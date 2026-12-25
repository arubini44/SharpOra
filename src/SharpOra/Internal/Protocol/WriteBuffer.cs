// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/packet.pyx (WriteBuffer)
//   src/oracledb/impl/base/buffer.pyx (Buffer write methods)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace SharpOra.Internal.Protocol;

/// <summary>
/// Serializes a request into TNS packets. Packets are accumulated in memory
/// and sent with <see cref="Flush"/> / <see cref="FlushAsync(CancellationToken)"/>, so that
/// serialization itself never performs I/O (this keeps message code free of
/// sync/async duplication).
/// </summary>
internal sealed class WriteBuffer
{
    private readonly Transport _transport;
    private readonly Capabilities _caps;
    private const int InitialSize = 16 * 1024;
    private byte[] _out;
    private int _end;            // total bytes of completed packets + current packet
    private int _packetStart;    // start of the current packet in _out
    private bool _inRequest;
    private byte _packetType;
    private byte _packetFlags;
    private ushort _dataFlags;
    private byte _seqNum;
    private byte _seqNumAtStart;

    public WriteBuffer(Transport transport, Capabilities caps, int initialSize = InitialSize)
    {
        _transport = transport;
        _caps = caps;
        _out = new byte[initialSize];
    }

    public Capabilities Caps => _caps;

    private int MaxPacketSize => (int)Math.Max(_caps.Sdu, 512);

    public ushort DataFlags
    {
        get => _dataFlags;
        set => _dataFlags = value;
    }

    public void StartRequest(byte packetType, byte packetFlags = 0, ushort dataFlags = 0)
    {
        _end = 0;
        _packetType = packetType;
        _packetFlags = packetFlags;
        _dataFlags = dataFlags;
        _inRequest = true;
        _seqNumAtStart = _seqNum;
        BeginPacket();
    }

    /// <summary>Forgets a request that could not be completed: nothing has been sent.</summary>
    public void Abandon()
    {
        _end = 0;
        _inRequest = false;
        _seqNum = _seqNumAtStart;
    }

    /// <summary>Releases the memory of a large request.</summary>
    public void Trim()
    {
        if (_out.Length > 64 * 1024 && _end == 0)
            _out = new byte[InitialSize];
    }

    private void BeginPacket()
    {
        _packetStart = _end;
        EnsureCapacity(_end + TnsConst.DataPacketHeaderSize);
        _end += TnsConst.PacketHeaderSize;
        if (_packetType == PacketType.Data)
            _end += 2; // room for the data flags
    }

    private void FinishPacket()
    {
        int size = _end - _packetStart;
        var header = _out.AsSpan(_packetStart, TnsConst.PacketHeaderSize);
        if (_caps.ProtocolVersion >= TnsConst.VersionMinLargeSdu)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)size);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)size);
            BinaryPrimitives.WriteUInt16BigEndian(header[2..], 0);
        }
        header[4] = _packetType;
        header[5] = _packetFlags;
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], 0);
        if (_packetType == PacketType.Data)
            BinaryPrimitives.WriteUInt16BigEndian(_out.AsSpan(_packetStart + TnsConst.PacketHeaderSize), _dataFlags);
    }

    /// <summary>Ends the request: completes the current packet.</summary>
    public void EndRequest()
    {
        if (!_inRequest)
            return;
        FinishPacket();
        _inRequest = false;
    }

    /// <summary>Ends the request and sends a second request (e.g. connect data that does not fit in the CONNECT packet).</summary>
    public void EndRequestAndStartNew(byte packetType)
    {
        FinishPacket();
        _packetType = packetType;
        _packetFlags = 0;
        _dataFlags = 0;
        BeginPacket();
    }

    /// <summary>The bytes serialized so far (packet headers included); for tests.</summary>
    internal ReadOnlySpan<byte> PendingBytes => _out.AsSpan(0, _end);

    public void Flush()
    {
        EndRequest();
        if (_end > 0)
            _transport.Write(_out.AsSpan(0, _end));
        _end = 0;
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        EndRequest();
        if (_end > 0)
            await _transport.WriteAsync(_out.AsMemory(0, _end), cancellationToken).ConfigureAwait(false);
        _end = 0;
    }

    private void EnsureCapacity(int size)
    {
        if (_out.Length < size)
            Array.Resize(ref _out, Math.Max(size, _out.Length * 2));
    }

    /// <summary>Makes sure <paramref name="count"/> bytes fit in the current packet, starting a new one if needed.</summary>
    private void Reserve(int count)
    {
        if (_end - _packetStart + count > MaxPacketSize)
        {
            FinishPacket();
            BeginPacket();
        }
        EnsureCapacity(_end + count);
    }

    // ------------------------------------------------------------------
    // primitives
    // ------------------------------------------------------------------

    public void WriteUInt8(byte value)
    {
        Reserve(1);
        _out[_end++] = value;
    }

    public void WriteUInt16BE(ushort value)
    {
        Reserve(2);
        BinaryPrimitives.WriteUInt16BigEndian(_out.AsSpan(_end), value);
        _end += 2;
    }

    public void WriteUInt16LE(ushort value)
    {
        Reserve(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_out.AsSpan(_end), value);
        _end += 2;
    }

    public void WriteUInt32BE(uint value)
    {
        Reserve(4);
        BinaryPrimitives.WriteUInt32BigEndian(_out.AsSpan(_end), value);
        _end += 4;
    }

    public void WriteUInt64BE(ulong value)
    {
        Reserve(8);
        BinaryPrimitives.WriteUInt64BigEndian(_out.AsSpan(_end), value);
        _end += 8;
    }

    /// <summary>Writes raw bytes, splitting them across packets if needed.</summary>
    public void WriteRaw(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int room = MaxPacketSize - (_end - _packetStart);
            if (room <= 0)
            {
                FinishPacket();
                BeginPacket();
                continue;
            }
            int n = Math.Min(room, data.Length);
            EnsureCapacity(_end + n);
            data[..n].CopyTo(_out.AsSpan(_end));
            _end += n;
            data = data[n..];
        }
    }

    public void WriteUB2(ushort value)
    {
        if (value == 0)
        {
            WriteUInt8(0);
        }
        else if (value <= byte.MaxValue)
        {
            WriteUInt8(1);
            WriteUInt8((byte)value);
        }
        else
        {
            WriteUInt8(2);
            WriteUInt16BE(value);
        }
    }

    public void WriteUB4(uint value)
    {
        if (value == 0)
        {
            WriteUInt8(0);
        }
        else if (value <= byte.MaxValue)
        {
            WriteUInt8(1);
            WriteUInt8((byte)value);
        }
        else if (value <= ushort.MaxValue)
        {
            WriteUInt8(2);
            WriteUInt16BE((ushort)value);
        }
        else
        {
            WriteUInt8(4);
            WriteUInt32BE(value);
        }
    }

    public void WriteUB8(ulong value)
    {
        if (value == 0)
        {
            WriteUInt8(0);
        }
        else if (value <= byte.MaxValue)
        {
            WriteUInt8(1);
            WriteUInt8((byte)value);
        }
        else if (value <= ushort.MaxValue)
        {
            WriteUInt8(2);
            WriteUInt16BE((ushort)value);
        }
        else if (value <= uint.MaxValue)
        {
            WriteUInt8(4);
            WriteUInt32BE((uint)value);
        }
        else
        {
            WriteUInt8(8);
            WriteUInt64BE(value);
        }
    }

    public void WriteSB4(int value)
    {
        byte sign = 0;
        uint abs = (uint)value;
        if (value < 0)
        {
            abs = (uint)-(long)value;
            sign = 0x80;
        }
        if (abs == 0)
        {
            WriteUInt8(0);
        }
        else if (abs <= byte.MaxValue)
        {
            WriteUInt8((byte)(1 | sign));
            WriteUInt8((byte)abs);
        }
        else if (abs <= ushort.MaxValue)
        {
            WriteUInt8((byte)(2 | sign));
            WriteUInt16BE((ushort)abs);
        }
        else
        {
            WriteUInt8((byte)(4 | sign));
            WriteUInt32BE(abs);
        }
    }

    /// <summary>
    /// Writes a length-prefixed byte string; values longer than 252 bytes are
    /// written in chunks of at most 32767 bytes (long length indicator).
    /// </summary>
    public void WriteBytesWithLength(ReadOnlySpan<byte> value)
    {
        if (value.Length <= TnsConst.MaxShortLength)
        {
            WriteUInt8((byte)value.Length);
            if (!value.IsEmpty)
                WriteRaw(value);
            return;
        }
        WriteUInt8(TnsConst.LongLengthIndicator);
        while (!value.IsEmpty)
        {
            int chunk = Math.Min(value.Length, TnsConst.ChunkSize);
            WriteUB4((uint)chunk);
            WriteRaw(value[..chunk]);
            value = value[chunk..];
        }
        WriteUB4(0);
    }

    /// <summary>Writes a length-prefixed string in the given encoding.</summary>
    public void WriteStringWithLength(string value, Encoding encoding)
    {
        int max = encoding.GetMaxByteCount(value.Length);
        byte[]? rented = null;
        Span<byte> bytes = max <= 1024 ? stackalloc byte[max] : (rented = ArrayPool<byte>.Shared.Rent(encoding.GetByteCount(value)));
        int n = encoding.GetBytes(value, bytes);
        WriteBytesWithLength(bytes[..n]);
        if (rented is not null)
            ArrayPool<byte>.Shared.Return(rented);
    }

    /// <summary>Writes a ub4 length followed (if non-empty) by the length-prefixed bytes.</summary>
    public void WriteBytesWithTwoLengths(ReadOnlySpan<byte> value, bool isNull = false)
    {
        if (isNull)
        {
            WriteUB4(0);
            return;
        }
        WriteUB4((uint)value.Length);
        if (!value.IsEmpty)
            WriteBytesWithLength(value);
    }

    public void WriteStrWithTwoLengths(string? value)
    {
        if (value is null)
        {
            WriteUB4(0);
            return;
        }
        WriteBytesWithTwoLengths(Encoding.UTF8.GetBytes(value));
    }

    /// <summary>Writes the UTF-8 bytes of a string with no length.</summary>
    public void WriteStr(string value)
    {
        int max = Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[]? rented = null;
        Span<byte> buf = max <= 512 ? stackalloc byte[max] : (rented = ArrayPool<byte>.Shared.Rent(max));
        int n = Encoding.UTF8.GetBytes(value, buf);
        WriteRaw(buf[..n]);
        if (rented is not null)
            ArrayPool<byte>.Shared.Return(rented);
    }

    public void WriteSeqNum()
    {
        _seqNum++;
        if (_seqNum == 0)
            _seqNum = 1;
        WriteUInt8(_seqNum);
    }

    public void WriteKeywordValue(string key, string value, uint flags = 0)
    {
        WriteBytesWithTwoLengths(Encoding.UTF8.GetBytes(key));
        WriteBytesWithTwoLengths(Encoding.UTF8.GetBytes(value));
        WriteUB4(flags);
    }
}
