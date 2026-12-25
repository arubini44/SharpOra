using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using SharpOra.Internal;
using SharpOra.Internal.Protocol;

namespace SharpOra;

/// <summary>A parameter of a <see cref="SharpOraCommand"/>, bound by name (<c>:name</c>) by default.</summary>
public sealed class SharpOraParameter : DbParameter
{
    private string _parameterName = string.Empty;
    private string? _normalizedName;
    private object? _value;
    private SharpOraDbType? _oraDbType;
    private DbType? _dbType;
    private string _sourceColumn = string.Empty;

    /// <summary>Creates an unnamed parameter.</summary>
    public SharpOraParameter()
    {
    }

    /// <summary>Creates a parameter with a name and a value.</summary>
    public SharpOraParameter(string parameterName, object? value)
    {
        ParameterName = parameterName;
        Value = value;
    }

    /// <summary>Creates a parameter with a name and an Oracle type.</summary>
    public SharpOraParameter(string parameterName, SharpOraDbType dbType)
    {
        ParameterName = parameterName;
        SharpOraDbType = dbType;
    }

    /// <summary>Creates a parameter with a name, an Oracle type and a direction.</summary>
    public SharpOraParameter(string parameterName, SharpOraDbType dbType, ParameterDirection direction)
    {
        ParameterName = parameterName;
        SharpOraDbType = dbType;
        Direction = direction;
    }

    /// <summary>Creates a parameter with a name, an Oracle type, a value and a direction.</summary>
    public SharpOraParameter(string parameterName, SharpOraDbType dbType, object? value, ParameterDirection direction)
    {
        ParameterName = parameterName;
        SharpOraDbType = dbType;
        Value = value;
        Direction = direction;
    }

    /// <summary>
    /// The parameter name. A leading ':' is ignored. Unquoted names match bind
    /// variables case-insensitively; a name in double quotes matches exactly.
    /// </summary>
    [AllowNull]
    public override string ParameterName
    {
        get => _parameterName;
        set
        {
            _parameterName = value ?? string.Empty;
            _normalizedName = null;
        }
    }

    /// <summary>The Oracle type of the parameter. When not set it is inferred from <see cref="DbType"/> or from the value.</summary>
    public SharpOraDbType SharpOraDbType
    {
        get => _oraDbType ?? (_value is Array array and not (byte[] or char[]) ? InferArrayType(_dbType, array) : InferOraDbType(_dbType, _value));
        set
        {
            _oraDbType = value;
            _dbType = null;
        }
    }

    /// <inheritdoc />
    public override DbType DbType
    {
        get => _dbType ?? ToDbType(SharpOraDbType);
        set
        {
            _dbType = value;
            _oraDbType = null;
        }
    }

    /// <inheritdoc />
    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    /// <inheritdoc />
    public override bool IsNullable { get; set; }

    /// <summary>
    /// For output strings and RAWs, the maximum size in characters (bytes for
    /// RAW) of the returned value; default 4000 (32767 when larger values are
    /// expected must be set explicitly). Input values are never truncated.
    /// </summary>
    public override int Size { get; set; }

    /// <inheritdoc />
    [AllowNull]
    public override string SourceColumn
    {
        get => _sourceColumn;
        set => _sourceColumn = value ?? string.Empty;
    }

    /// <inheritdoc />
    public override bool SourceColumnNullMapping { get; set; }

    /// <inheritdoc />
    public override DataRowVersion SourceVersion { get; set; } = DataRowVersion.Current;

    /// <inheritdoc />
    public override object? Value
    {
        get => _value;
        set => _value = value;
    }

    /// <inheritdoc />
    public override void ResetDbType()
    {
        _dbType = null;
        _oraDbType = null;
    }

    internal bool HasExplicitType => _oraDbType is not null || _dbType is not null;

    internal bool IsInputDirection => Direction is ParameterDirection.Input or ParameterDirection.InputOutput;

    internal bool IsOutputDirection => Direction is ParameterDirection.Output or ParameterDirection.InputOutput or ParameterDirection.ReturnValue;

    /// <summary>The bind name this parameter matches (normalized like python-oracledb).</summary>
    internal string NormalizedName => _normalizedName ??= Normalize(_parameterName);

    private static string Normalize(string name)
    {
        name = name.Trim();
        if (name.StartsWith(':'))
            name = name[1..];
        if (name.Length >= 2 && name[0] == '"' && name[^1] == '"')
            return name[1..^1];
        return name.ToUpperInvariant();
    }

    private static SharpOraDbType InferOraDbType(DbType? dbType, object? value)
    {
        if (dbType is { } d)
        {
            return d switch
            {
                DbType.AnsiString or DbType.String or DbType.Xml => SharpOraDbType.Varchar2,
                DbType.AnsiStringFixedLength or DbType.StringFixedLength => SharpOraDbType.Char,
                DbType.Binary or DbType.Guid => SharpOraDbType.Raw,
                DbType.Boolean => SharpOraDbType.Int16,
                DbType.Byte or DbType.SByte => SharpOraDbType.Byte,
                DbType.Int16 or DbType.UInt16 => SharpOraDbType.Int16,
                DbType.Int32 or DbType.UInt32 => SharpOraDbType.Int32,
                DbType.Int64 or DbType.UInt64 => SharpOraDbType.Int64,
                DbType.Decimal or DbType.Currency or DbType.VarNumeric => SharpOraDbType.Decimal,
                DbType.Double => SharpOraDbType.Double,
                DbType.Single => SharpOraDbType.Single,
                DbType.Date => SharpOraDbType.Date,
                DbType.DateTime or DbType.DateTime2 => value is DateTime dt && dt.Ticks % TimeSpan.TicksPerSecond != 0 ? SharpOraDbType.TimeStamp : SharpOraDbType.Date,
                DbType.DateTimeOffset => SharpOraDbType.TimeStampTZ,
                DbType.Time => SharpOraDbType.IntervalDS,
                _ => value is null or DBNull ? SharpOraDbType.Varchar2 : InferOraDbType(null, value),
            };
        }
        return value switch
        {
            null or DBNull => SharpOraDbType.Varchar2,
            string or char => SharpOraDbType.Varchar2,
            byte[] or Guid or ReadOnlyMemory<byte> or Memory<byte> => SharpOraDbType.Raw,
            decimal or BigInteger => SharpOraDbType.Decimal,
            int or uint => SharpOraDbType.Int32,
            long or ulong => SharpOraDbType.Int64,
            short or ushort => SharpOraDbType.Int16,
            byte or sbyte => SharpOraDbType.Byte,
            double => SharpOraDbType.Double,
            float => SharpOraDbType.Single,
            bool => SharpOraDbType.Int16,
            DateTime dt => dt.Ticks % TimeSpan.TicksPerSecond != 0 ? SharpOraDbType.TimeStamp : SharpOraDbType.Date,
            DateOnly => SharpOraDbType.Date,
            DateTimeOffset => SharpOraDbType.TimeStampTZ,
            TimeSpan or TimeOnly => SharpOraDbType.IntervalDS,
            Stream => SharpOraDbType.Blob,
            TextReader => SharpOraDbType.Clob,
            Enum => SharpOraDbType.Int64,
            _ => throw new NotSupportedException($"Values of type {value.GetType()} cannot be bound; convert them to a supported type or set SharpOraDbType."),
        };
    }

    private static DbType ToDbType(SharpOraDbType t) => t switch
    {
        SharpOraDbType.Varchar2 or SharpOraDbType.Long or SharpOraDbType.Clob or SharpOraDbType.RowId => DbType.AnsiString,
        SharpOraDbType.NVarchar2 or SharpOraDbType.NClob => DbType.String,
        SharpOraDbType.Char => DbType.AnsiStringFixedLength,
        SharpOraDbType.NChar => DbType.StringFixedLength,
        SharpOraDbType.Decimal => DbType.Decimal,
        SharpOraDbType.Int16 => DbType.Int16,
        SharpOraDbType.Int32 => DbType.Int32,
        SharpOraDbType.Int64 => DbType.Int64,
        SharpOraDbType.Byte => DbType.Byte,
        SharpOraDbType.Double or SharpOraDbType.BinaryDouble => DbType.Double,
        SharpOraDbType.Single or SharpOraDbType.BinaryFloat => DbType.Single,
        SharpOraDbType.Date => DbType.Date,
        SharpOraDbType.TimeStamp => DbType.DateTime,
        SharpOraDbType.TimeStampTZ or SharpOraDbType.TimeStampLTZ => DbType.DateTimeOffset,
        SharpOraDbType.IntervalDS => DbType.Time,
        SharpOraDbType.Raw or SharpOraDbType.LongRaw or SharpOraDbType.Blob => DbType.Binary,
        SharpOraDbType.Boolean => DbType.Boolean,
        _ => DbType.Object,
    };

    /// <summary>
    /// Creates the bind variable: picks the wire type, converts the value and
    /// computes the buffer sizes (like python-oracledb's OracleMetadata.from_value).
    /// </summary>
    /// <param name="isPlsql">The statement is a PL/SQL block.</param>
    /// <param name="session">The session the value is for.</param>
    /// <param name="arrayBindCount">Number of values in an array bind, 0 for a single value.</param>
    internal BindVar CreateBindVar(bool isPlsql, OracleSession session, int arrayBindCount = 0)
    {
        var oraDbType = SharpOraDbType;
        var m = CreateMetadata(oraDbType);
        var v = new BindVar(m) { IsInput = IsInputDirection, IsOutput = IsOutputDirection };
        int maxBytes = 0, maxChars = 0;
        if (arrayBindCount > 0)
        {
            v.Values = ConvertArray(oraDbType, m, session, arrayBindCount, ref maxBytes);
        }
        else if (IsInputDirection && _value is not (null or DBNull) && m.OraType != OraType.Cursor)
        {
            if (_value is Array and not (byte[] or char[]))
                throw new NotSupportedException($"The value of parameter '{_parameterName}' is an array; set SharpOraCommand.ArrayBindCount to execute the statement once per element.");
            v.Value = ConvertValue(oraDbType, m, _value, session, ref maxBytes);
            maxChars = (v.Value as string)?.Length ?? maxBytes;
        }

        if (m.OraType is OraType.Varchar or OraType.Char or OraType.Long or OraType.Raw or OraType.LongRaw)
        {
            if (isPlsql && maxBytes > 32767 && m.OraType is not (OraType.Long or OraType.LongRaw))
            {
                // PL/SQL strings are limited to 32767 bytes: bind a temporary LOB
                m.OraType = m.OraType == OraType.Raw ? OraType.Blob : OraType.Clob;
            }
            else
            {
                m.MaxSize = (uint)(IsOutputDirection ? Math.Max(Size > 0 ? Size : 4000, maxChars) : RoundUpSize(maxBytes, m.OraType));
            }
        }
        OraTypeInfo.FinalizeSizes(m);
        if (!IsOutputDirection && m.MaxSize > maxBytes && maxBytes > 0 && session.Caps.IsLong(m.OraType, m.BufferSize))
        {
            // rounding must not turn a value into a LONG: that has more
            // restrictions (some database character sets count more bytes)
            m.MaxSize = (uint)maxBytes;
            OraTypeInfo.FinalizeSizes(m);
        }
        return v;
    }

    /// <summary>
    /// Rounds up the declared size of an input value, so that values of
    /// different lengths can use the same cursor without binding again. The
    /// steps give buffers of 32, 128, 2000 and 4000 bytes, the sizes to which
    /// the server itself rounds binds to decide whether a cursor can be shared.
    /// </summary>
    private static int RoundUpSize(int size, byte oraType)
    {
        // the buffer of a character bind is four times its size (see FinalizeSizes)
        ReadOnlySpan<int> steps = oraType is OraType.Raw or OraType.LongRaw ? [32, 128, 2000] : [8, 32, 500, 1000];
        foreach (int step in steps)
        {
            if (size <= step)
                return step;
        }
        return size;
    }

    private static ColumnMetadata CreateMetadata(SharpOraDbType oraDbType)
    {
        byte oraType = oraDbType switch
        {
            SharpOraDbType.Varchar2 or SharpOraDbType.NVarchar2 or SharpOraDbType.RowId => OraType.Varchar,
            SharpOraDbType.Char or SharpOraDbType.NChar => OraType.Char,
            SharpOraDbType.Long => OraType.Long,
            SharpOraDbType.Decimal or SharpOraDbType.Int16 or SharpOraDbType.Int32 or SharpOraDbType.Int64
                or SharpOraDbType.Byte or SharpOraDbType.Double or SharpOraDbType.Single => OraType.Number,
            SharpOraDbType.BinaryDouble => OraType.BinaryDouble,
            SharpOraDbType.BinaryFloat => OraType.BinaryFloat,
            SharpOraDbType.Date => OraType.Date,
            SharpOraDbType.TimeStamp => OraType.Timestamp,
            SharpOraDbType.TimeStampTZ => OraType.TimestampTz,
            SharpOraDbType.TimeStampLTZ => OraType.TimestampLtz,
            SharpOraDbType.IntervalDS => OraType.IntervalDs,
            SharpOraDbType.Raw => OraType.Raw,
            SharpOraDbType.LongRaw => OraType.LongRaw,
            SharpOraDbType.Clob or SharpOraDbType.NClob => OraType.Clob,
            SharpOraDbType.Blob => OraType.Blob,
            SharpOraDbType.RefCursor => OraType.Cursor,
            SharpOraDbType.Boolean => OraType.Boolean,
            _ => throw new NotSupportedException($"Oracle type {oraDbType} is not supported for binding."),
        };
        byte csForm = oraDbType switch
        {
            SharpOraDbType.NVarchar2 or SharpOraDbType.NChar or SharpOraDbType.NClob => CsForm.NChar,
            SharpOraDbType.Varchar2 or SharpOraDbType.RowId or SharpOraDbType.Char or SharpOraDbType.Long or SharpOraDbType.Clob => CsForm.Implicit,
            _ => CsForm.None,
        };
        return new ColumnMetadata { OraType = oraType, CsForm = csForm };
    }

    /// <summary>
    /// Converts a value to the CLR type that the encoder expects for the wire
    /// type, and keeps track of the size of the longest text or binary value.
    /// </summary>
    private static object ConvertValue(SharpOraDbType oraDbType, ColumnMetadata m, object value, OracleSession session, ref int maxBytes)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        switch (m.OraType)
        {
            case OraType.Varchar:
            case OraType.Char:
            case OraType.Long:
            {
                string s = ConvertToString(value);
                maxBytes = Math.Max(maxBytes, m.CsForm == CsForm.NChar ? s.Length * 2 : System.Text.Encoding.UTF8.GetByteCount(s));
                return s;
            }
            case OraType.Raw:
            case OraType.LongRaw:
            {
                byte[] bytes = ConvertToBytes(value);
                maxBytes = Math.Max(maxBytes, bytes.Length);
                return bytes;
            }
            case OraType.Clob:
                return ConvertToString(value);
            case OraType.Blob:
                return ConvertToBytes(value);
            case OraType.Number:
                return ConvertToNumber(value);
            case OraType.BinaryDouble:
                return Convert.ToDouble(value, culture);
            case OraType.BinaryFloat:
                return Convert.ToSingle(value, culture);
            case OraType.Date:
            case OraType.Timestamp:
                return ConvertToDateTime(value);
            case OraType.TimestampTz:
                return ConvertToDateTimeOffset(value);
            case OraType.TimestampLtz:
                // The server reads the value in the time zone of the session. Its
                // offset is fixed at logon: it is not the local offset of the
                // value's date when daylight saving time differs.
                return value is DateTimeOffset dto ? dto.ToOffset(session.SessionTimeZoneOffset).DateTime : ConvertToDateTime(value);
            case OraType.IntervalDs:
                return value switch
                {
                    TimeSpan => value,
                    TimeOnly to => to.ToTimeSpan(),
                    _ => throw new InvalidCastException($"A value of type {value.GetType()} cannot be bound as INTERVAL DAY TO SECOND."),
                };
            case OraType.Boolean:
                return Convert.ToBoolean(value, culture);
            default:
                throw new NotSupportedException($"Oracle type {oraDbType} is not supported for binding.");
        }
    }

    private object?[] ConvertArray(SharpOraDbType oraDbType, ColumnMetadata m, OracleSession session, int count, ref int maxBytes)
    {
        if (Direction != ParameterDirection.Input)
            throw new NotSupportedException($"Parameter '{_parameterName}': array binding only supports input parameters.");
        if (m.OraType == OraType.Cursor)
            throw new NotSupportedException($"Parameter '{_parameterName}': a REF CURSOR cannot be used with array binding.");
        // a byte[] is a RAW value, not an array of numbers, unless the type says so
        if (_value is not Array array || array.Rank != 1 || (_value is byte[] && m.OraType != OraType.Number))
            throw new InvalidOperationException($"The value of parameter '{_parameterName}' must be an array because ArrayBindCount is set.");
        if (array.Length < count)
            throw new InvalidOperationException($"The value of parameter '{_parameterName}' has {array.Length} elements but ArrayBindCount is {count}.");
        var values = new object?[count];
        for (int i = 0; i < count; i++)
        {
            var value = array.GetValue(i);
            if (value is not (null or DBNull))
                values[i] = ConvertValue(oraDbType, m, value, session, ref maxBytes);
        }
        return values;
    }

    /// <summary>The type for the elements of an array bind: decided by the first value that is not null.</summary>
    private static SharpOraDbType InferArrayType(DbType? dbType, Array values)
    {
        SharpOraDbType? type = null;
        foreach (var value in values)
        {
            if (value is null or DBNull)
                continue;
            var t = InferOraDbType(dbType, value);
            type ??= t;
            // a single value with fractional seconds needs TIMESTAMP for all
            if (t != SharpOraDbType.TimeStamp && type != SharpOraDbType.Date)
                break;
            if (t == SharpOraDbType.TimeStamp)
                return type == SharpOraDbType.Date ? t : type.Value;
        }
        return type ?? InferOraDbType(dbType, null);
    }

    private static string ConvertToString(object value) => value switch
    {
        string s => s,
        char c => c.ToString(),
        char[] chars => new string(chars),
        TextReader reader => reader.ReadToEnd(),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static object ConvertToNumber(object value) => value switch
    {
        decimal or long or int or short or byte or sbyte or ushort or uint or ulong or double or float or BigInteger => value,
        bool b => b ? 1L : 0L,
        Enum e => Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture),
        string s => s,
        IConvertible c => c.ToDecimal(System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new InvalidCastException($"A value of type {value.GetType()} cannot be bound as a NUMBER."),
    };

    private static DateTime ConvertToDateTime(object value) => value switch
    {
        DateTime dt => dt,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset dto => dto.DateTime,
        _ => Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static DateTimeOffset ConvertToDateTimeOffset(object value) => value switch
    {
        DateTimeOffset dto => dto,
        DateTime { Kind: DateTimeKind.Utc } dt => new DateTimeOffset(dt),
        DateTime dt => new DateTimeOffset(dt),
        _ => throw new InvalidCastException($"A value of type {value.GetType()} cannot be bound as TIMESTAMP WITH TIME ZONE."),
    };

    private static byte[] ConvertToBytes(object value) => value switch
    {
        byte[] b => b,
        Guid g => g.ToByteArray(),
        ReadOnlyMemory<byte> rom => rom.ToArray(),
        Memory<byte> mem => mem.ToArray(),
        Stream s => ReadStream(s),
        _ => throw new InvalidCastException($"A value of type {value.GetType()} cannot be bound as RAW/BLOB."),
    };

    private static byte[] ReadStream(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Creates a copy of the parameter.</summary>
    public SharpOraParameter Clone()
    {
        var p = new SharpOraParameter
        {
            _parameterName = _parameterName,
            _value = _value,
            _oraDbType = _oraDbType,
            _dbType = _dbType,
            Direction = Direction,
            IsNullable = IsNullable,
            Size = Size,
            Precision = Precision,
            Scale = Scale,
            _sourceColumn = _sourceColumn,
            SourceColumnNullMapping = SourceColumnNullMapping,
            SourceVersion = SourceVersion,
        };
        return p;
    }
}
