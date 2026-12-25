// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/transport.pyx (packet extraction, socket options)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace SharpOra.Internal.Protocol;

/// <summary>A single TNS packet received from the server (header included).</summary>
internal sealed class Packet
{
    public Packet(byte[] buffer, int length)
    {
        Buffer = buffer;
        Length = length;
    }

    public byte[] Buffer { get; private set; }
    public int Length { get; private set; }

    /// <summary>Prepares a recycled packet for new content.</summary>
    public void Resize(int length)
    {
        if (Buffer.Length < length)
            Buffer = new byte[length];
        Length = length;
    }
    public byte Type => Buffer[4];
    public byte Flags => Buffer[5];

    /// <summary>Data flags of a DATA packet (the two bytes after the header).</summary>
    public ushort DataFlags => Length >= TnsConst.DataPacketHeaderSize
        ? BinaryPrimitives.ReadUInt16BigEndian(Buffer.AsSpan(TnsConst.PacketHeaderSize))
        : (ushort)0;

    /// <summary>
    /// True when a response ends with this packet (packet.pyx
    /// has_end_of_response); only meaningful when the server supports the end
    /// of response marker. A renegotiation request comes without a marker.
    /// </summary>
    public bool HasEndOfResponse
    {
        get
        {
            if ((DataFlags & (TnsConst.DataFlagsEndOfResponse | TnsConst.DataFlagsEof)) != 0)
                return true;
            if (Length < TnsConst.DataPacketHeaderSize + 1)
                return false;
            byte messageType = Buffer[TnsConst.DataPacketHeaderSize];
            return messageType == MessageType.Renegotiate
                || (messageType == MessageType.EndOfResponse && Length == TnsConst.DataPacketHeaderSize + 1);
        }
    }
}

/// <summary>
/// Owns the socket and splits the incoming byte stream into TNS packets. Every
/// operation exists in a synchronous and an asynchronous flavour: the
/// synchronous one performs blocking socket I/O and never waits on a task.
/// </summary>
internal sealed class Transport : IDisposable
{
    /// <summary>
    /// When the SHARPORA_DEBUG_PACKETS environment variable is set, every packet
    /// is dumped in hex to standard error (for protocol debugging, like
    /// python-oracledb's PYO_DEBUG_PACKETS). Dumps contain query data: never
    /// enable it in production.
    /// </summary>
    private static readonly bool DebugPackets = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHARPORA_DEBUG_PACKETS"));

    private Socket? _socket;
    private byte[] _recv = new byte[64 * 1024];
    private int _recvStart;
    private int _recvEnd;

    // packets given back by the reader, to be filled again
    private readonly Stack<Packet> _freePackets = new();
    private const int MaxFreePackets = 128;
    private const int MaxPacketSize = 16 * 1024 * 1024;

    // logon: everything must be finished by the deadline
    private long _deadline;
    private TimeSpan _handshakeTimeout;
    private CancellationTokenSource? _handshakeCancellation;
    private CancellationToken _handshakeUserToken;

    /// <summary>
    /// After the ACCEPT packet of a 12.1+ server the packet length is a 32-bit
    /// value; before it (and for older protocol versions) it is 16-bit.
    /// </summary>
    public bool FullPacketSize { get; set; }

    public bool IsConnected => _socket is not null;

    public string? Host { get; private set; }
    public int Port { get; private set; }

    public void Connect(string host, int port, TimeSpan timeout)
    {
        var socket = CreateSocket();
        try
        {
            var result = socket.BeginConnect(host, port, null, null);
            if (!result.AsyncWaitHandle.WaitOne(timeout))
                throw new TimeoutException($"Timed out connecting to {host}:{port} after {timeout.TotalSeconds:0.#} seconds.");
            socket.EndConnect(result);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        Attach(socket, host, port);
    }

    public async ValueTask ConnectAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var socket = CreateSocket();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"Timed out connecting to {host}:{port} after {timeout.TotalSeconds:0.#} seconds.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        Attach(socket, host, port);
    }

    private static Socket CreateSocket()
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        return socket;
    }

    private void Attach(Socket socket, string host, int port)
    {
        _socket?.Dispose();
        _socket = socket;
        _recvStart = _recvEnd = 0;
        FullPacketSize = false;
        Host = host;
        Port = port;
    }

    /// <summary>Enables TCP keepalive (EXPIRE_TIME in a connect descriptor).</summary>
    public void SetKeepAlive(int expireTimeMinutes)
    {
        if (_socket is null || expireTimeMinutes <= 0)
            return;
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        _socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, expireTimeMinutes * 60);
        _socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 6);
        _socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 10);
    }

    /// <summary>
    /// Limits the time taken by all the reads until the returned object is
    /// disposed. Asynchronous reads are also cancelled by the token.
    /// </summary>
    public Handshake BeginHandshake(TimeSpan timeout, bool async, CancellationToken cancellationToken)
    {
        _deadline = Environment.TickCount64 + Math.Max(1, (long)timeout.TotalMilliseconds);
        _handshakeTimeout = timeout;
        if (async)
        {
            _handshakeUserToken = cancellationToken;
            _handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _handshakeCancellation.CancelAfter(timeout);
        }
        return new Handshake(this);
    }

    private void EndHandshake()
    {
        _deadline = 0;
        _handshakeUserToken = default;
        _handshakeCancellation?.Dispose();
        _handshakeCancellation = null;
        if (_socket is { } socket)
            socket.ReceiveTimeout = 0;
    }

    internal readonly struct Handshake(Transport transport) : IDisposable
    {
        public void Dispose() => transport.EndHandshake();
    }

    private TimeoutException HandshakeTimedOut(Exception? inner = null) =>
        new($"Timed out waiting for the database to complete the logon after {_handshakeTimeout.TotalSeconds:0.#} seconds.", inner);

    private Socket Socket => _socket ?? throw new SharpOraException("The connection to the database is closed.", SharpOraException.ErrorConnectionClosed);

    /// <summary>Tries to extract a full packet from the bytes already received.</summary>
    public bool TryExtractPacket(out Packet packet)
    {
        int available = _recvEnd - _recvStart;
        if (available >= TnsConst.PacketHeaderSize)
        {
            var header = _recv.AsSpan(_recvStart, TnsConst.PacketHeaderSize);
            int size = FullPacketSize
                ? (int)BinaryPrimitives.ReadUInt32BigEndian(header)
                : BinaryPrimitives.ReadUInt16BigEndian(header);
            // an SDU is at most 2 MB: anything much larger is not a packet
            if (size is < TnsConst.PacketHeaderSize or > MaxPacketSize)
                throw new SharpOraException($"Invalid packet length {size} received from the server.", SharpOraException.ErrorProtocol);
            if (available >= size)
            {
                packet = RentPacket(size);
                _recv.AsSpan(_recvStart, size).CopyTo(packet.Buffer);
                _recvStart += size;
                if (_recvStart == _recvEnd)
                    _recvStart = _recvEnd = 0;
                if (DebugPackets)
                    Dump("Receiving packet", packet.Buffer.AsSpan(0, size));
                return true;
            }
            EnsureCapacity(size);
        }
        packet = null!;
        return false;
    }

    private Packet RentPacket(int size)
    {
        if (!_freePackets.TryPop(out var packet))
            return new Packet(new byte[Math.Max(size, 8192)], size);
        packet.Resize(size);
        return packet;
    }

    /// <summary>Gives back a packet whose content is not needed any more.</summary>
    public void ReturnPacket(Packet packet)
    {
        if (_freePackets.Count < MaxFreePackets)
            _freePackets.Push(packet);
    }

    /// <summary>Releases memory that is only useful while large responses are being read.</summary>
    public void Trim()
    {
        while (_freePackets.Count > 4)
            _freePackets.Pop();
        _freePackets.TrimExcess();
        if (_recv.Length > 64 * 1024 && _recvStart == _recvEnd)
        {
            _recv = new byte[64 * 1024];
            _recvStart = _recvEnd = 0;
        }
    }

    private void EnsureCapacity(int packetSize)
    {
        if (_recvStart > 0 && _recv.Length - _recvStart < packetSize)
        {
            // compact
            int len = _recvEnd - _recvStart;
            Buffer.BlockCopy(_recv, _recvStart, _recv, 0, len);
            _recvStart = 0;
            _recvEnd = len;
        }
        if (_recv.Length < packetSize)
            Array.Resize(ref _recv, packetSize);
    }

    private void PrepareReceive()
    {
        // complete packets have been extracted: what is left is the beginning
        // of one. Move it before the free space gets small, or the next
        // receives would only get a few bytes each.
        if (_recvStart > 0 && _recv.Length - _recvEnd < _recv.Length / 4)
        {
            int len = _recvEnd - _recvStart;
            Buffer.BlockCopy(_recv, _recvStart, _recv, 0, len);
            _recvStart = 0;
            _recvEnd = len;
        }
        if (_recvEnd == _recv.Length)
            Array.Resize(ref _recv, _recv.Length * 2);
    }

    public Packet ReadPacket()
    {
        while (true)
        {
            if (TryExtractPacket(out var packet))
                return packet;
            PrepareReceive();
            int n;
            try
            {
                if (_deadline != 0)
                {
                    long remaining = _deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        throw HandshakeTimedOut();
                    Socket.ReceiveTimeout = (int)Math.Min(remaining, int.MaxValue);
                }
                n = Socket.Receive(_recv, _recvEnd, _recv.Length - _recvEnd, SocketFlags.None);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock && _deadline != 0)
            {
                throw HandshakeTimedOut(e);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                Dispose();
                throw new SharpOraException("The connection to the database was lost: " + e.Message, SharpOraException.ErrorConnectionClosed, e);
            }
            if (n == 0)
            {
                Dispose();
                throw new SharpOraException("The connection was closed by the database.", SharpOraException.ErrorConnectionClosed);
            }
            _recvEnd += n;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Packet> ReadPacketAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (TryExtractPacket(out var packet))
                return packet;
            PrepareReceive();
            int n;
            try
            {
                n = await Socket.ReceiveAsync(_recv.AsMemory(_recvEnd), SocketFlags.None, _handshakeCancellation?.Token ?? cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
            {
                if (_handshakeCancellation is null)
                    throw;
                _handshakeUserToken.ThrowIfCancellationRequested();
                throw HandshakeTimedOut(e);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                Dispose();
                throw new SharpOraException("The connection to the database was lost: " + e.Message, SharpOraException.ErrorConnectionClosed, e);
            }
            if (n == 0)
            {
                Dispose();
                throw new SharpOraException("The connection was closed by the database.", SharpOraException.ErrorConnectionClosed);
            }
            _recvEnd += n;
        }
    }

    /// <summary>
    /// Reads whatever bytes are already waiting in the socket without blocking,
    /// then returns the next complete packet, if any.
    /// </summary>
    public bool TryReadAvailablePacket(out Packet packet)
    {
        if (TryExtractPacket(out packet))
            return true;
        var socket = _socket;
        while (socket is not null && socket.Available > 0)
        {
            PrepareReceive();
            // returns at once: there is something to read
            int n = socket.Receive(_recv, _recvEnd, _recv.Length - _recvEnd, SocketFlags.None);
            if (n <= 0)
                break;
            _recvEnd += n;
            if (TryExtractPacket(out packet))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when a read would not block: there is data, or the other side has
    /// closed the connection.
    /// </summary>
    public bool HasDataReady => _recvEnd > _recvStart || (_socket?.Poll(0, SelectMode.SelectRead) ?? true);

    public void Write(ReadOnlySpan<byte> data)
    {
        if (DebugPackets)
            Dump("Sending", data);
        try
        {
            while (!data.IsEmpty)
            {
                int n = Socket.Send(data, SocketFlags.None);
                data = data[n..];
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            Dispose();
            throw new SharpOraException("The connection to the database was lost: " + e.Message, SharpOraException.ErrorConnectionClosed, e);
        }
    }

    /// <summary>
    /// Sends an out-of-band break: a single byte of TCP urgent data
    /// (transport.pyx send_oob_break).
    /// </summary>
    public void SendOobBreak()
    {
        if (DebugPackets)
            Console.Error.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + " Sending out of band break");
        try
        {
            Socket.Send([(byte)'!'], SocketFlags.OutOfBand);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            Dispose();
            throw new SharpOraException("The connection to the database was lost: " + e.Message, SharpOraException.ErrorConnectionClosed, e);
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (DebugPackets)
            Dump("Sending", data.Span);
        try
        {
            while (!data.IsEmpty)
            {
                int n = await Socket.SendAsync(data, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                data = data[n..];
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            Dispose();
            throw new SharpOraException("The connection to the database was lost: " + e.Message, SharpOraException.ErrorConnectionClosed, e);
        }
    }

    private static void Dump(string operation, ReadOnlySpan<byte> data)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)).Append(' ').Append(operation).Append(" (").Append(data.Length).AppendLine(" bytes)");
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            var line = data.Slice(offset, Math.Min(16, data.Length - offset));
            sb.Append(offset.ToString("X4", System.Globalization.CultureInfo.InvariantCulture)).Append(" : ");
            foreach (var b in line)
                sb.Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)).Append(' ');
            sb.Append(' ', (16 - line.Length) * 3).Append('|');
            foreach (var b in line)
                sb.Append(b is >= 0x21 and < 0x7f ? (char)b : '.');
            sb.AppendLine("|");
        }
        Console.Error.Write(sb.ToString());
    }

    /// <summary>
    /// Closes the socket from another thread: the read or write in progress
    /// fails and its caller then disposes the transport.
    /// </summary>
    public void Abort() => _socket?.Dispose();

    public void Dispose()
    {
        var socket = _socket;
        _socket = null;
        if (socket is not null)
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
            socket.Dispose();
        }
        _recvStart = _recvEnd = 0;
    }
}
