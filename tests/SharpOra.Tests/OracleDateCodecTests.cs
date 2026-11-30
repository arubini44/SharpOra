using SharpOra.Internal.Protocol.Codecs;

namespace SharpOra.Tests;

public class OracleDateCodecTests
{
    // DATE: century+100, year+100, month, day, hour+1, minute+1, second+1
    [Theory]
    [InlineData("787C0102040506", 2024, 1, 2, 3, 4, 5)]
    [InlineData("76960C1F181818", 1850, 12, 31, 23, 23, 23)]
    [InlineData("64650101010101", 1, 1, 1, 0, 0, 0)]
    [InlineData("C7C70C1F183C3C", 9999, 12, 31, 23, 59, 59)]
    [InlineData("77640101010101", 1900, 1, 1, 0, 0, 0)]
    public void Date_round_trip(string hex, int y, int mo, int d, int h, int mi, int s)
    {
        var expected = new DateTime(y, mo, d, h, mi, s);
        Assert.Equal(expected, OracleDateCodec.DecodeDateTime(Convert.FromHexString(hex)));
        var buffer = new byte[7];
        OracleDateCodec.EncodeDate(expected, buffer);
        Assert.Equal(hex, Convert.ToHexString(buffer));
    }

    [Fact]
    public void Date_before_year_1_throws()
    {
        // 4712 BC: century 100 - 48 = 52, year 100 - 12 = 88
        var bytes = new byte[] { 52, 88, 1, 1, 1, 1, 1 };
        Assert.Throws<OverflowException>(() => OracleDateCodec.DecodeDateTime(bytes));
    }

    [Fact]
    public void Timestamp_with_fraction_uses_nanoseconds()
    {
        var value = new DateTime(2024, 2, 29, 13, 14, 15).AddTicks(1234567);
        var buffer = new byte[13];
        int n = OracleDateCodec.EncodeTimestamp(value, buffer);
        Assert.Equal(11, n);
        Assert.Equal("787C021D0E0F10" + 123456700.ToString("X8"), Convert.ToHexString(buffer.AsSpan(0, n)));
        Assert.Equal(value, OracleDateCodec.DecodeDateTime(buffer.AsSpan(0, n)));
    }

    [Fact]
    public void Timestamp_without_fraction_is_sent_as_date()
    {
        var buffer = new byte[13];
        Assert.Equal(7, OracleDateCodec.EncodeTimestamp(new DateTime(2024, 1, 1, 0, 0, 0), buffer));
    }

    [Fact]
    public void Nanoseconds_are_truncated_to_ticks()
    {
        // 999999999 ns -> 9999999 ticks
        var bytes = Convert.FromHexString("787C010101010" + "1" + 999999999.ToString("X8"));
        Assert.Equal(new DateTime(2024, 1, 1).AddTicks(9999999), OracleDateCodec.DecodeDateTime(bytes));
    }

    [Fact]
    public void Timestamp_tz_is_utc_on_the_wire()
    {
        var value = new DateTimeOffset(2024, 6, 1, 12, 30, 0, TimeSpan.FromHours(2));
        var buffer = new byte[13];
        int n = OracleDateCodec.EncodeTimestampTz(value, buffer);
        Assert.Equal(13, n);
        // 10:30 UTC, offset +02:00 -> hour byte 11, tz hour 22, tz minute 60
        Assert.Equal(11, buffer[4]);
        Assert.Equal(22, buffer[11]);
        Assert.Equal(60, buffer[12]);
        var decoded = OracleDateCodec.DecodeDateTimeOffset(buffer, TimeSpan.Zero);
        Assert.Equal(value, decoded);
        Assert.Equal(value.Offset, decoded.Offset);
    }

    [Fact]
    public void Negative_offset_round_trip()
    {
        var value = new DateTimeOffset(2024, 1, 15, 8, 0, 0, new TimeSpan(-9, -30, 0));
        var buffer = new byte[13];
        OracleDateCodec.EncodeTimestampTz(value, buffer);
        var decoded = OracleDateCodec.DecodeDateTimeOffset(buffer, TimeSpan.Zero);
        Assert.Equal(value, decoded);
        Assert.Equal(value.Offset, decoded.Offset);
    }

    [Fact]
    public void Named_time_zone_region_is_rejected()
    {
        var bytes = Convert.FromHexString("787C01010101010000000085" + "10");
        Assert.Throws<NotSupportedException>(() => OracleDateCodec.DecodeDateTimeOffset(bytes, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 0)]
    [InlineData(1, 2, 3, 4, 5000000)]
    [InlineData(-1, -2, -3, -4, -5000000)]
    [InlineData(999999, 23, 59, 59, 9999999)]
    public void Interval_ds_round_trip(int days, int hours, int minutes, int seconds, long ticks)
    {
        var value = new TimeSpan(days, hours, minutes, seconds) + TimeSpan.FromTicks(ticks);
        var buffer = new byte[11];
        OracleDateCodec.EncodeIntervalDS(value, buffer);
        Assert.Equal(value, OracleDateCodec.DecodeIntervalDS(buffer));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.5)]
    [InlineData(-1.5)]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    [InlineData(double.Epsilon)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Binary_double_round_trip(double value)
    {
        var buffer = new byte[8];
        OracleDateCodec.EncodeBinaryDouble(value, buffer);
        Assert.Equal(BitConverter.DoubleToInt64Bits(value), BitConverter.DoubleToInt64Bits(OracleDateCodec.DecodeBinaryDouble(buffer)));
    }

    [Fact]
    public void Binary_double_negative_zero_round_trip()
    {
        var buffer = new byte[8];
        OracleDateCodec.EncodeBinaryDouble(-0.0, buffer);
        Assert.Equal(BitConverter.DoubleToInt64Bits(-0.0), BitConverter.DoubleToInt64Bits(OracleDateCodec.DecodeBinaryDouble(buffer)));
    }

    [Fact]
    public void Binary_double_wire_format()
    {
        var buffer = new byte[8];
        OracleDateCodec.EncodeBinaryDouble(1.0, buffer); // 3FF0... with sign bit set
        Assert.Equal("BFF0000000000000", Convert.ToHexString(buffer));
        OracleDateCodec.EncodeBinaryDouble(-1.0, buffer); // BFF0... inverted
        Assert.Equal("400FFFFFFFFFFFFF", Convert.ToHexString(buffer));
    }

    [Theory]
    [InlineData(0.0f)]
    [InlineData(3.25f)]
    [InlineData(-3.25f)]
    [InlineData(float.MaxValue)]
    public void Binary_float_round_trip(float value)
    {
        var buffer = new byte[4];
        OracleDateCodec.EncodeBinaryFloat(value, buffer);
        Assert.Equal(value, OracleDateCodec.DecodeBinaryFloat(buffer));
    }
}
