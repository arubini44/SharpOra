using System.Collections.Concurrent;
using SharpOra.Internal.Protocol;

namespace SharpOra.Internal;

/// <summary>
/// A pool of physical sessions for one connection string. Sessions are
/// handed out LIFO; a semaphore bounds the total number of sessions.
/// </summary>
internal sealed class ConnectionPool : IDisposable
{
    private static readonly ConcurrentDictionary<string, ConnectionPool> Pools = new(StringComparer.Ordinal);

    private readonly SharpOraConnectionStringBuilder _settings;
    private readonly SemaphoreSlim _slots;
    private readonly Stack<IdleSession> _idle = new();
    private readonly Lock _lock = new();
    private readonly Timer _pruneTimer;
    private int _generation;
    private int _total;
    private bool _disposed;

    private readonly record struct IdleSession(OracleSession Session, long ReturnedAt);

    private ConnectionPool(SharpOraConnectionStringBuilder settings)
    {
        _settings = new SharpOraConnectionStringBuilder(settings.ConnectionString);
        int max = Math.Max(1, _settings.MaxPoolSize);
        if (_settings.MinPoolSize > max)
            throw new ArgumentException("Min Pool Size cannot be greater than Max Pool Size.");
        _slots = new SemaphoreSlim(max, max);
        var interval = TimeSpan.FromSeconds(Math.Clamp(_settings.ConnectionIdleTimeout / 2.0, 1, 30));
        _pruneTimer = new Timer(static s => ((ConnectionPool)s!).Prune(), this, interval, interval);
    }

    public static ConnectionPool Get(string connectionString, SharpOraConnectionStringBuilder settings) =>
        Pools.GetOrAdd(connectionString, static (_, s) => new ConnectionPool(s), settings);

    /// <summary>Creates a pool that is not registered globally (used by data sources).</summary>
    public static ConnectionPool CreateUnregistered(SharpOraConnectionStringBuilder settings) => new(settings);

    public static void Clear(string connectionString, SharpOraConnectionStringBuilder settings)
    {
        if (Pools.TryGetValue(connectionString, out var pool))
        {
            pool.Clear();
            return;
        }
        // the connection string may have had its password removed after open
        foreach (var p in Pools.Values)
        {
            if (string.Equals(p._settings.ConnectionStringWithoutPassword(), settings.ConnectionStringWithoutPassword(), StringComparison.Ordinal))
                p.Clear();
        }
    }

    public static void ClearAll()
    {
        foreach (var pool in Pools.Values)
            pool.Clear();
    }

    public static async ValueTask<OracleSession> OpenSessionAsync(SharpOraConnectionStringBuilder settings, bool async, CancellationToken cancellationToken)
    {
        uint authMode = settings.DbaPrivilege.ToUpperInvariant() switch
        {
            "SYSDBA" => TnsConst.AuthModeSysDba,
            "SYSOPER" => TnsConst.AuthModeSysOper,
            _ => 0,
        };
        var session = new OracleSession();
        try
        {
            await session.OpenAsync(new SessionSettings
            {
                DataSource = settings.DataSource,
                User = settings.UserId,
                Password = settings.Password,
                ConnectTimeout = TimeSpan.FromSeconds(settings.ConnectionTimeout <= 0 ? 15 : settings.ConnectionTimeout),
                AuthModeFlags = authMode,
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
        var timeout = TimeSpan.FromSeconds(_settings.ConnectionTimeout <= 0 ? 15 : _settings.ConnectionTimeout);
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
                if (!IsUsable(session))
                {
                    await DestroyAsync(session, async).ConfigureAwait(false);
                    continue;
                }
                if (_settings.ValidateConnection)
                {
                    try
                    {
                        await session.PingAsync(async, cancellationToken).ConfigureAwait(false);
                    }
                    catch (SharpOraException)
                    {
                        await DestroyAsync(session, async).ConfigureAwait(false);
                        continue;
                    }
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

    private bool IsUsable(OracleSession session)
    {
        if (!session.IsOpen || session.PoolGeneration != Volatile.Read(ref _generation))
            return false;
        int lifetime = _settings.ConnectionLifetime;
        return lifetime <= 0 || Environment.TickCount64 - session.CreatedAt < lifetime * 1000L;
    }

    public async ValueTask ReturnAsync(OracleSession session, bool async)
    {
        try
        {
            if (session.IsOpen && session.TxnInProgress)
            {
                // like ODP.NET: uncommitted work is rolled back when a
                // connection goes back to the pool
                try
                {
                    await session.RollbackAsync(async, CancellationToken.None).ConfigureAwait(false);
                }
                catch (SharpOraException)
                {
                    session.MarkBroken();
                }
            }
            if (_disposed || !IsUsable(session))
            {
                await DestroyAsync(session, async).ConfigureAwait(false);
                return;
            }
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
