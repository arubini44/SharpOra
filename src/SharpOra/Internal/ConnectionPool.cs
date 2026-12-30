using System.Collections.Concurrent;

namespace SharpOra.Internal;

/// <summary>
/// A pool of physical sessions for one connection string. Sessions are
/// handed out LIFO; a semaphore bounds the total number of sessions.
/// </summary>
internal sealed class ConnectionPool : IDisposable
{
    private static readonly ConcurrentDictionary<string, ConnectionPool> Pools = new(StringComparer.Ordinal);

    private readonly ConnectionSettings _settings;
    private readonly SemaphoreSlim _slots;
    private readonly Stack<IdleSession> _idle = new();
    private readonly Lock _lock = new();
    private readonly Timer _pruneTimer;
    private int _generation;
    private int _total;
    private volatile bool _disposed;

    private readonly record struct IdleSession(OracleSession Session, long ReturnedAt);

    /// <summary>Creates a pool that is not registered globally (used by data sources).</summary>
    public ConnectionPool(ConnectionSettings settings)
    {
        _settings = settings;
        int max = settings.MaxPoolSize;
        if (settings.MinPoolSize > max)
            throw new ArgumentException("Min Pool Size cannot be greater than Max Pool Size.");
        _slots = new SemaphoreSlim(max, max);
        var interval = TimeSpan.FromSeconds(Math.Clamp(_settings.ConnectionIdleTimeout / 2.0, 1, 30));
        _pruneTimer = new Timer(static s => ((ConnectionPool)s!).Prune(), this, interval, interval);
    }

    public ConnectionSettings Settings => _settings;

    /// <summary>The registered pool for a connection string, if there is one already.</summary>
    public static ConnectionPool? Find(string connectionString) => Pools.GetValueOrDefault(connectionString);

    /// <summary>The registered pool for the settings, created at the first use.</summary>
    public static ConnectionPool Get(ConnectionSettings settings)
    {
        if (Pools.TryGetValue(settings.ConnectionString, out var pool))
            return pool;
        // GetOrAdd alone could create two pools: the timer would keep the one in excess alive
        lock (Pools)
            return Pools.GetOrAdd(settings.ConnectionString, static (_, s) => new ConnectionPool(s), settings);
    }

    /// <summary>Clears the registered pools for the settings, also when these have lost the password after an open.</summary>
    public static void Clear(ConnectionSettings settings)
    {
        if (Find(settings.ConnectionString) is { } pool)
        {
            pool.Clear();
            return;
        }
        foreach (var p in Pools.Values)
        {
            if (string.Equals(p._settings.ConnectionStringWithoutPassword, settings.ConnectionStringWithoutPassword, StringComparison.Ordinal))
                p.Clear();
        }
    }

    public static void ClearAll()
    {
        foreach (var pool in Pools.Values)
            pool.Clear();
    }

    public static async ValueTask<OracleSession> OpenSessionAsync(ConnectionSettings settings, bool async, CancellationToken cancellationToken)
    {
        var session = new OracleSession();
        try
        {
            await session.OpenAsync(new SessionSettings
            {
                DataSource = settings.DataSource,
                TnsAdmin = settings.TnsAdmin,
                User = settings.UserId,
                Password = settings.Password,
                ConnectTimeout = settings.OpenTimeout,
                AuthModeFlags = settings.AuthMode,
            }, async, cancellationToken).ConfigureAwait(false);
            session.StatementCacheSize = settings.StatementCacheSize;
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public async ValueTask<OracleSession> RentAsync(bool async, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var timeout = _settings.OpenTimeout;
        bool acquired = async
            ? await _slots.WaitAsync(timeout, cancellationToken).ConfigureAwait(false)
            : _slots.Wait(timeout, cancellationToken);
        if (!acquired)
            throw new SharpOraException($"Timed out after {timeout.TotalSeconds:0} seconds waiting for a connection from the pool (Max Pool Size = {_settings.MaxPoolSize}).", SharpOraException.ErrorConnectionFailed);
        try
        {
            while (true)
            {
                OracleSession? session = null;
                lock (_lock)
                {
                    if (_idle.Count > 0)
                        session = _idle.Pop().Session;
                }
                if (session is null)
                    break;
                // CheckIdle notices, without a round trip, a connection that
                // the server or a firewall has closed in the meantime
                if (!IsUsable(session) || !session.CheckIdle())
                {
                    await DestroyAsync(session, async).ConfigureAwait(false);
                    continue;
                }
                if (_settings.ValidateConnection && !await ValidateAsync(session, async, (int)timeout.TotalSeconds, cancellationToken).ConfigureAwait(false))
                {
                    await DestroyAsync(session, async).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }
                return session;
            }

            var created = await OpenSessionAsync(_settings, async, cancellationToken).ConfigureAwait(false);
            created.PoolGeneration = Volatile.Read(ref _generation);
            created.CreatedAt = Environment.TickCount64;
            Interlocked.Increment(ref _total);
            return created;
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    /// <summary>Pings the server; a connection that does not answer in time is not valid.</summary>
    private static async ValueTask<bool> ValidateAsync(OracleSession session, bool async, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var operation = session.BeginOperation(owner: null, cancellationToken, timeoutSeconds);
        try
        {
            await session.PingAsync(async).ConfigureAwait(false);
            return true;
        }
        catch (SharpOraException)
        {
            return false;
        }
    }

    private bool IsUsable(OracleSession session)
    {
        // a pending error means that the server is about to close the session
        if (!session.IsOpen || session.ReadBuffer.PendingErrorNum != 0 || session.PoolGeneration != Volatile.Read(ref _generation))
            return false;
        int lifetime = _settings.ConnectionLifetime;
        return lifetime <= 0 || Environment.TickCount64 - session.CreatedAt < lifetime * 1000L;
    }

    public async ValueTask ReturnAsync(OracleSession session, bool async)
    {
        try
        {
            // Like ODP.NET: uncommitted work is rolled back when a connection
            // goes back to the pool. A session still used by another thread
            // cannot be given to anybody else.
            if (session.IsOpen && (session.IsBusy || (session.TxnInProgress && !await session.TryRollbackAsync(async).ConfigureAwait(false))))
                session.MarkBroken();
            if (_disposed || !IsUsable(session))
            {
                await DestroyAsync(session, async).ConfigureAwait(false);
                return;
            }
            session.TrimBuffers();
            lock (_lock)
                _idle.Push(new IdleSession(session, Environment.TickCount64));
        }
        finally
        {
            _slots.Release();
        }
    }

    private async ValueTask DestroyAsync(OracleSession session, bool async)
    {
        Interlocked.Decrement(ref _total);
        await session.CloseAsync(async).ConfigureAwait(false);
    }

    private void Prune()
    {
        List<OracleSession>? toClose = null;
        long now = Environment.TickCount64;
        long idleTimeout = _settings.ConnectionIdleTimeout * 1000L;
        lock (_lock)
        {
            if (_idle.Count == 0)
                return;
            // the stack is LIFO: the oldest idle sessions are at the bottom
            var items = _idle.ToArray(); // top (newest) first
            _idle.Clear();
            var kept = new List<IdleSession>(items.Length);
            for (int i = items.Length - 1; i >= 0; i--) // oldest first
            {
                var item = items[i];
                bool expired = (idleTimeout > 0 && now - item.ReturnedAt > idleTimeout && Volatile.Read(ref _total) - (toClose?.Count ?? 0) > _settings.MinPoolSize)
                               || !IsUsable(item.Session);
                if (expired)
                    (toClose ??= []).Add(item.Session);
                else
                    kept.Add(item);
            }
            // push back oldest first so the newest ends up on top again
            foreach (var item in kept)
                _idle.Push(item);
        }
        if (toClose is null)
            return;
        foreach (var session in toClose)
        {
            Interlocked.Decrement(ref _total);
            try
            {
                session.CloseAsync(async: false).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // best effort: the timer must never throw
            }
        }
    }

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        List<OracleSession> toClose;
        lock (_lock)
        {
            toClose = _idle.Select(i => i.Session).ToList();
            _idle.Clear();
        }
        foreach (var session in toClose)
        {
            Interlocked.Decrement(ref _total);
            try
            {
                session.CloseAsync(async: false).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // best effort: one failing logoff must not leak the other sessions
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pruneTimer.Dispose();
        Clear();
    }
}
