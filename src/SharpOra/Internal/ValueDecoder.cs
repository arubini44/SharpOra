using System.Diagnostics.CodeAnalysis;
using System.Text;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Codecs;

namespace SharpOra.Internal;

/// <summary>Decodes raw wire values (as stored in a <see cref="RowBuffer"/>) into CLR values.</summary>
internal static class ValueDecoder
{
    /// <summary>The default CLR value for a column (what GetValue returns).</summary>
    public static object Decode(ColumnMetadata m, ReadOnlySpan<byte> raw, OracleSession session) => m.OraType switch
    {
        OraType.Varchar or OraType.Char or OraType.Long => DecodeString(m, raw, session),
        OraType.Number or OraType.BinaryInteger => OracleNumberCodec.DecodeDecimal(raw),
        OraType.BinaryFloat => OracleDateCodec.DecodeBinaryFloat(raw),
        OraType.BinaryDouble => OracleDateCodec.DecodeBinaryDouble(raw),
        OraType.Date or OraType.Timestamp => OracleDateCodec.DecodeDateTime(raw),
        OraType.TimestampTz or OraType.TimestampLtz => OracleDateCodec.DecodeDateTimeOffset(raw, session.SessionTimeZoneOffset),
        OraType.IntervalDs => OracleDateCodec.DecodeIntervalDS(raw),
        OraType.IntervalYm => OracleDateCodec.DecodeIntervalYMMonths(raw),
        OraType.Raw or OraType.LongRaw => raw.ToArray(),
        OraType.Boolean => raw.Length > 0 && raw[0] == 1,
        _ => throw new NotSupportedException($"Values of type {OraTypeInfo.Name(m.OraType, m.CsForm)} are not supported."),
    };

    public static string DecodeString(ColumnMetadata m, ReadOnlySpan<byte> raw, OracleSession session)
    {
        if (m.CsForm == CsForm.NChar)
        {
            // national character data is sent in the national character set
            // without conversion
            return session.Caps.NCharsetId switch
            {
                TnsConst.CharsetAl16Utf16 => Encoding.BigEndianUnicode.GetString(raw),
                TnsConst.CharsetAl32Utf8 => Encoding.UTF8.GetString(raw),
                _ => throw new NotSupportedException(
                    $"The national character set (id {session.Caps.NCharsetId}) is not supported; only AL16UTF16 is supported for NCHAR/NVARCHAR2/NCLOB data."),
            };
        }
        return Encoding.UTF8.GetString(raw);
    }

    /// <summary>The CLR type returned by <see cref="Decode"/>.</summary>
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public static Type ClrType(ColumnMetadata m) => OraTypeInfo.ClrType(m.OraType);
}
