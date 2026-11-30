// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/messages/connect.pyx
//   src/oracledb/impl/thin/messages/protocol.pyx
//   src/oracledb/impl/thin/messages/data_types.pyx
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Text;

namespace SharpOra.Internal.Protocol.Messages;

/// <summary>The CONNECT packet sent to the listener, and its response (ACCEPT, REFUSE, REDIRECT).</summary>
internal sealed class ConnectMessage : Message
{
    private readonly byte[] _connectString;
    private readonly ushort _sdu;
    private readonly byte _packetFlags;
    private ushort _redirectDataLength;
    private bool _readRedirectDataLength;

    public ConnectMessage(OracleSession session, string connectString, int sdu, byte packetFlags)
        : base(session)
    {
        _connectString = Encoding.UTF8.GetBytes(connectString);
        _sdu = (ushort)Math.Clamp(sdu, 512, ushort.MaxValue);
        _packetFlags = packetFlags;
    }

    public string? RedirectData { get; private set; }

    public override void Send(WriteBuffer buf)
    {
        ushort serviceOptions = TnsConst.GsoDontCare;
        uint connectFlags1 = 0, connectFlags2 = 0;
        byte nsiFlags = TnsConst.NsiSupportSecurityReneg | TnsConst.NsiNaDisabled;
        if (buf.Caps.SupportsOob)
        {
            serviceOptions |= TnsConst.GsoCanRecvAttention;
            connectFlags2 |= TnsConst.ConnectFlagsCheckOob;
        }

        buf.StartRequest(PacketType.Connect, _packetFlags);
        buf.WriteUInt16BE(TnsConst.VersionDesired);
        buf.WriteUInt16BE(TnsConst.VersionMinimum);
        buf.WriteUInt16BE(serviceOptions);
        buf.WriteUInt16BE(_sdu);
        buf.WriteUInt16BE(_sdu);
        buf.WriteUInt16BE(TnsConst.ProtocolCharacteristics);
        buf.WriteUInt16BE(0);               // line turnaround
        buf.WriteUInt16BE(1);               // value of 1
        buf.WriteUInt16BE((ushort)_connectString.Length);
        buf.WriteUInt16BE(74);              // offset to connect data
        buf.WriteUInt32BE(0);               // max receivable data
        buf.WriteUInt8(nsiFlags);
        buf.WriteUInt8(nsiFlags);
        buf.WriteUInt64BE(0);               // obsolete
        buf.WriteUInt64BE(0);               // obsolete
        buf.WriteUInt64BE(0);               // obsolete
        buf.WriteUInt32BE(_sdu);            // SDU (large)
        buf.WriteUInt32BE(_sdu);            // TDU (large)
        buf.WriteUInt32BE(connectFlags1);
        buf.WriteUInt32BE(connectFlags2);
        if (_connectString.Length > TnsConst.MaxConnectData)
            buf.EndRequestAndStartNew(PacketType.Data);
        buf.WriteRaw(_connectString);
        buf.EndRequest();
    }

    public override void Process(ReadBuffer buf)
    {
        var packet = buf.CurrentPacket;
        switch (packet.Type)
        {
            case PacketType.Redirect:
            {
                if (!_readRedirectDataLength)
                {
                    _redirectDataLength = buf.ReadUInt16BE();
                    _readRedirectDataLength = true;
                }
                buf.MoveToNextPacket();
                var data = buf.ReadRaw(_redirectDataLength);
                if (_redirectDataLength > 0)
                    RedirectData = Encoding.UTF8.GetString(data);
                _readRedirectDataLength = false;
                break;
            }
            case PacketType.Accept:
            {
                ushort protocolVersion = buf.ReadUInt16BE();
                if (protocolVersion < TnsConst.VersionMinAccepted)
                    throw new SharpOraException("The database server version is not supported: Oracle Database 12.1 or later is required.", SharpOraException.ErrorServerVersion);
                ushort protocolOptions = buf.ReadUInt16BE();
                buf.SkipRaw(10);
                byte flags1 = buf.ReadUInt8();
                if ((flags1 & TnsConst.NsiNaRequired) != 0)
                    throw new SharpOraException("The server requires Native Network Encryption or Data Integrity, which is not supported by this driver.", SharpOraException.ErrorNotSupported);
                buf.SkipRaw(9);
                buf.Caps.Sdu = buf.ReadUInt32BE();
                uint flags2 = 0;
                if (protocolVersion >= TnsConst.VersionMinOobCheck)
                {
                    buf.SkipRaw(5);
                    flags2 = buf.ReadUInt32BE();
                }
                buf.Caps.AdjustForProtocol(protocolVersion, protocolOptions, flags2);
                Session.Transport.FullPacketSize = protocolVersion >= TnsConst.VersionMinLargeSdu;
                break;
            }
            case PacketType.Refuse:
                break; // handled by the caller using RefuseMessage
            case PacketType.Resend:
                break; // the caller sends the CONNECT packet again
            default:
                throw new SharpOraException($"Unexpected packet type {packet.Type} received in response to CONNECT.", SharpOraException.ErrorProtocol);
        }
    }
}

/// <summary>Protocol negotiation: exchanges versions, character sets and capabilities.</summary>
internal sealed class ProtocolMessage : Message
{
    public ProtocolMessage(OracleSession session)
        : base(session)
    {
    }

    public byte[]? ServerBanner { get; private set; }

    protected override void WriteMessage(WriteBuffer buf)
    {
        buf.WriteUInt8(MessageType.Protocol);
        buf.WriteUInt8(6);                  // protocol version (8.1 and higher)
        buf.WriteUInt8(0);                  // "array" terminator
        buf.WriteStr(OracleSession.DriverName);
        buf.WriteUInt8(0);                  // NULL terminator
    }

    protected override void ProcessMessage(ReadBuffer buf, byte messageType)
    {
        if (messageType != MessageType.Protocol)
        {
            base.ProcessMessage(buf, messageType);
            return;
        }
        var caps = buf.Caps;
        buf.SkipUB1();                      // server version
        buf.SkipUB1();                      // zero byte
        ServerBanner = buf.ReadNullTerminatedBytes();
        caps.CharsetId = buf.ReadUInt16LE();
        buf.SkipUB1();                      // server flags
        ushort numElem = buf.ReadUInt16LE();
        if (numElem > 0)
            buf.SkipRaw(numElem * 5);
        ushort fdoLength = buf.ReadUInt16BE();
        var fdo = buf.ReadRaw(fdoLength).ToArray();
        if (fdo.Length < 7)
            throw new SharpOraException("Invalid protocol negotiation data received.", SharpOraException.ErrorProtocol);
        int ix = 6 + fdo[5] + fdo[6];
        if (fdo.Length < ix + 5)
            throw new SharpOraException("Invalid protocol negotiation data received.", SharpOraException.ErrorProtocol);
        caps.NCharsetId = (ushort)((fdo[ix + 3] << 8) + fdo[ix + 4]);
        caps.SetExpansionRatio();
        if (buf.ReadBytesSpan(out var compileCaps))
            caps.AdjustForServerCompileCaps(compileCaps);
        if (buf.ReadBytesSpan(out var runtimeCaps))
            caps.AdjustForServerRuntimeCaps(runtimeCaps);
        EndOfResponse = true;
    }
}

/// <summary>Data types negotiation.</summary>
internal sealed class DataTypesMessage : Message
{
    public DataTypesMessage(OracleSession session)
        : base(session)
    {
    }

    protected override void WriteMessage(WriteBuffer buf)
    {
        // The client character set is always AL32UTF8: the server converts
        // CHAR/VARCHAR2 data from the database character set (this is how
        // python-oracledb supports every database character set).
        buf.WriteUInt8(MessageType.DataTypes);
        buf.WriteUInt16LE(TnsConst.CharsetAl32Utf8);
        buf.WriteUInt16LE(TnsConst.CharsetAl32Utf8);
        buf.WriteUInt8(TnsConst.EncodingMultiByte | TnsConst.EncodingConvLength);
        buf.WriteBytesWithLength(buf.Caps.CompileCaps);
        buf.WriteBytesWithLength(buf.Caps.RuntimeCaps);
        var entries = DataTypesTable.Entries;
        for (int i = 0; i + 2 < entries.Length; i += 3)
        {
            buf.WriteUInt16BE(entries[i]);
            buf.WriteUInt16BE(entries[i + 1]);
            buf.WriteUInt16BE(entries[i + 2]);
            buf.WriteUInt16BE(0);
        }
        buf.WriteUInt16BE(0);
    }

    protected override void ProcessMessage(ReadBuffer buf, byte messageType)
    {
        if (messageType != MessageType.DataTypes)
        {
            base.ProcessMessage(buf, messageType);
            return;
        }
        while (true)
        {
            ushort dataType = buf.ReadUInt16BE();
            if (dataType == 0)
                break;
            ushort convDataType = buf.ReadUInt16BE();
            if (convDataType != 0)
                buf.SkipRaw(4);
        }
        EndOfResponse = true;
    }
}
