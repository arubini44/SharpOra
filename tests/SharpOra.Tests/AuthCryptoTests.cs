using System.Text;
using SharpOra.Internal.Protocol;

namespace SharpOra.Tests;

/// <summary>
/// Golden vectors produced with python-oracledb's own crypto primitives
/// (encrypt_cbc, decrypt_cbc, get_derived_key from oracledb.thin_impl),
/// following AuthMessage._generate_verifier step by step with fixed random bytes.
/// </summary>
[Collection(nameof(AuthCryptoTests))] // AuthCrypto.RandomBytes is static
public class AuthCryptoTests
{
    private static O5LogonResult Run(uint verifierType, string password, string vfr, string sessKey, string? vgen, string? cskSalt, string? sder, string[] random)
    {
        var queue = new Queue<byte[]>(random.Select(Convert.FromHexString));
        var previous = AuthCrypto.RandomBytes;
        AuthCrypto.RandomBytes = n =>
        {
            var bytes = queue.Dequeue();
            Assert.Equal(n, bytes.Length);
            return bytes;
        };
        try
        {
            return AuthCrypto.GenerateVerifier(verifierType, Encoding.UTF8.GetBytes(password), null, vfr, sessKey, vgen, cskSalt, sder);
        }
        finally
        {
            AuthCrypto.RandomBytes = previous;
        }
    }

    [Fact]
    public void Verifier_11G()
    {
        var r = Run(TnsConst.Verifier11G2, "tiger",
            "1F262D343B424950575E656C737A8188",
            "D000E1DD062322BCA640EC06AA0C86C6B196191687D93C0B8E02A849A0AA93A37C0EC919C63C683F4CF0362E96872A9F",
            null, null, null,
            ["7C838A91989FA6ADB4BBC2C9D0D7DEE5ECF3FA01080F161D242B323940474E555C636A71787F868D949BA2A9B0B7BEC5", "BAC1C8CFD6DDE4EBF2F900070E151C23"]);
        Assert.Equal("7FDAD4A1EEEECA432CE76DB97AC9132A774AEE954D6041A3F93428BABDB7EFE9946CDC48CDB1031929FF79EF95A0772F", r.EncodedClientKey);
        Assert.Equal("0EFE89000B4DEEB0BF886D54E0EB8C078E8E8DD0DADB9249", Convert.ToHexString(r.ComboKey));
        Assert.Equal("F003619E8C61EA92EA256B0566B62EAA952C3015797EA4E5F882A081FA55267F", r.EncodedPassword);
        Assert.Null(r.SpeedyKey);
        Assert.True(AuthCrypto.VerifyServerResponse(r.ComboKey, "71C872B8C2A9DBA6F15B258E281C0A74B8A7713E5AA2EE5C83D0C538CAC9B59E"));
    }

    [Fact]
    public void Verifier_12C()
    {
        var r = Run(TnsConst.Verifier12C, "Secr3tè!",
            "1F262D343B424950575E656C737A8188",
            "C99E3B84BA1AF44D53C0CCD487A34DB8D8DC5C1A9EF3C0B5E0A91BB020E54816",
            "4096", "3E454C535A61686F767D848B9299A0A7", "3",
            ["7C838A91989FA6ADB4BBC2C9D0D7DEE5ECF3FA01080F161D242B323940474E55", "9BA2A9B0B7BEC5CCD3DAE1E8EFF6FD04", "BAC1C8CFD6DDE4EBF2F900070E151C23"]);
        Assert.Equal("571B83497F127E2F0BCA63D92FFF0D55951C27DCDD6C0A54FEDB34F825AE2D36", r.EncodedClientKey);
        Assert.Equal("A93E9D4D2CD262473A83EFDC317AD7B3D84038117BE7C7F4426281BE43F4AF6F", Convert.ToHexString(r.ComboKey));
        Assert.Equal("C0780BFD66D72E067F2123C3303D17ECAD116B6D3ABFF250B9A46AE275A564A0", r.EncodedPassword);
        Assert.Equal("8CEBB6BD486CE67C1CBF05A0B2752E45FF23F9053BEC1B207DC01358B9B87E0CE099953E8A089B456485BEA0FC1931CEE1EADF1E7A1C34EEF6837A9199B2BEB3DF483BD0394DD0110523E4DF6442E220", r.SpeedyKey);
        Assert.True(AuthCrypto.VerifyServerResponse(r.ComboKey, "F1FB15A45BBD0FC4ED765EF3E019998838A636EAC2B582AE1260EAA2C036A2EB"));
    }

    [Fact]
    public void Wrong_server_response_is_rejected()
    {
        var key = new byte[24];
        Assert.False(AuthCrypto.VerifyServerResponse(key, new string('0', 64)));
    }

    [Fact]
    public void Unsupported_verifier_throws_clear_error()
    {
        var e = Assert.Throws<SharpOraException>(() => AuthCrypto.GenerateVerifier(0x939, [1], null, "00", "00", null, null, null));
        Assert.Contains("verifier", e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EncryptCbc_always_pads()
    {
        var key = new byte[16];
        Assert.Equal(32, AuthCrypto.EncryptCbc(key, new byte[16]).Length);
        Assert.Equal(16, AuthCrypto.EncryptCbc(key, new byte[15]).Length);
    }
}
