// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/packet.pyx (ReadBuffer)
//   src/oracledb/impl/base/buffer.pyx (Buffer)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;
using System.Text;

namespace SharpOra.Internal.Protocol;

/// <summary>
/// Thrown (asynchronous mode only) when the parser needs a packet that has not
/// been received yet. The caller awaits more packets, restores the last save
/// point and parses again.
/// </summary>
internal sealed class OutOfPacketsException : Exception
{
    public static readonly OutOfPacketsException Instance = new();
}

/// <summary>
/// Thrown when a MARKER packet shows up in the middle of a response: the
/// server wants a break/reset handshake before it sends the error.
/// </summary>
internal sealed class MarkerDetectedException : Exception
{
    public static readonly MarkerDetectedException Instance = new();
}

/// <summary>
/// Reads TTC primitives from the packets of a server response. Values may be
/// split across packets; the buffer transparently moves to the next packet.
/// </summary>
internal sealed class ReadBuffer
{
    private readonly Transport _transport;
    private readonly Capabilities _caps;
    private readonly List<Packet> _packets = [];
    private int _nextPacketIndex;
    private Packet? _current;
    private byte[] _data = [];
    private int _pos;
    private int _size;
    private int _savedPacketIndex;
    private int _savedPos;
    private int _responseEnd;    // number of queued packets up to the last one known to end a response
    private byte[] _scratch = new byte[256];
    private byte[] _chunkBuffer = new byte[1024];
    private ChunkedRead _chunkedRead;

    /// <summary>
    /// Progress of a chunked value that needs packets not received yet: when it
    /// is parsed again after a receive, reading goes on from here instead of
    /// copying everything again (a large LOB read spans hundreds of packets).
    /// </summary>
    private struct ChunkedRead
    {
        public bool IsPending;
        public int StartPacket, StartPos;   // where the value begins
        public int Packet, Pos;             // where reading stopped
        public int Total;                   // bytes already in _chunkBuffer
        public int Remaining;               // bytes still missing from the current chunk
    }

    public ReadBuffer(Transport transport, Capabilities caps)
    {
        _transport = transport;
        _caps = caps;
    }

    public Capabilities Caps => _caps;

    /// <summary>When set, a missing packet raises <see cref="OutOfPacketsException"/> instead of a blocking read.</summary>
    public bool IsAsync { get; set; }

    /// <summary>Error number received in an in-band notification (or session shutdown).</summary>
    public int PendingErrorNum { get; set; }

    public Packet CurrentPacket => _current ?? throw new InvalidOperationException("No packet received.");

    public int Position => _pos;

    public int BytesLeftInPacket => _size - _pos;

    /// <summary>Discards all packets: called before a new request is sent.</summary>
    public void Reset()
    {
        ReleasePackets(_packets.Count);
        ClearPosition();
    }

    /// <summary>
    /// Discards the packets already read but keeps the queued ones. In
    /// asynchronous mode a receive also queues every packet that is already
    /// available, so packets after the current response (e.g. the marker that
    /// answers a late break) may be waiting here: <see cref="Reset"/> would
    /// lose them and the next read would wait forever.
    /// </summary>
    public void DiscardReadPackets()
    {
        ReleasePackets(_nextPacketIndex);
        ClearPosition();
    }

    private void ClearPosition()
    {
        _nextPacketIndex = 0;
        _savedPacketIndex = 0;
        _savedPos = 0;
        _current = null;
        _data = [];
        _pos = _size = 0;
    }

    /// <summary>Gives the first packets back to the transport: nothing refers to them any more.</summary>
    private void ReleasePackets(int count)
    {
        if (count <= 0)
            return;
        for (int i = 0; i < count; i++)
            _transport.ReturnPacket(_packets[i]);
        _packets.RemoveRange(0, count);
        _nextPacketIndex = Math.Max(0, _nextPacketIndex - count);
        _savedPacketIndex = Math.Max(0, _savedPacketIndex - count);
        _responseEnd = Math.Max(0, _responseEnd - count);
        _chunkedRead.IsPending = false;
    }

    /// <summary>Releases memory that is only useful while large responses are being read.</summary>
    public void Trim()
    {
        Reset();
        if (_scratch.Length > MaxIdleBuffer)
            _scratch = new byte[256];
        if (_chunkBuffer.Length > MaxIdleBuffer)
            _chunkBuffer = new byte[1024];
        _transport.Trim();
    }

    private const int MaxIdleBuffer = 64 * 1024;

    public bool HasUnreadPackets => _nextPacketIndex < _packets.Count;

    // ------------------------------------------------------------------
    // packet acquisition
    // ------------------------------------------------------------------

    /// <summary>
    /// Processes a packet received from the transport. Control packets are
    /// handled immediately and discarded; everything else is queued.
    /// </summary>
    public void AddPacket(Packet packet)
    {
        if (packet.Type == PacketType.Control)
        {
            ProcessControlPacket(packet);
            _transport.ReturnPacket(packet);
            CheckConnected();
            return;
        }
        _packets.Add(packet);
        if (packet.Type != PacketType.Data || packet.HasEndOfResponse)
            _responseEnd = _packets.Count;
    }

    private void ProcessControlPacket(Packet packet)
    {
        var span = packet.Buffer.AsSpan(0, packet.Length);
        if (span.Length < TnsConst.PacketHeaderSize + 2)
            return;
        ushort controlType = BinaryPrimitives.ReadUInt16BigEndian(span[TnsConst.PacketHeaderSize..]);
        // out-of-band breaks are not usable on this connection: send breaks
        // in band (buffer.pyx _process_control_packet)
        if (controlType == TnsConst.ControlResetOob)
            _caps.SupportsOob = false;
        else if (controlType == TnsConst.ControlInbandNotification && span.Length >= TnsConst.PacketHeaderSize + 10)
            PendingErrorNum = (int)BinaryPrimitives.ReadUInt32BigEndian(span[(TnsConst.PacketHeaderSize + 6)..]);
    }

    private void CheckConnected()
    {
        if (PendingErrorNum != 0 && PendingErrorNum != TnsConst.ErrSessionShutdown && PendingErrorNum != TnsConst.ErrInbandMessage)
        {
            _transport.Dispose();
            if (PendingErrorNum == TnsConst.ErrExceededIdleTime)
                throw new SharpOraException("ORA-02396: exceeded maximum idle time, please connect again", TnsConst.ErrExceededIdleTime);
            throw new SharpOraException($"Unsupported in-band notification with error number {PendingErrorNum} received; the connection has been closed.", PendingErrorNum);
        }
    }

    /// <summary>Reads one more packet from the socket (synchronously) and queues it.</summary>
    public void ReceivePacket()
    {
        int count = _packets.Count;
        while (_packets.Count == count)
            AddPacket(_transport.ReadPacket());
    }

    /// <summary>
    /// Awaits one more packet and then also queues any packets that are already
    /// available without waiting (reduces re-parsing in asynchronous mode).
    /// </summary>
    public async ValueTask ReceivePacketAsync(CancellationToken cancellationToken)
    {
        int count = _packets.Count;
        while (_packets.Count == count)
            AddPacket(await _transport.ReadPacketAsync(cancellationToken).ConfigureAwait(false));
        while (_transport.TryReadAvailablePacket(out var more))
            AddPacket(more);
    }

    /// <summary>
    /// Awaits all the packets of a response (or a packet that interrupts it,
    /// such as a marker). Only for servers that mark the end of a response.
    /// </summary>
    public async ValueTask ReceiveResponseAsync()
    {
        while (_responseEnd <= _nextPacketIndex)
            await ReceivePacketAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves to the next packet of the response, receiving it first if needed.
    /// </summary>
    public void MoveToNextPacket(bool checkMarker = false)
    {
        if (_nextPacketIndex >= _packets.Count)
        {
            if (IsAsync)
                throw OutOfPacketsException.Instance;
            // synchronous reads never go back: the packets read so far are free
            ReleasePackets(_nextPacketIndex);
            ReceivePacket();
        }
        StartPacket();
        if (checkMarker && _current!.Type == PacketType.Marker)
            throw MarkerDetectedException.Instance;
    }

    private void StartPacket()
    {
        _current = _packets[_nextPacketIndex++];
        _data = _current.Buffer;
        _size = _current.Length;
        _pos = TnsConst.PacketHeaderSize;
        if (_current.Type == PacketType.Data)
        {
            ushort dataFlags = ReadUInt16BE();
            if (dataFlags == TnsConst.DataFlagsEof)
                PendingErrorNum = TnsConst.ErrSessionShutdown;
        }
    }

    public void SavePoint()
    {
        ReleasePackets(_nextPacketIndex - 1); // reading never goes back before this point
        _savedPacketIndex = _nextPacketIndex - 1;
        _savedPos = _pos;
        _chunkedRead.IsPending = false;
    }

    public void RestorePoint() => MoveTo(_savedPacketIndex, _savedPos);

    private void MoveTo(int packetIndex, int pos)
    {
        if (packetIndex != _nextPacketIndex - 1)
        {
            _current = _packets[packetIndex];
            _data = _current.Buffer;
            _size = _current.Length;
            _nextPacketIndex = packetIndex + 1;
        }
        _pos = pos;
    }

    // ------------------------------------------------------------------
    // raw access
    // ------------------------------------------------------------------

    /// <summary>
    /// Returns the next <paramref name="count"/> bytes. The span is only valid
    /// until the next read call.
    /// </summary>
    public ReadOnlySpan<byte> ReadRaw(int count)
    {
        if (count == 0)
            return default; // must not wait for another packet
        if (_pos == _size)
            MoveToNextPacket(checkMarker: true);
        if (count <= _size - _pos)
        {
            var span = new ReadOnlySpan<byte>(_data, _pos, count);
            _pos += count;
            return span;
        }
        if (_scratch.Length < count)
            _scratch = new byte[Math.Max(count, _scratch.Length * 2)];
        ReadRawInto(_scratch.AsSpan(0, count));
        return new ReadOnlySpan<byte>(_scratch, 0, count);
    }

    /// <summary>Copies the next bytes (possibly spanning packets) into the destination.</summary>
    public void ReadRawInto(Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            if (_pos == _size)
                MoveToNextPacket(checkMarker: true);
            int n = Math.Min(destination.Length, _size - _pos);
            _data.AsSpan(_pos, n).CopyTo(destination);
            _pos += n;
            destination = destination[n..];
        }
    }

    public void SkipRaw(long count)
    {
        while (count > 0)
        {
            if (_pos == _size)
                MoveToNextPacket(checkMarker: true);
            int n = (int)Math.Min(count, _size - _pos);
            _pos += n;
            count -= n;
        }
    }

    public byte ReadUInt8()
    {
        if (_pos == _size)
            MoveToNextPacket(checkMarker: true);
        return _data[_pos++];
    }

    public sbyte ReadSB1() => (sbyte)ReadUInt8();

    public ushort ReadUInt16BE() => BinaryPrimitives.ReadUInt16BigEndian(ReadRaw(2));

    public ushort ReadUInt16LE() => BinaryPrimitives.ReadUInt16LittleEndian(ReadRaw(2));

    public uint ReadUInt32BE() => BinaryPrimitives.ReadUInt32BigEndian(ReadRaw(4));

    // ------------------------------------------------------------------
    // TTC "universal" integers: a length byte (high bit = negative) followed
    // by that many big-endian bytes
    // ------------------------------------------------------------------

    private int GetIntLength(int maxLength, out bool isNegative)
    {
        byte b = ReadUInt8();
        isNegative = (b & 0x80) != 0;
        int length = b & 0x7f;
        if (length > maxLength)
            throw new SharpOraException($"Integer of length {length} exceeds the maximum length {maxLength}.", SharpOraException.ErrorProtocol);
        return length;
    }

    private ulong ReadUniversal(int maxLength, bool allowNegative, out bool isNegative)
    {
        int length = GetIntLength(maxLength, out isNegative);
        if (isNegative && !allowNegative)
            throw new SharpOraException("Unexpected negative integer received from the server.", SharpOraException.ErrorProtocol);
        if (length == 0)
            return 0;
        return DecodeInteger(ReadRaw(length));
    }

    internal static ulong DecodeInteger(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        foreach (byte b in bytes)
            value = (value << 8) | b;
        return value;
    }

    public byte ReadUB1() => ReadUInt8();

    public ushort ReadUB2() => (ushort)ReadUniversal(2, false, out _);

    public uint ReadUB4() => (uint)ReadUniversal(4, false, out _);

    public ulong ReadUB8() => ReadUniversal(8, false, out _);

    public short ReadSB2()
    {
        var v = (short)ReadUniversal(2, true, out bool neg);
        return neg ? (short)-v : v;
    }

    public int ReadSB4()
    {
        var v = (int)ReadUniversal(4, true, out bool neg);
        return neg ? -v : v;
    }

    public long ReadSB8()
    {
        var v = (long)ReadUniversal(8, true, out bool neg);
        return neg ? -v : v;
    }

    public void SkipUB1() => ReadUInt8();

    public void SkipUB2() => SkipInt(2, false);

    public void SkipUB4() => SkipInt(4, false);

    public void SkipUB8() => SkipInt(8, false);

    public void SkipSB4() => SkipInt(4, true);

    private void SkipInt(int maxLength, bool allowNegative)
    {
        int length = GetIntLength(maxLength, out bool neg);
        if (neg && !allowNegative)
            throw new SharpOraException("Unexpected negative integer received from the server.", SharpOraException.ErrorProtocol);
        SkipRaw(length);
    }

    // ------------------------------------------------------------------
    // length-prefixed byte strings
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads a byte string preceded by a one byte length (0 and 255 mean NULL;
    /// 254 introduces a chunked value of ub4-length chunks terminated by a zero
    /// length). Returns false for NULL. The span is valid until the next read.
    /// </summary>
    public bool ReadBytesSpan(out ReadOnlySpan<byte> value)
    {
        byte length = ReadUInt8();
        if (length == 0 || length == TnsConst.NullLengthIndicator)
        {
            value = default;
            return false;
        }
        if (length != TnsConst.LongLengthIndicator)
        {
            value = ReadRaw(length);
            return true;
        }
        value = ReadChunks();
        return true;
    }

    private ReadOnlySpan<byte> ReadChunks()
    {
        var read = new ChunkedRead { IsPending = true, StartPacket = _nextPacketIndex - 1, StartPos = _pos };
        if (_chunkedRead.IsPending && _chunkedRead.StartPacket == read.StartPacket && _chunkedRead.StartPos == read.StartPos)
        {
            read = _chunkedRead;
            MoveTo(read.Packet, read.Pos);
        }
        // reading another chunked value overwrites the buffer: whatever was
        // pending is lost and will be read again from its beginning
        _chunkedRead.IsPending = false;

        while (true)
        {
            if (IsAsync)
            {
                read.Packet = _nextPacketIndex - 1;
                read.Pos = _pos;
                _chunkedRead = read;
            }
            if (read.Remaining == 0)
            {
                uint chunk = ReadUB4();
                if (chunk == 0)
                    break;
                if ((long)read.Total + chunk > Array.MaxLength)
                    throw new SharpOraException("Value received from the database is too large.", SharpOraException.ErrorProtocol);
                int needed = read.Total + (int)chunk;
                if (_chunkBuffer.Length < needed)
                    Array.Resize(ref _chunkBuffer, (int)Math.Min(Array.MaxLength, Math.Max(needed, (long)_chunkBuffer.Length * 2)));
                read.Remaining = (int)chunk;
                continue;
            }
            if (_pos == _size)
                MoveToNextPacket(checkMarker: true);
            int n = Math.Min(read.Remaining, _size - _pos);
            _data.AsSpan(_pos, n).CopyTo(_chunkBuffer.AsSpan(read.Total));
            _pos += n;
            read.Total += n;
            read.Remaining -= n;
        }
        _chunkedRead.IsPending = false;
        return new ReadOnlySpan<byte>(_chunkBuffer, 0, read.Total);
    }

    public byte[]? ReadBytes() => ReadBytesSpan(out var span) ? span.ToArray() : null;

    public void SkipBytes()
    {
        byte length = ReadUInt8();
        if (length != TnsConst.LongLengthIndicator)
        {
            if (length != TnsConst.NullLengthIndicator)
                SkipRaw(length);
            return;
        }
        while (true)
        {
            uint chunk = ReadUB4();
            if (chunk == 0)
                break;
            SkipRaw(chunk);
        }
    }

    /// <summary>Reads a ub4 length and, if non-zero, a byte string.</summary>
    public byte[]? ReadBytesWithLength() => ReadUB4() > 0 ? ReadBytes() : null;

    public void SkipBytesWithLength()
    {
        if (ReadUB4() > 0)
            SkipBytes();
    }

    public string? ReadStr(byte csfrm)
    {
        if (!ReadBytesSpan(out var span))
            return null;
        return csfrm == CsForm.NChar ? Encoding.BigEndianUnicode.GetString(span) : Encoding.UTF8.GetString(span);
    }

    public string? ReadStrWithLength() => ReadUB4() > 0 ? ReadStr(CsForm.Implicit) : null;

    /// <summary>Reads bytes up to and including a NUL terminator.</summary>
    public byte[] ReadNullTerminatedBytes()
    {
        var result = new List<byte>();
        while (true)
        {
            byte b = ReadUInt8();
            result.Add(b);
            if (b == 0)
                break;
        }
        return result.ToArray();
    }

    /// <summary>Reads a physical rowid structure.</summary>
    public RowidValue ReadRowid()
    {
        var r = new RowidValue
        {
            Rba = ReadUB4(),
            PartitionId = ReadUB2(),
        };
        SkipUB1();
        r.BlockNum = ReadUB4();
        r.SlotNum = ReadUB2();
        return r;
    }
}

/// <summary>The components of a physical rowid.</summary>
internal struct RowidValue
{
    public uint Rba;
    public ushort PartitionId;
    public uint BlockNum;
    public ushort SlotNum;
}
