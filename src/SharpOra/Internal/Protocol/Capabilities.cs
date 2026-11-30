// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/capabilities.pyx
// Copyright (c) 2021, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

namespace SharpOra.Internal.Protocol;

/// <summary>
/// Capabilities negotiated between the client and the server. Starts with
/// what this driver supports and is reduced according to what the server
/// reports during connect.
/// </summary>
internal sealed class Capabilities
{
    public ushort ProtocolVersion;
    public byte TtcFieldVersion;
    public ushort CharsetId;
    public ushort NCharsetId;
    public byte ExpansionRatio = 1;
    public readonly byte[] CompileCaps = new byte[CCap.Max];
    public readonly byte[] RuntimeCaps = new byte[RCap.Max];
    public uint MaxStringSize = 4000;
    public bool SupportsFastAuth;
    public bool SupportsEndOfResponse;
    public bool SupportsRequestBoundaries;

    /// <summary>
    /// Whether breaks are sent out of band (TCP urgent data). Servers on Unix
    /// do not look for in-band INTERRUPT markers while a call runs (e.g. during
    /// dbms_lock.sleep), so only an out-of-band break interrupts it there.
    /// As in python-oracledb, the client asks for it unless it runs on Windows
    /// and keeps it only if the server accepts (GSO_CAN_RECV_ATTENTION).
    /// python-oracledb also disables it for asyncio, whose transports cannot
    /// send urgent data; SharpOra sends breaks with a blocking socket call in
    /// both modes, so the same mechanism serves async calls.
    /// </summary>
    public bool SupportsOob = !OperatingSystem.IsWindows();

    /// <summary>The server wants the client to check out-of-band breaks after ACCEPT.</summary>
    public bool SupportsOobCheck;

    /// <summary>Session data unit, initially 8K until the server accepts a value.</summary>
    public uint Sdu = 8192;

    public Capabilities()
    {
        InitCompileCaps();
        InitRuntimeCaps();
    }

    public void AdjustForProtocol(ushort protocolVersion, ushort protocolOptions, uint flags)
    {
        ProtocolVersion = protocolVersion;
        if (SupportsOob)
            SupportsOob = (protocolOptions & TnsConst.GsoCanRecvAttention) != 0;
        if ((flags & TnsConst.AcceptFlagCheckOob) != 0)
            SupportsOobCheck = true;
        if ((flags & TnsConst.AcceptFlagFastAuth) != 0)
            SupportsFastAuth = true;
        if (protocolVersion >= TnsConst.VersionMinEndOfResponse
            && (flags & TnsConst.AcceptFlagHasEndOfResponse) != 0)
        {
            CompileCaps[CCap.Ttc4] |= CCap.EndOfResponse;
            SupportsEndOfResponse = true;
        }
    }

    public void AdjustForServerCompileCaps(ReadOnlySpan<byte> serverCaps)
    {
        if (serverCaps.Length > CCap.FieldVersion && serverCaps[CCap.FieldVersion] < TtcFieldVersion)
        {
            TtcFieldVersion = serverCaps[CCap.FieldVersion];
            CompileCaps[CCap.FieldVersion] = TtcFieldVersion;
        }
        if (serverCaps.Length > CCap.Ttc4 && (serverCaps[CCap.Ttc4] & CCap.ExplicitBoundary) != 0)
            SupportsRequestBoundaries = true;
    }

    public void AdjustForServerRuntimeCaps(ReadOnlySpan<byte> serverCaps)
    {
        if (serverCaps.Length > RCap.Ttc && (serverCaps[RCap.Ttc] & RCap.Ttc32K) != 0)
            MaxStringSize = 32767;
        else
            MaxStringSize = 4000;
    }

    private void InitCompileCaps()
    {
        TtcFieldVersion = CCap.FieldVersionMax;
        var c = CompileCaps;
        c[CCap.SqlVersion] = CCap.SqlVersionMax;
        c[CCap.LogonTypes] = CCap.O5Logon | CCap.O5LogonNp | CCap.O7Logon
                             | CCap.O8LogonLongIdentifier | CCap.O9LogonLongPassword;
        c[CCap.FeatureBackport] = CCap.CtbImplicitPool | CCap.CtbOauthMsgOnErr;
        c[CCap.FieldVersion] = TtcFieldVersion;
        c[CCap.ServerDefineConv] = 1;
        c[CCap.DequeueWithSelector] = 1;
        c[CCap.Ttc1] = CCap.FastBvec | CCap.EndOfCallStatus | CCap.IndRcd;
        c[CCap.Oci1] = CCap.FastSessionPropagate | CCap.AppCtxPiggyback;
        c[CCap.TdsVersion] = CCap.TdsVersionMax;
        c[CCap.RpcVersion] = CCap.RpcVersionMax;
        c[CCap.RpcSig] = CCap.RpcSigValue;
        c[CCap.DbfVersion] = CCap.DbfVersionMax;
        c[CCap.Lob] = CCap.LobUb8Size | CCap.LobEncs | CCap.LobPrefetchLength
                      | CCap.LobTempSize | CCap.Lob12C | CCap.LobPrefetchData;
        c[CCap.Ub2Dty] = 1;
        c[CCap.Lob2] = CCap.Lob2Quasi | CCap.Lob2_2GbPrefetch;
        c[CCap.Ttc3] = CCap.ImplicitResults | CCap.BigChunkClr | CCap.KeepOutOrder | CCap.Ltxid;
        c[CCap.Ttc2] = CCap.Zlnp;
        c[CCap.Oci2] = CCap.Drcp;
        c[CCap.ClientFn] = CCap.ClientFnMax;
        c[CCap.SessSignatureVersion] = CCap.FieldVersion12_2;
        c[CCap.Ttc4] = CCap.InbandNotification | CCap.ExplicitBoundary | CCap.FastRenegotiation;
        // Deliberately not advertised (python-oracledb does): vector support,
        // pipelining, sessionless transactions, HA readiness, end-user security
        // context and transaction priority. The driver does not implement them,
        // so the server must not use them.
        // TTC5: token support is advertised by python-oracledb together with
        // pipelining; tokens only matter for pipelining, so it is left out too.
    }

    private void InitRuntimeCaps()
    {
        RuntimeCaps[RCap.Compat] = RCap.Compat81;
        RuntimeCaps[RCap.Ttc] = RCap.TtcZeroCopy | RCap.Ttc32K;
    }

    /// <summary>
    /// Sets the expansion ratio used by the server to decide whether a string
    /// bind is "long" (which changes the order in which binds are sent).
    /// </summary>
    public void SetExpansionRatio()
    {
        // python-oracledb first assigns 4 for UTFE/ZHT32EUC/ZHT32SOPS/ZHT32TRIS
        // but a following if/elif/else overwrites it with 1, so the effective
        // ratio for those character sets is 1. Mirror the effective behaviour
        // (it is what has been tested against real servers).
        ExpansionRatio = CharsetId switch
        {
            830 or 833 or 835 or 837 or 842 or 871 or 853 or 864 => 3,
            829 or 832 or 838 or 840 or 845 or 846 or 850 or 852 or 862
                or 865 or 866 or 867 or 868 or 992 => 2,
            _ => 1,
        };
    }

    public bool IsLong(byte oraTypeNum, uint bufferSize)
    {
        if (oraTypeNum == OraType.Char || oraTypeNum == OraType.Varchar)
            return (ulong)bufferSize * ExpansionRatio > MaxStringSize;
        return bufferSize > MaxStringSize;
    }
}
