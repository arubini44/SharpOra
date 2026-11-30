// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/protocol.pyx (message processing, break/reset)
//   src/oracledb/impl/thin/connection.pyx (connect phases, post connect)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using SharpOra.Internal.Protocol;
using SharpOra.Internal.Protocol.Messages;

namespace SharpOra.Internal;

/// <summary>Settings needed to open a physical session.</summary>
internal sealed class SessionSettings
{
    public required string DataSource { get; init; }
    public required string User { get; init; }
    public required string Password { get; init; }
    public string? NewPassword { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public uint AuthModeFlags { get; init; }
    public string? Edition { get; init; }
}

/// <summary>
/// A physical connection to the database: the socket, the protocol state and
/// the session-level bookkeeping (cursors to close, temporary LOBs, ...).
/// This class knows nothing about ADO.NET.
/// </summary>
internal sealed class OracleSession : IDisposable
{
    public const string DriverName = "SharpOra";
    /// <summary>Driver version reported to the server; keep in sync with the package version.</summary>
    public const string DriverVersion = "0.1.0";

    /// <summary>The version encoded as python-oracledb does: major &lt;&lt; 24 | minor &lt;&lt; 20 | patch &lt;&lt; 12.</summary>
    public const uint DriverVersionNumber = 0u << 24 | 1u << 20 | 0u << 12;

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // guards the lists of cursors/temporary LOBs released with the next request
    // (filled from readers and the statement cache, possibly on other threads)
    private readonly Lock _pendingLock = new();
    private List<ushort>? _cursorsToClose;
    private List<byte[]>? _tempLobsToClose;
    private int _tempLobsTotalSize;
    private volatile bool _breakInProgress;
    private int _busy;

    public OracleSession()
    {
        Caps = new Capabilities();
        Transport = new Transport();
        ReadBuffer = new ReadBuffer(Transport, Caps);
        WriteBuffer = new WriteBuffer(Transport, Caps);
    }

    public Capabilities Caps { get; }
    public Transport Transport { get; }
    public ReadBuffer ReadBuffer { get; }
    public WriteBuffer WriteBuffer { get; }

    public bool InConnect { get; private set; } = true;
    public bool IsBroken { get; private set; }
    public bool IsOpen => !IsBroken && Transport.IsConnected && !InConnect;
    public bool TxnInProgress { get; private set; }

    /// <summary>Pool bookkeeping: generation at creation (ClearPool bumps it) and creation time.</summary>
    public int PoolGeneration { get; set; }
    public long CreatedAt { get; set; } = Environment.TickCount64;

    /// <summary>Per-session cache of parsed statements (cursor ids reused across commands).</summary>
    public StatementCache StatementCache { get; } = new();

    public byte[]? SessionKey { get; set; }
    public uint SessionId { get; set; }
    public ushort SerialNum { get; set; }
    public string? CurrentSchema { get; set; }
    public string? Edition { get; set; }
    public string? ServiceName { get; set; }
    public string? DbName { get; private set; }
    public string? InstanceName { get; private set; }
    public int MaxIdentifierLength { get; private set; } = 30;
    public (int Major, int Minor, int Update, int PortRelease, int PortUpdate) ServerVersion { get; private set; }
    public string ServerVersionString { get; private set; } = "";

    /// <summary>The session time zone set at logon (fixed offset, like python-oracledb).</summary>
    public TimeSpan SessionTimeZoneOffset { get; private set; }

    /// <summary>Maximum number of parsed statements kept open per session (0 disables caching).</summary>
    public int StatementCacheSize
    {
        get => StatementCache.MaxSize;
        set => StatementCache.SetMaxSize(value, this);
    }

    // ------------------------------------------------------------------
    // connect
    // ------------------------------------------------------------------

    public async ValueTask OpenAsync(SessionSettings settings, bool async, CancellationToken cancellationToken)
    {
        var descriptor = ConnectDescriptor.Parse(settings.DataSource);
        var connectTimeout = descriptor.TransportConnectTimeout ?? settings.ConnectTimeout;
        string program = GetProgramName();
        string machine = Environment.MachineName;
        string osUser = Environment.UserName;
        string connectionId = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

        Exception? lastError = null;
        var addresses = descriptor.Addresses.ToList();
        if (descriptor.LoadBalance && addresses.Count > 1)
            Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(addresses));

        for (int attempt = 0; attempt <= descriptor.RetryCount; attempt++)
        {
            if (attempt > 0)
            {
                if (async)
                    await Task.Delay(TimeSpan.FromSeconds(descriptor.RetryDelay), cancellationToken).ConfigureAwait(false);
                else
                    Thread.Sleep(TimeSpan.FromSeconds(descriptor.RetryDelay));
            }
            foreach (var address in addresses)
            {
                try
                {
                    var connectString = descriptor.BuildConnectString(address, program, machine, osUser, connectionId);
                    await ConnectPhaseOneAsync(address, connectString, descriptor, connectTimeout, async, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is SharpOraException or System.Net.Sockets.SocketException or IOException or TimeoutException)
                {
                    Transport.Dispose();
                    lastError = e;
                    continue;
                }
                await ConnectPhaseTwoAsync(settings, program, machine, osUser, async, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        throw lastError is SharpOraException { Number: > 0 } oraError
            ? oraError
            : new SharpOraException($"Cannot connect to {settings.DataSource}: {lastError?.Message}", SharpOraException.ErrorConnectionFailed, lastError);
    }

    private async ValueTask ConnectPhaseOneAsync(NetAddress address, string connectString, ConnectDescriptor descriptor,
        TimeSpan timeout, bool async, CancellationToken cancellationToken)
    {
        string host = address.Host;
        int port = address.Port;
        if (async)
            await Transport.ConnectAsync(host, port, timeout, cancellationToken).ConfigureAwait(false);
        else
            Transport.Connect(host, port, timeout);
        Transport.SetKeepAlive(descriptor.ExpireTime);

        byte packetFlags = 0;
        ConnectMessage? message = null;
        while (true)
        {
            message ??= new ConnectMessage(this, connectString, descriptor.Sdu, packetFlags);
            await ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
            byte packetType = ReadBuffer.CurrentPacket.Type;
            if (message.RedirectData is not null)
            {
                // redirect data is "<address descriptor>\0<connect string>"
                var redirect = message.RedirectData;
                int nul = redirect.IndexOf('\0', StringComparison.Ordinal);
                if (nul < 0)
                    throw new SharpOraException($"Invalid redirect data received from the listener: {redirect}", SharpOraException.ErrorProtocol);
                var target = ConnectDescriptor.Parse(redirect[..nul]).Addresses[0];
                host = target.Host;
                port = target.Port;
                connectString = redirect[(nul + 1)..];
                if (async)
                    await Transport.ConnectAsync(host, port, timeout, cancellationToken).ConfigureAwait(false);
                else
                    Transport.Connect(host, port, timeout);
                Transport.SetKeepAlive(descriptor.ExpireTime);
                message = null;
                packetFlags = TnsConst.PacketFlagRedirect;
                continue;
            }
            if (packetType == PacketType.Accept)
            {
                // from now on packets may be as large as the negotiated SDU
                break;
            }
            if (packetType == PacketType.Refuse)
                throw CreateRefuseError(message.RefuseMessage, descriptor, address);
            // RESEND: send the same CONNECT packet again
        }
    }

    private static SharpOraException CreateRefuseError(string? response, ConnectDescriptor descriptor, NetAddress address)
    {
        int code = 0;
        if (response is not null)
        {
            int pos = response.IndexOf("(ERR=", StringComparison.Ordinal);
            if (pos > 0)
            {
                int end = response.IndexOf(')', pos);
                if (end > 0)
                    int.TryParse(response.AsSpan(pos + 5, end - pos - 5), NumberStyles.Integer, CultureInfo.InvariantCulture, out code);
            }
        }
        return code switch
        {
            TnsConst.ErrInvalidServiceName => new SharpOraException(
                $"ORA-12514: Cannot connect to database. Service {descriptor.ServiceName} is not registered with the listener at host {address.Host} port {address.Port}.", code),
            TnsConst.ErrInvalidSid => new SharpOraException(
                $"ORA-12505: Cannot connect to database. SID {descriptor.Sid} is not registered with the listener at host {address.Host} port {address.Port}.", code),
            0 => new SharpOraException("The listener refused the connection with an unexpected response.", SharpOraException.ErrorListenerRefused),
            _ => new SharpOraException($"ORA-{code:D5}: The listener refused the connection.", code),
        };
    }

    private async ValueTask ConnectPhaseTwoAsync(SessionSettings settings, string program, string machine, string osUser,
        bool async, CancellationToken cancellationToken)
    {
        // the protocol and data types messages never use the end of response
        // marker, even when the server supports it
        bool supportsEndOfResponse = Caps.SupportsEndOfResponse;
        Caps.SupportsEndOfResponse = false;

        // if out-of-band breaks were negotiated and the server asks for a
        // check, send an urgent byte followed by a RESET marker to see if the
        // server understands it (connection.pyx _connect_phase_two). A
        // RESET_OOB control packet from the server turns them off again
        // (ReadBuffer.ProcessControlPacket). Without the check the server
        // sends RESET_OOB and drops the connection about a minute later.
        if (Caps.SupportsOob && Caps.SupportsOobCheck)
        {
            Transport.SendOobBreak();
            await SendMarkerAsync(TnsConst.MarkerReset, async).ConfigureAwait(false);
        }

        await ProcessMessageAsync(new ProtocolMessage(this), async, cancellationToken).ConfigureAwait(false);
        await ProcessMessageAsync(new DataTypesMessage(this), async, cancellationToken).ConfigureAwait(false);
        Caps.SupportsEndOfResponse = supportsEndOfResponse;

        SessionTimeZoneOffset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
        var auth = new AuthMessage(this, new AuthParameters
        {
            User = settings.User,
            Password = Encoding.UTF8.GetBytes(settings.Password),
            NewPassword = settings.NewPassword is null ? null : Encoding.UTF8.GetBytes(settings.NewPassword),
            AuthModeFlags = settings.AuthModeFlags,
            Program = program,
            Machine = machine,
            Terminal = "unknown",
            OsUser = osUser,
            Pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            Edition = settings.Edition,
            AlterSessionStatement = GetAlterSessionStatement(),
        });
        await ProcessMessageAsync(auth, async, cancellationToken).ConfigureAwait(false);
        if (auth.Resend)
        {
            auth.Resend = false;
            await ProcessMessageAsync(auth, async, cancellationToken).ConfigureAwait(false);
        }

        var data = auth.SessionData;
        SessionId = uint.Parse(data["AUTH_SESSION_ID"], CultureInfo.InvariantCulture);
        SerialNum = ushort.Parse(data["AUTH_SERIAL_NUM"], CultureInfo.InvariantCulture);
        DbName = data.GetValueOrDefault("AUTH_SC_DBUNIQUE_NAME");
        ServiceName = data.GetValueOrDefault("AUTH_SC_SERVICE_NAME");
        InstanceName = data.GetValueOrDefault("AUTH_INSTANCENAME");
        if (data.TryGetValue("AUTH_MAX_IDEN_LENGTH", out var maxIden) && int.TryParse(maxIden, CultureInfo.InvariantCulture, out int mil))
            MaxIdentifierLength = mil;
        ServerVersion = auth.GetVersion(Caps);
        var v = ServerVersion;
        ServerVersionString = string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Update}.{v.PortRelease}.{v.PortUpdate}");
        ReadBuffer.PendingErrorNum = 0;
        InConnect = false;
    }

    private string GetAlterSessionStatement()
    {
        // Same approach as python-oracledb: the session time zone is set to the
        // client's current UTC offset (or ORA_SDTZ when defined).
        string tz;
        var env = Environment.GetEnvironmentVariable("ORA_SDTZ");
        if (!string.IsNullOrEmpty(env))
        {
            tz = env.ToUpperInvariant() is "LOCAL" or "DBTIMEZONE" ? env : "'" + env.Replace("'", "''", StringComparison.Ordinal) + "'";
            if (TimeSpan.TryParse(env.TrimStart('+'), CultureInfo.InvariantCulture, out var parsed))
                SessionTimeZoneOffset = env.StartsWith('-') ? -parsed.Duration() : parsed;
        }
        else
        {
            var offset = SessionTimeZoneOffset;
            var sign = offset < TimeSpan.Zero ? "-" : "+";
            var abs = offset.Duration();
            tz = string.Create(CultureInfo.InvariantCulture, $"'{sign}{abs.Hours:D2}:{abs.Minutes:D2}'");
        }
        return "ALTER SESSION SET TIME_ZONE=" + tz;
    }

    private static string GetProgramName()
    {
        try
        {
            var name = Process.GetCurrentProcess().ProcessName;
            if (!string.IsNullOrEmpty(name))
                return name;
        }
        catch (InvalidOperationException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }
        return DriverName;
    }

    // ------------------------------------------------------------------
    // message processing
    // ------------------------------------------------------------------

    /// <summary>
    /// Sends a message and processes the response. With <paramref name="async"/>
    /// false every operation is a blocking socket call, so the returned
    /// ValueTask is always already completed.
    /// </summary>
    public async ValueTask ProcessMessageAsync(Message message, bool async, CancellationToken cancellationToken)
    {
        ReadBuffer.IsAsync = async;
        try
        {
            await ProcessMessageCoreAsync(message, async).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not SharpOraException { Number: > 0 } && !InConnect)
        {
            // Anything other than an Oracle error leaves the protocol in an
            // unknown state: the session cannot be used any more.
            MarkBroken();
            throw;
        }
        if (message.ErrorOccurred)
        {
            if (message.Retry)
            {
                message.ErrorOccurred = false;
                await ProcessMessageAsync(message, async, cancellationToken).ConfigureAwait(false);
                return;
            }
            message.CheckAndThrow();
        }
    }

    private async ValueTask ProcessMessageCoreAsync(Message message, bool async)
    {
        ReadBuffer.Reset();
        message.Send(WriteBuffer);
        await FlushAsync(async).ConfigureAwait(false);
        if (!message.IsOneWay)
        {
            await ReceiveFirstPacketAsync(message, async).ConfigureAwait(false);
            await ProcessResponseAsync(message, async).ConfigureAwait(false);
        }

        if (message.FlushOutBinds)
        {
            ReadBuffer.DiscardReadPackets();
            WriteBuffer.StartRequest(PacketType.Data);
            WriteBuffer.WriteUInt8(MessageType.FlushOutBinds);
            WriteBuffer.EndRequest();
            await FlushAsync(async).ConfigureAwait(false);
            await ReceiveFirstPacketAsync(message, async).ConfigureAwait(false);
            await ProcessResponseAsync(message, async).ConfigureAwait(false);
        }

        if (_breakInProgress)
        {
            // the break was sent after the server completed the call: the
            // server answers the break with a reset handshake and an error.
            // Its marker may already be queued (asynchronous receive): keep it.
            // An out-of-band break that arrives after the call is followed by
            // an INTERRUPT marker, as protocol.pyx _process_message does.
            ReadBuffer.DiscardReadPackets();
            if (Caps.SupportsOob)
                await SendMarkerAsync(TnsConst.MarkerInterrupt, async).ConfigureAwait(false);
            await ReceiveFirstPacketAsync(message, async).ConfigureAwait(false);
            await ProcessResponseAsync(message, async).ConfigureAwait(false);
            _breakInProgress = false;
        }

        TxnInProgress = (message.CallStatus & TnsConst.EocsFlagsTxnInProgress) != 0;
    }

    private ValueTask FlushAsync(bool async) => FlushSerializedAsync(WriteBuffer, async);

    /// <summary>
    /// Sends a buffer while holding the write lock, so that a break marker sent
    /// from another thread (cancellation) never interleaves with a request.
    /// </summary>
    private async ValueTask FlushSerializedAsync(WriteBuffer buffer, bool async)
    {
        if (async)
            await _writeLock.WaitAsync().ConfigureAwait(false);
        else
            _writeLock.Wait();
        try
        {
            if (async)
                await buffer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            else
                buffer.Flush();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async ValueTask NextPacketAsync(bool async)
    {
        if (async && !ReadBuffer.HasUnreadPackets)
            await ReadBuffer.ReceivePacketAsync(CancellationToken.None).ConfigureAwait(false);
        ReadBuffer.MoveToNextPacket();
    }

    private async ValueTask ReceiveFirstPacketAsync(Message message, bool async)
    {
        await NextPacketAsync(async).ConfigureAwait(false);
        var packet = ReadBuffer.CurrentPacket;
        if (packet.Type == PacketType.Marker)
        {
            await ResetAsync(async).ConfigureAwait(false);
        }
        else if (packet.Type == PacketType.Refuse)
        {
            ReadBuffer.SkipRaw(2);
            ushort length = ReadBuffer.ReadUInt16BE();
            message.RefuseMessage = length == 0 ? null : Encoding.UTF8.GetString(ReadBuffer.ReadRaw(length));
        }
    }

    private async ValueTask ProcessResponseAsync(Message message, bool async)
    {
        while (true)
        {
            try
            {
                message.Process(ReadBuffer);
                return;
            }
            catch (OutOfPacketsException)
            {
                await ReadBuffer.ReceivePacketAsync(CancellationToken.None).ConfigureAwait(false);
                message.OnOutOfPackets();
                ReadBuffer.RestorePoint();
            }
            catch (MarkerDetectedException)
            {
                await ResetAsync(async).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Performs the break/reset handshake: sends a RESET marker and discards
    /// packets until the server's RESET marker arrives. The buffer is then
    /// positioned on the first packet after the markers (the error).
    /// </summary>
    private async ValueTask ResetAsync(bool async)
    {
        await SendMarkerAsync(TnsConst.MarkerReset, async).ConfigureAwait(false);
        byte packetType;
        while (true)
        {
            packetType = ReadBuffer.CurrentPacket.Type;
            if (packetType == PacketType.Marker)
            {
                ReadBuffer.SkipRaw(2);
                byte markerType = ReadBuffer.ReadUInt8();
                if (markerType == TnsConst.MarkerReset)
                    break;
            }
            await NextPacketAsync(async).ConfigureAwait(false);
        }
        while (packetType == PacketType.Marker)
        {
            await NextPacketAsync(async).ConfigureAwait(false);
            packetType = ReadBuffer.CurrentPacket.Type;
        }
        _breakInProgress = false;
    }

    private async ValueTask SendMarkerAsync(byte markerType, bool async)
    {
        var buf = new WriteBuffer(Transport, Caps);
        buf.StartRequest(PacketType.Marker);
        buf.WriteUInt8(1);
        buf.WriteUInt8(0);
        buf.WriteUInt8(markerType);
        buf.EndRequest();
        await FlushSerializedAsync(buf, async).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the server to interrupt the call in progress (cancellation or
    /// timeout). Called from another thread while a call is running; the
    /// running call then receives ORA-01013.
    /// </summary>
    public void SendBreak()
    {
        if (_breakInProgress || IsBroken || !Transport.IsConnected)
            return;
        _breakInProgress = true;
        try
        {
            if (Caps.SupportsOob)
            {
                // the write lock keeps the urgent byte out of a request that
                // another thread may be writing
                _writeLock.Wait();
                try
                {
                    Transport.SendOobBreak();
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            else
            {
                SendMarkerAsync(TnsConst.MarkerInterrupt, async: false).GetAwaiter().GetResult();
            }
        }
        catch (SharpOraException)
        {
            // the connection is going away; the running call will notice
        }
    }

    // ------------------------------------------------------------------
    // simple calls
    // ------------------------------------------------------------------

    public ValueTask PingAsync(bool async, CancellationToken cancellationToken) =>
        ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Ping), async, cancellationToken);

    public ValueTask CommitAsync(bool async, CancellationToken cancellationToken) =>
        ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Commit), async, cancellationToken);

    public ValueTask RollbackAsync(bool async, CancellationToken cancellationToken) =>
        ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Rollback), async, cancellationToken);

    /// <summary>Logs off and closes the socket. Errors are swallowed: the session is going away anyway.</summary>
    public async ValueTask CloseAsync(bool async)
    {
        if (IsOpen)
        {
            try
            {
                await ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Logoff), async, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SharpOraException or IOException or TimeoutException or OperationCanceledException)
            {
            }
        }
        Dispose();
    }

    public void MarkBroken()
    {
        IsBroken = true;
        Transport.Dispose();
    }

    /// <summary>Guards against concurrent use of one connection from several threads.</summary>
    public void EnterBusy()
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("The connection is already in use by another operation. A SharpOraConnection does not support concurrent operations: finish or dispose the open reader first.");
    }

    public void ExitBusy() => Volatile.Write(ref _busy, 0);

    // ------------------------------------------------------------------
    // resources released with the next request
    // ------------------------------------------------------------------

    public void AddCursorToClose(ushort cursorId)
    {
        if (cursorId == 0 || IsBroken)
            return;
        lock (_pendingLock)
        {
            _cursorsToClose ??= [];
            if (!_cursorsToClose.Contains(cursorId))
                _cursorsToClose.Add(cursorId);
        }
    }

    public List<ushort>? TakeCursorsToClose()
    {
        lock (_pendingLock)
        {
            var list = _cursorsToClose;
            _cursorsToClose = null;
            return list;
        }
    }

    public void AddTempLobToClose(byte[] locator)
    {
        lock (_pendingLock)
        {
            (_tempLobsToClose ??= []).Add(locator);
            _tempLobsTotalSize += locator.Length;
        }
    }

    public List<byte[]>? TakeTempLobsToClose(out int totalSize)
    {
        lock (_pendingLock)
        {
            var list = _tempLobsToClose;
            totalSize = _tempLobsTotalSize;
            _tempLobsToClose = null;
            _tempLobsTotalSize = 0;
            return list;
        }
    }

    public void Dispose()
    {
        IsBroken = true;
        Transport.Dispose();
    }
}
