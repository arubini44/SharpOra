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
    private readonly ConnectionSettings _settings;
    private readonly Lazy<ConnectionPool>? _pool;

    /// <summary>Creates a data source for the given connection string.</summary>
    public SharpOraDataSource(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _settings = new ConnectionSettings(connectionString);
        if (_settings.Pooling)
            _pool = new Lazy<ConnectionPool>(() => new ConnectionPool(_settings));
    }

    /// <summary>The connection string (password removed unless Persist Security Info is set).</summary>
    public override string ConnectionString => _settings.PublicConnectionString;

    internal ConnectionPool? Pool => _pool?.Value;

    internal ConnectionSettings Settings => _settings;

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
            DisposePool();
        base.Dispose(disposing);
    }

    private void DisposePool()
    {
        if (_pool is { IsValueCreated: true })
            _pool.Value.Dispose();
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsyncCore()
    {
        DisposePool();
        return base.DisposeAsyncCore();
    }
}
