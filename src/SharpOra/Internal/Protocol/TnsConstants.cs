// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/constants.pxi, src/oracledb/impl/base/constants.pxi,
//   src/oracledb/base_impl.pxd
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

namespace SharpOra.Internal.Protocol;

/// <summary>TNS packet types.</summary>
internal static class PacketType
{
    public const byte Connect = 1;
    public const byte Accept = 2;
    public const byte Refuse = 4;
    public const byte Redirect = 5;
    public const byte Data = 6;
    public const byte Resend = 11;
    public const byte Marker = 12;
    public const byte Control = 14;
}

internal static class TnsConst
{
    public const int PacketHeaderSize = 8;
    public const int DataPacketHeaderSize = PacketHeaderSize + 2;

    // packet flags
    public const byte PacketFlagRedirect = 0x04;
    public const byte PacketFlagTlsReneg = 0x08;

    // data flags
    public const ushort DataFlagsEndOfRequest = 0x800;
    public const ushort DataFlagsEndOfResponse = 0x2000;
    public const ushort DataFlagsEof = 0x0040;

    // marker types
    public const byte MarkerBreak = 1;
    public const byte MarkerReset = 2;
    public const byte MarkerInterrupt = 3;

    // control packet types
    public const ushort ControlInbandNotification = 8;
    public const ushort ControlResetOob = 9;

    // protocol versions
    public const ushort VersionDesired = 319;
    public const ushort VersionMinimum = 300;
    public const ushort VersionMinAccepted = 315; // 12.1
    public const ushort VersionMinLargeSdu = 315;
    public const ushort VersionMinOobCheck = 318;
    public const ushort VersionMinEndOfResponse = 319;

    // connect flags
    public const ushort GsoDontCare = 0x0001;
    public const ushort GsoCanRecvAttention = 0x0400;
    public const byte NsiNaRequired = 0x10;
    public const byte NsiNaDisabled = 0x04;
    public const byte NsiSupportSecurityReneg = 0x80;
    public const ushort ProtocolCharacteristics = 0x4f98;
    public const int MaxConnectData = 230;

    public const uint ConnectFlagsCheckOob = 0x00000001;
    public const uint AcceptFlagCheckOob = 0x00000001;
    public const uint AcceptFlagFastAuth = 0x10000000;
    public const uint AcceptFlagHasEndOfResponse = 0x02000000;

    // errors handled specially by the protocol
    public const int ErrInconsistentDataTypes = 932;
    public const int ErrVarNotInSelectList = 1007;
    public const int ErrInbandMessage = 12573;
    public const int ErrInvalidServiceName = 12514;
    public const int ErrInvalidSid = 12505;
    public const int ErrNoDataFound = 1403;
    public const int ErrSessionShutdown = 12572;
    public const int ErrArrayDmlErrors = 24381;
    public const int ErrExceededIdleTime = 2396;

    // length indicators
    public const byte MaxShortLength = 252;
    public const byte LongLengthIndicator = 254;
    public const byte NullLengthIndicator = 255;
    public const int ChunkSize = 32767;
    public const byte EscapeChar = 253;

    public const int MaxRowidLength = 18;
    public const uint MaxLongLength = 0x7fffffff;
    public const int MaxUrowidLength = 5267;
    public const uint DurationSession = 10;

    public const uint DurationMid = 0x80000000;
    public const int DurationOffset = 60;
    public const byte HasRegionId = 0x80;
    public const int TzHourOffset = 20;
    public const int TzMinuteOffset = 60;

    public const ushort CharsetUtf8 = 871;
    public const ushort CharsetAl32Utf8 = 873;
    public const ushort CharsetAl16Utf16 = 2000;
    public const byte EncodingMultiByte = 0x01;
    public const byte EncodingConvLength = 0x02;

    // end of call status flags
    public const uint EocsFlagsTxnInProgress = 0x00000002;

    // keywords
    public const ushort KeywordCurrentSchema = 168;
    public const ushort KeywordEdition = 172;
    public const ushort KeywordServiceName = 183;

    // bind
    public const byte BindUseIndicators = 0x0001;
    public const byte BindArray = 0x0040;
    public const byte BindDirOutput = 16;
    public const byte BindDirInput = 32;
    public const byte BindDirInputOutput = 48;

    // UDS flags
    public const uint UdsFlagsIsJson = 0x00000100;
    public const uint UdsFlagsIsOson = 0x00000800;

    // verifier types
    public const uint Verifier11G1 = 0xb152;
    public const uint Verifier11G2 = 0x1b25;
    public const uint Verifier12C = 0x4815;

    // auth modes
    public const uint AuthModeLogon = 0x00000001;
    public const uint AuthModeChangePassword = 0x00000002;
    public const uint AuthModeSysDba = 0x00000020;
    public const uint AuthModeSysOper = 0x00000040;
    public const uint AuthModeWithPassword = 0x00000100;

    // LOB locator
    public const int LobLocOffsetFlag1 = 4;
    public const int LobLocOffsetFlag3 = 6;
    public const int LobLocOffsetFlag4 = 7;
    public const byte LobLocFlagsBlob = 0x01;
    public const byte LobLocFlagsValueBased = 0x20;
    public const byte LobLocFlagsAbstract = 0x40;
    public const byte LobLocFlagsInit = 0x08;
    public const byte LobLocFlagsVarLengthCharset = 0x80;
    public const byte LobLocFlagsTemp = 0x01;
    public const byte LobLocFlagsLittleEndian = 0x40;
    public const uint LobPrefetchFlag = 0x2000000;
    public const uint LobOpenReadWrite = 2;
}

/// <summary>TTC message types.</summary>
internal static class MessageType
{
    public const byte Protocol = 1;
    public const byte DataTypes = 2;
    public const byte Function = 3;
    public const byte Error = 4;
    public const byte RowHeader = 6;
    public const byte RowData = 7;
    public const byte Parameter = 8;
    public const byte Status = 9;
    public const byte IoVector = 11;
    public const byte LobData = 14;
    public const byte Warning = 15;
    public const byte DescribeInfo = 16;
    public const byte Piggyback = 17;
    public const byte FlushOutBinds = 19;
    public const byte BitVector = 21;
    public const byte ServerSidePiggyback = 23;
    public const byte OnewayFn = 26;
    public const byte ImplicitResultset = 27;
    public const byte Renegotiate = 28;
    public const byte EndOfResponse = 29;
    public const byte Token = 33;
    public const byte FastAuth = 34;
}

/// <summary>TTC function codes.</summary>
internal static class TtcFunction
{
    public const byte AuthPhaseOne = 118;
    public const byte AuthPhaseTwo = 115;
    public const byte CloseCursors = 105;
    public const byte Commit = 14;
    public const byte Execute = 94;
    public const byte Fetch = 5;
    public const byte LobOp = 96;
    public const byte Logoff = 9;
    public const byte Ping = 147;
    public const byte ReExecute = 4;
    public const byte ReExecuteAndFetch = 78;
    public const byte Rollback = 15;
    public const byte SetEndToEndAttr = 135;
}

internal static class ExecOption
{
    public const uint Parse = 0x01;
    public const uint Bind = 0x08;
    public const uint Define = 0x10;
    public const uint Execute = 0x20;
    public const uint Fetch = 0x40;
    public const uint Commit = 0x100;
    public const uint CommitReExecute = 0x1;
    public const uint PlsqlBind = 0x400;
    public const uint NotPlsql = 0x8000;
    public const uint Describe = 0x20000;
    public const uint NoCompressedFetch = 0x40000;
    public const uint BatchErrors = 0x80000;

    public const uint FlagsDmlRowCounts = 0x4000;
    public const uint FlagsImplicitResultset = 0x8000;
}

internal static class ServerPiggyback
{
    public const byte QueryCacheInvalidation = 1;
    public const byte OsPidMts = 2;
    public const byte TraceEvent = 3;
    public const byte SessRet = 4;
    public const byte Sync = 5;
    public const byte Ltxid = 7;
    public const byte AcReplayContext = 8;
    public const byte ExtSync = 9;
    public const byte SessSignature = 10;
}

internal static class LobOp
{
    public const uint GetLength = 0x0001;
    public const uint Read = 0x0002;
    public const uint Trim = 0x0020;
    public const uint Write = 0x0040;
    public const uint GetChunkSize = 0x4000;
    public const uint CreateTemp = 0x0110;
    public const uint FreeTemp = 0x0111;
    public const uint Open = 0x8000;
    public const uint Close = 0x10000;
    public const uint IsOpen = 0x11000;
    public const uint Array = 0x80000;
}

/// <summary>Oracle internal data type numbers.</summary>
internal static class OraType
{
    public const byte Varchar = 1;
    public const byte Number = 2;
    public const byte BinaryInteger = 3;
    public const byte Long = 8;
    public const byte Rowid = 11;
    public const byte Date = 12;
    public const byte Raw = 23;
    public const byte LongRaw = 24;
    public const byte Char = 96;
    public const byte BinaryFloat = 100;
    public const byte BinaryDouble = 101;
    public const byte Cursor = 102;
    public const byte Object = 109;
    public const byte Clob = 112;
    public const byte Blob = 113;
    public const byte Bfile = 114;
    public const byte Json = 119;
    public const byte Vector = 127;
    public const byte Timestamp = 180;
    public const byte TimestampTz = 181;
    public const byte IntervalYm = 182;
    public const byte IntervalDs = 183;
    public const byte Urowid = 208;
    public const byte TimestampLtz = 231;
    public const byte Boolean = 252;
}

internal static class CsForm
{
    public const byte None = 0;
    public const byte Implicit = 1;
    public const byte NChar = 2;
}

/// <summary>Compile-time capability indexes and values.</summary>
internal static class CCap
{
    public const int SqlVersion = 0;
    public const int LogonTypes = 4;
    public const int FeatureBackport = 5;
    public const int FieldVersion = 7;
    public const int ServerDefineConv = 8;
    public const int DequeueWithSelector = 9;
    public const int Ttc1 = 15;
    public const int Oci1 = 16;
    public const int TdsVersion = 17;
    public const int RpcVersion = 18;
    public const int RpcSig = 19;
    public const int DbfVersion = 21;
    public const int Lob = 23;
    public const int Ttc2 = 26;
    public const int Ub2Dty = 27;
    public const int Oci2 = 31;
    public const int ClientFn = 34;
    public const int Oci3 = 35;
    public const int Ttc3 = 37;
    public const int SessSignatureVersion = 39;
    public const int Ttc4 = 40;
    public const int Lob2 = 42;
    public const int Ttc5 = 44;
    public const int FeatureBackport2 = 45;
    public const int VectorFeatures = 52;
    public const int Ttc6 = 54;
    public const int Max = 55;

    public const byte SqlVersionMax = 6;
    public const byte FieldVersion11_2 = 6;
    public const byte FieldVersion12_1 = 7;
    public const byte FieldVersion12_2 = 8;
    public const byte FieldVersion12_2Ext1 = 9;
    public const byte FieldVersion18_1 = 10;
    public const byte FieldVersion18_1Ext1 = 11;
    public const byte FieldVersion19_1 = 12;
    public const byte FieldVersion19_1Ext1 = 13;
    public const byte FieldVersion20_1 = 14;
    public const byte FieldVersion20_1Ext1 = 15;
    public const byte FieldVersion21_1 = 16;
    public const byte FieldVersion23_1 = 17;
    public const byte FieldVersion23_1Ext1 = 18;
    public const byte FieldVersion23_1Ext2 = 19;
    public const byte FieldVersion23_1Ext3 = 20;
    public const byte FieldVersion23_1Ext4 = 21;
    public const byte FieldVersion23_1Ext5 = 22;
    public const byte FieldVersion23_3Ext6 = 23;
    public const byte FieldVersion23_4 = 24;
    public const byte FieldVersionMax = 24;

    public const byte O5Logon = 8;
    public const byte O5LogonNp = 2;
    public const byte O7Logon = 32;
    public const byte O8LogonLongIdentifier = 64;
    public const byte O9LogonLongPassword = 0x80;
    public const byte CtbImplicitPool = 0x08;
    public const byte CtbOauthMsgOnErr = 0x10;
    public const byte EndOfCallStatus = 0x01;
    public const byte IndRcd = 0x08;
    public const byte FastBvec = 0x20;
    public const byte FastSessionPropagate = 0x10;
    public const byte AppCtxPiggyback = 0x80;
    public const byte TdsVersionMax = 3;
    public const byte RpcVersionMax = 7;
    public const byte RpcSigValue = 3;
    public const byte DbfVersionMax = 1;
    public const byte Ltxid = 0x08;
    public const byte ImplicitResults = 0x10;
    public const byte BigChunkClr = 0x20;
    public const byte KeepOutOrder = 0x80;
    public const byte LobUb8Size = 0x01;
    public const byte LobEncs = 0x02;
    public const byte LobPrefetchData = 0x04;
    public const byte LobTempSize = 0x08;
    public const byte LobPrefetchLength = 0x40;
    public const byte Lob12C = 0x80;
    public const byte Lob2Quasi = 0x01;
    public const byte Lob2_2GbPrefetch = 0x04;
    public const byte Drcp = 0x10;
    public const byte Zlnp = 0x04;
    public const byte FastRenegotiation = 0x02;
    public const byte InbandNotification = 0x04;
    public const byte ExplicitBoundary = 0x40;
    public const byte EndOfResponse = 0x20;
    public const byte ClientFnMax = 12;
}

/// <summary>Runtime capability indexes and values.</summary>
internal static class RCap
{
    public const int Compat = 0;
    public const int Ttc = 6;
    public const int Max = 13;
    public const byte Compat81 = 2;
    public const byte TtcZeroCopy = 0x01;
    public const byte Ttc32K = 0x04;
}
