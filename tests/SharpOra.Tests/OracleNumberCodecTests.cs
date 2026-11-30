using System.Globalization;
using System.Numerics;
using SharpOra.Internal.Protocol.Codecs;

namespace SharpOra.Tests;

public class OracleNumberCodecTests
{
    // (canonical text, NUMBER bytes) pairs obtained from Oracle Database 12.1
    // with SELECT DUMP(literal, 16) FROM dual.
    public static TheoryData<string, string> Vectors => new()
    {
        { "0", "80" },
        { "1", "C102" },
        { "-1", "3E6466" },
        { "2", "C103" },
        { "-2", "3E6366" },
        { "10", "C10B" },
        { "-10", "3E5B66" },
        { "100", "C202" },
        { "-100", "3D6466" },
        { "123", "C20218" },
        { "-123", "3D644E66" },
        { "1234", "C20D23" },
        { "12345", "C302182E" },
        { "123456789", "C502182E445A" },
        { "0.1", "C00B" },
        { "-0.1", "3F5B66" },
        { "0.01", "C002" },
        { "-0.01", "3F6466" },
        { "0.001", "BF0B" },
        { "1.5", "C10233" },
        { "-1.5", "3E643366" },
        { "123.45", "C202182E" },
        { "-123.45", "3D644E3866" },
        { "0.000001", "BE02" },
        { "0.0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000001", "8002" },
        { "-0.0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000001", "7F6466" },
        { "999999999999999999999999999999999999999000000000000000000000000000000000000000000000000000000000000000000000000000000000000000", "FF646464646464646464646464646464646464645B" },
        { "-999999999999999999999999999999999999999000000000000000000000000000000000000000000000000000000000000000000000000000000000000000", "00020202020202020202020202020202020202020B" },
        { "99999999999999999999999999999999999999", "D364646464646464646464646464646464646464" },
        { "-99999999999999999999999999999999999999", "2C0202020202020202020202020202020202020266" },
        { "100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000", "FF0B" },
        { "0.000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000001", "800B" },
        { "9223372036854775807", "CA0A1722490445374E3B08" },
        { "-9223372036854775808", "355C4F441D62212F182B5D66" },
        { "9223372036854775808", "CA0A1722490445374E3B09" },
        { "79228162514264337593543950335", "CF085D1D111A0F1B2C263C242C600424" },
        { "79228162514264337593543950336", "CF085D1D111A0F1B2C263C242C600425" },
        { "0.3333333333333333333333333333333333333333", "C02222222222222222222222222222222222222222" },
        { "3.14159265358979323846264338327950288", "C1040F105D42245A5021272F1B2C272150331D51" },
        { "2147483647", "C51630312530" },
        { "-2147483648", "3A503635413566" },
        { "4294967296", "C52B5F614961" },
        { "1000000", "C402" },
        { "0.5", "C033" },
        { "-0.5", "3F3366" },
        { "12.5", "C10D33" },
        { "101", "C20202" },
        { "-101", "3D646466" },
        { "1001", "C20B02" },
        { "10101", "C3020202" },
        { "0.000123", "BF0218" },
        { "123000000000000000000000", "CC0D1F" },
        { "-0.000123", "40644E66" },
        { "0.0000005", "BD33" },
    };

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Decode_matches_database_text(string text, string hex)
    {
        var bytes = Convert.FromHexString(hex);
        Assert.Equal(text, OracleNumberCodec.DecodeToString(bytes, out bool isInteger));
        Assert.Equal(!text.Contains('.'), isInteger);
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Encode_matches_database_bytes(string text, string hex)
    {
        Span<byte> buffer = stackalloc byte[22];
        int n = OracleNumberCodec.Encode(text, buffer);
        Assert.Equal(hex, Convert.ToHexString(buffer[..n]));
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Decimal_is_exact_or_throws(string text, string hex)
    {
        var bytes = Convert.FromHexString(hex);
        if (FitsDecimal(text))
            Assert.Equal(decimal.Parse(text, CultureInfo.InvariantCulture), OracleNumberCodec.DecodeDecimal(bytes));
        else
            Assert.Throws<OverflowException>(() => OracleNumberCodec.DecodeDecimal(bytes));
    }

    /// <summary>System.Decimal is exact when the scale is at most 28 and the mantissa fits in 96 bits.</summary>
    private static bool FitsDecimal(string text)
    {
        var t = text.TrimStart('-');
        int dot = t.IndexOf('.');
        string digits = dot < 0 ? t : t.Remove(dot, 1);
        int scale = dot < 0 ? 0 : t.Length - dot - 1;
        var mantissa = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        return scale <= 28 && mantissa <= BigInteger.Parse("79228162514264337593543950335", CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("9223372036854775807")]
    [InlineData("-9223372036854775808")]
    [InlineData("123456789")]
    public void Int64_round_trip(string text)
    {
        long value = long.Parse(text, CultureInfo.InvariantCulture);
        Span<byte> buffer = stackalloc byte[22];
        int n = OracleNumberCodec.Encode(value, buffer);
        Assert.Equal(value, OracleNumberCodec.DecodeInt64(buffer[..n]));
    }

    [Fact]
    public void Int64_overflow_throws()
    {
        var bytes = Convert.FromHexString("CA0A1722490445374E3B09"); // 9223372036854775808
        Assert.Throws<OverflowException>(() => OracleNumberCodec.DecodeInt64(bytes));
        Assert.Equal(BigInteger.Parse("9223372036854775808", CultureInfo.InvariantCulture), OracleNumberCodec.DecodeBigInteger(bytes));
    }

    [Fact]
    public void Int64_of_fraction_throws()
    {
        var bytes = Convert.FromHexString("C10233"); // 1.5
        Assert.Throws<InvalidCastException>(() => OracleNumberCodec.DecodeInt64(bytes));
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(-0.1)]
    [InlineData(1.0 / 3)]
    [InlineData(1e-100)]
    [InlineData(1.7976931348623157e125)]
    [InlineData(123456.789)]
    [InlineData(5e-324)]
    public void Double_round_trip_uses_shortest_text(double value)
    {
        var buffer = new byte[22];
        if (Math.Abs(value) < 1e-129 && value != 0)
        {
            Assert.Throws<ArgumentException>(() => OracleNumberCodec.Encode(value, buffer));
            return;
        }
        int n = OracleNumberCodec.Encode(value, buffer);
        Assert.Equal(value, OracleNumberCodec.DecodeDouble(buffer.AsSpan(0, n)));
    }

    [Theory]
    [InlineData("0.1")]
    [InlineData("79228162514264337593543950335")]
    [InlineData("-79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001")]
    [InlineData("1234567890.123456789")]
    public void Decimal_round_trip(string text)
    {
        var value = decimal.Parse(text, CultureInfo.InvariantCulture);
        Span<byte> buffer = stackalloc byte[22];
        int n = OracleNumberCodec.Encode(value, buffer);
        Assert.Equal(value, OracleNumberCodec.DecodeDecimal(buffer[..n]));
    }

    [Fact]
    public void Decimal_keeps_scale_out_of_the_encoding()
    {
        Span<byte> a = stackalloc byte[22];
        Span<byte> b = stackalloc byte[22];
        int na = OracleNumberCodec.Encode(1.50m, a);
        int nb = OracleNumberCodec.Encode(1.5m, b);
        Assert.Equal(Convert.ToHexString(b[..nb]), Convert.ToHexString(a[..na]));
    }

    [Theory]
    [InlineData("1e126")]
    [InlineData("1e-131")]
    [InlineData("12345678901234567890123456789012345678901")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("1.2.3")]
    public void Encode_rejects_unrepresentable_values(string text)
    {
        var buffer = new byte[22];
        Assert.Throws<ArgumentException>(() => OracleNumberCodec.Encode(text, buffer));
    }

    [Fact]
    public void Negative_infinity_is_rejected()
    {
        Assert.Throws<OverflowException>(() => OracleNumberCodec.DecodeToString([0x00], out _));
    }

    [Fact]
    public void Negative_zero_encodes_as_zero()
    {
        Span<byte> buffer = stackalloc byte[22];
        int n = OracleNumberCodec.Encode("-0", buffer);
        Assert.Equal("80", Convert.ToHexString(buffer[..n]));
        n = OracleNumberCodec.Encode(-0.0, buffer);
        Assert.Equal("80", Convert.ToHexString(buffer[..n]));
    }
}
