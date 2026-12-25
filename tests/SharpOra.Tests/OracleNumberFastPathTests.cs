using System.Globalization;
using System.Numerics;
using SharpOra.Internal.Protocol.Codecs;

namespace SharpOra.Tests;

/// <summary>
/// The arithmetic fast paths of the NUMBER codec must agree bit for bit with
/// the text-based implementation (ported from python-oracledb and checked
/// against DUMP vectors), including the scale of decimals and the exceptions.
/// </summary>
public class OracleNumberFastPathTests
{
    private static string Outcome<T>(Func<T> action)
    {
        try
        {
            object value = action()!;
            return value switch
            {
                decimal d => string.Join(',', decimal.GetBits(d)),
                double d => BitConverter.DoubleToInt64Bits(d).ToString("X16", CultureInfo.InvariantCulture),
                _ => string.Create(CultureInfo.InvariantCulture, $"{value}"),
            };
        }
        catch (Exception e) when (e is OverflowException or InvalidCastException or SharpOraException)
        {
            return e.GetType().Name + ": " + e.Message;
        }
    }

    private static void AssertSameDecoding(byte[] data)
    {
        var hex = Convert.ToHexString(data);
        Assert.Equal((hex, Outcome(() => OracleNumberCodec.DecodeDecimalFromText(data))), (hex, Outcome(() => OracleNumberCodec.DecodeDecimal(data))));
        Assert.Equal((hex, Outcome(() => OracleNumberCodec.DecodeDoubleFromText(data))), (hex, Outcome(() => OracleNumberCodec.DecodeDouble(data))));
        Assert.Equal((hex, Outcome(() => OracleNumberCodec.DecodeInt64FromText(data))), (hex, Outcome(() => OracleNumberCodec.DecodeInt64(data))));
    }

    [Fact]
    public void Decoding_matches_text_path_for_every_length_and_exponent()
    {
        var random = new Random(20240607);
        for (int pairs = 1; pairs <= 20; pairs++)
        {
            for (int exponent = 128; exponent <= 255; exponent++)
            {
                for (int variant = 0; variant < 6; variant++)
                {
                    bool negative = variant % 2 == 1;
                    var digits = new int[pairs];
                    for (int i = 0; i < pairs; i++)
                        digits[i] = variant < 4 ? random.Next(100) : random.Next(2) * 99;
                    // normalized: no zero pair at either end; favour trailing single zeros
                    digits[0] = Math.Max(1, digits[0]);
                    digits[^1] = variant == 2 ? 10 * random.Next(1, 10) : Math.Max(1, digits[^1]);
                    AssertSameDecoding(Build(exponent, digits, negative));
                }
            }
        }
    }

    [Fact]
    public void Decoding_matches_text_path_for_malformed_bytes()
    {
        var random = new Random(7);
        for (int i = 0; i < 20_000; i++)
        {
            var data = new byte[random.Next(1, 23)];
            random.NextBytes(data);
            AssertNoWorseThanText(data);
        }

        // values that are not normalized or not valid must take the text path,
        // whatever it does with them (some raise IndexOutOfRange in both)
        static void AssertNoWorseThanText(byte[] data)
        {
            Assert.Equal(Run(() => OracleNumberCodec.DecodeDecimalFromText(data)), Run(() => OracleNumberCodec.DecodeDecimal(data)));
            Assert.Equal(Run(() => OracleNumberCodec.DecodeInt64FromText(data)), Run(() => OracleNumberCodec.DecodeInt64(data)));
            Assert.Equal(Run(() => OracleNumberCodec.DecodeDoubleFromText(data)), Run(() => OracleNumberCodec.DecodeDouble(data)));
        }

        static string Run<T>(Func<T> action)
        {
            try
            {
                return Outcome(action);
            }
            catch (Exception e)
            {
                return e.GetType().Name;
            }
        }
    }

    private static byte[] Build(int exponent, int[] digits, bool negative)
    {
        var data = new List<byte> { (byte)(negative ? ~exponent : exponent) };
        foreach (int d in digits)
            data.Add((byte)(negative ? 101 - d : d + 1));
        if (negative && digits.Length < 20)
            data.Add(102);
        return data.ToArray();
    }

    private static void AssertSameEncoding(decimal value)
    {
        Span<byte> expected = stackalloc byte[24];
        Span<byte> actual = stackalloc byte[24];
        int n = OracleNumberCodec.Encode(value.ToString(CultureInfo.InvariantCulture), expected);
        int m = OracleNumberCodec.Encode(value, actual);
        Assert.Equal((value, Convert.ToHexString(expected[..n])), (value, Convert.ToHexString(actual[..m])));
        // and it reads back as the same number
        Assert.Equal(value, OracleNumberCodec.DecodeDecimal(actual[..m]));
    }

    [Fact]
    public void Decimal_encoding_matches_text_path()
    {
        var random = new Random(99);
        Span<byte> bytes = stackalloc byte[12];
        for (int i = 0; i < 40_000; i++)
        {
            random.NextBytes(bytes);
            int keep = random.Next(0, 13); // shorter mantissas too
            bytes[keep..].Clear();
            var value = new decimal(BitConverter.ToInt32(bytes), BitConverter.ToInt32(bytes[4..]), BitConverter.ToInt32(bytes[8..]),
                random.Next(2) == 0, (byte)random.Next(29));
            AssertSameEncoding(value);
        }
        foreach (var value in new[] { 0m, 0.0m, -0.0m, 1m, -1m, 1.50m, 100m, 1e28m, decimal.MaxValue, decimal.MinValue, 1e-28m, -1e-28m, 1844674407370955161.5m, 18446744073709551615m, 1e18m, 1e18m + 1 })
            AssertSameEncoding(value);
    }

    [Fact]
    public void Integer_encoding_matches_text_path()
    {
        var random = new Random(5);
        var values = new List<long> { 0, 1, -1, 99, 100, 101, -100, long.MaxValue, long.MinValue, long.MinValue + 1, 1_000_000_000_000_000_000 };
        for (int i = 0; i < 40_000; i++)
            values.Add(random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64));
        Span<byte> expected = stackalloc byte[24];
        Span<byte> actual = stackalloc byte[24];
        foreach (long value in values)
        {
            int n = OracleNumberCodec.Encode(value.ToString(CultureInfo.InvariantCulture), expected);
            int m = OracleNumberCodec.Encode(value, actual);
            Assert.Equal((value, Convert.ToHexString(expected[..n])), (value, Convert.ToHexString(actual[..m])));
            Assert.Equal(value, OracleNumberCodec.DecodeInt64(actual[..m]));

            ulong unsigned = (ulong)value;
            n = OracleNumberCodec.Encode(unsigned.ToString(CultureInfo.InvariantCulture), expected);
            m = OracleNumberCodec.Encode(unsigned, actual);
            Assert.Equal((unsigned, Convert.ToHexString(expected[..n])), (unsigned, Convert.ToHexString(actual[..m])));
            Assert.Equal(new BigInteger(unsigned), OracleNumberCodec.DecodeBigInteger(actual[..m]));
        }
    }
}
