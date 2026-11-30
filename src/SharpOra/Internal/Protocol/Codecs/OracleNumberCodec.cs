// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/base/decoders.pyx (decode_number)
//   src/oracledb/impl/base/encoders.pyx (encode_number)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Globalization;
using System.Numerics;

namespace SharpOra.Internal.Protocol.Codecs;

/// <summary>
/// Encoder/decoder for the Oracle NUMBER wire format: one exponent byte
/// (base 100, excess 64, sign in the high bit) followed by up to 20 base-100
/// mantissa digits. Negative numbers have inverted digits and a trailing 102
/// byte when the mantissa has fewer than 20 digits.
/// </summary>
internal static class OracleNumberCodec
{
    public const int MaxDigits = 40;
    private const int NumberAsTextChars = 172;

    /// <summary>
    /// Decodes a NUMBER into its exact decimal text representation (e.g.
    /// "-123.45", "0.001", "1E+125" is never produced: plain notation only).
    /// Returns "-1E126" style text is not possible; the special "negative
    /// infinity" encoding (single 0x00 byte) raises an exception.
    /// </summary>
    public static string DecodeToString(ReadOnlySpan<byte> data, out bool isInteger)
    {
        Span<char> chars = stackalloc char[NumberAsTextChars + 2];
        int n = Decode(data, chars, out isInteger);
        return new string(chars[..n]);
    }

    /// <summary>Decodes into the supplied character buffer and returns the number of characters.</summary>
    public static int Decode(ReadOnlySpan<byte> data, Span<char> output, out bool isInteger)
    {
        int numBytes = data.Length;
        if (numBytes == 0)
            throw new SharpOraException("Invalid NUMBER value received (zero length).", SharpOraException.ErrorProtocol);
        if (numBytes > 21)
            throw new SharpOraException($"Invalid NUMBER value received ({numBytes} bytes).", SharpOraException.ErrorProtocol);

        // the reference does this in int8 arithmetic relying on wraparound;
        // in unsigned byte space the exponent byte is in 128..255 for both
        // signs, so the subtraction gives -65..62 directly
        bool isPositive = (data[0] & 0x80) != 0;
        int exponentByte = isPositive ? data[0] : (byte)~data[0];
        int exponent = exponentByte - 193;
        int decimalPointIndex = exponent * 2 + 2;

        isInteger = true;
        int numChars = 0;

        if (numBytes == 1)
        {
            if (isPositive)
            {
                output[0] = '0';
                return 1;
            }
            // a lone 0x00 byte is the encoding of -1E126 ("negative infinity")
            throw new OverflowException("The NUMBER value is the special value -1E126 (negative infinity), which cannot be represented.");
        }
        if (isPositive && data[0] == 0xFF && numBytes == 2 && data[1] == 101)
            throw new OverflowException("The NUMBER value is the special value 1E126 (positive infinity), which cannot be represented.");

        if (!isPositive && data[numBytes - 1] == 102)
            numBytes--;

        Span<byte> digits = stackalloc byte[MaxDigits + 2];
        int numDigits = 0;
        for (int i = 1; i < numBytes; i++)
        {
            int b = data[i];
            b = isPositive ? b - 1 : 101 - b;
            if (b < 0 || b > 99)
                throw new SharpOraException("Invalid NUMBER value received (bad mantissa digit).", SharpOraException.ErrorProtocol);
            int digit = b / 10;
            if (digit == 0 && numDigits == 0)
            {
                decimalPointIndex--;
            }
            else if (digit == 10)
            {
                // not reachable for valid data (b <= 99) but kept from the reference
                digits[numDigits] = 1;
                digits[numDigits + 1] = 0;
                numDigits += 2;
                decimalPointIndex++;
            }
            else
            {
                digits[numDigits++] = (byte)digit;
            }
            digit = b % 10;
            if (digit != 0 || i < numBytes - 1)
                digits[numDigits++] = (byte)digit;
        }

        // the reference keeps trailing zeros produced by the last-but-one
        // mantissa byte only when followed by more digits; strip zeros after
        // the decimal point so the text is canonical
        if (!isPositive)
            output[numChars++] = '-';
        if (decimalPointIndex <= 0)
        {
            output[numChars++] = '0';
            output[numChars++] = '.';
            isInteger = false;
            for (int i = decimalPointIndex; i < 0; i++)
                output[numChars++] = '0';
        }
        for (int i = 0; i < numDigits; i++)
        {
            if (i > 0 && i == decimalPointIndex)
            {
                output[numChars++] = '.';
                isInteger = false;
            }
            output[numChars++] = (char)('0' + digits[i]);
        }
        if (decimalPointIndex > numDigits)
        {
            for (int i = numDigits; i < decimalPointIndex; i++)
                output[numChars++] = '0';
        }
        if (!isInteger)
        {
            // drop trailing zeros of the fractional part (e.g. "1.50" -> "1.5")
            while (output[numChars - 1] == '0')
                numChars--;
            if (output[numChars - 1] == '.')
            {
                numChars--;
                isInteger = true;
            }
        }
        if (numChars == 2 && output[0] == '-' && output[1] == '0')
        {
            // "-0" cannot be produced by the server but normalize anyway
            output[0] = '0';
            numChars = 1;
        }
        return numChars;
    }

    public static decimal DecodeDecimal(ReadOnlySpan<byte> data)
    {
        Span<char> chars = stackalloc char[NumberAsTextChars + 2];
        int n = Decode(data, chars, out _);
        return TextToDecimal(chars[..n]);
    }

    /// <summary>
    /// Converts exact decimal text to <see cref="decimal"/>, throwing when the
    /// value cannot be represented exactly (more than 28/29 significant digits
    /// or out of range): a silently rounded value would be a wrong value.
    /// </summary>
    public static decimal TextToDecimal(ReadOnlySpan<char> text)
    {
        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            throw new OverflowException($"The NUMBER value {text.ToString()} is outside the range of System.Decimal.");
        // verify exactness: decimal.Parse silently rounds excess digits
        Span<char> back = stackalloc char[64];
        if (!value.TryFormat(back, out int written, default, CultureInfo.InvariantCulture))
            throw new OverflowException($"The NUMBER value {text.ToString()} cannot be represented exactly as System.Decimal.");
        if (!SameNumber(text, back[..written]))
            throw new OverflowException($"The NUMBER value {text.ToString()} has more precision than System.Decimal can hold; use GetDouble() or GetFieldValue<string>() / GetFieldValue<BigInteger>() instead.");
        return value;
    }

    /// <summary>Compares two plain decimal texts ignoring trailing fractional zeros and a leading "0." vs ".".</summary>
    private static bool SameNumber(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        return Normalize(a).SequenceEqual(Normalize(b));

        static ReadOnlySpan<char> Normalize(ReadOnlySpan<char> s)
        {
            if (s.Contains('.'))
            {
                s = s.TrimEnd('0');
                if (s.Length > 0 && s[^1] == '.')
                    s = s[..^1];
            }
            if (s.SequenceEqual("-0"))
                return "0";
            return s;
        }
    }

    public static double DecodeDouble(ReadOnlySpan<byte> data)
    {
        Span<char> chars = stackalloc char[NumberAsTextChars + 2];
        int n = Decode(data, chars, out _);
        return double.Parse(chars[..n], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }

    public static long DecodeInt64(ReadOnlySpan<byte> data)
    {
        Span<char> chars = stackalloc char[NumberAsTextChars + 2];
        int n = Decode(data, chars, out bool isInteger);
        if (!isInteger)
            throw new InvalidCastException($"The NUMBER value {chars[..n].ToString()} is not an integer.");
        if (!long.TryParse(chars[..n], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value))
            throw new OverflowException($"The NUMBER value {chars[..n].ToString()} is outside the range of System.Int64.");
        return value;
    }

    public static BigInteger DecodeBigInteger(ReadOnlySpan<byte> data)
    {
        Span<char> chars = stackalloc char[NumberAsTextChars + 2];
        int n = Decode(data, chars, out bool isInteger);
        if (!isInteger)
            throw new InvalidCastException($"The NUMBER value {chars[..n].ToString()} is not an integer.");
        return BigInteger.Parse(chars[..n], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------
    // encoding
    // ------------------------------------------------------------------

    public static int Encode(decimal value, Span<byte> buffer)
    {
        Span<char> text = stackalloc char[64];
        value.TryFormat(text, out int n, default, CultureInfo.InvariantCulture);
        return Encode(text[..n], buffer);
    }

    public static int Encode(long value, Span<byte> buffer)
    {
        Span<char> text = stackalloc char[32];
        value.TryFormat(text, out int n, default, CultureInfo.InvariantCulture);
        return Encode(text[..n], buffer);
    }

    public static int Encode(ulong value, Span<byte> buffer)
    {
        Span<char> text = stackalloc char[32];
        value.TryFormat(text, out int n, default, CultureInfo.InvariantCulture);
        return Encode(text[..n], buffer);
    }

    public static int Encode(double value, Span<byte> buffer)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentException("NaN and infinity cannot be stored in an Oracle NUMBER; use BINARY_DOUBLE.");
        Span<char> text = stackalloc char[64];
        // "R" gives the shortest text that round-trips, like Python's repr()
        value.TryFormat(text, out int n, "R", CultureInfo.InvariantCulture);
        return Encode(text[..n], buffer);
    }

    public static int Encode(BigInteger value, Span<byte> buffer)
    {
        return Encode(value.ToString(CultureInfo.InvariantCulture), buffer);
    }

    /// <summary>
    /// Encodes decimal text (optional sign, digits, optional fraction and
    /// exponent) into NUMBER bytes; returns the length (at most 22 bytes).
    /// </summary>
    public static int Encode(ReadOnlySpan<char> value, Span<byte> buffer)
    {
        int valueLength = value.Length;
        if (valueLength == 0)
            throw new ArgumentException("An empty string cannot be converted to a NUMBER.");
        if (valueLength > NumberAsTextChars)
            throw new ArgumentException("The number text is too long to be converted to a NUMBER.");

        Span<byte> digits = stackalloc byte[NumberAsTextChars + 2];
        int numDigits = 0;
        int pos = 0;
        bool isNegative = false;
        if (value[0] == '-')
        {
            isNegative = true;
            pos++;
        }
        else if (value[0] == '+')
        {
            pos++;
        }

        while (pos < valueLength)
        {
            char c = value[pos];
            if (c == '.' || c == 'e' || c == 'E')
                break;
            if (c < '0' || c > '9')
                throw new ArgumentException($"'{value.ToString()}' is not a valid number.");
            int digit = c - '0';
            pos++;
            if (digit == 0 && numDigits == 0)
                continue;
            digits[numDigits++] = (byte)digit;
        }
        int decimalPointIndex = numDigits;

        if (pos < valueLength && value[pos] == '.')
        {
            pos++;
            while (pos < valueLength)
            {
                char c = value[pos];
                if (c == 'e' || c == 'E')
                    break;
                if (c < '0' || c > '9')
                    throw new ArgumentException($"'{value.ToString()}' is not a valid number.");
                int digit = c - '0';
                pos++;
                if (digit == 0 && numDigits == 0)
                {
                    decimalPointIndex--;
                    continue;
                }
                digits[numDigits++] = (byte)digit;
            }
        }

        if (pos < valueLength && (value[pos] == 'e' || value[pos] == 'E'))
        {
            pos++;
            bool exponentIsNegative = false;
            if (pos < valueLength)
            {
                if (value[pos] == '-')
                {
                    exponentIsNegative = true;
                    pos++;
                }
                else if (value[pos] == '+')
                {
                    pos++;
                }
            }
            int exponentPos = pos;
            while (pos < valueLength)
            {
                if (value[pos] < '0' || value[pos] > '9')
                    throw new ArgumentException($"'{value.ToString()}' has an invalid exponent.");
                pos++;
            }
            if (exponentPos == pos)
                throw new ArgumentException($"'{value.ToString()}' has an empty exponent.");
            if (!int.TryParse(value[exponentPos..pos], NumberStyles.None, CultureInfo.InvariantCulture, out int exponent) || exponent > 1000)
                throw new ArgumentException($"'{value.ToString()}' cannot be represented as an Oracle NUMBER.");
            decimalPointIndex += exponentIsNegative ? -exponent : exponent;
        }

        if (pos < valueLength)
            throw new ArgumentException($"'{value.ToString()}' is not a valid number.");

        // skip trailing zeros
        while (numDigits > 0 && digits[numDigits - 1] == 0)
            numDigits--;

        if (numDigits == 0)
        {
            buffer[0] = 128; // zero
            return 1;
        }

        if (numDigits > MaxDigits || decimalPointIndex > 126 || decimalPointIndex < -129)
            throw new ArgumentException($"'{value.ToString()}' cannot be represented as an Oracle NUMBER (more than 40 significant digits or exponent out of range).");

        // if the exponent is odd, prepend a zero
        bool prependZero = false;
        if ((decimalPointIndex & 1) != 0)
        {
            prependZero = true;
            digits[numDigits++] = 0;
            decimalPointIndex++;
        }

        // make the number of digits even
        if ((numDigits & 1) != 0)
            digits[numDigits++] = 0;
        int numPairs = numDigits / 2;
        // 40 significant digits with an odd exponent would need 21 mantissa
        // bytes; Oracle stores at most 20, so refuse rather than corrupt
        if (numPairs > 20)
            throw new ArgumentException($"'{value.ToString()}' has too many significant digits to be stored exactly in an Oracle NUMBER.");

        int length = numPairs + 1;
        int exponentOnWire = decimalPointIndex / 2 + 192;
        if (isNegative)
            exponentOnWire = ~exponentOnWire;
        buffer[0] = (byte)exponentOnWire;

        int digitsPos = 0;
        for (int pairNum = 0; pairNum < numPairs; pairNum++)
        {
            int digit;
            if (pairNum == 0 && prependZero)
            {
                digit = digits[digitsPos];
                digitsPos++;
            }
            else
            {
                digit = digits[digitsPos] * 10 + digits[digitsPos + 1];
                digitsPos += 2;
            }
            digit = isNegative ? 101 - digit : digit + 1;
            buffer[pairNum + 1] = (byte)digit;
        }

        if (isNegative && numDigits < MaxDigits)
        {
            buffer[numPairs + 1] = 102;
            length++;
        }
        return length;
    }
}
