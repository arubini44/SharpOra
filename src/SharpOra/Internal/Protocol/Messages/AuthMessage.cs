// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/messages/auth.pyx
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Globalization;
using System.Text;

namespace SharpOra.Internal.Protocol.Messages;

/// <summary>Parameters of an authentication request.</summary>
internal sealed class AuthParameters
{
    public required string User { get; init; }
    public required byte[] Password { get; init; }
    public byte[]? NewPassword { get; init; }
    public uint AuthModeFlags { get; init; }
    public required string Program { get; init; }
    public required string Machine { get; init; }
    public required string Terminal { get; init; }
    public required string OsUser { get; init; }
    public required string Pid { get; init; }
    public string? Edition { get; init; }
    public required string AlterSessionStatement { get; init; }
}

/// <summary>
/// O5LOGON authentication. Phase one sends the user name and client info and
/// receives the verifier data and the encrypted server session key; phase two
/// sends the encrypted password and session settings.
/// </summary>
internal sealed class AuthMessage : Message
{
    private readonly AuthParameters _p;
    private readonly byte[] _userBytes;
    private uint _authMode;
    private uint _verifierType;
    private O5LogonResult? _logon;

    public AuthMessage(OracleSession session, AuthParameters parameters)
        : base(session)
    {
        _p = parameters;
        _userBytes = Encoding.UTF8.GetBytes(parameters.User);
        FunctionCode = TtcFunction.AuthPhaseOne;
        Resend = true;
        _authMode = parameters.NewPassword is null ? TnsConst.AuthModeLogon : 0;
        _authMode |= parameters.AuthModeFlags;
    }

    public Dictionary<string, string> SessionData { get; } = new(StringComparer.Ordinal);

    protected override void WriteMessage(WriteBuffer buf)
    {
        byte hasUser = (byte)(_userBytes.Length > 0 ? 1 : 0);
        uint numPairs;
        if (FunctionCode == TtcFunction.AuthPhaseOne)
        {
            numPairs = 5;
        }
        else
        {
            numPairs = 4 + 2;
            _authMode |= TnsConst.AuthModeWithPassword;
            if (_verifierType == TnsConst.Verifier12C)
                numPairs += 1;
            _logon = AuthCrypto.GenerateVerifier(
                _verifierType,
                _p.Password,
                _p.NewPassword,
                Get("AUTH_VFR_DATA"),
                Get("AUTH_SESSKEY"),
                SessionData.GetValueOrDefault("AUTH_PBKDF2_VGEN_COUNT"),
                SessionData.GetValueOrDefault("AUTH_PBKDF2_CSK_SALT"),
                SessionData.GetValueOrDefault("AUTH_PBKDF2_SDER_COUNT"));
            Session.SessionKey = _logon.ComboKey;
            if (_p.NewPassword is not null)
            {
                numPairs += 1;
                _authMode |= TnsConst.AuthModeChangePassword;
            }
            if (_p.Edition is not null)
                numPairs += 1;
        }

        WriteFunctionCode(buf);
        buf.WriteUInt8(hasUser);            // pointer (authusr)
        buf.WriteUB4((uint)_userBytes.Length);
        buf.WriteUB4(_authMode);            // authentication mode
        buf.WriteUInt8(1);                  // pointer (authivl)
        buf.WriteUB4(numPairs);             // number of key/value pairs
        buf.WriteUInt8(1);                  // pointer (authovl)
        buf.WriteUInt8(1);                  // pointer (authovln)
        if (hasUser != 0)
            buf.WriteBytesWithLength(_userBytes);

        if (FunctionCode == TtcFunction.AuthPhaseOne)
        {
            buf.WriteKeywordValue("AUTH_TERMINAL", _p.Terminal);
            buf.WriteKeywordValue("AUTH_PROGRAM_NM", _p.Program);
            buf.WriteKeywordValue("AUTH_MACHINE", _p.Machine);
            buf.WriteKeywordValue("AUTH_PID", _p.Pid);
            buf.WriteKeywordValue("AUTH_SID", _p.OsUser);
        }
        else
        {
            var logon = _logon!;
            buf.WriteKeywordValue("AUTH_SESSKEY", logon.EncodedClientKey, 1);
            if (_verifierType == TnsConst.Verifier12C)
                buf.WriteKeywordValue("AUTH_PBKDF2_SPEEDY_KEY", logon.SpeedyKey!);
            buf.WriteKeywordValue("AUTH_PASSWORD", logon.EncodedPassword);
            if (logon.EncodedNewPassword is not null)
                buf.WriteKeywordValue("AUTH_NEWPASSWORD", logon.EncodedNewPassword);
            buf.WriteKeywordValue("SESSION_CLIENT_CHARSET", "873");
            buf.WriteKeywordValue("SESSION_CLIENT_DRIVER_NAME", OracleSession.DriverName + " thn : " + OracleSession.DriverVersion);
            buf.WriteKeywordValue("SESSION_CLIENT_VERSION", OracleSession.DriverVersionNumber.ToString(CultureInfo.InvariantCulture));
            buf.WriteKeywordValue("AUTH_ALTER_SESSION", _p.AlterSessionStatement + "\0", 1);
            if (_p.Edition is not null)
                buf.WriteKeywordValue("AUTH_ORA_EDITION", _p.Edition);
        }
    }

    private string Get(string key) =>
        SessionData.TryGetValue(key, out var value)
            ? value
            : throw new SharpOraException($"The server did not send {key} during authentication.", SharpOraException.ErrorProtocol);

    protected override void ProcessReturnParameters(ReadBuffer buf)
    {
        ushort numParams = buf.ReadUB2();
        for (int i = 0; i < numParams; i++)
        {
            var key = buf.ReadStrWithLength() ?? "";
            var value = buf.ReadStrWithLength() ?? "";
            if (key == "AUTH_VFR_DATA")
                _verifierType = buf.ReadUB4();
            else
                buf.SkipUB4();              // flags
            SessionData[key] = value;
        }
        if (FunctionCode == TtcFunction.AuthPhaseOne)
        {
            FunctionCode = TtcFunction.AuthPhaseTwo;
        }
        else if (Session.SessionKey is not null)
        {
            if (!SessionData.TryGetValue("AUTH_SVR_RESPONSE", out var response)
                || !AuthCrypto.VerifyServerResponse(Session.SessionKey, response))
            {
                throw new SharpOraException("The server response could not be verified: the server may not be the one expected.", SharpOraException.ErrorInvalidServerResponse);
            }
        }
    }

    /// <summary>Returns the 5-part server version (format changed in 18c).</summary>
    public (int, int, int, int, int) GetVersion(Capabilities caps)
    {
        uint n = uint.Parse(Get("AUTH_VERSION_NO"), CultureInfo.InvariantCulture);
        if (caps.TtcFieldVersion >= CCap.FieldVersion18_1Ext1)
        {
            return ((int)((n >> 24) & 0xFF), (int)((n >> 16) & 0xFF), (int)((n >> 12) & 0x0F),
                    (int)((n >> 4) & 0xFF), (int)(n & 0x0F));
        }
        return ((int)((n >> 24) & 0xFF), (int)((n >> 20) & 0x0F), (int)((n >> 12) & 0x0F),
                (int)((n >> 8) & 0x0F), (int)(n & 0x0F));
    }
}
