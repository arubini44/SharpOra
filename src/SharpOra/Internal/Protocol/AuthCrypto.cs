// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/crypto.pyx (encrypt_cbc, decrypt_cbc, get_derived_key)
//   src/oracledb/impl/thin/messages/auth.pyx (_generate_verifier, _encrypt_passwords)
// Copyright (c) 2021, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Security.Cryptography;
using System.Text;

namespace SharpOra.Internal.Protocol;

/// <summary>Result of the O5LOGON key exchange.</summary>
internal sealed class O5LogonResult
{
    /// <summary>Client half of the session key, hex encoded (AUTH_SESSKEY).</summary>
    public required string EncodedClientKey { get; init; }

    /// <summary>The combined session key used to encrypt the password and verify the server.</summary>
    public required byte[] ComboKey { get; init; }

    /// <summary>Encrypted password, hex encoded (AUTH_PASSWORD).</summary>
    public required string EncodedPassword { get; init; }

    /// <summary>AUTH_PBKDF2_SPEEDY_KEY for 12C verifiers, otherwise null.</summary>
    public string? SpeedyKey { get; init; }

    /// <summary>Encrypted new password (AUTH_NEWPASSWORD) when changing the password.</summary>
    public string? EncodedNewPassword { get; init; }
}

/// <summary>
/// Implements the client side of Oracle's O5LOGON authentication for the 11G
/// (SHA-1) and 12C (PBKDF2/SHA-512) password verifiers.
/// </summary>
internal static class AuthCrypto
{
    /// <summary>
    /// Replaces the source of randomness on the current thread only, so that
    /// unit tests obtain deterministic vectors without affecting the logons
    /// that other tests make at the same time.
    /// </summary>
    [ThreadStatic]
    internal static Func<int, byte[]>? RandomBytesOverride;

    private static byte[] RandomBytes(int count) => RandomBytesOverride?.Invoke(count) ?? RandomNumberGenerator.GetBytes(count);

    public static O5LogonResult GenerateVerifier(
        uint verifierType,
        byte[] password,
        byte[]? newPassword,
        string authVfrDataHex,
        string authSessKeyHex,
        string? pbkdf2VgenCount,
        string? pbkdf2CskSaltHex,
        string? pbkdf2SderCount)
    {
        byte[] verifierData = Convert.FromHexString(authVfrDataHex);
        byte[] passwordHash;
        byte[]? passwordKey = null;
        int keyLength;

        if (verifierType == TnsConst.Verifier12C)
        {
            keyLength = 32;
            int iterations = ParseCount(pbkdf2VgenCount, "AUTH_PBKDF2_VGEN_COUNT");
            byte[] salt = [.. verifierData, .. "AUTH_PBKDF2_SPEEDY_KEY"u8];
            passwordKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, 64);
            byte[] hashInput = [.. passwordKey, .. verifierData];
            passwordHash = SHA512.HashData(hashInput)[..32];
        }
        else if (verifierType == TnsConst.Verifier11G1 || verifierType == TnsConst.Verifier11G2)
        {
            keyLength = 24;
            byte[] hashInput = [.. password, .. verifierData];
            passwordHash = [.. SHA1.HashData(hashInput), 0, 0, 0, 0];
        }
        else
        {
            throw new SharpOraException(
                $"The password verifier type 0x{verifierType:x} is not supported. Only the 11G and 12C verifiers are supported; ask the DBA to reset the password so that an 11G or 12C verifier is generated.",
                SharpOraException.ErrorUnsupportedVerifier);
        }

        // decrypt the server half of the session key and generate the client half
        byte[] sessionKeyPartA = DecryptCbc(passwordHash, Convert.FromHexString(authSessKeyHex));
        byte[] sessionKeyPartB = RandomBytes(sessionKeyPartA.Length);
        byte[] encodedClientKey = EncryptCbc(passwordHash, sessionKeyPartB);

        string clientKeyHex;
        byte[] comboKey;
        if (sessionKeyPartA.Length == 48)
        {
            clientKeyHex = Convert.ToHexString(encodedClientKey)[..96];
            var b = new byte[24];
            for (int i = 16; i < 40; i++)
                b[i - 16] = (byte)(sessionKeyPartA[i] ^ sessionKeyPartB[i]);
            // MD5 is mandated by the protocol here (key mixing for the 11G verifier)
#pragma warning disable CA5351
            byte[] part1 = MD5.HashData(b.AsSpan(0, 16));
            byte[] part2 = MD5.HashData(b.AsSpan(16));
#pragma warning restore CA5351
            comboKey = [.. part1, .. part2];
            comboKey = comboKey[..keyLength];
        }
        else
        {
            clientKeyHex = Convert.ToHexString(encodedClientKey)[..64];
            byte[] salt = Convert.FromHexString(pbkdf2CskSaltHex ?? throw MissingKey("AUTH_PBKDF2_CSK_SALT"));
            int iterations = ParseCount(pbkdf2SderCount, "AUTH_PBKDF2_SDER_COUNT");
            byte[] tempKey = [.. sessionKeyPartB.AsSpan(0, keyLength), .. sessionKeyPartA.AsSpan(0, keyLength)];
            byte[] tempKeyHex = Encoding.ASCII.GetBytes(Convert.ToHexString(tempKey));
            comboKey = Rfc2898DeriveBytes.Pbkdf2(tempKeyHex, salt, iterations, HashAlgorithmName.SHA512, keyLength);
        }

        string? speedyKey = null;
        if (verifierType == TnsConst.Verifier12C)
        {
            byte[] speedySalt = RandomBytes(16);
            byte[] speedy = EncryptCbc(comboKey, [.. speedySalt, .. passwordKey!]);
            speedyKey = Convert.ToHexString(speedy.AsSpan(0, 80));
        }

        byte[] pwSalt = RandomBytes(16);
        string encodedPassword = Convert.ToHexString(EncryptCbc(comboKey, [.. pwSalt, .. password]));
        string? encodedNewPassword = newPassword is null
            ? null
            : Convert.ToHexString(EncryptCbc(comboKey, [.. pwSalt, .. newPassword]));

        return new O5LogonResult
        {
            EncodedClientKey = clientKeyHex,
            ComboKey = comboKey,
            EncodedPassword = encodedPassword,
            SpeedyKey = speedyKey,
            EncodedNewPassword = encodedNewPassword,
        };
    }

    /// <summary>Checks AUTH_SVR_RESPONSE: the decrypted text must contain "SERVER_TO_CLIENT" at offset 16.</summary>
    public static bool VerifyServerResponse(byte[] comboKey, string serverResponseHex)
    {
        byte[] response = DecryptCbc(comboKey, Convert.FromHexString(serverResponseHex));
        return response.Length >= 32 && response.AsSpan(16, 16).SequenceEqual("SERVER_TO_CLIENT"u8);
    }

    private static int ParseCount(string? value, string name)
    {
        if (value is null || !int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int count) || count <= 0)
            throw MissingKey(name);
        return count;
    }

    private static SharpOraException MissingKey(string name) =>
        new($"The server did not send a valid {name} value during authentication.", SharpOraException.ErrorProtocol);

    /// <summary>AES-CBC decryption with a zero IV and no padding removal (as the protocol requires).</summary>
    public static byte[] DecryptCbc(byte[] key, byte[] encrypted)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(encrypted, new byte[16], PaddingMode.None);
    }

    /// <summary>
    /// AES-CBC encryption with a zero IV. The plain text is always padded
    /// PKCS#7-style (a full block is added when already aligned), matching
    /// python-oracledb's encrypt_cbc.
    /// </summary>
    public static byte[] EncryptCbc(byte[] key, byte[] plainText)
    {
        int n = 16 - plainText.Length % 16;
        var padded = new byte[plainText.Length + n];
        plainText.CopyTo(padded, 0);
        for (int i = plainText.Length; i < padded.Length; i++)
            padded[i] = (byte)n;
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(padded, new byte[16], PaddingMode.None);
    }
}
