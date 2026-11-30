using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using SharpOra.Internal;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Codecs;
using SharpOra.Internal.Protocol.Messages;

namespace SharpOra;

/// <summary>A SQL statement or PL/SQL block to execute against an Oracle database.</summary>
public sealed class SharpOraCommand : DbCommand
{
    private string _commandText = string.Empty;
    private SharpOraConnection? _connection;
    private SharpOraTransaction? _transaction;
    private int _commandTimeout;
    private int _fetchSize = 100;

    /// <summary>Creates a command.</summary>
    public SharpOraCommand()
    {
    }

    /// <summary>Creates a command with the given text.</summary>
    public SharpOraCommand(string commandText)
    {
        CommandText = commandText;
    }

    /// <summary>Creates a command with the given text for the given connection.</summary>
    public SharpOraCommand(string commandText, SharpOraConnection connection)
    {
        CommandText = commandText;
        Connection = connection;
    }

    /// <summary>The SQL text, PL/SQL block, or stored procedure name (with <see cref="CommandType.StoredProcedure"/>).</summary>
    [AllowNull]
    public override string CommandText
    {
        get => _commandText;
        set => _commandText = value ?? string.Empty;
    }

    /// <summary>Timeout in seconds (0 = no timeout, the default as in ODP.NET). When it expires the call is interrupted and ORA-01013 is raised.</summary>
    public override int CommandTimeout
    {
        get => _commandTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _commandTimeout = value;
        }
    }

    /// <inheritdoc />
    public override CommandType CommandType { get; set; } = CommandType.Text;

    /// <summary>
    /// When true (the default) parameters are matched to bind variables by
    /// name; when false, by position.
    /// </summary>
    public bool BindByName { get; set; } = true;

    /// <summary>
    /// Number of rows fetched per round trip (default 100). Note: unlike
    /// ODP.NET's FetchSize, this is a row count, not a byte count.
    /// </summary>
    public int FetchSize
    {
        get => _fetchSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _fetchSize = value;
        }
    }

    /// <summary>The connection used by the command.</summary>
    public new SharpOraConnection? Connection
    {
        get => _connection;
        set => _connection = value;
    }

    /// <inheritdoc />
    protected override DbConnection? DbConnection
    {
        get => _connection;
        set => _connection = (SharpOraConnection?)value;
    }

    /// <summary>The parameters of the command.</summary>
    public new SharpOraParameterCollection Parameters { get; } = new();

    /// <inheritdoc />
    protected override DbParameterCollection DbParameterCollection => Parameters;

    /// <summary>The transaction of the command (informational: the connection's transaction is always used).</summary>
    public new SharpOraTransaction? Transaction
    {
        get => _transaction;
        set => _transaction = value;
    }

    /// <inheritdoc />
    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set => _transaction = (SharpOraTransaction?)value;
    }

    /// <inheritdoc />
    public override bool DesignTimeVisible { get; set; }

    /// <inheritdoc />
    public override UpdateRowSource UpdatedRowSource { get; set; } = UpdateRowSource.None;

    /// <summary>Used internally to run statements that must not commit (SET TRANSACTION).</summary>
    internal bool SuppressAutoCommit { get; set; }

    /// <summary>Creates a parameter.</summary>
    public new SharpOraParameter CreateParameter() => new();

    /// <inheritdoc />
    protected override DbParameter CreateDbParameter() => CreateParameter();

    /// <summary>Statements are prepared (and cached) on first execution: this is a no-op.</summary>
    public override void Prepare()
    {
    }

    /// <summary>Interrupts the call currently running on the command's connection (it fails with ORA-01013).</summary>
    public override void Cancel()
    {
        if (_connection is { State: ConnectionState.Open } conn)
            conn.Session.SendBreak();
    }

    // ------------------------------------------------------------------
    // execution entry points
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public override int ExecuteNonQuery() => ExecuteNonQueryAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
        ExecuteNonQueryAsync(async: true, cancellationToken).AsTask();

    internal async ValueTask<int> ExecuteNonQueryAsync(bool async, CancellationToken cancellationToken)
    {
        var reader = await ExecuteReaderAsync(CommandBehavior.Default, async, cancellationToken).ConfigureAwait(false);
        int affected = reader.RecordsAffected;
        if (async)
            await reader.DisposeAsync().ConfigureAwait(false);
        else
            reader.Dispose();
        return affected;
    }

    /// <inheritdoc />
    public override object? ExecuteScalar() => ExecuteScalarAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) =>
        ExecuteScalarAsync(async: true, cancellationToken).AsTask();

    private async ValueTask<object?> ExecuteScalarAsync(bool async, CancellationToken cancellationToken)
    {
        var reader = await ExecuteReaderAsync(CommandBehavior.SingleRow, async, cancellationToken).ConfigureAwait(false);
        try
        {
            if (reader.FieldCount > 0 && (async ? await reader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read()))
                return reader.GetValue(0);
            return null;
        }
        finally
        {
            if (async)
                await reader.DisposeAsync().ConfigureAwait(false);
            else
                reader.Dispose();
        }
    }

    /// <summary>Executes the command and returns a reader.</summary>
    public new SharpOraDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);

    /// <summary>Executes the command and returns a reader.</summary>
    public new SharpOraDataReader ExecuteReader(CommandBehavior behavior) =>
        ExecuteReaderAsync(behavior, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Executes the command and returns a reader.</summary>
    public new Task<SharpOraDataReader> ExecuteReaderAsync(CancellationToken cancellationToken = default) =>
        ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);

    /// <summary>Executes the command and returns a reader.</summary>
    public new Task<SharpOraDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken = default) =>
        ExecuteReaderAsync(behavior, async: true, cancellationToken).AsTask();

    /// <inheritdoc />
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

    /// <inheritdoc />
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
        await ExecuteReaderAsync(behavior, async: true, cancellationToken).ConfigureAwait(false);

    // ------------------------------------------------------------------
    // core
    // ------------------------------------------------------------------

    private SharpOraConnection CheckConnection()
    {
        var conn = _connection ?? throw new InvalidOperationException("The command has no connection.");
        if (conn.State != ConnectionState.Open)
            throw new InvalidOperationException("The connection is not open.");
        if (string.IsNullOrWhiteSpace(_commandText))
            throw new InvalidOperationException("The command text is empty.");
        conn.CheckNoOpenReader();
        return conn;
    }

    private string BuildSql()
    {
        if (CommandType == CommandType.Text)
            return _commandText;
        if (CommandType == CommandType.TableDirect)
            return "SELECT * FROM " + _commandText;
        // stored procedure: BEGIN [:ret :=] name(args); END;
        var sb = new StringBuilder("BEGIN ");
        var ret = Parameters.Items.FirstOrDefault(p => p.Direction == ParameterDirection.ReturnValue);
        if (ret is not null)
            sb.Append(':').Append(BindPlaceholder(ret)).Append(" := ");
        sb.Append(_commandText).Append('(');
        bool first = true;
        foreach (var p in Parameters.Items)
        {
            if (p.Direction == ParameterDirection.ReturnValue)
                continue;
            if (!first)
                sb.Append(", ");
            first = false;
            if (BindByName)
                sb.Append(p.NormalizedName.Contains('"') ? p.NormalizedName : QuoteIfNeeded(p.NormalizedName)).Append(" => ");
            sb.Append(':').Append(BindPlaceholder(p));
        }
        sb.Append("); END;");
        return sb.ToString();
    }

    private static string BindPlaceholder(SharpOraParameter p)
    {
        var name = p.ParameterName.Trim().TrimStart(':');
        return name.Length > 0 ? QuoteIfNeeded(p.NormalizedName) : "P" + p.GetHashCode().ToString(CultureInfo.InvariantCulture);
    }

    private static string QuoteIfNeeded(string normalizedName)
    {
        foreach (char c in normalizedName)
        {
            if (!(char.IsUpper(c) || char.IsDigit(c) || c is '_' or '$' or '#'))
                return "\"" + normalizedName + "\"";
        }
        return normalizedName.Length > 0 && char.IsLetter(normalizedName[0]) ? normalizedName : "\"" + normalizedName + "\"";
    }

    internal async ValueTask<SharpOraDataReader> ExecuteReaderAsync(CommandBehavior behavior, bool async, CancellationToken cancellationToken)
    {
        var conn = CheckConnection();
        cancellationToken.ThrowIfCancellationRequested();
        var session = conn.Session;
        string sql = BuildSql();

        session.EnterBusy();
        Statement? stmt = null;
        bool readerOwnsStatement = false;
        var tempLobs = new List<LobLocator>();
        using var timeout = _commandTimeout > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(_commandTimeout)) : null;
        using var linked = timeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked?.Token ?? cancellationToken;
        try
        {
            using var registration = token.CanBeCanceled ? token.Register(static s => ((OracleSession)s!).SendBreak(), session) : default;
            stmt = session.StatementCache.Get(sql, session);
            var cursor = new CursorState(stmt, _fetchSize);
            var binds = BindParameters(stmt, session);
            await CreateTempLobsAsync(session, stmt, tempLobs, async, token).ConfigureAwait(false);

            var message = new ExecuteMessage(session, cursor)
            {
                AutoCommit = conn.Transaction is null && !SuppressAutoCommit && !stmt.IsQuery,
            };
            message.Preprocess();
            await session.ProcessMessageAsync(message, async, CancellationToken.None).ConfigureAwait(false);
            if (message.Resend)
                await session.ProcessMessageAsync(message, async, CancellationToken.None).ConfigureAwait(false);

            await ApplyOutParametersAsync(session, stmt, binds, async, token).ConfigureAwait(false);

            SharpOraDataReader reader;
            if (stmt.IsQuery && stmt.FetchVars is not null)
            {
                reader = new SharpOraDataReader(conn, this, cursor, behavior, ownsStatement: true, recordsAffected: -1);
                readerOwnsStatement = true;
                conn.OpenReader = reader;
            }
            else
            {
                int affected = stmt.IsDml ? (int)Math.Min(cursor.RowCount, int.MaxValue) : -1;
                reader = SharpOraDataReader.Empty(conn, this, behavior, affected);
            }
            return reader;
        }
        catch (SharpOraException e) when (e.Number == 1013 && token.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("The command was cancelled.", e, cancellationToken);
            throw new SharpOraException($"ORA-01013: The command timed out after {_commandTimeout} seconds.", 1013, e);
        }
        finally
        {
            foreach (var lob in tempLobs)
                LobOperations.FreeTemp(session, lob);
            if (stmt is not null && !readerOwnsStatement)
                session.StatementCache.Return(stmt, session);
            session.ExitBusy();
        }
    }

    /// <summary>Matches parameters to the bind variables of the statement.</summary>
    private List<(SharpOraParameter Parameter, BindVar Var)> BindParameters(Statement stmt, OracleSession session)
    {
        var result = new List<(SharpOraParameter, BindVar)>();
        if (stmt.Binds.Count == 0)
            return result;

        if (BindByName)
        {
            var byName = new Dictionary<string, SharpOraParameter>(StringComparer.Ordinal);
            foreach (var p in Parameters.Items)
                byName.TryAdd(p.NormalizedName, p);
            foreach (var name in stmt.BindNames)
            {
                if (!byName.TryGetValue(name, out var p))
                    throw new SharpOraException($"ORA-01008: not all variables bound (no parameter for bind variable :{name}).", 1008);
                var v = p.CreateBindVar(stmt.IsPlsql);
                CheckNChar(v, session);
                foreach (var info in stmt.BindsByName[name])
                    SetVar(stmt, info, v, session);
                result.Add((p, v));
            }
        }
        else
        {
            if (Parameters.Count != stmt.Binds.Count)
                throw new SharpOraException($"ORA-01008: not all variables bound (the statement has {stmt.Binds.Count} bind variables but {Parameters.Count} parameters were supplied).", 1008);
            for (int i = 0; i < stmt.Binds.Count; i++)
            {
                var p = Parameters.Items[i];
                var v = p.CreateBindVar(stmt.IsPlsql);
                CheckNChar(v, session);
                SetVar(stmt, stmt.Binds[i], v, session);
                result.Add((p, v));
            }
        }
        return result;
    }

    private static void CheckNChar(BindVar v, OracleSession session)
    {
        if (v.Metadata.CsForm == CsForm.NChar && session.Caps.NCharsetId != TnsConst.CharsetAl16Utf16)
            throw new NotSupportedException($"The national character set (id {session.Caps.NCharsetId}) is not supported; only AL16UTF16 is supported for NCHAR/NVARCHAR2/NCLOB binds.");
    }

    private static void SetVar(Statement stmt, BindInfo info, BindVar v, OracleSession session)
    {
        var m = v.Metadata;
        if (m.OraType == OraType.Cursor)
            stmt.BindsChanged = true;
        if (info.HasMetadata && stmt.CursorId != 0 && (info.OraType != m.OraType || info.CsForm != m.CsForm))
        {
            // The server keeps the parse of an open cursor (including the
            // select-list types derived from the binds) and would convert the
            // new values to the old types (ORA-01722, ORA-01867, ...): when a
            // bind changes type the statement must be parsed again.
            StatementCache.ClearCursor(stmt, session);
        }
        if (!info.HasMetadata || info.OraType != m.OraType || info.CsForm != m.CsForm
            || info.MaxSize != m.MaxSize || info.BufferSize != m.BufferSize)
        {
            info.OraType = m.OraType;
            info.CsForm = m.CsForm;
            info.MaxSize = m.MaxSize;
            info.BufferSize = m.BufferSize;
            info.HasMetadata = true;
            info.IsLong = session.Caps.IsLong(m.OraType, m.BufferSize);
            stmt.BindsChanged = true;
        }
        info.Var = v;
    }

    private static async ValueTask CreateTempLobsAsync(OracleSession session, Statement stmt, List<LobLocator> tempLobs, bool async, CancellationToken cancellationToken)
    {
        var done = new HashSet<BindVar>(ReferenceEqualityComparer.Instance);
        foreach (var info in stmt.Binds)
        {
            var v = info.Var!;
            if (!done.Add(v))
                continue;
            if (v.Metadata.OraType is OraType.Clob or OraType.Blob && v.Value is not null and not LobLocator)
            {
                var lob = await LobOperations.CreateTempWithValueAsync(session, v.Metadata.OraType, v.Metadata.CsForm, v.Value, async, cancellationToken).ConfigureAwait(false);
                tempLobs.Add(lob);
                v.Value = lob;
            }
        }
    }

    private async ValueTask ApplyOutParametersAsync(OracleSession session, Statement stmt, List<(SharpOraParameter Parameter, BindVar Var)> binds,
        bool async, CancellationToken cancellationToken)
    {
        foreach (var (p, v) in binds)
        {
            if (!p.IsOutputDirection)
                continue;
            if (!v.HasOutValue)
            {
                p.Value = DBNull.Value;
                continue;
            }
            if (v.OutValue is List<object?> list)
            {
                // DML RETURNING: one value per affected row
                var values = new object?[list.Count];
                for (int i = 0; i < list.Count; i++)
                    values[i] = await ConvertOutValueAsync(session, p, v, list[i], async, cancellationToken).ConfigureAwait(false);
                p.Value = values.Length switch
                {
                    0 => DBNull.Value,
                    1 => values[0],
                    _ => values,
                };
            }
            else
            {
                p.Value = await ConvertOutValueAsync(session, p, v, v.OutValue, async, cancellationToken).ConfigureAwait(false);
            }
        }
        _ = stmt;
    }

    private async ValueTask<object?> ConvertOutValueAsync(OracleSession session, SharpOraParameter p, BindVar v, object? outValue,
        bool async, CancellationToken cancellationToken)
    {
        switch (outValue)
        {
            case null:
                return DBNull.Value;
            case CursorState child:
                return new SharpOraDataReader(_connection!, this, child, CommandBehavior.Default, ownsStatement: false, recordsAffected: -1, isRefCursor: true);
            case LobLocator lob:
            {
                var value = await LobOperations.ReadAllAsync(session, lob, async, cancellationToken).ConfigureAwait(false);
                LobOperations.FreeTemp(session, lob);
                return value;
            }
            case string s:
                return s;
            case byte[] raw:
                return ConvertRaw(session, p, v.Metadata, raw);
            default:
                return outValue;
        }
    }

    private static object ConvertRaw(OracleSession session, SharpOraParameter p, ColumnMetadata m, byte[] raw)
    {
        if (m.OraType == OraType.Number)
        {
            return p.SharpOraDbType switch
            {
                SharpOraDbType.Int16 => checked((short)OracleNumberCodec.DecodeInt64(raw)),
                SharpOraDbType.Int32 => checked((int)OracleNumberCodec.DecodeInt64(raw)),
                SharpOraDbType.Int64 => OracleNumberCodec.DecodeInt64(raw),
                SharpOraDbType.Byte => checked((byte)OracleNumberCodec.DecodeInt64(raw)),
                SharpOraDbType.Double => OracleNumberCodec.DecodeDouble(raw),
                SharpOraDbType.Single => (float)OracleNumberCodec.DecodeDouble(raw),
                _ => OracleNumberCodec.DecodeDecimal(raw),
            };
        }
        if (m.OraType == OraType.Date && p.Value is DateOnly)
            return DateOnly.FromDateTime(OracleDateCodec.DecodeDateTime(raw));
        if (m.OraType == OraType.TimestampLtz)
            return OracleDateCodec.DecodeDateTimeOffset(raw, session.SessionTimeZoneOffset);
        return ValueDecoder.Decode(m, raw, session);
    }

    /// <summary>Creates a copy of the command (same connection, text and cloned parameters).</summary>
    public SharpOraCommand Clone()
    {
        var clone = new SharpOraCommand(_commandText)
        {
            _connection = _connection,
            _transaction = _transaction,
            CommandType = CommandType,
            CommandTimeout = CommandTimeout,
            BindByName = BindByName,
            FetchSize = FetchSize,
        };
        foreach (var p in Parameters.Items)
            clone.Parameters.Add(p.Clone());
        return clone;
    }
}
