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

    /// <summary>Savepoints are supported.</summary>
    public override bool SupportsSavepoints => true;

    /// <summary>
    /// Creates a savepoint, or moves the existing one with the same name here.
    /// Names that are not plain identifiers are quoted; case does not matter
    /// for the others.
    /// </summary>
    /// <param name="savepointName">The name of the savepoint.</param>
    public override void Save(string savepointName) =>
        SavepointAsync("savepoint ", savepointName, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc cref="Save(string)" />
    /// <param name="savepointName">The name of the savepoint.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    public override Task SaveAsync(string savepointName, CancellationToken cancellationToken = default) =>
        SavepointAsync("savepoint ", savepointName, async: true, cancellationToken).AsTask();

    /// <summary>Undoes what was done after the savepoint. The transaction and the savepoint remain.</summary>
    /// <param name="savepointName">The name of the savepoint.</param>
    public override void Rollback(string savepointName) =>
        SavepointAsync("rollback to savepoint ", savepointName, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc cref="Rollback(string)" />
    /// <param name="savepointName">The name of the savepoint.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    public override Task RollbackAsync(string savepointName, CancellationToken cancellationToken = default) =>
        SavepointAsync("rollback to savepoint ", savepointName, async: true, cancellationToken).AsTask();

    /// <summary>Does nothing: Oracle has no such statement, savepoints end with the transaction.</summary>
    /// <param name="savepointName">The name of the savepoint.</param>
    public override void Release(string savepointName)
    {
        _ = QuoteSavepoint(savepointName);
        _ = ActiveConnection();
    }

    private async ValueTask SavepointAsync(string statement, string name, bool async, CancellationToken cancellationToken)
    {
        var sql = statement + QuoteSavepoint(name);
        var conn = ActiveConnection();
        cancellationToken.ThrowIfCancellationRequested();
        var command = new SharpOraCommand(sql, conn) { Transaction = this };
        await using (command.ConfigureAwait(false))
        {
            if (async)
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            else
                command.ExecuteNonQuery();
        }
    }

    private static string QuoteSavepoint(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, "savepointName");
        // a savepoint name cannot be a bind variable
        if (name.AsSpan().IndexOfAny('"', '\0') >= 0)
            throw new ArgumentException("A savepoint name cannot contain double quotes.", "savepointName");
        bool plain = char.IsAsciiLetter(name[0]);
        foreach (char c in name)
            plain &= char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#';
        // quoted in the way Oracle stores it, so that reserved words can be used as well
        return $"\"{(plain ? name.ToUpperInvariant() : name)}\"";
    }

    private SharpOraConnection ActiveConnection()
    {
        var conn = _connection ?? throw new InvalidOperationException("The transaction has already been committed or rolled back.");
        if (conn.State != ConnectionState.Open)
            throw new InvalidOperationException("The connection is not open.");
        return conn;
    }

    private async ValueTask CompleteAsync(bool commit, bool async, CancellationToken cancellationToken)
    {
        var conn = ActiveConnection();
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
