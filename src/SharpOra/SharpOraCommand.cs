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
    private int _fetchSize; // 0 = not set
    private int _arrayBindCount;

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

    /// <summary>
    /// Timeout in seconds (0 = no timeout, the default as in ODP.NET) for the
    /// execution and for each later round trip that fetches rows or LOB data.
    /// When it expires the call is interrupted and ORA-01013 is raised.
    /// </summary>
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
    /// name (<c>:name</c>, case-insensitive unless quoted); extra parameters are ignored.
    /// When false, by position: the n-th parameter fills the n-th placeholder
    /// and the counts must match. In SQL each occurrence of a placeholder is a
    /// position (<c>:a ... :a</c> takes two parameters); in PL/SQL a name used
    /// several times is a single position. For <see cref="CommandType.StoredProcedure"/>
    /// the parameters are passed positionally to the procedure, after the
    /// <see cref="ParameterDirection.ReturnValue"/> parameter if any, and their names are not used.
    /// </summary>
    /// <remarks>ODP.NET defaults to binding by position; SharpOra defaults to binding by name.</remarks>
    public bool BindByName { get; set; } = true;

    /// <summary>
    /// Number of rows fetched per round trip. When it is not set, the first
    /// round trip fetches 100 rows and the following ones progressively more
    /// (up to 5000 rows or about 1 MB); queries with LOB columns or a FOR UPDATE
    /// clause always use 100. When it is set, every round trip uses exactly
    /// this number. Note: unlike ODP.NET's FetchSize, this is a row count, not
    /// a byte count.
    /// </summary>
    public int FetchSize
    {
        get => _fetchSize > 0 ? _fetchSize : CursorState.DefaultFetchSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _fetchSize = value;
        }
    }

    /// <summary>
    /// Array binding: when greater than 0, an INSERT, UPDATE, DELETE or MERGE
    /// statement is executed this many times in a single round trip. The value
    /// of every parameter must then be an array with at least this many
    /// elements (null or <see cref="DBNull"/> elements are NULL); the n-th
    /// execution uses the n-th elements. The number of affected rows is the
    /// total. Execution stops at the first error; outside a transaction
    /// everything is then rolled back. <see cref="SharpOraException.Offset"/>
    /// is the number of rows processed before the error: for an INSERT, the
    /// index of the failing element. Only input parameters are supported.
    /// </summary>
    public int ArrayBindCount
    {
        get => _arrayBindCount;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _arrayBindCount = value;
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

    /// <summary>
    /// Interrupts this command if it is running: the call in progress fails with
    /// ORA-01013. Does nothing otherwise. Can be called from any thread.
    /// </summary>
    public override void Cancel() => _connection?.CurrentSession?.SendBreak(owner: this);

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
                return await reader.GetValueAsync(0, async, cancellationToken).ConfigureAwait(false);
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
        return conn;
    }

    internal string BuildSql()
    {
        if (CommandType == CommandType.Text)
            return _commandText;
        if (CommandType == CommandType.TableDirect)
            return "SELECT * FROM " + _commandText;
        // stored procedure: BEGIN [:ret :=] name(args); END;
        // The parameters appear in the order of OrderedParameters(), so that
        // positional binding matches the generated placeholders.
        var sb = new StringBuilder("BEGIN ");
        var ordered = OrderedParameters();
        int start = 0;
        if (ordered.Count > 0 && ordered[0].Direction == ParameterDirection.ReturnValue)
        {
            sb.Append(':').Append(BindPlaceholder(ordered[0], 0)).Append(" := ");
            start = 1;
        }
        sb.Append(_commandText).Append('(');
        for (int i = start; i < ordered.Count; i++)
        {
            var p = ordered[i];
            if (i > start)
                sb.Append(", ");
            // a parameter without a name can only be passed by position
            if (BindByName && p.NormalizedName.Length > 0)
                sb.Append(QuoteIfNeeded(p.NormalizedName)).Append(" => ");
            sb.Append(':').Append(BindPlaceholder(p, i));
        }
        sb.Append("); END;");
        return sb.ToString();
    }

    /// <summary>
    /// The parameters in bind order: for a stored procedure the return value
    /// comes first (it is the first placeholder of the generated block),
    /// wherever it is in the collection.
    /// </summary>
    private List<SharpOraParameter> OrderedParameters()
    {
        var items = Parameters.Items;
        if (CommandType != CommandType.StoredProcedure)
            return items;
        int ret = items.FindIndex(p => p.Direction == ParameterDirection.ReturnValue);
        if (ret <= 0)
            return items;
        var ordered = new List<SharpOraParameter>(items.Count) { items[ret] };
        for (int i = 0; i < items.Count; i++)
        {
            if (i != ret)
                ordered.Add(items[i]);
        }
        return ordered;
    }

    /// <summary>
    /// The placeholder generated for a stored procedure parameter: its name, or
    /// its position when binding by position or when it has no name. Numbers
    /// keep parameters with the same (or no) name distinct (PL/SQL merges binds
    /// that share a name) and do not change from one execution to the next, so
    /// that the cached cursor is found again.
    /// </summary>
    private string BindPlaceholder(SharpOraParameter p, int index) =>
        BindByName && p.NormalizedName.Length > 0
            ? QuoteIfNeeded(p.NormalizedName)
            : (index + 1).ToString(CultureInfo.InvariantCulture);

    private static string QuoteIfNeeded(string normalizedName)
    {
        // no Oracle name contains quotes; here they would end the name and let
        // the rest of it become part of the generated block
        if (normalizedName.Contains('"'))
            throw new ArgumentException($"Invalid parameter name '{normalizedName}'.");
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

        using var operation = session.BeginOperation(this, cancellationToken, _commandTimeout);
        Statement? stmt = null;
        CursorState? cursor = null;
        bool readerOwnsStatement = false;
        BoundLobs? boundLobs = null;
        try
        {
            stmt = session.StatementCache.Get(sql, session);
            if ((behavior & CommandBehavior.SchemaOnly) != 0)
                return await DescribeAsync(conn, stmt, behavior, async).ConfigureAwait(false);

            CheckArrayBind(stmt);
            var binds = BindParameters(stmt, session);
            if (HasLobValues(stmt))
                await CreateTempLobsAsync(session, stmt, boundLobs = new BoundLobs(session), async).ConfigureAwait(false);
            cursor = new CursorState(session, stmt, _fetchSize, singleRow: (behavior & CommandBehavior.SingleRow) != 0) { BoundLobs = boundLobs };

            bool autoCommit = conn.Transaction is null && !SuppressAutoCommit && !stmt.IsQuery;
            var message = new ExecuteMessage(session, cursor)
            {
                AutoCommit = autoCommit,
                NumExecs = Math.Max(1, _arrayBindCount),
            };
            message.Preprocess();
            try
            {
                await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
            }
            catch (SharpOraException) when (_arrayBindCount > 0 && autoCommit && session is { IsOpen: true, TxnInProgress: true })
            {
                // the rows before the failing one have been changed but not
                // committed: without this the next statement would commit them
                await session.RollbackAsync(async).ConfigureAwait(false);
                throw;
            }
            if (message.Resend)
            {
                MessageWithData.CheckFetchTypes(stmt);
                await session.ProcessMessageAsync(message, async).ConfigureAwait(false);
            }

            await ApplyOutParametersAsync(session, binds, boundLobs, async).ConfigureAwait(false);

            SharpOraDataReader reader;
            if (stmt.IsQuery && stmt.FetchVars is not null)
            {
                cursor.KeepBoundLobs();
                reader = new SharpOraDataReader(conn, this, cursor, behavior, ownsStatement: true);
                readerOwnsStatement = true;
            }
            else if (cursor.ImplicitResults is { Count: > 0 } results)
            {
                // PL/SQL returned result sets with DBMS_SQL.RETURN_RESULT
                foreach (var result in results)
                    result.KeepBoundLobs();
                reader = new SharpOraDataReader(conn, this, results, stmt, behavior);
                readerOwnsStatement = true;
            }
            else
            {
                int affected = stmt.IsDml ? (int)Math.Min(cursor.RowCount, int.MaxValue) : -1;
                reader = SharpOraDataReader.Empty(conn, this, behavior, affected);
            }
            return reader;
        }
        catch (SharpOraException e) when (operation.Translate(e) is { } translated)
        {
            throw translated;
        }
        finally
        {
            boundLobs?.RemoveUser();
            if (!readerOwnsStatement)
            {
                cursor?.ReleaseRows();
                if (stmt is not null)
                    session.StatementCache.Return(stmt, session);
            }
        }
    }

    /// <summary>
    /// <see cref="CommandBehavior.SchemaOnly"/>: a query is parsed and described
    /// but not executed (its parameters are not needed); any other statement is
    /// not sent at all.
    /// </summary>
    private async ValueTask<SharpOraDataReader> DescribeAsync(SharpOraConnection conn, Statement stmt, CommandBehavior behavior, bool async)
    {
        if (!stmt.IsQuery)
            return SharpOraDataReader.Empty(conn, this, behavior, recordsAffected: -1);
        var session = conn.Session;
        StatementCache.ClearCursor(stmt, session); // the table may have changed since the last execution
        var cursor = new CursorState(session, stmt, _fetchSize);
        await session.ProcessMessageAsync(new ExecuteMessage(session, cursor) { ParseOnly = true }, async).ConfigureAwait(false);
        cursor.ReleaseRows();
        var columns = stmt.FetchVars ?? [];
        // the next execution starts afresh
        StatementCache.ClearCursor(stmt, session);
        return SharpOraDataReader.Schema(conn, this, columns, behavior);
    }

    private void CheckArrayBind(Statement stmt)
    {
        if (_arrayBindCount == 0)
            return;
        if (!stmt.IsDml || stmt.IsReturning)
            throw new NotSupportedException("ArrayBindCount can only be used with INSERT, UPDATE, DELETE and MERGE statements without a RETURNING clause.");
        if (stmt.Binds.Count == 0)
            throw new InvalidOperationException("ArrayBindCount is set but the statement has no bind variables.");
    }

    /// <summary>Matches parameters to the bind variables of the statement.</summary>
    private List<(SharpOraParameter Parameter, BindVar Var)> BindParameters(Statement stmt, OracleSession session)
    {
        var matches = MatchParameters(stmt);
        var result = new List<(SharpOraParameter, BindVar)>(matches.Count);
        foreach (var (p, infos) in matches)
        {
            var v = p.CreateBindVar(stmt.IsPlsql, session, _arrayBindCount);
            CheckNChar(v, session);
            foreach (var info in infos)
                SetVar(stmt, info, v, session);
            result.Add((p, v));
        }
        return result;
    }

    /// <summary>
    /// Pairs each parameter with the bind placeholders it fills. By name, a
    /// parameter fills every occurrence of its name and extra parameters are
    /// ignored. By position, the n-th parameter fills the n-th placeholder; as
    /// in OCI, a name repeated in SQL is one placeholder per occurrence, while
    /// in PL/SQL it is a single placeholder.
    /// </summary>
    internal List<(SharpOraParameter Parameter, IReadOnlyList<BindInfo> Binds)> MatchParameters(Statement stmt)
    {
        var result = new List<(SharpOraParameter, IReadOnlyList<BindInfo>)>(stmt.BindNames.Count);
        if (stmt.Binds.Count == 0)
            return result;

        if (BindByName)
        {
            var items = CommandType == CommandType.StoredProcedure ? OrderedParameters() : Parameters.Items;
            for (int i = 0; i < stmt.BindNames.Count; i++)
            {
                var name = stmt.BindNames[i];
                // most often parameters are added in the order of the statement
                var p = i < items.Count && HasPlaceholder(items[i], i, name) ? items[i] : null;
                for (int j = 0; j < items.Count && !(p is not null && j >= i); j++)
                {
                    // with a repeated parameter name the first one wins
                    if (HasPlaceholder(items[j], j, name))
                    {
                        p = items[j];
                        break;
                    }
                }
                if (p is null)
                    throw new SharpOraException($"ORA-01008: not all variables bound (no parameter for bind variable :{name}).", 1008);
                result.Add((p, stmt.BindsByName[name]));
            }
        }
        else
        {
            var ordered = OrderedParameters();
            if (ordered.Count < stmt.Binds.Count)
                throw new SharpOraException($"ORA-01008: not all variables bound (the statement has {stmt.Binds.Count} bind positions but {ordered.Count} parameters were supplied).", 1008);
            if (ordered.Count > stmt.Binds.Count)
                throw new SharpOraException($"ORA-01036: illegal variable name/number (the statement has {stmt.Binds.Count} bind positions but {ordered.Count} parameters were supplied).", 1036);
            for (int i = 0; i < stmt.Binds.Count; i++)
                result.Add((ordered[i], [stmt.Binds[i]]));
        }
        return result;
    }

    /// <summary>True when the parameter goes with the placeholder name (see <see cref="BindPlaceholder"/> for parameters without a name).</summary>
    private bool HasPlaceholder(SharpOraParameter p, int index, string name) =>
        p.NormalizedName.Length > 0
            ? string.Equals(p.NormalizedName, name, StringComparison.Ordinal)
            : CommandType == CommandType.StoredProcedure && string.Equals((index + 1).ToString(CultureInfo.InvariantCulture), name, StringComparison.Ordinal);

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
        if (info.HasMetadata && !info.IsLong && !v.IsOutput && info.OraType == m.OraType && info.CsForm == m.CsForm && info.BufferSize > m.BufferSize)
        {
            // the value fits in what has already been declared
            m.MaxSize = info.MaxSize;
            m.BufferSize = info.BufferSize;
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

    private static bool HasLobValues(Statement stmt)
    {
        foreach (var info in stmt.Binds)
        {
            if (info.Var is { Metadata.OraType: OraType.Clob or OraType.Blob } v && (v.Value is not null || v.Values is not null))
                return true;
        }
        return false;
    }

    /// <summary>Replaces LOB values with temporary LOBs (a variable bound twice is converted once).</summary>
    private static async ValueTask CreateTempLobsAsync(OracleSession session, Statement stmt, BoundLobs lobs, bool async)
    {
        foreach (var info in stmt.Binds)
        {
            var v = info.Var!;
            if (v.Metadata.OraType is not (OraType.Clob or OraType.Blob))
                continue;
            v.Value = await ConvertAsync(v.Metadata, v.Value).ConfigureAwait(false);
            for (int i = 0; i < v.Values?.Length; i++)
                v.Values[i] = await ConvertAsync(v.Metadata, v.Values[i]).ConfigureAwait(false);
        }

        async ValueTask<object?> ConvertAsync(ColumnMetadata m, object? value)
        {
            if (value is null or LobLocator)
                return value;
            var lob = await LobOperations.CreateTempWithValueAsync(session, m.OraType, m.CsForm, value, async).ConfigureAwait(false);
            lobs.Add(lob);
            return lob;
        }
    }

    private async ValueTask ApplyOutParametersAsync(OracleSession session, List<(SharpOraParameter Parameter, BindVar Var)> binds, BoundLobs? boundLobs, bool async)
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
                    values[i] = await ConvertOutValueAsync(session, p, v, list[i], boundLobs, async).ConfigureAwait(false);
                p.Value = values.Length switch
                {
                    0 => DBNull.Value,
                    1 => values[0],
                    _ => values,
                };
            }
            else
            {
                p.Value = await ConvertOutValueAsync(session, p, v, v.OutValue, boundLobs, async).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<object?> ConvertOutValueAsync(OracleSession session, SharpOraParameter p, BindVar v, object? outValue, BoundLobs? boundLobs, bool async)
    {
        switch (outValue)
        {
            case null:
                return DBNull.Value;
            case CursorState child:
                child.KeepBoundLobs();
                return new SharpOraDataReader(_connection!, this, child, CommandBehavior.Default, ownsStatement: false, closesCursor: true);
            case LobLocator lob:
                try
                {
                    return await LobOperations.ReadAllAsync(session, lob, async).ConfigureAwait(false);
                }
                finally
                {
                    if (boundLobs?.Contains(lob) != true)
                        LobOperations.FreeTemp(session, lob);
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
            _fetchSize = _fetchSize,
            ArrayBindCount = ArrayBindCount,
        };
        foreach (var p in Parameters.Items)
            clone.Parameters.Add(p.Clone());
        return clone;
    }
}
