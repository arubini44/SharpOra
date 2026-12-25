using System.Buffers.Binary;
using System.Text;

namespace SharpOra.FakeServer;

/// <summary>Serializes TTC primitives, written independently of the driver so that the two check each other.</summary>
public sealed class TtcWriter
{
    private byte[] _data = new byte[1024];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Written => _data.AsSpan(0, Length);

    public byte[] ToArray() => Written.ToArray();

    private Span<byte> Take(int count)
    {
        if (_data.Length - Length < count)
            Array.Resize(ref _data, Math.Max(_data.Length * 2, Length + count));
        var span = _data.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public TtcWriter U8(int value)
    {
        Take(1)[0] = (byte)value;
        return this;
    }

    public TtcWriter BE16(int value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(Take(2), (ushort)value);
        return this;
    }

    public TtcWriter LE16(int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Take(2), (ushort)value);
        return this;
    }

    public TtcWriter BE32(uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(Take(4), value);
        return this;
    }

    public TtcWriter Raw(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(Take(bytes.Length));
        return this;
    }

    /// <summary>A "universal" integer: length byte (high bit = negative) and big-endian magnitude.</summary>
    public TtcWriter Int(long value)
    {
        ulong magnitude = value < 0 ? (ulong)-value : (ulong)value;
        Span<byte> be = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(be, magnitude);
        be = be.TrimStart((byte)0);
        U8(be.Length | (value < 0 ? 0x80 : 0));
        return Raw(be);
    }

    /// <summary>Length-prefixed bytes; long values are chunked. Null is a zero length.</summary>
    public TtcWriter Bytes(ReadOnlySpan<byte> value, int chunkSize = 32767)
    {
        if (value.Length <= 252)
        {
            U8(value.Length);
            return Raw(value);
        }
        U8(254);
        while (!value.IsEmpty)
        {
            int n = Math.Min(chunkSize, value.Length);
            Int(n);
            Raw(value[..n]);
            value = value[n..];
        }
        return Int(0);
    }

    /// <summary>An integer length followed, when not zero, by length-prefixed bytes.</summary>
    public TtcWriter Bytes2(ReadOnlySpan<byte> value)
    {
        Int(value.Length);
        return value.IsEmpty ? this : Bytes(value);
    }

    public TtcWriter Str2(string value) => Bytes2(Encoding.UTF8.GetBytes(value));
}
