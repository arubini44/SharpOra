// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/messages/base.pyx (Message)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

namespace SharpOra.Internal.Protocol.Messages;

/// <summary>Error information returned by the server in an ERROR message.</summary>
internal sealed class ErrorInfo
{
    public int Number;
    public ushort CursorId;
    public int Position;
    public ulong RowCount;
    public string? Message;
    public RowidValue Rowid;
    public List<(int Code, uint Offset, string? Message)>? BatchErrors;
}

/// <summary>
/// Base class of all requests sent to the server. Each message knows how to
/// serialize itself and how to process the server response.
/// </summary>
internal abstract class Message
{
    protected Message(OracleSession session)
    {
        Session = session;
    }

    public OracleSession Session { get; }

    public byte MessageTypeCode { get; protected set; } = MessageType.Function;
    public byte FunctionCode { get; protected set; }
    public uint CallStatus { get; protected set; }
    public bool EndOfResponse { get; set; }
    public bool ErrorOccurred { get; set; }
    public bool FlushOutBinds { get; set; }
    public bool Resend { get; set; }
    public bool Retry { get; set; }
    public bool IsOneWay { get; protected set; }
    public ErrorInfo Error { get; } = new();
    public (int Number, string Message)? Warning { get; protected set; }

    /// <summary>
    /// An error detected by the driver in a value of the response. It is raised
    /// once the whole response has been read, so that the session stays usable.
    /// </summary>
    protected SharpOraException? ValueError { get; set; }

    /// <summary>Error message read from a REFUSE packet during connect.</summary>
    public string? RefuseMessage { get; set; }

    public virtual void Send(WriteBuffer buf)
    {
        buf.StartRequest(PacketType.Data);
        WriteMessage(buf);
        buf.EndRequest();
    }

    protected virtual void WriteMessage(WriteBuffer buf) => WriteFunctionCode(buf);

    protected void WriteFunctionCode(WriteBuffer buf)
    {
        WritePiggybacks(buf);
        buf.WriteUInt8(MessageTypeCode);
        buf.WriteUInt8(FunctionCode);
        buf.WriteSeqNum();
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion23_1Ext1)
            buf.WriteUB8(0); // token number
    }

    protected static void WritePiggybackCode(WriteBuffer buf, byte code)
    {
        buf.WriteUInt8(MessageType.Piggyback);
        buf.WriteUInt8(code);
        buf.WriteSeqNum();
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion23_1Ext1)
            buf.WriteUB8(0); // token number
    }

    private void WritePiggybacks(WriteBuffer buf)
    {
        var cursors = Session.TakeCursorsToClose();
        if (cursors is not null)
        {
            WritePiggybackCode(buf, TtcFunction.CloseCursors);
            buf.WriteUInt8(1); // pointer
            buf.WriteUB4((uint)cursors.Count);
            foreach (var id in cursors)
                buf.WriteUB4(id);
        }
        var lobs = Session.TakeTempLobsToClose(out int totalSize);
        if (lobs is not null)
            WriteCloseTempLobsPiggyback(buf, lobs, totalSize);
    }

    private static void WriteCloseTempLobsPiggyback(WriteBuffer buf, List<byte[]> lobs, int totalSize)
    {
        WritePiggybackCode(buf, TtcFunction.LobOp);
        uint opCode = LobOp.FreeTemp | LobOp.Array;
        buf.WriteUInt8(1);                  // pointer
        buf.WriteUB4((uint)totalSize);
        buf.WriteUInt8(0);                  // dest lob locator
        buf.WriteUB4(0);
        buf.WriteUB4(0);                    // source lob locator
        buf.WriteUB4(0);
        buf.WriteUInt8(0);                  // source lob offset
        buf.WriteUInt8(0);                  // dest lob offset
        buf.WriteUInt8(0);                  // charset
        buf.WriteUB4(opCode);
        buf.WriteUInt8(0);                  // scn
        buf.WriteUB4(0);                    // losbscn
        buf.WriteUB8(0);                    // lobscnl
        buf.WriteUB8(0);
        buf.WriteUInt8(0);
        // array lob fields
        buf.WriteUInt8(0);
        buf.WriteUB4(0);
        buf.WriteUInt8(0);
        buf.WriteUB4(0);
        buf.WriteUInt8(0);
        buf.WriteUB4(0);
        foreach (var locator in lobs)
            buf.WriteRaw(locator);
    }

    /// <summary>Processes the response until the end of the response is reached.</summary>
    public virtual void Process(ReadBuffer buf)
    {
        EndOfResponse = false;
        FlushOutBinds = false;
        while (!EndOfResponse)
        {
            buf.SavePoint();
            byte messageType = buf.ReadUInt8();
            ProcessMessage(buf, messageType);
        }
    }

    protected virtual void ProcessMessage(ReadBuffer buf, byte messageType)
    {
        switch (messageType)
        {
            case MessageType.Error:
                ProcessErrorInfo(buf);
                break;
            case MessageType.Warning:
                ProcessWarningInfo(buf);
                break;
            case MessageType.Token:
                buf.SkipUB8();
                break;
            case MessageType.Status:
                CallStatus = buf.ReadUB4();
                buf.SkipUB2(); // end to end seq#
                if (!buf.Caps.SupportsEndOfResponse)
                    EndOfResponse = true;
                break;
            case MessageType.Parameter:
                ProcessReturnParameters(buf);
                break;
            case MessageType.ServerSidePiggyback:
                ProcessServerSidePiggyback(buf);
                break;
            case MessageType.EndOfResponse:
                EndOfResponse = true;
                break;
            case MessageType.Renegotiate:
                throw new SharpOraException("The server requested a protocol renegotiation, which is not supported by this driver.", SharpOraException.ErrorNotSupported);
            default:
                throw new SharpOraException($"Unexpected message type {messageType} received at position {buf.Position - 1}.", SharpOraException.ErrorProtocol);
        }
    }

    protected virtual void ProcessReturnParameters(ReadBuffer buf) =>
        throw new SharpOraException("Unexpected PARAMETER message received.", SharpOraException.ErrorProtocol);

    protected virtual void ProcessErrorInfo(ReadBuffer buf)
    {
        var info = Error;
        CallStatus = buf.ReadUB4();         // end of call status
        buf.SkipUB2();                      // end to end seq#
        buf.SkipUB4();                      // current row number
        buf.SkipUB2();                      // error number
        buf.SkipUB2();                      // array elem error
        buf.SkipUB2();                      // array elem error
        info.CursorId = buf.ReadUB2();      // cursor id
        short errorPos = buf.ReadSB2();     // error position
        buf.SkipUB1();                      // sql type (19c and earlier)
        buf.SkipUB1();                      // fatal?
        buf.SkipUB1();                      // flags
        buf.SkipUB1();                      // user cursor options
        buf.SkipUB1();                      // UPI parameter
        byte flags = buf.ReadUInt8();
        if ((flags & 0x20) != 0)
            Warning = (24344, "Creation succeeded with compilation errors.");
        info.Rowid = buf.ReadRowid();       // rowid
        buf.SkipUB4();                      // OS error
        buf.SkipUB1();                      // statement number
        buf.SkipUB1();                      // call number
        buf.SkipUB2();                      // padding
        buf.SkipUB4();                      // success iters
        buf.SkipBytesWithLength();          // oerrdd (logical rowid)

        // batch error codes
        ushort numErrors = buf.ReadUB2();
        List<(int Code, uint Offset, string? Message)>? batch = null;
        if (numErrors > 0)
        {
            batch = new(numErrors);
            byte firstByte = buf.ReadUInt8();
            for (int i = 0; i < numErrors; i++)
            {
                if (firstByte == TnsConst.LongLengthIndicator)
                    buf.SkipUB4();          // chunk length ignored
                batch.Add((buf.ReadUB2(), 0, null));
            }
            if (firstByte == TnsConst.LongLengthIndicator)
                buf.SkipRaw(1);             // end marker
        }

        // batch error offsets
        uint numOffsets = buf.ReadUB4();
        if (numOffsets > 0)
        {
            if (numOffsets > 65535)
                throw new SharpOraException("Too many batch errors.", SharpOraException.ErrorProtocol);
            byte firstByte = buf.ReadUInt8();
            for (int i = 0; i < numOffsets; i++)
            {
                if (firstByte == TnsConst.LongLengthIndicator)
                    buf.SkipUB4();
                uint offset = buf.ReadUB4();
                if (batch is not null && i < batch.Count)
                    batch[i] = (batch[i].Code, offset, null);
            }
            if (firstByte == TnsConst.LongLengthIndicator)
                buf.SkipRaw(1);
        }

        // batch error messages
        ushort numMessages = buf.ReadUB2();
        if (numMessages > 0)
        {
            buf.SkipRaw(1);                 // packed size
            for (int i = 0; i < numMessages; i++)
            {
                buf.SkipUB2();              // chunk length
                var msg = buf.ReadStr(CsForm.Implicit)?.TrimEnd();
                if (batch is not null && i < batch.Count)
                    batch[i] = (batch[i].Code, batch[i].Offset, msg);
                buf.SkipRaw(2);             // end marker
            }
        }
        info.BatchErrors = batch;

        info.Number = (int)buf.ReadUB4();   // error number (extended)
        info.RowCount = buf.ReadUB8();      // row number (extended)

        // fields added in Oracle Database 20c
        if (buf.Caps.TtcFieldVersion >= CCap.FieldVersion20_1)
        {
            buf.SkipUB4();                  // sql type
            buf.SkipUB4();                  // server checksum
        }

        if (info.Number != 0)
        {
            ErrorOccurred = true;
            if (errorPos > 0)
                info.Position = errorPos;
            info.Message = buf.ReadStr(CsForm.Implicit)?.TrimEnd();
        }

        // an error message marks the end of a response if no explicit end of
        // response is available
        if (!buf.Caps.SupportsEndOfResponse)
            EndOfResponse = true;
    }

    private void ProcessWarningInfo(ReadBuffer buf)
    {
        ushort errorNum = buf.ReadUB2();
        ushort numBytes = buf.ReadUB2();
        buf.SkipUB2();                      // flags
        if (errorNum != 0 && numBytes > 0)
        {
            var message = buf.ReadStr(CsForm.Implicit)?.TrimEnd() ?? "";
            Warning = (errorNum, message);
        }
    }

    protected void ProcessKeywordValuePairs(ReadBuffer buf, ushort numPairs)
    {
        for (int i = 0; i < numPairs; i++)
        {
            string? textValue = null;
            ushort numBytes = buf.ReadUB2();
            if (numBytes > 0)
                textValue = buf.ReadStr(CsForm.Implicit);
            numBytes = buf.ReadUB2();
            if (numBytes > 0)
                buf.SkipBytes();
            ushort keyword = buf.ReadUB2();
            if (keyword == TnsConst.KeywordCurrentSchema)
                Session.CurrentSchema = textValue;
            else if (keyword == TnsConst.KeywordEdition)
                Session.Edition = textValue;
            else if (keyword == TnsConst.KeywordServiceName)
                Session.ServiceName = textValue;
        }
    }

    private void ProcessServerSidePiggyback(ReadBuffer buf)
    {
        byte opcode = buf.ReadUInt8();
        switch (opcode)
        {
            case ServerPiggyback.Ltxid:
                buf.SkipBytesWithLength();
                break;
            case ServerPiggyback.QueryCacheInvalidation:
            case ServerPiggyback.TraceEvent:
                break;
            case ServerPiggyback.OsPidMts:
                buf.SkipUB2();
                buf.SkipBytes();
                break;
            case ServerPiggyback.Sync:
            {
                buf.SkipUB2();              // number of DTYs
                buf.SkipUB1();              // length of DTYs
                ushort numElements = buf.ReadUB2();
                buf.SkipUB1();              // length
                ProcessKeywordValuePairs(buf, numElements);
                buf.SkipUB4();              // overall flags
                break;
            }
            case ServerPiggyback.ExtSync:
                buf.SkipUB2();
                buf.SkipUB1();
                break;
            case ServerPiggyback.AcReplayContext:
                buf.SkipUB2();
                buf.SkipUB1();
                buf.SkipUB4();
                buf.SkipUB4();
                buf.SkipUB1();
                buf.SkipBytesWithLength();
                break;
            case ServerPiggyback.SessRet:
            {
                buf.SkipUB2();
                buf.SkipUB1();
                ushort numElements = buf.ReadUB2();
                if (numElements > 0)
                {
                    buf.SkipUB1();
                    for (int i = 0; i < numElements; i++)
                    {
                        if (buf.ReadUB2() > 0)
                            buf.SkipBytes();   // key
                        if (buf.ReadUB2() > 0)
                            buf.SkipBytes();   // value
                        buf.SkipUB2();         // flags
                    }
                }
                buf.SkipUB4();                 // session flags
                Session.SessionId = buf.ReadUB4();
                Session.SerialNum = buf.ReadUB2();
                break;
            }
            case ServerPiggyback.SessSignature:
                buf.SkipUB2();
                buf.SkipUB1();
                buf.SkipUB8();
                buf.SkipUB8();
                buf.SkipUB8();
                break;
            default:
                throw new SharpOraException($"Unknown server side piggyback opcode {opcode}.", SharpOraException.ErrorProtocol);
        }
    }

    /// <summary>Raises the server error, or the one found in the values, if one occurred.</summary>
    public void CheckAndThrow()
    {
        if (!ErrorOccurred)
        {
            if (ValueError is not null)
                throw ValueError;
            return;
        }
        int offset = Error.Position;
        if (offset == 0)
            offset = (int)Math.Min(Error.RowCount, int.MaxValue);
        var ex = SharpOraException.FromServer(Error.Number, Error.Message, offset);
        if (ex.IsSessionDead)
            Session.MarkBroken();
        throw ex;
    }

    /// <summary>Called when processing restarts after more packets arrived (async mode).</summary>
    public virtual void OnOutOfPackets()
    {
    }
}

/// <summary>A message consisting only of a function code (ping, commit, rollback, logoff).</summary>
internal sealed class SimpleFunctionMessage : Message
{
    public SimpleFunctionMessage(OracleSession session, byte functionCode)
        : base(session)
    {
        FunctionCode = functionCode;
    }
}
