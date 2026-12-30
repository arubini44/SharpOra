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
    public string? TnsAdmin { get; init; }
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

    // taken from the assembly, whose version is the one of the package
    private static readonly Version AssemblyVersion = typeof(OracleSession).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>Driver version reported to the server (V$SESSION_CONNECT_INFO).</summary>
    public static readonly string DriverVersion = AssemblyVersion.ToString(3);

    public static readonly uint DriverVersionNumber = EncodeVersion(AssemblyVersion);

    /// <summary>Encodes a version as python-oracledb does: major &lt;&lt; 24 | minor &lt;&lt; 20 | patch &lt;&lt; 12.</summary>
    internal static uint EncodeVersion(Version version) =>
        (uint)version.Major << 24 | (uint)version.Minor << 20 | (uint)version.Build << 12;

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // guards the lists of cursors/temporary LOBs released with the next request
    // (filled from readers and the statement cache, possibly on other threads)
    private readonly Lock _pendingLock = new();
    private List<ushort>? _cursorsToClose;
    private List<byte[]>? _tempLobsToClose;
    private int _tempLobsTotalSize;

    // what the request being serialized took from the lists above
    private List<ushort>? _sentCursors;
    private List<byte[]>? _sentTempLobs;

    /// <summary>How long the server may take to answer a break before the connection is given up.</summary>
    internal TimeSpan BreakResponseTimeout { get; set; } = TimeSpan.FromSeconds(10);

    // state of the running operation and call, see SendBreak
    private readonly Lock _stateLock = new();
    private bool _busy;
    private object? _owner;
    private bool _callInProgress;
    private bool _callAborted;
    private bool _breakSent;
    private bool _cancelRequested;
    private long _callNumber;
    private long _breakCallNumber;
    private Timer? _breakTimer;
    private TimeSpan? _sessionTimeZoneOffset;
    private RowBuffer? _spareRows;
    private bool _ignoreCancel;         // under _stateLock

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
    public TimeSpan SessionTimeZoneOffset => _sessionTimeZoneOffset
        ?? throw new NotSupportedException("Time zone conversions need a session time zone with a fixed offset, but ORA_SDTZ names a region. Set it to an offset such as +01:00.");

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
        var descriptor = ConnectDescriptor.Resolve(settings.DataSource, settings.TnsAdmin);
        // the descriptor may limit the TCP connection alone; the connection
        // timeout covers everything up to the end of the logon
        var tcpTimeout = descriptor.TransportConnectTimeout ?? settings.ConnectTimeout;
        var totalTimeout = tcpTimeout > settings.ConnectTimeout ? tcpTimeout : settings.ConnectTimeout;
        string program = ProgramName;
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
                using var handshake = Transport.BeginHandshake(totalTimeout, async, cancellationToken);
                try
                {
                    var connectString = descriptor.BuildConnectString(address, program, machine, osUser, connectionId);
                    await ConnectPhaseOneAsync(address, connectString, descriptor, tcpTimeout, async, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is SharpOraException or System.Net.Sockets.SocketException or IOException or TimeoutException)
                {
                    Transport.Dispose();
                    lastError = e;
                    continue;
                }
                try
                {
                    await ConnectPhaseTwoAsync(settings, program, machine, osUser, async).ConfigureAwait(false);
                }
                catch (TimeoutException e)
                {
                    throw new SharpOraException($"Cannot connect to {settings.DataSource}: {e.Message}", SharpOraException.ErrorConnectionFailed, e);
                }
                return;
            }
        }
        if (lastError is SharpOraException { Number: > 0 } oraError)
            throw oraError;
        var hint = descriptor.NotAnAlias is null ? "" : $" ('{settings.DataSource.Trim()}' was used as a host name because {descriptor.NotAnAlias}.)";
        throw new SharpOraException($"Cannot connect to {settings.DataSource}: {lastError?.Message}{hint}", SharpOraException.ErrorConnectionFailed, lastError);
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
            await ProcessMessageAsync(message, async).ConfigureAwait(false);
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
        bool async)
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

        await ProcessMessageAsync(new ProtocolMessage(this), async).ConfigureAwait(false);
        await ProcessMessageAsync(new DataTypesMessage(this), async).ConfigureAwait(false);
        Caps.SupportsEndOfResponse = supportsEndOfResponse;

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
        await ProcessMessageAsync(auth, async).ConfigureAwait(false);
        if (auth.Resend)
        {
            auth.Resend = false;
            await ProcessMessageAsync(auth, async).ConfigureAwait(false);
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
            // the offset of a region depends on the date: it stays unknown
            _sessionTimeZoneOffset = env.Contains(':', StringComparison.Ordinal) && TimeSpan.TryParse(env.TrimStart('+'), CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
        else
        {
            var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
            _sessionTimeZoneOffset = offset;
            var sign = offset < TimeSpan.Zero ? "-" : "+";
            var abs = offset.Duration();
            tz = string.Create(CultureInfo.InvariantCulture, $"'{sign}{abs.Hours:D2}:{abs.Minutes:D2}'");
        }
        return "ALTER SESSION SET TIME_ZONE=" + tz;
    }

    /// <summary>The name of this process, shown in V$SESSION (it does not change: read it once).</summary>
    private static readonly string ProgramName = GetProgramName();

    private static string GetProgramName()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var name = process.ProcessName;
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
    /// ValueTask is always already completed. A call is not cancelled with a
    /// token but with <see cref="SendBreak"/>: the server has to be told, and
    /// the response has to be read in any case.
    /// </summary>
    public async ValueTask ProcessMessageAsync(Message message, bool async)
    {
        while (true)
        {
            ReadBuffer.IsAsync = async;
            WriteRequest(message);
            try
            {
                await ExchangeAsync(message, async).ConfigureAwait(false);
            }
            catch (Exception) when (!InConnect)
            {
                // Errors reported by the server are raised below, once the
                // response has been read. Anything thrown while reading it
                // leaves the protocol in an unknown state: the session cannot
                // be used any more.
                MarkBroken();
                throw;
            }
            if (!message.ErrorOccurred || !message.Retry)
                break;
            message.ErrorOccurred = false;
        }
        message.CheckAndThrow();
    }

    /// <summary>
    /// Serializes a request. Nothing is sent yet: if a value cannot be
    /// converted, or the operation has been cancelled, the session stays usable.
    /// </summary>
    private void WriteRequest(Message message)
    {
        lock (_stateLock)
        {
            if (_cancelRequested)
            {
                _cancelRequested = false;
                throw new SharpOraException("ORA-01013: user requested cancel of current operation", 1013);
            }
        }
        ReadBuffer.Reset();
        try
        {
            message.Send(WriteBuffer);
        }
        catch
        {
            WriteBuffer.Abandon();
            RestorePiggybacks();
            throw;
        }
        _sentCursors = null;
        _sentTempLobs = null;
    }

    private async ValueTask ExchangeAsync(Message message, bool async)
    {
        await FlushAsync(WriteBuffer, startsCall: true, async).ConfigureAwait(false);
        if (!message.IsOneWay)
        {
            // With an explicit end of response marker (23ai) the whole response
            // is awaited before it is parsed: nothing has to be parsed twice.
            if (async && Caps.SupportsEndOfResponse)
                await ReadBuffer.ReceiveResponseAsync().ConfigureAwait(false);
            await ReceiveFirstPacketAsync(message, async).ConfigureAwait(false);
            await ProcessResponseAsync(message, async).ConfigureAwait(false);
        }

        if (message.FlushOutBinds)
        {
            ReadBuffer.DiscardReadPackets();
            WriteBuffer.StartRequest(PacketType.Data);
            WriteBuffer.WriteUInt8(MessageType.FlushOutBinds);
            WriteBuffer.EndRequest();
            await FlushAsync(WriteBuffer, startsCall: false, async).ConfigureAwait(false);
            await ReceiveFirstPacketAsync(message, async).ConfigureAwait(false);
            await ProcessResponseAsync(message, async).ConfigureAwait(false);
        }

        if (!await TryEndCallAsync(async).ConfigureAwait(false))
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
            EndCall();
        }

        TxnInProgress = (message.CallStatus & TnsConst.EocsFlagsTxnInProgress) != 0;
    }

    /// <summary>
    /// Sends a buffer while holding the write lock, so that a break sent from
    /// another thread (cancellation) never interleaves with a request.
    /// </summary>
    private async ValueTask FlushAsync(WriteBuffer buffer, bool startsCall, bool async)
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
            if (startsCall && StartCall())
                SendBreakLocked();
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
        byte packetType = ReadBuffer.CurrentPacket.Type;
        if (packetType == PacketType.Marker)
        {
            await ResetAsync(async).ConfigureAwait(false);
        }
        else if (packetType == PacketType.Refuse)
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
        // a break sent after our RESET marker would interrupt the next call
        lock (_stateLock)
            _callAborted = true;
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
        lock (_stateLock)
            _breakSent = false; // answered
    }

    private ValueTask SendMarkerAsync(byte markerType, bool async) =>
        FlushAsync(CreateMarker(markerType), startsCall: false, async);

    private WriteBuffer CreateMarker(byte markerType)
    {
        var buf = new WriteBuffer(Transport, Caps, 64);
        buf.StartRequest(PacketType.Marker);
        buf.WriteUInt8(1);
        buf.WriteUInt8(0);
        buf.WriteUInt8(markerType);
        buf.EndRequest();
        return buf;
    }

    // ------------------------------------------------------------------
    // operations and cancellation
    //
    // An operation (EnterBusy ... ExitBusy) is what the application sees: it
    // makes zero or more calls, i.e. round trips. A break is only sent while a
    // call is in progress: the server would hold on to any other one and
    // interrupt the next call, which may belong to somebody else when the
    // session comes from a pool. Between two calls a cancellation is only
    // noted, and stops the next call before it is sent.
    // ------------------------------------------------------------------

    /// <summary>The request has been sent. Returns true if a break must follow it at once.</summary>
    private bool StartCall()
    {
        lock (_stateLock)
        {
            _callInProgress = true;
            _callAborted = false;
            _breakSent = false;
            bool cancel = _cancelRequested;
            _cancelRequested = false;
            _breakSent = cancel;
            return cancel;
        }
    }

    /// <summary>
    /// The response has been read. Returns false if a break was sent in the
    /// meantime: its answer must be read before the call can end.
    /// </summary>
    private async ValueTask<bool> TryEndCallAsync(bool async)
    {
        // breaks are sent with the write lock held: past this point a break has
        // either been sent completely or will not be sent for this call
        if (async)
            await _writeLock.WaitAsync().ConfigureAwait(false);
        else
            _writeLock.Wait();
        try
        {
            lock (_stateLock)
            {
                if (_breakSent)
                    return false;
            }
            EndCall();
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void EndCall()
    {
        lock (_stateLock)
        {
            _callInProgress = false;
            _breakSent = false;
            _callNumber++;
        }
        _breakTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Asks the server to interrupt the call in progress (cancellation or
    /// timeout). Called from any thread; the running call then receives
    /// ORA-01013. Does nothing when no operation is running, or when the
    /// running one belongs to another <paramref name="owner"/>.
    /// </summary>
    public void SendBreak(object? owner = null)
    {
        // a request that cannot be written for this long means a dead network
        if (!_writeLock.Wait(BreakResponseTimeout))
        {
            Transport.Abort();
            return;
        }
        try
        {
            lock (_stateLock)
            {
                if (!_busy || _ignoreCancel || IsBroken || (owner is not null && !ReferenceEquals(owner, _owner)))
                    return;
                if (!_callInProgress)
                {
                    _cancelRequested = true;
                    return;
                }
                if (_breakSent || _callAborted)
                    return;
                _breakSent = true;
            }
            SendBreakLocked();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void SendBreakLocked()
    {
        try
        {
            if (Caps.SupportsOob)
                Transport.SendOobBreak();
            else
                CreateMarker(TnsConst.MarkerInterrupt).Flush();
        }
        catch (SharpOraException)
        {
            return; // the connection is going away; the running call will notice
        }
        // a server that can no longer be reached does not answer the break
        // either: do not leave the caller waiting forever
        long call;
        lock (_stateLock)
        {
            call = _callNumber;
            _breakTimer ??= new Timer(static s => ((OracleSession)s!).OnBreakNotAnswered(), this, Timeout.Infinite, Timeout.Infinite);
            _breakCallNumber = call;
        }
        _breakTimer.Change(BreakResponseTimeout, Timeout.InfiniteTimeSpan);
    }

    private void OnBreakNotAnswered()
    {
        lock (_stateLock)
        {
            if (!_callInProgress || _callNumber != _breakCallNumber)
                return;
        }
        Transport.Abort();
    }

    /// <summary>
    /// Starts an operation: guards against concurrent use of one connection
    /// from several threads, and connects the token and the timeout (seconds,
    /// 0 = none) to <see cref="SendBreak"/>.
    /// </summary>
    public Operation BeginOperation(object? owner = null, CancellationToken cancellationToken = default, int timeoutSeconds = 0)
    {
        EnterBusy(owner);
        var timeout = timeoutSeconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : null;
        return new Operation(this, cancellationToken, timeout, timeoutSeconds);
    }

    private void EnterBusy(object? owner)
    {
        lock (_stateLock)
        {
            if (_busy)
                throw new InvalidOperationException("The connection is already in use by another operation. Several readers can be open on a SharpOraConnection, but it does not support concurrent operations: await each call before the next one, or use a connection per thread.");
            _busy = true;
            _owner = owner;
            _cancelRequested = false;
        }
    }

    private void ExitBusy()
    {
        lock (_stateLock)
        {
            _busy = false;
            _owner = null;
            _cancelRequested = false;
        }
    }

    /// <summary>A running operation; dispose it to end it.</summary>
    internal readonly struct Operation : IDisposable
    {
        private static readonly Action<object?> Break = static s => ((OracleSession)s!).SendBreak();

        private readonly OracleSession _session;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _tokenRegistration;
        private readonly CancellationTokenSource? _timeout;
        private readonly CancellationTokenRegistration _timeoutRegistration;
        private readonly int _timeoutSeconds;

        public Operation(OracleSession session, CancellationToken token, CancellationTokenSource? timeout, int timeoutSeconds)
        {
            _session = session;
            _token = token;
            _timeout = timeout;
            _timeoutSeconds = timeoutSeconds;
            // with a token already cancelled the callback runs at once, and the
            // first call is not even sent
            if (token.CanBeCanceled)
                _tokenRegistration = token.UnsafeRegister(Break, session);
            if (timeout is not null)
                _timeoutRegistration = timeout.Token.UnsafeRegister(Break, session);
        }

        /// <summary>
        /// The exception to raise instead of <paramref name="e"/> when it is the
        /// effect of the token or of the timeout, otherwise null.
        /// </summary>
        public Exception? Translate(SharpOraException e)
        {
            // the connection is closed if the server did not answer the break
            bool isClosed = e.Number == SharpOraException.ErrorConnectionClosed;
            if (e.Number != 1013 && !isClosed)
                return null;
            if (_token.IsCancellationRequested)
                return new OperationCanceledException("The command was cancelled.", e, _token);
            if (_timeout is not { IsCancellationRequested: true })
                return null;
            return isClosed
                ? new SharpOraException($"The command timed out after {_timeoutSeconds} seconds and the database did not answer the request to interrupt it; the connection has been closed.", SharpOraException.ErrorCallTimeout, e)
                : new SharpOraException($"ORA-01013: The command timed out after {_timeoutSeconds} seconds.", 1013, e);
        }

        public void Dispose()
        {
            // waits for a callback that is already running, so that it cannot
            // affect the next operation
            _tokenRegistration.Dispose();
            _timeoutRegistration.Dispose();
            _timeout?.Dispose();
            _session.ExitBusy();
        }
    }

    // ------------------------------------------------------------------
    // simple calls
    // ------------------------------------------------------------------

    public ValueTask PingAsync(bool async) =>
        ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Ping), async);

    public ValueTask CommitAsync(bool async) =>
        ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Commit), async);

    /// <summary>Rolls back. A cancellation has no effect on it: undoing the work is what the caller of a cancelled command needs.</summary>
    public async ValueTask RollbackAsync(bool async)
    {
        lock (_stateLock)
        {
            _cancelRequested = false;
            _ignoreCancel = true;
        }
        try
        {
            await ProcessMessageAsync(new SimpleFunctionMessage(this, TtcFunction.Rollback), async).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
                _ignoreCancel = false;
        }
    }

    /// <summary>
    /// Checks an idle session without a round trip: reads what the server may
    /// have sent since the last call (a notification, or the end of the
    /// connection), as pool.pyx _check_connection does.
    /// </summary>
    public bool CheckIdle()
    {
        if (!IsOpen || ReadBuffer.PendingErrorNum != 0 || ReadBuffer.HasUnreadPackets)
            return false;
        try
        {
            while (Transport.HasDataReady)
            {
                // only control packets are expected here
                if (!Transport.TryReadAvailablePacket(out var packet) || packet.Type != PacketType.Control)
                    return false;
                ReadBuffer.AddPacket(packet);
            }
        }
        catch (Exception e) when (e is SharpOraException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            return false;
        }
        return ReadBuffer.PendingErrorNum == 0;
    }

    /// <summary>Releases oversized buffers before the session goes back to the pool.</summary>
    public void TrimBuffers()
    {
        ReadBuffer.Trim();
        WriteBuffer.Trim();
        if (_spareRows is { Capacity: > 256 * 1024 })
            _spareRows = null;
    }

    // ------------------------------------------------------------------
    // row storage, reused by the cursors of the session
    // ------------------------------------------------------------------

    public RowBuffer RentRowBuffer() => Interlocked.Exchange(ref _spareRows, null) ?? new RowBuffer(this);

    public void ReturnRowBuffer(RowBuffer rows)
    {
        rows.Clear();
        if (rows.Capacity > 8 * 1024 * 1024)
            return; // exceptionally large rows
        Interlocked.Exchange(ref _spareRows, rows);
    }

    /// <summary>
    /// Logs off and closes the socket. If another thread is using the session
    /// its call fails; a server that does not answer is not waited for long.
    /// </summary>
    public async ValueTask CloseAsync(bool async)
    {
        if (IsOpen && !IsBusy)
            await TryCallAsync(TtcFunction.Logoff, async).ConfigureAwait(false);
        Dispose();
    }

    /// <summary>Rolls back before the session is given to somebody else; false if that is not possible.</summary>
    public ValueTask<bool> TryRollbackAsync(bool async) => TryCallAsync(TtcFunction.Rollback, async);

    /// <summary>Makes a call that nobody can cancel: if it takes too long the connection is dropped.</summary>
    private async ValueTask<bool> TryCallAsync(byte function, bool async)
    {
        using var deadline = new Timer(static s => ((OracleSession)s!).Transport.Abort(), this, CleanupTimeout, Timeout.InfiniteTimeSpan);
        try
        {
            using (BeginOperation())
                await ProcessMessageAsync(new SimpleFunctionMessage(this, function), async).ConfigureAwait(false);
            return IsOpen;
        }
        catch (Exception e) when (e is SharpOraException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Time allowed for the calls made while closing a connection.</summary>
    internal static TimeSpan CleanupTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>An operation is running, on this or on another thread.</summary>
    public bool IsBusy
    {
        get
        {
            lock (_stateLock)
                return _busy;
        }
    }

    public void MarkBroken()
    {
        IsBroken = true;
        Transport.Dispose();
    }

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
            _sentCursors = _cursorsToClose;
            _cursorsToClose = null;
            return _sentCursors;
        }
    }

    /// <summary>The request that carried these resources was not sent: keep them for the next one.</summary>
    private void RestorePiggybacks()
    {
        foreach (var id in _sentCursors ?? [])
            AddCursorToClose(id);
        foreach (var locator in _sentTempLobs ?? [])
            AddTempLobToClose(locator);
        _sentCursors = null;
        _sentTempLobs = null;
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
            _sentTempLobs = _tempLobsToClose;
            totalSize = _tempLobsTotalSize;
            _tempLobsToClose = null;
            _tempLobsTotalSize = 0;
            return _sentTempLobs;
        }
    }

    public void Dispose()
    {
        IsBroken = true;
        _breakTimer?.Dispose();
        Transport.Dispose();
    }
}
