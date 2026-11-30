// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/base/decoders.pyx (decode_date, decode_interval_ds,
//   decode_binary_float/double), src/oracledb/impl/base/encoders.pyx,
//   src/oracledb/impl/base/converters.pyx (time zone handling)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;

namespace SharpOra.Internal.Protocol.Codecs;

/// <summary>
/// DATE (7 bytes), TIMESTAMP (7 or 11 bytes) and TIMESTAMP WITH TIME ZONE
/// (13 bytes) wire formats: century+100, year+100, month, day, hour+1,
/// minute+1, second+1, nanoseconds (uint32 BE), tz hour+20, tz minute+60.
/// TIMESTAMP WITH TIME ZONE values are sent in UTC.
/// </summary>
internal static class OracleDateCodec
{
    public readonly struct Parts
    {
        public readonly int Year, Month, Day, Hour, Minute, Second, Nanosecond, TzHour, TzMinute;
        public readonly bool HasTz;

        public Parts(int year, int month, int day, int hour, int minute, int second, int nanosecond, bool hasTz, int tzHour, int tzMinute)
        {
            Year = year; Month = month; Day = day; Hour = hour; Minute = minute; Second = second;
            Nanosecond = nanosecond; HasTz = hasTz; TzHour = tzHour; TzMinute = tzMinute;
        }
    }

    public static Parts DecodeParts(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7)
            throw new SharpOraException($"Invalid DATE/TIMESTAMP value received ({data.Length} bytes).", SharpOraException.ErrorProtocol);
        int year = (data[0] - 100) * 100 + data[1] - 100;
        int nanos = data.Length >= 11 ? (int)BinaryPrimitives.ReadUInt32BigEndian(data[7..]) : 0;
        bool hasTz = false;
        int tzHour = 0, tzMinute = 0;
        if (data.Length > 11 && data[11] != 0 && data[12] != 0)
        {
            if ((data[11] & TnsConst.HasRegionId) != 0)
                throw new NotSupportedException("TIMESTAMP WITH TIME ZONE values using a named time zone region are not supported; use an offset-based time zone (for example with TO_TIMESTAMP_TZ or by setting the database/session time zone to an offset).");
            hasTz = true;
            tzHour = data[11] - TnsConst.TzHourOffset;
            tzMinute = data[12] - TnsConst.TzMinuteOffset;
        }
        return new Parts(year, data[2], data[3], data[4] - 1, data[5] - 1, data[6] - 1, nanos, hasTz, tzHour, tzMinute);
    }

    /// <summary>
    /// Decodes to a <see cref="DateTime"/> (Kind Unspecified). Nanoseconds are
    /// truncated to the 100ns tick resolution of DateTime.
    /// </summary>
    public static DateTime DecodeDateTime(ReadOnlySpan<byte> data)
    {
        var p = DecodeParts(data);
        var dt = ToDateTime(p);
        if (p.HasTz)
            dt = dt.AddMinutes(p.TzHour * 60 + p.TzMinute);
        return dt;
    }

    private static DateTime ToDateTime(in Parts p)
    {
        if (p.Year < 1 || p.Year > 9999)
            throw new OverflowException($"The date year {p.Year} is outside the range supported by System.DateTime (1..9999).");
        return new DateTime(p.Year, p.Month, p.Day, p.Hour, p.Minute, p.Second, DateTimeKind.Unspecified)
            .AddTicks(p.Nanosecond / 100);
    }

    /// <summary>
    /// Decodes TIMESTAMP WITH TIME ZONE (UTC on the wire plus offset) into a
    /// <see cref="DateTimeOffset"/>. For TIMESTAMP WITH LOCAL TIME ZONE the
    /// value is in the session time zone, whose offset must be supplied.
    /// </summary>
    public static DateTimeOffset DecodeDateTimeOffset(ReadOnlySpan<byte> data, TimeSpan sessionOffset)
    {
        var p = DecodeParts(data);
        var dt = ToDateTime(p);
        if (p.HasTz)
        {
            var offset = new TimeSpan(p.TzHour, p.TzMinute, 0);
            return new DateTimeOffset(dt + offset, offset);
        }
        // TIMESTAMP WITH TIME ZONE always carries the offset; a value without
        // one is either LTZ (session time zone) or a zero offset (UTC)
        if (data.Length > 11)
            return new DateTimeOffset(dt, TimeSpan.Zero);
        return new DateTimeOffset(dt, sessionOffset);
    }

    /// <summary>Encodes a DATE (7 bytes).</summary>
    public static void EncodeDate(DateTime value, Span<byte> buffer)
    {
        int year = value.Year;
        buffer[0] = (byte)(year / 100 + 100);
        buffer[1] = (byte)(year % 100 + 100);
        buffer[2] = (byte)value.Month;
        buffer[3] = (byte)value.Day;
        buffer[4] = (byte)(value.Hour + 1);
        buffer[5] = (byte)(value.Minute + 1);
        buffer[6] = (byte)(value.Second + 1);
    }

    /// <summary>Encodes a TIMESTAMP; returns 7 when there are no fractional seconds (the protocol requires a DATE then).</summary>
    public static int EncodeTimestamp(DateTime value, Span<byte> buffer)
    {
        EncodeDate(value, buffer);
        uint nanos = (uint)(value.Ticks % TimeSpan.TicksPerSecond) * 100;
        BinaryPrimitives.WriteUInt32BigEndian(buffer[7..], nanos);
        return nanos == 0 ? 7 : 11;
    }

    /// <summary>Encodes a TIMESTAMP WITH TIME ZONE (13 bytes: UTC value plus offset).</summary>
    public static int EncodeTimestampTz(DateTimeOffset value, Span<byte> buffer)
    {
        var utc = value.UtcDateTime;
        EncodeDate(utc, buffer);
        uint nanos = (uint)(utc.Ticks % TimeSpan.TicksPerSecond) * 100;
        BinaryPrimitives.WriteUInt32BigEndian(buffer[7..], nanos);
        int offsetMinutes = (int)value.Offset.TotalMinutes;
        buffer[11] = (byte)(offsetMinutes / 60 + TnsConst.TzHourOffset);
        buffer[12] = (byte)(offsetMinutes % 60 + TnsConst.TzMinuteOffset);
        return 13;
    }

    // ------------------------------------------------------------------
    // INTERVAL DAY TO SECOND: days (uint32 BE, excess 2^31), hours/minutes/
    // seconds (excess 60), fractional nanoseconds (uint32 BE, excess 2^31)
    // ------------------------------------------------------------------

    public static TimeSpan DecodeIntervalDS(ReadOnlySpan<byte> data)
    {
        if (data.Length < 11)
            throw new SharpOraException("Invalid INTERVAL DAY TO SECOND value received.", SharpOraException.ErrorProtocol);
        long days = (long)BinaryPrimitives.ReadUInt32BigEndian(data) - TnsConst.DurationMid;
        int hours = data[4] - TnsConst.DurationOffset;
        int minutes = data[5] - TnsConst.DurationOffset;
        int seconds = data[6] - TnsConst.DurationOffset;
        long fseconds = (long)BinaryPrimitives.ReadUInt32BigEndian(data[7..]) - TnsConst.DurationMid;
        long ticks = checked(days * TimeSpan.TicksPerDay + hours * TimeSpan.TicksPerHour
                              + minutes * TimeSpan.TicksPerMinute + seconds * TimeSpan.TicksPerSecond
                              + fseconds / 100);
        return new TimeSpan(ticks);
    }

    public static void EncodeIntervalDS(TimeSpan value, Span<byte> buffer)
    {
        long ticks = value.Ticks;
        long days = ticks / TimeSpan.TicksPerDay;
        long rem = ticks % TimeSpan.TicksPerDay;
        int hours = (int)(rem / TimeSpan.TicksPerHour);
        rem %= TimeSpan.TicksPerHour;
        int minutes = (int)(rem / TimeSpan.TicksPerMinute);
        rem %= TimeSpan.TicksPerMinute;
        int seconds = (int)(rem / TimeSpan.TicksPerSecond);
        rem %= TimeSpan.TicksPerSecond;
        long nanos = rem * 100;
        BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)(days + TnsConst.DurationMid));
        buffer[4] = (byte)(hours + TnsConst.DurationOffset);
        buffer[5] = (byte)(minutes + TnsConst.DurationOffset);
        buffer[6] = (byte)(seconds + TnsConst.DurationOffset);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[7..], (uint)(nanos + TnsConst.DurationMid));
    }

    /// <summary>INTERVAL YEAR TO MONTH: returns the total number of months.</summary>
    public static int DecodeIntervalYMMonths(ReadOnlySpan<byte> data)
    {
        long years = (long)BinaryPrimitives.ReadUInt32BigEndian(data) - TnsConst.DurationMid;
        int months = data[4] - TnsConst.DurationOffset;
        return checked((int)(years * 12 + months));
    }

    // ------------------------------------------------------------------
    // BINARY_FLOAT / BINARY_DOUBLE: IEEE big endian with the sign bit flipped
    // for positive values and all bits inverted for negative values (so the
    // bytes sort like the numbers)
    // ------------------------------------------------------------------

    public static double DecodeBinaryDouble(ReadOnlySpan<byte> data)
    {
        Span<byte> b = stackalloc byte[8];
        data[..8].CopyTo(b);
        if ((b[0] & 0x80) != 0)
        {
            b[0] &= 0x7f;
        }
        else
        {
            for (int i = 0; i < 8; i++)
                b[i] = (byte)~b[i];
        }
        return BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(b));
    }

    public static float DecodeBinaryFloat(ReadOnlySpan<byte> data)
    {
        Span<byte> b = stackalloc byte[4];
        data[..4].CopyTo(b);
        if ((b[0] & 0x80) != 0)
        {
            b[0] &= 0x7f;
        }
        else
        {
            for (int i = 0; i < 4; i++)
                b[i] = (byte)~b[i];
        }
        return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(b));
    }

    public static void EncodeBinaryDouble(double value, Span<byte> buffer)
    {
        BinaryPrimitives.WriteInt64BigEndian(buffer, BitConverter.DoubleToInt64Bits(value));
        if ((buffer[0] & 0x80) == 0)
        {
            buffer[0] |= 0x80;
        }
        else
        {
            for (int i = 0; i < 8; i++)
                buffer[i] = (byte)~buffer[i];
        }
    }

    public static void EncodeBinaryFloat(float value, Span<byte> buffer)
    {
        BinaryPrimitives.WriteInt32BigEndian(buffer, BitConverter.SingleToInt32Bits(value));
        if ((buffer[0] & 0x80) == 0)
        {
            buffer[0] |= 0x80;
        }
        else
        {
            for (int i = 0; i < 4; i++)
                buffer[i] = (byte)~buffer[i];
        }
    }
}
