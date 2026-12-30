using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpOra.Internal;

namespace SharpOra;

/// <summary>A connection to an Oracle database.</summary>
public sealed class SharpOraConnection : DbConnection
{
    private string _connectionString = string.Empty;
    private ConnectionSettings _settings = ConnectionSettings.Empty;
    private ConnectionState _state = ConnectionState.Closed;
    private OracleSession? _session;
    private ConnectionPool? _pool;
    private string _serverVersion = string.Empty;

    /// <summary>Creates a connection with no connection string.</summary>
    public SharpOraConnection()
    {
    }

    /// <summary>Creates a connection with the given connection string.</summary>
    public SharpOraConnection(string connectionString)
    {
        ConnectionString = connectionString;
    }

    internal SharpOraConnection(SharpOraDataSource dataSource)
    {
        _settings = dataSource.Settings;
        _connectionString = _settings.PublicConnectionString;
        _pool = dataSource.Pool;
    }

    /// <inheritdoc />
    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set
        {
            if (_state != ConnectionState.Closed)
                throw new InvalidOperationException("The connection string cannot be changed while the connection is open.");
            value ??= string.Empty;
            _pool = ConnectionPool.Find(value);
            _settings = _pool?.Settings ?? new ConnectionSettings(value);
            _connectionString = value;
        }
    }

    /// <summary>The service name of the database (Oracle has no "current database" to change).</summary>
    public override string Database => _session?.ServiceName ?? string.Empty;

    /// <inheritdoc />
    public override string DataSource => _settings.DataSource;

    /// <summary>The database version, e.g. "12.1.0.1.0". Requires an open connection.</summary>
    public override string ServerVersion
    {
        get
        {
            if (_state != ConnectionState.Open)
                throw new InvalidOperationException("The connection is not open.");
            return _serverVersion;
        }
    }

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <inheritdoc />
    public override int ConnectionTimeout => _settings.ConnectionTimeout;

    /// <summary>The Oracle session id (SID) of the connection.</summary>
    public int SessionId => (int)(Session.SessionId);

    /// <summary>The factory that creates SharpOra objects.</summary>
    protected override DbProviderFactory DbProviderFactory => SharpOraFactory.Instance;

    internal OracleSession Session =>
        _session ?? throw new InvalidOperationException("The connection is not open.");

    /// <summary>The session if the connection is open, for calls from other threads.</summary>
    internal OracleSession? CurrentSession => _session;

    internal SharpOraTransaction? Transaction { get; set; }

    // The readers to close with the connection. Any number of them can be open:
    // each has its own server cursor and rows, and only the round trips take
    // turns. Nested cursors are not here, they end with their parent.
    private readonly List<SharpOraDataReader> _readers = [];

    internal void AddReader(SharpOraDataReader reader)
    {
        lock (_readers)
            _readers.Add(reader);
    }

    internal void RemoveReader(SharpOraDataReader reader)
    {
        lock (_readers)
        {
            // most often the last one opened is the first one closed
            int index = _readers.LastIndexOf(reader);
            if (index >= 0)
                _readers.RemoveAt(index);
        }
    }

    private SharpOraDataReader[] TakeReaders()
    {
        lock (_readers)
        {
            if (_readers.Count == 0)
                return [];
            var readers = _readers.ToArray();
            _readers.Clear();
            return readers;
        }
    }

    /// <inheritdoc />
    public override void Open() => OpenAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task OpenAsync(CancellationToken cancellationToken) => OpenAsync(async: true, cancellationToken).AsTask();

    private async ValueTask OpenAsync(bool async, CancellationToken cancellationToken)
    {
        if (_state != ConnectionState.Closed)
            throw new InvalidOperationException("The connection is already open.");
        if (string.IsNullOrWhiteSpace(_settings.DataSource))
            throw new InvalidOperationException("The connection string does not specify a Data Source.");
        cancellationToken.ThrowIfCancellationRequested();

        _state = ConnectionState.Connecting;
        try
        {
            if (_settings.Pooling)
            {
                _pool ??= ConnectionPool.Get(_settings);
                _session = await _pool.RentAsync(async, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _session = await ConnectionPool.OpenSessionAsync(_settings, async, cancellationToken).ConfigureAwait(false);
            }
            _serverVersion = _session.ServerVersionString;
            _state = ConnectionState.Open;
        }
        catch
        {
            _state = ConnectionState.Closed;
            _session = null;
            throw;
        }
        // hides the password; the connection can still be opened again
        _connectionString = _settings.PublicConnectionString;
        OnStateChange(StateOpened);
    }

    private static readonly StateChangeEventArgs StateOpened = new(ConnectionState.Closed, ConnectionState.Open);
    private static readonly StateChangeEventArgs StateClosed = new(ConnectionState.Open, ConnectionState.Closed);

    /// <inheritdoc />
    public override void Close() => CloseAsync(async: false).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task CloseAsync() => CloseAsync(async: true).AsTask();

    private async ValueTask CloseAsync(bool async)
    {
        if (_state == ConnectionState.Closed)
            return;
        // release the cursors of the readers while the session is still attached
        foreach (var reader in TakeReaders())
            reader.CloseFromConnection();
        var session = _session;
        _session = null;
        if (Transaction is { } tx)
        {
            Transaction = null;
            tx.Complete();
        }
        if (session is not null)
        {
            if (_pool is not null && _settings.Pooling)
                await _pool.ReturnAsync(session, async).ConfigureAwait(false);
            else
                await session.CloseAsync(async).ConfigureAwait(false);
        }
        _state = ConnectionState.Closed;
        OnStateChange(StateClosed);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Close();
        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await CloseAsync(async: true).ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Oracle has no notion of changing the current database.</summary>
    public override void ChangeDatabase(string databaseName) =>
        throw new NotSupportedException("Oracle does not support changing the database of a connection.");

    /// <summary>Checks that the connection is alive with a round trip to the server.</summary>
    public bool Ping()
    {
        try
        {
            PingAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();
            return true;
        }
        catch (SharpOraException)
        {
            return false;
        }
    }

    /// <summary>Checks that the connection is alive with a round trip to the server.</summary>
    public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await PingAsync(async: true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SharpOraException)
        {
            return false;
        }
    }

    private async ValueTask PingAsync(bool async, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = Session;
        using var operation = session.BeginOperation(this, cancellationToken);
        try
        {
            await session.PingAsync(async).ConfigureAwait(false);
        }
        catch (SharpOraException e) when (operation.Translate(e) is { } translated)
        {
            throw translated;
        }
    }

    /// <summary>Creates a command associated with this connection.</summary>
    public new SharpOraCommand CreateCommand() => new() { Connection = this };

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand() => CreateCommand();

    /// <summary>Starts a transaction (Read Committed).</summary>
    public new SharpOraTransaction BeginTransaction() => BeginTransaction(IsolationLevel.ReadCommitted);

    /// <summary>Starts a transaction with the given isolation level (ReadCommitted or Serializable).</summary>
    public new SharpOraTransaction BeginTransaction(IsolationLevel isolationLevel) =>
        BeginTransactionAsync(isolationLevel, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginTransaction(isolationLevel);

    /// <inheritdoc />
    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken) =>
        await BeginTransactionAsync(isolationLevel, async: true, cancellationToken).ConfigureAwait(false);

    private async ValueTask<SharpOraTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, bool async, CancellationToken cancellationToken)
    {
        if (_state != ConnectionState.Open)
            throw new InvalidOperationException("The connection is not open.");
        if (Transaction is not null)
            throw new InvalidOperationException("A transaction is already active on this connection; Oracle does not support nested transactions.");
        if (isolationLevel == IsolationLevel.Unspecified)
            isolationLevel = IsolationLevel.ReadCommitted;
        string? statement = isolationLevel switch
        {
            IsolationLevel.ReadCommitted => null,
            IsolationLevel.Serializable => "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
            _ => throw new ArgumentException($"Isolation level {isolationLevel} is not supported by Oracle; use ReadCommitted or Serializable.", nameof(isolationLevel)),
        };
        if (statement is not null)
        {
            using var cmd = CreateCommand();
            cmd.CommandText = statement;
            cmd.SuppressAutoCommit = true;
            await cmd.ExecuteNonQueryAsync(async, cancellationToken).ConfigureAwait(false);
        }
        var tx = new SharpOraTransaction(this, isolationLevel);
        Transaction = tx;
        return tx;
    }

    /// <summary>Closes all idle pooled connections for this connection's connection string.</summary>
    public static void ClearPool(SharpOraConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection._pool is { } pool)
            pool.Clear(); // also the pool of a data source
        else
            ConnectionPool.Clear(connection._settings);
    }

    /// <summary>Closes all idle pooled connections of every pool.</summary>
    public static void ClearAllPools() => ConnectionPool.ClearAll();

    /// <summary>
    /// The connection is broken (for example after a network failure): it must
    /// be closed and must not go back to the pool.
    /// </summary>
    internal bool IsBroken => _session is { IsBroken: true };

    /// <summary>Returns schema information (only the "MetaDataCollections" collection is supported).</summary>
    public override DataTable GetSchema() => GetSchema("MetaDataCollections");

    /// <summary>Returns schema information (only the "MetaDataCollections" collection is supported).</summary>
    public override DataTable GetSchema(string collectionName) => GetSchema(collectionName, []);

    /// <summary>Returns schema information (only the "MetaDataCollections" collection is supported).</summary>
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues)
    {
        if (!string.Equals(collectionName, "MetaDataCollections", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"Schema collection '{collectionName}' is not supported.");
        var table = new DataTable("MetaDataCollections");
        table.Columns.Add("CollectionName", typeof(string));
        table.Columns.Add("NumberOfRestrictions", typeof(int));
        table.Columns.Add("NumberOfIdentifierParts", typeof(int));
        table.Rows.Add("MetaDataCollections", 0, 0);
        return table;
    }
}
