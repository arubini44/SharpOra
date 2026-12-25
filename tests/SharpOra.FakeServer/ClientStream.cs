using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace SharpOra.FakeServer;

/// <summary>Raised when the client sent something the protocol does not allow.</summary>
public sealed class FakeProtocolException(string message) : Exception(message);

/// <summary>Raised when a MARKER packet arrives where a request was expected.</summary>
internal sealed class MarkerReceivedException(byte markerType) : Exception
{
    public byte MarkerType { get; } = markerType;
}

/// <summary>Reads requests: TTC primitives over the DATA packets sent by the client.</summary>
internal sealed class ClientStream(Socket socket)
{
    private byte[] _packet = new byte[8192];
    private int _pos;
    private int _size;

    public bool LargePackets { get; set; }

    /// <summary>The negotiated packet size, once known.</summary>
    public int Sdu { get; set; }
    public byte PacketType => _packet[4];

    private bool Fill(Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            int n = socket.Receive(destination);
            if (n == 0)
                return false;
            destination = destination[n..];
        }
        return true;
    }

    /// <summary>Reads the next packet; false when the client closed the connection.</summary>
    public bool NextPacket()
    {
        if (!Fill(_packet.AsSpan(0, 8)))
            return false;
        int size = LargePackets ? (int)BinaryPrimitives.ReadUInt32BigEndian(_packet) : BinaryPrimitives.ReadUInt16BigEndian(_packet);
        if (size < 8)
            throw new FakeProtocolException($"Invalid packet size {size}.");
        if (_packet.Length < size)
            Array.Resize(ref _packet, size);
        if (!Fill(_packet.AsSpan(8, size - 8)))
            return false;
        _size = size;
        _pos = _packet[4] switch { 6 => 10, 12 => size, _ => 8 }; // markers are read with MarkerType
        return true;
    }

    public byte MarkerType => _packet[10];

    /// <summary>Unread bytes in the current packet (must be zero after a whole request).</summary>
    public int Remaining => _size - _pos;

    public byte U8()
    {
        while (_pos == _size)
        {
            if (!NextPacket())
                throw new FakeProtocolException("The client closed the connection inside a request.");
            if (PacketType == 12)
                throw new MarkerReceivedException(MarkerType);
        }
        return _packet[_pos++];
    }

    public byte[] Raw(int count)
    {
        var result = new byte[count];
        int done = 0;
        while (done < count)
        {
            result[done++] = U8();
            int n = Math.Min(count - done, _size - _pos);
            _packet.AsSpan(_pos, n).CopyTo(result.AsSpan(done));
            _pos += n;
            done += n;
        }
        return result;
    }

    public int BE16() => U8() << 8 | U8();

    public long Int()
    {
        int length = U8();
        bool negative = (length & 0x80) != 0;
        length &= 0x7f;
        if (length > 8)
            throw new FakeProtocolException($"Invalid integer length {length}.");
        ulong value = 0;
        for (int i = 0; i < length; i++)
            value = value << 8 | U8();
        return negative ? -(long)value : (long)value;
    }

    public byte[]? Bytes()
    {
        int length = U8();
        if (length is 0 or 255)
            return null;
        if (length == 253)
        {
            U8(); // BOOLEAN null: escape and one byte
            return null;
        }
        if (length != 254)
            return Raw(length);
        using var ms = new MemoryStream();
        while (Int() is > 0 and var chunk)
            ms.Write(Raw((int)chunk));
        return ms.ToArray();
    }

    public void Expect(int expected, string what)
    {
        int actual = U8();
        if (actual != expected)
            throw new FakeProtocolException($"{what}: expected {expected}, got {actual}.");
    }

    /// <summary>
    /// The rest of the request as text (used for the connect and authentication
    /// phases). A packet that is full (the client may leave a few bytes unused)
    /// is followed by another one.
    /// </summary>
    public string RestAsText()
    {
        var text = new StringBuilder();
        while (true)
        {
            text.Append(Encoding.Latin1.GetString(_packet, _pos, _size - _pos));
            _pos = _size;
            if (Sdu == 0 || _size < Sdu - 8 || !NextPacket())
                return text.ToString();
        }
    }
}
