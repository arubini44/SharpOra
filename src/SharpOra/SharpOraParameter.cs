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
        set => _parameterName = value ?? string.Empty;
    }

    /// <summary>The Oracle type of the parameter. When not set it is inferred from <see cref="DbType"/> or from the value.</summary>
    public SharpOraDbType SharpOraDbType
    {
        get => _oraDbType ?? InferOraDbType(_dbType, _value);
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
    internal string NormalizedName
    {
        get
        {
            var name = _parameterName.Trim();
            if (name.StartsWith(':'))
                name = name[1..];
            if (name.Length >= 2 && name[0] == '"' && name[^1] == '"')
                return name[1..^1];
            return name.ToUpperInvariant();
        }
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
    internal BindVar CreateBindVar(bool isPlsql)
    {
        var oraDbType = SharpOraDbType;
        object? raw = _value is DBNull ? null : _value;
        object? value = IsInputDirection ? raw : null;
        var m = new ColumnMetadata();
        switch (oraDbType)
        {
            case SharpOraDbType.Varchar2:
            case SharpOraDbType.NVarchar2:
            case SharpOraDbType.Char:
            case SharpOraDbType.NChar:
            case SharpOraDbType.Long:
            case SharpOraDbType.RowId:
            {
                m.OraType = oraDbType switch
                {
                    SharpOraDbType.Char or SharpOraDbType.NChar => OraType.Char,
                    SharpOraDbType.Long => OraType.Long,
                    _ => OraType.Varchar,
                };
                m.CsForm = oraDbType is SharpOraDbType.NVarchar2 or SharpOraDbType.NChar ? CsForm.NChar : CsForm.Implicit;
                string? s = value is null ? null : ConvertToString(value);
                value = s;
                int byteLength = s is null ? 0 : (m.CsForm == CsForm.NChar ? s.Length * 2 : System.Text.Encoding.UTF8.GetByteCount(s));
                if (isPlsql && byteLength > 32767 && m.OraType != OraType.Long)
                {
                    // PL/SQL strings are limited to 32767 bytes: bind a temporary CLOB
                    m.OraType = OraType.Clob;
                    break;
                }
                int size = IsOutputDirection ? Math.Max(Size > 0 ? Size : 4000, s?.Length ?? 0) : Math.Max(1, byteLength);
                m.MaxSize = (uint)size;
                break;
            }
            case SharpOraDbType.Decimal:
            case SharpOraDbType.Int16:
            case SharpOraDbType.Int32:
            case SharpOraDbType.Int64:
            case SharpOraDbType.Byte:
            case SharpOraDbType.Double:
            case SharpOraDbType.Single:
                m.OraType = OraType.Number;
                value = value is null ? null : ConvertToNumber(value);
                break;
            case SharpOraDbType.BinaryDouble:
                m.OraType = OraType.BinaryDouble;
                value = value is null ? null : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                break;
            case SharpOraDbType.BinaryFloat:
                m.OraType = OraType.BinaryFloat;
                value = value is null ? null : Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture);
                break;
            case SharpOraDbType.Date:
                m.OraType = OraType.Date;
                value = value is null ? null : ConvertToDateTime(value);
                break;
            case SharpOraDbType.TimeStamp:
                m.OraType = OraType.Timestamp;
                value = value is null ? null : ConvertToDateTime(value);
                break;
            case SharpOraDbType.TimeStampTZ:
                m.OraType = OraType.TimestampTz;
                value = value is null ? null : ConvertToDateTimeOffset(value);
                break;
            case SharpOraDbType.TimeStampLTZ:
                m.OraType = OraType.TimestampLtz;
                value = value switch
                {
                    null => null,
                    DateTimeOffset dto => dto.ToLocalTime().DateTime,
                    _ => ConvertToDateTime(value),
                };
                break;
            case SharpOraDbType.IntervalDS:
                m.OraType = OraType.IntervalDs;
                value = value switch
                {
                    null => null,
                    TimeSpan ts => ts,
                    TimeOnly to => to.ToTimeSpan(),
                    _ => throw new InvalidCastException($"A value of type {value.GetType()} cannot be bound as INTERVAL DAY TO SECOND."),
                };
                break;
            case SharpOraDbType.Raw:
            case SharpOraDbType.LongRaw:
            {
                m.OraType = oraDbType == SharpOraDbType.Raw ? OraType.Raw : OraType.LongRaw;
                byte[]? bytes = value is null ? null : ConvertToBytes(value);
                value = bytes;
                int length = bytes?.Length ?? 0;
                if (isPlsql && length > 32767 && m.OraType == OraType.Raw)
                {
                    m.OraType = OraType.Blob;
                    break;
                }
                int size = IsOutputDirection ? Math.Max(Size > 0 ? Size : 4000, length) : Math.Max(1, length);
                m.MaxSize = (uint)size;
                break;
            }
            case SharpOraDbType.Clob:
            case SharpOraDbType.NClob:
                m.OraType = OraType.Clob;
                m.CsForm = oraDbType == SharpOraDbType.NClob ? CsForm.NChar : CsForm.Implicit;
                value = value is null ? null : ConvertToString(value);
                break;
            case SharpOraDbType.Blob:
                m.OraType = OraType.Blob;
                value = value is null ? null : ConvertToBytes(value);
                break;
            case SharpOraDbType.RefCursor:
                m.OraType = OraType.Cursor;
                value = null;
                break;
            case SharpOraDbType.Boolean:
                m.OraType = OraType.Boolean;
                value = value is null ? null : Convert.ToBoolean(value, System.Globalization.CultureInfo.InvariantCulture);
                break;
            default:
                throw new NotSupportedException($"Oracle type {oraDbType} is not supported for binding.");
        }
        if (m.OraType is OraType.Clob)
            m.CsForm = m.CsForm == CsForm.None ? CsForm.Implicit : m.CsForm;
        OraTypeInfo.FinalizeSizes(m);
        return new BindVar(m)
        {
            Value = value,
            IsInput = IsInputDirection,
            IsOutput = IsOutputDirection,
        };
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
