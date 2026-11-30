// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/transport.pyx (packet extraction, socket options)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;
using System.Net.Sockets;

namespace SharpOra.Internal.Protocol;

/// <summary>A single TNS packet received from the server (header included).</summary>
internal sealed class Packet
{
    public Packet(byte[] buffer, int length)
    {
        Buffer = buffer;
        Length = length;
    }

    public byte[] Buffer { get; }
    public int Length { get; }
    public byte Type => Buffer[4];
    public byte Flags => Buffer[5];

    /// <summary>Data flags of a DATA packet (the two bytes after the header).</summary>
    public ushort DataFlags => Length >= TnsConst.DataPacketHeaderSize
        ? BinaryPrimitives.ReadUInt16BigEndian(Buffer.AsSpan(TnsConst.PacketHeaderSize))
        : (ushort)0;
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

    /// <summary>Receive timeout for synchronous reads (0 = infinite).</summary>
    public void SetReceiveTimeout(int milliseconds)
    {
        if (_socket is not null)
            _socket.ReceiveTimeout = milliseconds;
    }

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
            if (size < TnsConst.PacketHeaderSize)
                throw new SharpOraException($"Invalid packet length {size} received from the server.", SharpOraException.ErrorProtocol);
            if (available >= size)
            {
                var buffer = new byte[size];
                _recv.AsSpan(_recvStart, size).CopyTo(buffer);
                _recvStart += size;
                if (_recvStart == _recvEnd)
                    _recvStart = _recvEnd = 0;
                packet = new Packet(buffer, size);
                if (DebugPackets)
                    Dump("Receiving packet", buffer);
                return true;
            }
            EnsureCapacity(size);
        }
        packet = null!;
        return false;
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
        if (_recvEnd == _recv.Length)
        {
            if (_recvStart > 0)
            {
                int len = _recvEnd - _recvStart;
                Buffer.BlockCopy(_recv, _recvStart, _recv, 0, len);
                _recvStart = 0;
                _recvEnd = len;
            }
            else
            {
                Array.Resize(ref _recv, _recv.Length * 2);
            }
        }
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
                n = Socket.Receive(_recv, _recvEnd, _recv.Length - _recvEnd, SocketFlags.None);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
            {
                throw new TimeoutException("Timed out waiting for the database to respond.", e);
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
                n = await Socket.ReceiveAsync(_recv.AsMemory(_recvEnd), SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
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
            int n = socket.Receive(_recv, _recvEnd, Math.Min(socket.Available, _recv.Length - _recvEnd), SocketFlags.None);
            if (n <= 0)
                break;
            _recvEnd += n;
            if (TryExtractPacket(out packet))
                return true;
        }
        return false;
    }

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
