using System.Data.Common;
using SharpOra.Internal;

namespace SharpOra;

/// <summary>
/// A data source for one connection string, with its own connection pool.
/// Register it as a singleton (e.g. in dependency injection) and create
/// connections from it.
/// </summary>
public sealed class SharpOraDataSource : DbDataSource
{
    private readonly string _connectionString;
    private readonly SharpOraConnectionStringBuilder _settings;
    private ConnectionPool? _pool;

    /// <summary>Creates a data source for the given connection string.</summary>
    public SharpOraDataSource(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _connectionString = connectionString;
        _settings = new SharpOraConnectionStringBuilder(connectionString);
    }

    /// <summary>The connection string (password removed unless Persist Security Info is set).</summary>
    public override string ConnectionString =>
        _settings.PersistSecurityInfo ? _connectionString : _settings.ConnectionStringWithoutPassword();

    internal ConnectionPool? Pool => _settings.Pooling ? _pool ??= ConnectionPool.CreateUnregistered(_settings) : null;

    internal string FullConnectionString => _connectionString;

    /// <summary>Creates a new (closed) connection.</summary>
    public new SharpOraConnection CreateConnection() => (SharpOraConnection)CreateDbConnection();

    /// <summary>Creates and opens a connection.</summary>
    public new SharpOraConnection OpenConnection() => (SharpOraConnection)base.OpenConnection();

    /// <summary>Creates and opens a connection.</summary>
    public new async ValueTask<SharpOraConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
        (SharpOraConnection)await base.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override DbConnection CreateDbConnection() => new SharpOraConnection(this);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _pool?.Dispose();
        base.Dispose(disposing);
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsyncCore()
    {
        _pool?.Dispose();
        return base.DisposeAsyncCore();
    }
}
