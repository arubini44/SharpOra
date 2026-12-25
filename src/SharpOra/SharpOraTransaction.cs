using System.Data;
using System.Data.Common;

namespace SharpOra;

/// <summary>
/// A local transaction. While a transaction is active, statements on the
/// connection are not auto-committed; outside a transaction every statement
/// commits on success (like ODP.NET).
/// </summary>
public sealed class SharpOraTransaction : DbTransaction
{
    private SharpOraConnection? _connection;
    private readonly IsolationLevel _isolationLevel;

    internal SharpOraTransaction(SharpOraConnection connection, IsolationLevel isolationLevel)
    {
        _connection = connection;
        _isolationLevel = isolationLevel;
    }

    /// <summary>The connection of the transaction (null once it has completed).</summary>
    public new SharpOraConnection? Connection => _connection;

    /// <inheritdoc />
    protected override DbConnection? DbConnection => _connection;

    /// <inheritdoc />
    public override IsolationLevel IsolationLevel => _isolationLevel;

    /// <summary>True once committed or rolled back.</summary>
    public bool IsCompleted => _connection is null;

    /// <inheritdoc />
    public override void Commit() => CompleteAsync(commit: true, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task CommitAsync(CancellationToken cancellationToken = default) =>
        CompleteAsync(commit: true, async: true, cancellationToken).AsTask();

    /// <inheritdoc />
    public override void Rollback() => CompleteAsync(commit: false, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task RollbackAsync(CancellationToken cancellationToken = default) =>
        CompleteAsync(commit: false, async: true, cancellationToken).AsTask();

    private async ValueTask CompleteAsync(bool commit, bool async, CancellationToken cancellationToken)
    {
        var conn = _connection ?? throw new InvalidOperationException("The transaction has already been committed or rolled back.");
        if (conn.State != ConnectionState.Open)
            throw new InvalidOperationException("The connection is not open.");
        conn.CheckNoOpenReader();
        // Once sent, a commit is not interrupted: its outcome would be unknown.
        // A rollback always goes through, even with a token that is already
        // cancelled: that may well be the reason for it.
        if (commit)
            cancellationToken.ThrowIfCancellationRequested();
        var session = conn.Session;
        using (session.BeginOperation(this))
        {
            if (commit)
                await session.CommitAsync(async).ConfigureAwait(false);
            else
                await session.RollbackAsync(async).ConfigureAwait(false);
        }
        Complete();
    }

    /// <summary>Detaches the transaction from its connection.</summary>
    internal void Complete()
    {
        if (_connection is { } conn && ReferenceEquals(conn.Transaction, this))
            conn.Transaction = null;
        _connection = null;
    }

    /// <summary>Rolls back the transaction if it has not been completed.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && _connection is { State: ConnectionState.Open } && !_connection.IsBroken)
        {
            try
            {
                Rollback();
            }
            catch (SharpOraException)
            {
                Complete();
            }
        }
        Complete();
        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (_connection is { State: ConnectionState.Open } && !_connection.IsBroken)
        {
            try
            {
                await RollbackAsync().ConfigureAwait(false);
            }
            catch (SharpOraException)
            {
                Complete();
            }
        }
        Complete();
        GC.SuppressFinalize(this);
    }
}
