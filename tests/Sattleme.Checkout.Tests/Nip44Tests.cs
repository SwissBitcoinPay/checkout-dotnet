using System;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>NIP-44 v2 against its official vectors (https://github.com/paulmillr/nip44, the app's copy).</summary>
public sealed class Nip44Tests
{
    private static readonly JsonObject Nip44Vectors = Vectors.Read("vectors/nip44/nip44.vectors.json");

    [Fact]
    public void Pads_plaintexts_to_the_specs_lengths()
    {
        foreach (var pair in Nip44Vectors.A("calc_padded_len").Items)
        {
            var values = (JsonArray)pair;
            Assert.Equal((int)JsonRead.Number(values[1])!.Value, Nip44.PaddedLength((int)JsonRead.Number(values[0])!.Value));
        }
    }

    [Fact]
    public void Derives_the_specs_conversation_keys_and_refuses_invalid_ones()
    {
        foreach (JsonObject vector in Nip44Vectors.A("get_conversation_key").Items)
        {
            Assert.Equal(vector.S("conversation_key"), Text.Hex(Nip44.ConversationKey(Vectors.Hex(vector.S("sec1")), vector.S("pub2"))));
        }
        foreach (JsonObject vector in Nip44Vectors.A("invalid_get_conversation_key").Items)
        {
            Assert.ThrowsAny<ArgumentException>(() => Nip44.ConversationKey(Vectors.Hex(vector.S("sec1")), vector.S("pub2")));
        }
    }

    [Fact]
    public void Gives_both_parties_the_same_conversation_key()
    {
        var a = RandomSource.Secure.Bytes(32);
        var b = RandomSource.Secure.Bytes(32);
        Assert.Equal(Text.Hex(Nip44.ConversationKey(a, Secp256k1.PublicKeyOf(b))), Text.Hex(Nip44.ConversationKey(b, Secp256k1.PublicKeyOf(a))));
    }

    [Fact]
    public void Derives_the_specs_message_keys()
    {
        var messageKeys = Nip44Vectors.O("get_message_keys");
        var key = Vectors.Hex(messageKeys.S("conversation_key"));
        foreach (JsonObject expected in messageKeys.A("keys").Items)
        {
            var (chachaKey, chachaNonce, hmacKey) = Nip44.MessageKeys(key, Vectors.Hex(expected.S("nonce")));
            Assert.Equal(expected.S("chacha_key"), Text.Hex(chachaKey));
            Assert.Equal(expected.S("chacha_nonce"), Text.Hex(chachaNonce));
            Assert.Equal(expected.S("hmac_key"), Text.Hex(hmacKey));
        }
    }

    [Fact]
    public void Encrypts_and_decrypts_the_specs_payloads()
    {
        foreach (JsonObject vector in Nip44Vectors.A("encrypt_decrypt").Items)
        {
            var key = Vectors.Hex(vector.S("conversation_key"));
            Assert.Equal(vector.S("payload"), Nip44.EncryptWithNonce(vector.S("plaintext"), key, Vectors.Hex(vector.S("nonce"))));
            Assert.Equal(vector.S("plaintext"), Nip44.Decrypt(vector.S("payload"), key));
        }
    }

    [Fact]
    public void Refuses_the_specs_invalid_payloads_telling_another_version_apart()
    {
        foreach (JsonObject vector in Nip44Vectors.A("invalid_decrypt").Items)
        {
            var error = Record.Exception(() => Nip44.Decrypt(vector.S("payload"), Vectors.Hex(vector.S("conversation_key"))));
            Assert.True(error is FormatException or UnknownNip44VersionException, vector.S("note"));
        }
        Assert.Throws<UnknownNip44VersionException>(() => Nip44.Decrypt("#future", new byte[32]));
    }

    [Fact]
    public void Refuses_a_plaintext_of_no_byte_or_of_more_than_65535()
    {
        Assert.ThrowsAny<ArgumentException>(() => Nip44.Encrypt("", new byte[32], RandomSource.Secure));
        Assert.ThrowsAny<ArgumentException>(() => Nip44.Encrypt(new string('a', 65_536), new byte[32], RandomSource.Secure));
        Assert.Equal(new string('a', 65_535), Nip44.Decrypt(Nip44.Encrypt(new string('a', 65_535), new byte[32], RandomSource.Secure), new byte[32]));
    }

    [Fact]
    public void Keeps_a_plaintexts_leading_byte_order_mark_UTF8_is_decoded_strictly()
    {
        var key = RandomSource.Secure.Bytes(32);
        Assert.Equal("\ufeff{}", Nip44.Decrypt(Nip44.Encrypt("\ufeff{}", key, RandomSource.Secure), key));
    }

    [Fact]
    public void Opens_no_record_whose_plaintext_starts_with_a_byte_order_mark_not_JSON()
    {
        var signer = TestMerchant.Bytes(3);
        var encryptionKey = TestMerchant.Bytes(4);
        var address = string.Concat(System.Linq.Enumerable.Repeat("ab", 32));
        var author = Secp256k1.PublicKeyOf(signer);
        OpenedRecord<Json>? Open(NostrEvent @event) => Records.Open(@event.ToJson(), "t", encryptionKey, address, author, (value, _) => value);
        var sealedRecord = Records.Seal("t", Json.Of(1), signer, encryptionKey, address, 1_791_378_000, RandomSource.Secure);
        Assert.True(Vectors.JsonEquals(Json.Of(1), Open(sealedRecord)!.Value));
        // The same record, its plaintext after a byte order mark, signed by its author.
        var plaintext = ("\ufeff" + new JsonObject().Set("t", "t").Set("v", 1).Write()).PadRight(256, ' ');
        var @event = Events.Sign(1_791_378_000, 30078, [["d", address]], Nip44.Encrypt(plaintext, encryptionKey, RandomSource.Secure), signer, RandomSource.Secure);
        Assert.Null(Open(@event));
    }

    [Fact]
    public void Draws_a_fresh_nonce_each_time()
    {
        var key = RandomSource.Secure.Bytes(32);
        Assert.NotEqual(Nip44.Encrypt("Sunrise Bakery", key, RandomSource.Secure), Nip44.Encrypt("Sunrise Bakery", key, RandomSource.Secure));
    }
}
