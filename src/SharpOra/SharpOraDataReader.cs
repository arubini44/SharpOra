using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpOra.Internal;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Codecs;
using SharpOra.Internal.Protocol.Messages;

namespace SharpOra;

/// <summary>Reads the rows of a query, of a REF CURSOR or of the result sets returned by a PL/SQL block, forward only.</summary>
public sealed class SharpOraDataReader : DbDataReader
{
    private readonly SharpOraConnection _connection;
    private readonly OracleSession? _session;       // cursor numbers mean nothing on any other session
    private readonly SharpOraDataReader? _parent;   // the reader of the row that holds a nested cursor
    private readonly bool _isRegistered;            // the connection closes this reader
    private readonly SharpOraCommand? _command;
    private readonly CommandBehavior _behavior;
    private readonly bool _ownsStatement;
    private readonly bool _closesCursor;
    private readonly int _recordsAffected;
    private readonly List<CursorState>? _results;   // implicit results; _cursor is the current one
    private readonly Statement? _resultsOwner;      // the PL/SQL block: closing its cursor would close the results
    private int _resultIndex;
    private CursorState? _cursor;

    // the current batch: refreshed after every fetch, cleared on close
    private FetchVar[] _vars = [];
    private ColumnNames? _names;
    private RowBuffer? _rows;
    private int _row = -1;
    private bool _closed;
    private bool _readAny;

    internal SharpOraDataReader(SharpOraConnection connection, SharpOraCommand? command, CursorState? cursor, CommandBehavior behavior,
        bool ownsStatement, int recordsAffected = -1, bool closesCursor = false, SharpOraDataReader? parent = null)
    {
        _connection = connection;
        _session = connection.CurrentSession;
        _parent = parent;
        _command = command;
        _behavior = behavior;
        _ownsStatement = ownsStatement;
        _recordsAffected = recordsAffected;
        _closesCursor = closesCursor;
        SetCursor(cursor);
        if (cursor is not null && parent is null)
        {
            _isRegistered = true;
            connection.AddReader(this);
        }
    }

    /// <summary>Creates a reader for the result sets returned by a PL/SQL block.</summary>
    internal SharpOraDataReader(SharpOraConnection connection, SharpOraCommand command, List<CursorState> results, Statement resultsOwner, CommandBehavior behavior)
        : this(connection, command, results[0], behavior, ownsStatement: false, closesCursor: true)
    {
        _results = results;
        _resultsOwner = resultsOwner;
    }

    internal static SharpOraDataReader Empty(SharpOraConnection connection, SharpOraCommand? command, CommandBehavior behavior, int recordsAffected) =>
        new(connection, command, cursor: null, behavior, ownsStatement: false, recordsAffected);

    /// <summary>Creates a reader with columns but no rows.</summary>
    internal static SharpOraDataReader Schema(SharpOraConnection connection, SharpOraCommand command, FetchVar[] columns, CommandBehavior behavior) =>
        new(connection, command, cursor: null, behavior, ownsStatement: false) { _vars = columns };

    private void SetCursor(CursorState? cursor)
    {
        _cursor = cursor;
        _row = -1;
        _readAny = false;
        RefreshBatch();
    }

    private void RefreshBatch()
    {
        _vars = _cursor?.Statement.FetchVars ?? [];
        _names = null;
        _rows = _cursor?.Rows;
    }

    /// <summary>The connection is still on the session where the cursor was opened.</summary>
    private bool IsAttached => _session is not null && ReferenceEquals(_connection.CurrentSession, _session);

    private OracleSession Session =>
        IsAttached ? _session! : throw new ObjectDisposedException(GetType().FullName, "The connection of the reader has been closed.");

    /// <inheritdoc />
    public override int FieldCount => _vars.Length;

    /// <inheritdoc />
    public override int Depth => 0;

    /// <inheritdoc />
    public override bool IsClosed => _closed || _parent is { IsClosed: true };

    /// <summary>Rows affected by a DML statement, -1 for queries and other statements.</summary>
    public override int RecordsAffected => _recordsAffected;

    /// <inheritdoc />
    public override bool HasRows
    {
        get
        {
            if (_cursor is null || IsClosed)
                return false;
            if (_readAny || _cursor.BufferIndex < _cursor.BufferRowCount)
                return true;
            if (!_cursor.MoreRowsToFetch)
                return false;
            FetchAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();
            return _cursor.BufferIndex < _cursor.BufferRowCount;
        }
    }

    /// <inheritdoc />
    public override object this[int ordinal] => GetValue(ordinal);

    /// <inheritdoc />
    public override object this[string name] => GetValue(GetOrdinal(name));

    // ------------------------------------------------------------------
    // navigation
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public override bool Read() =>
        TryReadBuffered(out bool result) ? result : FetchAndReadAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancellationToken);
        // Task.FromResult does not allocate for booleans
        return TryReadBuffered(out bool result) ? Task.FromResult(result) : FetchAndReadAsync(async: true, cancellationToken).AsTask();
    }

    /// <summary>Moves to the next row if that needs no round trip; returns false if it does.</summary>
    private bool TryReadBuffered(out bool result)
    {
        // the database closes a nested cursor when its parent runs again, and
        // may give its number to another one
        ObjectDisposedException.ThrowIf(IsClosed, this);
        var cursor = _cursor;
        if (cursor is not null && cursor.BufferIndex < cursor.BufferRowCount)
        {
            _row = cursor.BufferIndex++;
            _readAny = true;
            return result = true;
        }
        _row = -1;
        result = false;
        return cursor is null || !cursor.MoreRowsToFetch;
    }

    private async ValueTask<bool> FetchAndReadAsync(bool async, CancellationToken cancellationToken)
    {
        await FetchAsync(async, cancellationToken).ConfigureAwait(false);
        // a batch may be empty only at the end of the cursor
        return TryReadBuffered(out bool result) && result;
    }

    private async ValueTask FetchAsync(bool async, CancellationToken cancellationToken)
    {
        var cursor = _cursor!;
        var session = Session;
        using var operation = session.BeginOperation(_command, cancellationToken, _command?.CommandTimeout ?? 0);
        try
        {
            // A REF CURSOR with LOB columns needs a define round trip first.
            // The reference implementation relies on it to return rows as well;
            // if it does not, they are fetched here: no rows must only ever
            // mean that the server said there are no more.
            if (cursor.Statement.RequiresDefine)
            {
                MessageWithData.CheckFetchTypes(cursor.Statement);
                var execute = new ExecuteMessage(session, cursor);
                execute.Preprocess();
                await session.ProcessMessageAsync(execute, async).ConfigureAwait(false);
                if (cursor.BufferRowCount > 0 || !cursor.MoreRowsToFetch)
                    return;
            }
            await session.ProcessMessageAsync(new FetchMessage(session, cursor), async).ConfigureAwait(false);
        }
        catch (SharpOraException e) when (operation.Translate(e) is { } translated)
        {
            throw translated;
        }
        finally
        {
            RefreshBatch();
        }
    }

    /// <summary>
    /// Moves to the next result set returned by a PL/SQL block with
    /// <c>DBMS_SQL.RETURN_RESULT</c>. Queries have a single result set.
    /// </summary>
    public override bool NextResult()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        ReleaseCursor();
        if (_results is null || (_behavior & CommandBehavior.SingleResult) != 0 || _resultIndex + 1 >= _results.Count)
        {
            SetCursor(null);
            return false;
        }
        SetCursor(_results[++_resultIndex]);
        return true;
    }

    /// <inheritdoc />
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancellationToken);
        try
        {
            return Task.FromResult(NextResult()); // never needs a round trip
        }
        catch (Exception e)
        {
            return Task.FromException<bool>(e);
        }
    }

    /// <inheritdoc />
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    // ------------------------------------------------------------------
    // close
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public override void Close() => CloseAsync(async: false).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task CloseAsync() => CloseAsync(async: true).AsTask();

    private async ValueTask CloseAsync(bool async)
    {
        if (_closed)
            return;
        CloseFromConnection();
        if ((_behavior & CommandBehavior.CloseConnection) != 0)
        {
            if (async)
                await _connection.CloseAsync().ConfigureAwait(false);
            else
                _connection.Close();
        }
    }

    /// <summary>Closes the reader but never the connection.</summary>
    internal void CloseFromConnection()
    {
        _closed = true;
        _row = -1;
        if (_isRegistered)
            _connection.RemoveReader(this);
        ReleaseCursor();
        // result sets that were never reached
        for (int i = _resultIndex + 1; i < _results?.Count; i++)
        {
            _cursor = _results[i];
            ReleaseCursor();
        }
        if (_resultsOwner is not null && IsAttached)
            _session!.StatementCache.Return(_resultsOwner, _session);
    }

    /// <summary>Gives back what the current cursor holds: its rows, and its statement or server cursor.</summary>
    private void ReleaseCursor()
    {
        var cursor = _cursor;
        _cursor = null;
        _rows = null;
        if (cursor is null)
            return;
        cursor.ReleaseRows();
        if (!IsAttached)
            return;
        var session = _session!;
        if (_ownsStatement)
        {
            session.StatementCache.Return(cursor.Statement, session);
        }
        else if (_closesCursor)
        {
            session.AddCursorToClose(cursor.Statement.CursorId);
            cursor.Statement.CursorId = 0; // the server may use the number again
        }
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
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------
    // metadata
    // ------------------------------------------------------------------

    private FetchVar Var(int ordinal)
    {
        var vars = _vars;
        if ((uint)ordinal >= (uint)vars.Length)
            throw new IndexOutOfRangeException($"Column ordinal {ordinal} is out of range (the reader has {vars.Length} columns).");
        return vars[ordinal];
    }

    /// <inheritdoc />
    public override string GetName(int ordinal) => Var(ordinal).Described.Name;

    /// <inheritdoc />
    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int ordinal = (_names ??= GetColumnNames()).Find(name);
        return ordinal >= 0 ? ordinal : throw new IndexOutOfRangeException($"Column '{name}' not found.");
    }

    private ColumnNames GetColumnNames()
    {
        var statement = _cursor?.Statement;
        if (statement?.ColumnNames is { } known && ReferenceEquals(known.Columns, _vars))
            return known;
        var names = new ColumnNames(_vars);
        if (statement is not null && ReferenceEquals(statement.FetchVars, _vars))
            statement.ColumnNames = names;
        return names;
    }

    /// <summary>The Oracle type name of the column (e.g. "VARCHAR2", "NUMBER", "CLOB").</summary>
    public override string GetDataTypeName(int ordinal) => Var(ordinal).Described.DataTypeName;

    /// <inheritdoc />
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal) => ValueDecoder.ClrType(Var(ordinal).Described);

    /// <inheritdoc />
    [UnconditionalSuppressMessage("Trimming", "IL2111", Justification = "The DataType column only stores Type instances; no members of System.Type are accessed through reflection.")]
    public override DataTable GetSchemaTable()
    {
        var table = new DataTable("SchemaTable");
        table.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
        table.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
        table.Columns.Add(SchemaTableColumn.ColumnSize, typeof(int));
        table.Columns.Add(SchemaTableColumn.NumericPrecision, typeof(short));
        table.Columns.Add(SchemaTableColumn.NumericScale, typeof(short));
        table.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
        table.Columns.Add(SchemaTableColumn.ProviderType, typeof(int));
        table.Columns.Add(SchemaTableColumn.IsLong, typeof(bool));
        table.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));
        table.Columns.Add(SchemaTableColumn.IsUnique, typeof(bool));
        table.Columns.Add(SchemaTableColumn.IsKey, typeof(bool));
        table.Columns.Add(SchemaTableColumn.BaseColumnName, typeof(string));
        table.Columns.Add(SchemaTableColumn.BaseSchemaName, typeof(string));
        table.Columns.Add(SchemaTableColumn.BaseTableName, typeof(string));
        table.Columns.Add("DataTypeName", typeof(string));
        var vars = _vars;
        for (int i = 0; i < vars.Length; i++)
        {
            var m = vars[i].Described;
            var row = table.NewRow();
            row[SchemaTableColumn.ColumnName] = m.Name;
            row[SchemaTableColumn.ColumnOrdinal] = i;
            row[SchemaTableColumn.ColumnSize] = m.OraType is OraType.Varchar or OraType.Char or OraType.Raw ? (int)m.MaxSize : (int)Math.Min(m.BufferSize, int.MaxValue);
            row[SchemaTableColumn.NumericPrecision] = (short)m.Precision;
            row[SchemaTableColumn.NumericScale] = (short)m.Scale;
            row[SchemaTableColumn.DataType] = ValueDecoder.ClrType(m);
            row[SchemaTableColumn.ProviderType] = (int)m.OraType;
            row[SchemaTableColumn.IsLong] = m.OraType is OraType.Long or OraType.LongRaw or OraType.Clob or OraType.Blob;
            row[SchemaTableColumn.AllowDBNull] = m.Nullable;
            row[SchemaTableColumn.IsUnique] = false;
            row[SchemaTableColumn.IsKey] = false;
            row[SchemaTableColumn.BaseColumnName] = m.Name;
            row[SchemaTableColumn.BaseSchemaName] = DBNull.Value;
            row[SchemaTableColumn.BaseTableName] = DBNull.Value;
            row["DataTypeName"] = m.DataTypeName;
            table.Rows.Add(row);
        }
        return table;
    }

    // ------------------------------------------------------------------
    // values
    // ------------------------------------------------------------------

    /// <summary>
    /// The wire value of a column of the current row (empty when the value is
    /// kept as an object). Throws when it is NULL.
    /// </summary>
    private ReadOnlySpan<byte> Raw(int ordinal, out byte oraType)
    {
        var vars = _vars;
        if (_row >= 0 && (uint)ordinal < (uint)vars.Length && _rows!.TryGetBytes(_row, ordinal, out var value))
        {
            oraType = vars[ordinal].Fetch.OraType;
            return value;
        }
        _ = CurrentRow(ordinal);
        throw new InvalidCastException($"Column {ordinal} ('{GetName(ordinal)}') is NULL; check IsDBNull first.");
    }

    /// <summary>The rows, after checking that there is a current one and that the column exists.</summary>
    private RowBuffer CurrentRow(int ordinal)
    {
        if (_row >= 0 && (uint)ordinal < (uint)_vars.Length)
            return _rows!;
        ObjectDisposedException.ThrowIf(_closed, this);
        _ = Var(ordinal);
        throw new InvalidOperationException("No current row: call Read() first.");
    }

    private string DecodeText(int ordinal, ReadOnlySpan<byte> raw) => ValueDecoder.DecodeString(_vars[ordinal].Fetch, raw, Session);

    /// <inheritdoc />
    public override bool IsDBNull(int ordinal) => CurrentRow(ordinal).IsNull(_row, ordinal);

    /// <summary>
    /// The value of a cell that is not plain bytes, or null if it is. LOBs are
    /// returned whole (string or byte[]): the part beyond the prefetched data is
    /// read from the server the first time.
    /// </summary>
    private object? ObjectCell(int ordinal)
    {
        switch (CurrentRow(ordinal).GetObject(_row, ordinal))
        {
            case null:
                return null;
            case PrefetchedLob { Value: { } value }:
                return value;
            case PrefetchedLob or LobLocator:
                return ReadLobAsync(ordinal, async: false, CancellationToken.None).GetAwaiter().GetResult();
            case UnsupportedValue unsupported:
                throw new NotSupportedException($"Column {ordinal} ('{GetName(ordinal)}'): values of type {unsupported.Metadata.DataTypeName} are not supported.");
            case var other:
                return other;
        }
    }

    /// <summary>Reads a LOB cell completely and keeps the value.</summary>
    private async ValueTask<object> ReadLobAsync(int ordinal, bool async, CancellationToken cancellationToken)
    {
        var rows = _rows!;
        int row = _row;
        var session = Session;
        var cell = rows.GetObject(row, ordinal)!;
        object? value = cell is PrefetchedLob prefetched ? LobOperations.GetPrefetchedValue(prefetched, session) : null;
        if (value is null)
        {
            using var operation = session.BeginOperation(_command, cancellationToken, _command?.CommandTimeout ?? 0);
            try
            {
                value = cell is PrefetchedLob lob
                    ? await LobOperations.GetFullValueAsync(session, lob, async).ConfigureAwait(false)
                    : await LobOperations.ReadAllAsync(session, (LobLocator)cell, async).ConfigureAwait(false);
            }
            catch (SharpOraException e) when (operation.Translate(e) is { } translated)
            {
                throw translated;
            }
        }
        if (cell is PrefetchedLob whole)
            whole.SetValue(value); // the LOB itself stays with the row, to be freed with it
        else
            rows.ReplaceObject(row, ordinal, value);
        return value;
    }

    private bool IsUnreadLob(int ordinal) =>
        CurrentRow(ordinal).GetObject(_row, ordinal) is PrefetchedLob { Value: null } or LobLocator;

    /// <summary>Reads the value asynchronously: LOBs larger than the prefetched part are read with asynchronous I/O.</summary>
    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);
        try
        {
            return IsUnreadLob(ordinal) ? ReadLobThenGetAsync() : Task.FromResult(GetFieldValue<T>(ordinal));
        }
        catch (Exception e)
        {
            return Task.FromException<T>(e);
        }

        async Task<T> ReadLobThenGetAsync()
        {
            await ReadLobAsync(ordinal, async: true, cancellationToken).ConfigureAwait(false);
            return GetFieldValue<T>(ordinal);
        }
    }

    /// <summary>Like <see cref="GetValue"/>, but a LOB can be read asynchronously.</summary>
    internal async ValueTask<object> GetValueAsync(int ordinal, bool async, CancellationToken cancellationToken)
    {
        if (async && IsUnreadLob(ordinal))
            await ReadLobAsync(ordinal, async, cancellationToken).ConfigureAwait(false);
        return GetValue(ordinal);
    }

    /// <inheritdoc />
    public override object GetValue(int ordinal)
    {
        var rows = CurrentRow(ordinal);
        if (rows.IsNull(_row, ordinal))
            return DBNull.Value;
        return ObjectCell(ordinal) switch
        {
            null when rows.HasRepeats => DecodeShared(rows, ordinal),
            null => ValueDecoder.Decode(_vars[ordinal].Fetch, Raw(ordinal, out _), Session),
            CursorState child => new SharpOraDataReader(_connection, _command, child, CommandBehavior.Default, ownsStatement: false, parent: this),
            var value => value,
        };
    }

    /// <summary>Decodes a value; rows that repeat it get the same object.</summary>
    private object DecodeShared(RowBuffer rows, int ordinal)
    {
        if (rows.GetShared(_row, ordinal) is { } shared)
            return shared;
        var value = ValueDecoder.Decode(_vars[ordinal].Fetch, Raw(ordinal, out _), Session);
        if (value is not byte[]) // the application may change it
            rows.Share(_row, ordinal, value);
        return value;
    }

    /// <inheritdoc />
    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int n = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < n; i++)
            values[i] = GetValue(i);
        return n;
    }

    /// <inheritdoc />
    public override string GetString(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        switch (oraType)
        {
            case OraType.Varchar or OraType.Char or OraType.Long:
                var rows = _rows!;
                if (!rows.HasRepeats)
                    return DecodeText(ordinal, raw);
                if (rows.GetShared(_row, ordinal) is string shared)
                    return shared;
                var text = DecodeText(ordinal, raw);
                rows.Share(_row, ordinal, text);
                return text;
            case OraType.Number or OraType.BinaryInteger:
                return OracleNumberCodec.DecodeToString(raw, out _);
            default:
                return ObjectCell(ordinal) as string ?? Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }

    /// <inheritdoc />
    public override decimal GetDecimal(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeDecimal(raw),
            OraType.BinaryDouble => checked((decimal)OracleDateCodec.DecodeBinaryDouble(raw)),
            OraType.BinaryFloat => checked((decimal)OracleDateCodec.DecodeBinaryFloat(raw)),
            OraType.Varchar or OraType.Char => decimal.Parse(DecodeText(ordinal, raw), NumberStyles.Number, CultureInfo.InvariantCulture),
            _ => throw InvalidCast(ordinal, typeof(decimal)),
        };
    }

    /// <inheritdoc />
    public override double GetDouble(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeDouble(raw),
            OraType.BinaryDouble => OracleDateCodec.DecodeBinaryDouble(raw),
            OraType.BinaryFloat => OracleDateCodec.DecodeBinaryFloat(raw),
            _ => throw InvalidCast(ordinal, typeof(double)),
        };
    }

    /// <inheritdoc />
    public override float GetFloat(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.BinaryFloat => OracleDateCodec.DecodeBinaryFloat(raw),
            OraType.Number or OraType.BinaryInteger => (float)OracleNumberCodec.DecodeDouble(raw),
            OraType.BinaryDouble => (float)OracleDateCodec.DecodeBinaryDouble(raw),
            _ => throw InvalidCast(ordinal, typeof(float)),
        };
    }

    /// <inheritdoc />
    public override long GetInt64(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeInt64(raw),
            OraType.BinaryDouble => ToInt64Exact(OracleDateCodec.DecodeBinaryDouble(raw)),
            OraType.BinaryFloat => ToInt64Exact(OracleDateCodec.DecodeBinaryFloat(raw)),
            OraType.Varchar or OraType.Char => long.Parse(DecodeText(ordinal, raw), NumberStyles.Integer, CultureInfo.InvariantCulture),
            _ => throw InvalidCast(ordinal, typeof(long)),
        };
    }

    private static long ToInt64Exact(double d)
    {
        if (d != Math.Floor(d) || d < long.MinValue || d >= 9223372036854775808.0)
            throw new InvalidCastException($"The value {d.ToString(CultureInfo.InvariantCulture)} cannot be converted to System.Int64 without loss.");
        return (long)d;
    }

    /// <inheritdoc />
    public override int GetInt32(int ordinal)
    {
        long v = GetInt64(ordinal);
        if (v is < int.MinValue or > int.MaxValue)
            throw new OverflowException($"The value {v} of column {ordinal} is outside the range of System.Int32.");
        return (int)v;
    }

    /// <inheritdoc />
    public override short GetInt16(int ordinal)
    {
        long v = GetInt64(ordinal);
        if (v is < short.MinValue or > short.MaxValue)
            throw new OverflowException($"The value {v} of column {ordinal} is outside the range of System.Int16.");
        return (short)v;
    }

    /// <inheritdoc />
    public override byte GetByte(int ordinal)
    {
        long v = GetInt64(ordinal);
        if (v is < byte.MinValue or > byte.MaxValue)
            throw new OverflowException($"The value {v} of column {ordinal} is outside the range of System.Byte.");
        return (byte)v;
    }

    /// <inheritdoc />
    public override bool GetBoolean(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Boolean => raw.Length > 0 && raw[0] == 1,
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeDecimal(raw) != 0,
            OraType.Varchar or OraType.Char => DecodeText(ordinal, raw).Trim() is "1" or "Y" or "y" or "T" or "t" or "TRUE" or "true" or "True",
            _ => throw InvalidCast(ordinal, typeof(bool)),
        };
    }

    /// <inheritdoc />
    public override DateTime GetDateTime(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Date or OraType.Timestamp => OracleDateCodec.DecodeDateTime(raw),
            OraType.TimestampTz or OraType.TimestampLtz => OracleDateCodec.DecodeDateTimeOffset(raw, Session.SessionTimeZoneOffset).DateTime,
            _ => throw InvalidCast(ordinal, typeof(DateTime)),
        };
    }

    /// <summary>Gets a TIMESTAMP WITH (LOCAL) TIME ZONE value (DATE/TIMESTAMP values get the session offset).</summary>
    public DateTimeOffset GetDateTimeOffset(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.TimestampTz or OraType.TimestampLtz => OracleDateCodec.DecodeDateTimeOffset(raw, Session.SessionTimeZoneOffset),
            OraType.Date or OraType.Timestamp => new DateTimeOffset(OracleDateCodec.DecodeDateTime(raw), Session.SessionTimeZoneOffset),
            _ => throw InvalidCast(ordinal, typeof(DateTimeOffset)),
        };
    }

    /// <summary>Gets an INTERVAL DAY TO SECOND value.</summary>
    public TimeSpan GetTimeSpan(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType == OraType.IntervalDs ? OracleDateCodec.DecodeIntervalDS(raw) : throw InvalidCast(ordinal, typeof(TimeSpan));
    }

    /// <inheritdoc />
    public override Guid GetGuid(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Raw or OraType.LongRaw when raw.Length == 16 => new Guid(raw),
            OraType.Varchar or OraType.Char => Guid.Parse(DecodeText(ordinal, raw)),
            _ => throw InvalidCast(ordinal, typeof(Guid)),
        };
    }

    /// <inheritdoc />
    public override char GetChar(int ordinal)
    {
        var s = GetString(ordinal);
        if (s.Length == 0)
            throw new InvalidCastException($"Column {ordinal} is an empty string.");
        return s[0];
    }

    /// <inheritdoc />
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        var raw = BinaryValue(ordinal, typeof(byte[]));
        if (buffer is null)
            return raw.Length;
        if (dataOffset >= raw.Length)
            return 0;
        int n = (int)Math.Min(length, raw.Length - dataOffset);
        raw.Slice((int)dataOffset, n).CopyTo(buffer.AsSpan(bufferOffset));
        return n;
    }

    /// <inheritdoc />
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        var s = GetString(ordinal);
        if (buffer is null)
            return s.Length;
        if (dataOffset >= s.Length)
            return 0;
        int n = (int)Math.Min(length, s.Length - dataOffset);
        s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
        return n;
    }

    /// <summary>Returns a read-only stream over a RAW, LONG RAW or BLOB value.</summary>
    public override Stream GetStream(int ordinal) =>
        new MemoryStream(BinaryArray(ordinal, typeof(Stream)), writable: false);

    /// <summary>The value as an array: for a BLOB the one that was read, which can be large, for the others a copy.</summary>
    private byte[] BinaryArray(int ordinal, Type target)
    {
        _ = Raw(ordinal, out byte oraType);
        return oraType is OraType.Blob or OraType.Bfile ? (byte[])ObjectCell(ordinal)! : BinaryValue(ordinal, target).ToArray();
    }

    private ReadOnlySpan<byte> BinaryValue(int ordinal, Type target)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType switch
        {
            OraType.Raw or OraType.LongRaw => raw,
            OraType.Blob or OraType.Bfile => (byte[])ObjectCell(ordinal)!,
            _ => throw InvalidCast(ordinal, target),
        };
    }

    /// <summary>Returns a reader over a character value (VARCHAR2, CHAR, LONG, CLOB, NCLOB).</summary>
    public override TextReader GetTextReader(int ordinal) => new StringReader(GetString(ordinal));

    /// <summary>Returns the REF CURSOR / CURSOR expression value of a column as a reader.</summary>
    public SharpOraDataReader GetDataReader(int ordinal) =>
        GetValue(ordinal) as SharpOraDataReader ?? throw InvalidCast(ordinal, typeof(SharpOraDataReader));

    /// <inheritdoc />
    protected override DbDataReader GetDbDataReader(int ordinal) => GetDataReader(ordinal);

    /// <inheritdoc />
    public override T GetFieldValue<T>(int ordinal)
    {
        // value types: resolved at compile time for each T, and never boxed
        if (typeof(T) == typeof(int)) return As<T, int>(GetInt32(ordinal));
        if (typeof(T) == typeof(long)) return As<T, long>(GetInt64(ordinal));
        if (typeof(T) == typeof(decimal)) return As<T, decimal>(GetDecimal(ordinal));
        if (typeof(T) == typeof(double)) return As<T, double>(GetDouble(ordinal));
        if (typeof(T) == typeof(DateTime)) return As<T, DateTime>(GetDateTime(ordinal));
        if (typeof(T) == typeof(bool)) return As<T, bool>(GetBoolean(ordinal));
        if (typeof(T) == typeof(short)) return As<T, short>(GetInt16(ordinal));
        if (typeof(T) == typeof(byte)) return As<T, byte>(GetByte(ordinal));
        if (typeof(T) == typeof(float)) return As<T, float>(GetFloat(ordinal));
        if (typeof(T) == typeof(DateTimeOffset)) return As<T, DateTimeOffset>(GetDateTimeOffset(ordinal));
        if (typeof(T) == typeof(DateOnly)) return As<T, DateOnly>(DateOnly.FromDateTime(GetDateTime(ordinal)));
        if (typeof(T) == typeof(TimeSpan)) return As<T, TimeSpan>(GetTimeSpan(ordinal));
        if (typeof(T) == typeof(Guid)) return As<T, Guid>(GetGuid(ordinal));
        if (typeof(T) == typeof(char)) return As<T, char>(GetChar(ordinal));
        if (typeof(T) == typeof(BigInteger)) return As<T, BigInteger>(GetBigInteger(ordinal));

        if (IsDBNull(ordinal))
        {
            if (typeof(T) == typeof(object) || typeof(T) == typeof(DBNull))
                return (T)(object)DBNull.Value;
            if (default(T) is null)
                return default!; // reference type or Nullable<T>
            throw new InvalidCastException($"Column {ordinal} ('{GetName(ordinal)}') is NULL and cannot be returned as {typeof(T).Name}.");
        }
        if (typeof(T) == typeof(int?)) return As<T, int?>(GetInt32(ordinal));
        if (typeof(T) == typeof(long?)) return As<T, long?>(GetInt64(ordinal));
        if (typeof(T) == typeof(decimal?)) return As<T, decimal?>(GetDecimal(ordinal));
        if (typeof(T) == typeof(double?)) return As<T, double?>(GetDouble(ordinal));
        if (typeof(T) == typeof(DateTime?)) return As<T, DateTime?>(GetDateTime(ordinal));
        if (typeof(T) == typeof(bool?)) return As<T, bool?>(GetBoolean(ordinal));
        if (typeof(T) == typeof(short?)) return As<T, short?>(GetInt16(ordinal));
        if (typeof(T) == typeof(byte?)) return As<T, byte?>(GetByte(ordinal));
        if (typeof(T) == typeof(float?)) return As<T, float?>(GetFloat(ordinal));
        if (typeof(T) == typeof(DateTimeOffset?)) return As<T, DateTimeOffset?>(GetDateTimeOffset(ordinal));
        if (typeof(T) == typeof(DateOnly?)) return As<T, DateOnly?>(DateOnly.FromDateTime(GetDateTime(ordinal)));
        if (typeof(T) == typeof(TimeSpan?)) return As<T, TimeSpan?>(GetTimeSpan(ordinal));
        if (typeof(T) == typeof(Guid?)) return As<T, Guid?>(GetGuid(ordinal));
        if (typeof(T) == typeof(char?)) return As<T, char?>(GetChar(ordinal));
        if (typeof(T) == typeof(BigInteger?)) return As<T, BigInteger?>(GetBigInteger(ordinal));

        object value;
        if (typeof(T) == typeof(string)) value = GetString(ordinal);
        else if (typeof(T) == typeof(byte[])) value = BinaryArray(ordinal, typeof(T));
        else if (typeof(T) == typeof(Stream)) value = GetStream(ordinal);
        else if (typeof(T) == typeof(TextReader)) value = GetTextReader(ordinal);
        else if (typeof(T) == typeof(SharpOraDataReader) || typeof(T) == typeof(DbDataReader)) value = GetDataReader(ordinal);
        else value = GetValue(ordinal);
        return (T)value;
    }

    /// <summary>Reinterprets a value as T, which the caller has checked to be the same type.</summary>
    private static T As<T, TValue>(TValue value) => Unsafe.As<TValue, T>(ref value);

    private BigInteger GetBigInteger(int ordinal)
    {
        var raw = Raw(ordinal, out byte oraType);
        return oraType is OraType.Number or OraType.BinaryInteger
            ? OracleNumberCodec.DecodeBigInteger(raw)
            : throw InvalidCast(ordinal, typeof(BigInteger));
    }

    private InvalidCastException InvalidCast(int ordinal, Type target) =>
        new($"Column {ordinal} ('{GetName(ordinal)}') of type {GetDataTypeName(ordinal)} cannot be read as {target.Name}.");
}
