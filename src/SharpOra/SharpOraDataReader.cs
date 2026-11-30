using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using SharpOra.Internal;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Codecs;
using SharpOra.Internal.Protocol.Messages;

namespace SharpOra;

/// <summary>Reads the rows of a query or of a REF CURSOR, forward only.</summary>
public sealed class SharpOraDataReader : DbDataReader
{
    private readonly SharpOraConnection _connection;
    private readonly SharpOraCommand? _command;
    private readonly CursorState? _cursor;
    private readonly CommandBehavior _behavior;
    private readonly bool _ownsStatement;
    private readonly bool _isRefCursor;
    private readonly int _recordsAffected;
    private int _row = -1;
    private bool _closed;
    private bool _readAny;

    internal SharpOraDataReader(SharpOraConnection connection, SharpOraCommand? command, CursorState? cursor, CommandBehavior behavior,
        bool ownsStatement, int recordsAffected, bool isRefCursor = false)
    {
        _connection = connection;
        _command = command;
        _cursor = cursor;
        _behavior = behavior;
        _ownsStatement = ownsStatement;
        _recordsAffected = recordsAffected;
        _isRefCursor = isRefCursor;
    }

    internal static SharpOraDataReader Empty(SharpOraConnection connection, SharpOraCommand? command, CommandBehavior behavior, int recordsAffected) =>
        new(connection, command, null, behavior, ownsStatement: false, recordsAffected);

    private OracleSession Session => _connection.Session;

    private FetchVar[] Vars => _cursor?.Statement.FetchVars ?? [];

    /// <inheritdoc />
    public override int FieldCount => Vars.Length;

    /// <inheritdoc />
    public override int Depth => 0;

    /// <inheritdoc />
    public override bool IsClosed => _closed;

    /// <summary>Rows affected by a DML statement, -1 for queries and other statements.</summary>
    public override int RecordsAffected => _recordsAffected;

    /// <inheritdoc />
    public override bool HasRows
    {
        get
        {
            if (_cursor is null || _closed)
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
    public override bool Read() => ReadAsync(async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => ReadAsync(async: true, cancellationToken).AsTask();

    private async ValueTask<bool> ReadAsync(bool async, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var cursor = _cursor;
        if (cursor is null)
            return false;
        if (cursor.BufferIndex >= cursor.BufferRowCount)
        {
            if (!cursor.MoreRowsToFetch)
            {
                _row = -1;
                return false;
            }
            await FetchAsync(async, cancellationToken).ConfigureAwait(false);
            if (cursor.BufferIndex >= cursor.BufferRowCount)
            {
                _row = -1;
                return false;
            }
        }
        _row = cursor.BufferIndex++;
        _readAny = true;
        return true;
    }

    private async ValueTask FetchAsync(bool async, CancellationToken cancellationToken)
    {
        var cursor = _cursor!;
        var session = Session;
        session.EnterBusy();
        try
        {
            using var registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static s => ((OracleSession)s!).SendBreak(), session)
                : default;
            Message message;
            // a REF CURSOR with LOB columns needs a define round trip (which also fetches)
            if (cursor.Statement.RequiresDefine)
            {
                var exec = new ExecuteMessage(session, cursor);
                exec.Preprocess();
                message = exec;
            }
            else
            {
                message = new FetchMessage(session, cursor);
            }
            try
            {
                await session.ProcessMessageAsync(message, async, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SharpOraException e) when (e.Number == 1013 && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The fetch was cancelled.", e, cancellationToken);
            }
        }
        finally
        {
            session.ExitBusy();
        }
    }

    /// <summary>Multiple result sets (implicit results) are not supported yet: always false.</summary>
    public override bool NextResult()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _row = -1;
        return false;
    }

    /// <inheritdoc />
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(NextResult());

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
        ReleaseCursor();
        if ((_behavior & CommandBehavior.CloseConnection) != 0)
        {
            if (async)
                await _connection.CloseAsync().ConfigureAwait(false);
            else
                _connection.Close();
        }
    }

    internal ValueTask CloseFromConnectionAsync(bool async)
    {
        _ = async;
        ReleaseCursor();
        return default;
    }

    private void ReleaseCursor()
    {
        _closed = true;
        if (ReferenceEquals(_connection.OpenReader, this))
            _connection.OpenReader = null;
        if (_cursor is null || _connection.State != ConnectionState.Open)
            return;
        var session = Session;
        if (_ownsStatement)
            session.StatementCache.Return(_cursor.Statement, session);
        else if (_isRefCursor)
            session.AddCursorToClose(_cursor.Statement.CursorId);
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
        var vars = Vars;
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
        var vars = Vars;
        for (int i = 0; i < vars.Length; i++)
        {
            if (string.Equals(vars[i].Described.Name, name, StringComparison.Ordinal))
                return i;
        }
        for (int i = 0; i < vars.Length; i++)
        {
            if (string.Equals(vars[i].Described.Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        throw new IndexOutOfRangeException($"Column '{name}' not found.");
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
        var vars = Vars;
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

    private RowBuffer Rows
    {
        get
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_row < 0)
                throw new InvalidOperationException("No current row: call Read() first.");
            return _cursor!.Rows;
        }
    }

    private ColumnMetadata Fetch(int ordinal) => Var(ordinal).Fetch;

    /// <inheritdoc />
    public override bool IsDBNull(int ordinal)
    {
        _ = Var(ordinal);
        return Rows.IsNull(_row, ordinal);
    }

    private ReadOnlySpan<byte> Raw(int ordinal)
    {
        var rows = Rows;
        _ = Var(ordinal);
        if (rows.IsNull(_row, ordinal))
            throw new InvalidCastException($"Column {ordinal} ('{GetName(ordinal)}') is NULL; check IsDBNull first.");
        return rows.GetBytes(_row, ordinal);
    }

    private object? ObjectCell(int ordinal)
    {
        var rows = Rows;
        if (!rows.IsObject(_row, ordinal))
            return null;
        var value = rows.GetObject(_row, ordinal);
        return value is PrefetchedLob lob ? MaterializeLob(ordinal, lob) : value;
    }

    /// <summary>
    /// Returns the full value of a LOB cell (string or byte[]), reading the part
    /// beyond the prefetched data from the server if needed, and caches it.
    /// </summary>
    private object MaterializeLob(int ordinal, PrefetchedLob lob)
    {
        var session = Session;
        object value;
        if (LobOperations.IsComplete(lob, session))
        {
            value = lob.Locator.OraType == OraType.Blob ? lob.Data : LobOperations.DecodePrefetched(lob, session);
        }
        else
        {
            session.EnterBusy();
            try
            {
                value = LobOperations.GetFullValueAsync(session, lob, async: false, CancellationToken.None).GetAwaiter().GetResult();
            }
            finally
            {
                session.ExitBusy();
            }
        }
        _cursor!.Rows.SetObject(_row, ordinal, value);
        return value;
    }

    private async ValueTask MaterializeLobAsync(int ordinal, CancellationToken cancellationToken)
    {
        var rows = Rows;
        if (!rows.IsObject(_row, ordinal) || rows.GetObject(_row, ordinal) is not PrefetchedLob lob)
            return;
        var session = Session;
        if (LobOperations.IsComplete(lob, session))
        {
            MaterializeLob(ordinal, lob);
            return;
        }
        session.EnterBusy();
        object value;
        try
        {
            value = await LobOperations.GetFullValueAsync(session, lob, async: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            session.ExitBusy();
        }
        rows.SetObject(_row, ordinal, value);
    }

    /// <summary>Reads the value asynchronously: LOBs larger than the prefetched part are read with asynchronous I/O.</summary>
    public override async Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken)
    {
        if (!IsDBNull(ordinal))
            await MaterializeLobAsync(ordinal, cancellationToken).ConfigureAwait(false);
        return GetFieldValue<T>(ordinal);
    }

    /// <inheritdoc />
    public override object GetValue(int ordinal)
    {
        var rows = Rows;
        var m = Fetch(ordinal);
        if (rows.IsNull(_row, ordinal))
            return DBNull.Value;
        if (rows.IsObject(_row, ordinal))
        {
            return ObjectCell(ordinal) switch
            {
                CursorState child => new SharpOraDataReader(_connection, _command, child, CommandBehavior.Default, ownsStatement: false, recordsAffected: -1),
                LobLocator lob => LobOperations.ReadAllAsync(Session, lob, async: false, CancellationToken.None).GetAwaiter().GetResult(),
                { } other => other,
                null => DBNull.Value,
            };
        }
        return ValueDecoder.Decode(m, rows.GetBytes(_row, ordinal), Session);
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
        var m = Fetch(ordinal);
        if (ObjectCell(ordinal) is string s)
            return s;
        if (m.OraType is OraType.Clob)
            throw new InvalidCastException($"Column {ordinal} ('{GetName(ordinal)}') is NULL; check IsDBNull first.");
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.Varchar or OraType.Char or OraType.Long => ValueDecoder.DecodeString(m, raw, Session),
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeToString(raw, out _),
            _ => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    /// <inheritdoc />
    public override decimal GetDecimal(int ordinal)
    {
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeDecimal(raw),
            OraType.BinaryDouble => checked((decimal)OracleDateCodec.DecodeBinaryDouble(raw)),
            OraType.BinaryFloat => checked((decimal)OracleDateCodec.DecodeBinaryFloat(raw)),
            OraType.Varchar or OraType.Char => decimal.Parse(ValueDecoder.DecodeString(m, raw, Session), NumberStyles.Number, CultureInfo.InvariantCulture),
            _ => throw InvalidCast(ordinal, typeof(decimal)),
        };
    }

    /// <inheritdoc />
    public override double GetDouble(int ordinal)
    {
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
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
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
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
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeInt64(raw),
            OraType.BinaryDouble => ToInt64Exact(OracleDateCodec.DecodeBinaryDouble(raw)),
            OraType.BinaryFloat => ToInt64Exact(OracleDateCodec.DecodeBinaryFloat(raw)),
            OraType.Varchar or OraType.Char => long.Parse(ValueDecoder.DecodeString(m, raw, Session), NumberStyles.Integer, CultureInfo.InvariantCulture),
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
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.Boolean => raw.Length > 0 && raw[0] == 1,
            OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeDecimal(raw) != 0,
            OraType.Varchar or OraType.Char => ValueDecoder.DecodeString(m, raw, Session).Trim() is "1" or "Y" or "y" or "T" or "t" or "TRUE" or "true" or "True",
            _ => throw InvalidCast(ordinal, typeof(bool)),
        };
    }

    /// <inheritdoc />
    public override DateTime GetDateTime(int ordinal)
    {
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.Date or OraType.Timestamp => OracleDateCodec.DecodeDateTime(raw),
            OraType.TimestampTz or OraType.TimestampLtz => OracleDateCodec.DecodeDateTimeOffset(raw, Session.SessionTimeZoneOffset).DateTime,
            _ => throw InvalidCast(ordinal, typeof(DateTime)),
        };
    }

    /// <summary>Gets a TIMESTAMP WITH (LOCAL) TIME ZONE value (DATE/TIMESTAMP values get the session offset).</summary>
    public DateTimeOffset GetDateTimeOffset(int ordinal)
    {
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.TimestampTz or OraType.TimestampLtz => OracleDateCodec.DecodeDateTimeOffset(raw, Session.SessionTimeZoneOffset),
            OraType.Date or OraType.Timestamp => new DateTimeOffset(OracleDateCodec.DecodeDateTime(raw), Session.SessionTimeZoneOffset),
            _ => throw InvalidCast(ordinal, typeof(DateTimeOffset)),
        };
    }

    /// <summary>Gets an INTERVAL DAY TO SECOND value.</summary>
    public TimeSpan GetTimeSpan(int ordinal)
    {
        var m = Fetch(ordinal);
        if (m.OraType != OraType.IntervalDs)
            throw InvalidCast(ordinal, typeof(TimeSpan));
        return OracleDateCodec.DecodeIntervalDS(Raw(ordinal));
    }

    /// <inheritdoc />
    public override Guid GetGuid(int ordinal)
    {
        var m = Fetch(ordinal);
        var raw = Raw(ordinal);
        return m.OraType switch
        {
            OraType.Raw or OraType.LongRaw when raw.Length == 16 => new Guid(raw),
            OraType.Varchar or OraType.Char => Guid.Parse(ValueDecoder.DecodeString(m, raw, Session)),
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
        var m = Fetch(ordinal);
        if (m.OraType is not (OraType.Raw or OraType.LongRaw or OraType.Blob))
            throw InvalidCast(ordinal, typeof(byte[]));
        var raw = BinaryValue(ordinal);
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
    public override Stream GetStream(int ordinal)
    {
        var m = Fetch(ordinal);
        if (m.OraType is not (OraType.Raw or OraType.LongRaw or OraType.Blob))
            throw InvalidCast(ordinal, typeof(Stream));
        return new MemoryStream(BinaryValue(ordinal).ToArray(), writable: false);
    }

    private ReadOnlySpan<byte> BinaryValue(int ordinal)
    {
        if (ObjectCell(ordinal) is byte[] lobBytes)
            return lobBytes;
        return Raw(ordinal);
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
        if (IsDBNull(ordinal))
        {
            if (typeof(T) == typeof(object) || typeof(T) == typeof(DBNull))
                return (T)(object)DBNull.Value;
            if (default(T) is null)
                return default!; // reference type or Nullable<T>
            throw new InvalidCastException($"Column {ordinal} ('{GetName(ordinal)}') is NULL and cannot be returned as {typeof(T).Name}.");
        }
        var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        object value;
        if (t == typeof(decimal)) value = GetDecimal(ordinal);
        else if (t == typeof(int)) value = GetInt32(ordinal);
        else if (t == typeof(long)) value = GetInt64(ordinal);
        else if (t == typeof(short)) value = GetInt16(ordinal);
        else if (t == typeof(byte)) value = GetByte(ordinal);
        else if (t == typeof(double)) value = GetDouble(ordinal);
        else if (t == typeof(float)) value = GetFloat(ordinal);
        else if (t == typeof(bool)) value = GetBoolean(ordinal);
        else if (t == typeof(string)) value = GetString(ordinal);
        else if (t == typeof(DateTime)) value = GetDateTime(ordinal);
        else if (t == typeof(DateOnly)) value = DateOnly.FromDateTime(GetDateTime(ordinal));
        else if (t == typeof(DateTimeOffset)) value = GetDateTimeOffset(ordinal);
        else if (t == typeof(TimeSpan)) value = GetTimeSpan(ordinal);
        else if (t == typeof(Guid)) value = GetGuid(ordinal);
        else if (t == typeof(char)) value = GetChar(ordinal);
        else if (t == typeof(byte[])) value = Fetch(ordinal).OraType is OraType.Raw or OraType.LongRaw or OraType.Blob ? BinaryValue(ordinal).ToArray() : throw InvalidCast(ordinal, t);
        else if (t == typeof(BigInteger)) value = Fetch(ordinal).OraType is OraType.Number or OraType.BinaryInteger ? OracleNumberCodec.DecodeBigInteger(Raw(ordinal)) : throw InvalidCast(ordinal, t);
        else if (t == typeof(Stream)) value = GetStream(ordinal);
        else if (t == typeof(TextReader)) value = GetTextReader(ordinal);
        else if (t == typeof(SharpOraDataReader) || t == typeof(DbDataReader)) value = GetDataReader(ordinal);
        else value = GetValue(ordinal);
        return (T)value;
    }

    private InvalidCastException InvalidCast(int ordinal, Type target) =>
        new($"Column {ordinal} ('{GetName(ordinal)}') of type {GetDataTypeName(ordinal)} cannot be read as {target.Name}.");
}
