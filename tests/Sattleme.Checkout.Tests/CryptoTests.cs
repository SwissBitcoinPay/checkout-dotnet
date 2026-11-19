using System;
using System.IO;
using System.Linq;
using System.Text;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// ChaCha20 (RFC 8439), written here since .NET has it only inside ChaCha20-Poly1305, against the
/// RFC's test vectors (§2.3.2, §2.4.2, Appendix A.2 #1 and #3). NIP-44's official vectors check it
/// too (Nip44Tests).
/// </summary>
public sealed class ChaCha20Tests
{
    private static readonly byte[] SequentialKey = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    [Fact]
    public void Gives_the_block_of_rfc_8439_section_2_3_2()
    {
        var block = ChaCha20.Xor(SequentialKey, Vectors.Hex("000000090000004a00000000"), new byte[64], counter: 1);
        Assert.Equal(
            "10f1e7e4d13b5915500fdd1fa32071c4c7d1f4c733c068030422aa9ac3d46c4ed2826446079faa0914c2d705d98b02a2b5129cd1de164eb9cbd083e8a2503c4e",
            Text.Hex(block));
    }

    [Fact]
    public void Encrypts_the_sunscreen_text_of_rfc_8439_section_2_4_2()
    {
        var plaintext = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
        var ciphertext = ChaCha20.Xor(SequentialKey, Vectors.Hex("000000000000004a00000000"), plaintext, counter: 1);
        Assert.Equal(
            "6e2e359a2568f98041ba0728dd0d6981e97e7aec1d4360c20a27afccfd9fae0bf91b65c5524733ab8f593dabcd62b3571639d624e65152ab8f530c359f0861d8"
            + "07ca0dbf500d6a6156a38e088a22b65e52bc514d16ccf806818ce91ab77937365af90bbf74a35be6b40b8eedf2785e42874d",
            Text.Hex(ciphertext));
        // Its own inverse.
        Assert.Equal(plaintext, ChaCha20.Xor(SequentialKey, Vectors.Hex("000000000000004a00000000"), ciphertext, counter: 1));
    }

    [Fact]
    public void Gives_the_keystreams_of_rfc_8439_appendix_a_2()
    {
        Assert.Equal(
            "76b8e0ada0f13d90405d6ae55386bd28bdd219b8a08ded1aa836efcc8b770dc7da41597c5157488d7724e03fb8d84a376a43b8f41518a11cc387b669b2ee6586",
            Text.Hex(ChaCha20.Xor(new byte[32], new byte[12], new byte[64])));
        var jabberwocky = Encoding.ASCII.GetBytes(
            "'Twas brillig, and the slithy toves\nDid gyre and gimble in the wabe:\nAll mimsy were the borogoves,\nAnd the mome raths outgrabe.");
        Assert.Equal(
            "62e6347f95ed87a45ffae7426f27a1df5fb69110044c0d73118effa95b01e5cf166d3df2d721caf9b21e5fb14c616871fd84c54f9d65b283196c7fe4f60553eb"
            + "f39c6402c42234e32a356b3e764312a61a5532055716ead6962568f87d3f3f7704c6a8d1bcd1bf4d50d6154b6da731b187b58dfd728afa36757a797ac188d1",
            Text.Hex(ChaCha20.Xor(Vectors.Hex("1c9240a5eb55d38af333888604f6b5f0473917c1402b80099dca5cbc207075c0"), Vectors.Hex("000000000000000000000002"), jabberwocky, counter: 42)));
    }

    [Fact]
    public void Refuses_a_key_or_a_nonce_of_another_length()
    {
        Assert.Throws<ArgumentException>(() => ChaCha20.Xor(new byte[31], new byte[12], new byte[1]));
        Assert.Throws<ArgumentException>(() => ChaCha20.Xor(new byte[32], new byte[8], new byte[1]));
    }
}

/// <summary>HKDF-SHA256 (RFC 5869) and HMAC-SHA256, as the derivations use them: RFC 5869's test case 1.</summary>
public sealed class HkdfTests
{
    [Fact]
    public void Gives_the_keys_of_rfc_5869_test_case_1()
    {
        var prk = Hashes.HkdfExtract(Vectors.Hex(string.Concat(Enumerable.Repeat("0b", 22))), Vectors.Hex("000102030405060708090a0b0c"));
        Assert.Equal("077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5", Text.Hex(prk));
        Assert.Equal(
            "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865",
            Text.Hex(Hashes.HkdfExpand(prk, Vectors.Hex("f0f1f2f3f4f5f6f7f8f9"), 42)));
    }

    [Fact]
    public void Compares_macs_in_constant_time_and_by_length_first()
    {
        Assert.True(Hashes.FixedTimeEquals([1, 2, 3], [1, 2, 3]));
        Assert.False(Hashes.FixedTimeEquals([1, 2, 3], [1, 2, 4]));
        Assert.False(Hashes.FixedTimeEquals([1, 2, 3], [1, 2]));
    }
}

/// <summary>
/// BIP-340 Schnorr signatures through NBitcoin.Secp256k1, against the BIP's own test vectors
/// (Vectors/bip340/test-vectors.csv: github.com/bitcoin/bips, bip-0340, commit
/// 93f161194fbaed12c44f5e2a0c1d4f2b1b317cb0, BSD-2-Clause OR MIT OR CC0-1.0, its LICENSE beside
/// it). The vectors of messages of other lengths than 32 bytes (15 to 18) are left out: an event's
/// id, the only message the package signs or verifies, is 32 bytes.
/// </summary>
public sealed class Bip340Tests
{
    private static readonly string[][] Rows = [.. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Vectors", "bip340", "test-vectors.csv"))
        .Skip(1)
        .Where(line => line.Length > 0)
        .Select(line => line.Split(','))];

    public static TheoryData<int, string> Cases()
    {
        var rows = new TheoryData<int, string>();
        foreach (var row in Rows.Where(row => row[4].Length == 64))
        {
            rows.Add(int.Parse(row[0], System.Globalization.CultureInfo.InvariantCulture), row.Length > 7 ? row[7] : "");
        }
        return rows;
    }

    [Fact]
    public void Reads_every_vector_of_the_file()
    {
        Assert.Equal(19, Rows.Length);
        Assert.Equal(15, Cases().Count);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Signs_and_verifies_as_bip_340_says(int index, string comment)
    {
        var row = Rows.Single(r => r[0] == index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var (secret, publicKey, aux, message, signature, valid) = (row[1], row[2].ToLowerInvariant(), row[3], row[4].ToLowerInvariant(), row[5].ToLowerInvariant(), row[6] == "TRUE");
        if (secret.Length > 0)
        {
            Assert.Equal(publicKey, Secp256k1.PublicKeyOf(Vectors.Hex(secret.ToLowerInvariant())));
            Assert.Equal(signature, Text.Hex(Secp256k1.Sign(Vectors.Hex(message), Vectors.Hex(secret.ToLowerInvariant()), Vectors.Hex(aux.ToLowerInvariant()))));
        }
        Assert.Equal(valid, Secp256k1.Verify(signature, message, publicKey));
        Assert.NotNull(comment);
    }

    [Fact]
    public void Tells_public_and_secret_keys()
    {
        // Vector 5's public key is not on the curve.
        Assert.False(Secp256k1.IsPublicKey(Rows[5][2].ToLowerInvariant()));
        Assert.True(Secp256k1.IsPublicKey(Rows[0][2].ToLowerInvariant()));
        Assert.False(Secp256k1.IsPublicKey(Rows[0][2]));
        Assert.False(Secp256k1.IsSecretKey(new byte[32]));
        Assert.False(Secp256k1.IsSecretKey(Vectors.Hex("fffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364141")));
        Assert.True(Secp256k1.IsSecretKey(Vectors.Hex("fffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364140")));
        Assert.Throws<ArgumentException>(() => Secp256k1.PublicKeyOf(new byte[32]));
    }
}
