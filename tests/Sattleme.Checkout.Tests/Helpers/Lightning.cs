using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Sattleme.Checkout.Internal;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>
/// BOLT11 invoices built for tests (node's test/helpers/lightning.ts), so that a test chooses their
/// fields. The signature is 65 zero bytes: nothing verifies it.
/// </summary>
internal static class Lightning
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private static readonly uint[] Generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];

    internal static uint Polymod(IEnumerable<int> values)
    {
        uint chk = 1;
        foreach (var value in values)
        {
            var top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ (uint)value;
            for (var i = 0; i < 5; i++)
            {
                if (((top >> i) & 1) != 0)
                {
                    chk ^= Generator[i];
                }
            }
        }
        return chk;
    }

    internal static List<int> ExpandHrp(string hrp)
    {
        var codes = hrp.Select(c => (int)c).ToList();
        return [.. codes.Select(c => c >> 5), 0, .. codes.Select(c => c & 31)];
    }

    /// <summary>The bech32 (or, with <paramref name="constant"/>, bech32m) string of <paramref name="hrp"/> and <paramref name="words"/>.</summary>
    internal static string EncodeBech32(string hrp, IReadOnlyList<int> words, uint constant = 1)
    {
        var mod = Polymod([.. ExpandHrp(hrp), .. words, 0, 0, 0, 0, 0, 0]) ^ constant;
        var checksum = Enumerable.Range(0, 6).Select(i => (int)((mod >> (5 * (5 - i))) & 31));
        return $"{hrp}1{string.Concat(words.Concat(checksum).Select(w => Charset[w]))}";
    }

    internal static List<int> BytesToWords(ReadOnlySpan<byte> bytes)
    {
        var words = new List<int>();
        var accumulator = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            accumulator = ((accumulator << 8) | b) & 0xffff;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                words.Add((accumulator >> bits) & 31);
            }
        }
        if (bits > 0)
        {
            words.Add((accumulator << (5 - bits)) & 31);
        }
        return words;
    }

    internal static List<int> IntegerWords(long value, int? length = null)
    {
        var words = new List<int>();
        var rest = value;
        do
        {
            words.Insert(0, (int)(rest % 32));
            rest /= 32;
        }
        while (rest > 0);
        while (length is { } wanted && words.Count < wanted)
        {
            words.Insert(0, 0);
        }
        return words;
    }

    private static List<int> Field(int tag, IReadOnlyList<int> data) => [tag, data.Count / 32, data.Count % 32, .. data];

    /// <summary>A 32-byte preimage made of <paramref name="seed"/>, and its payment hash, hex.</summary>
    public static (string Preimage, string PaymentHash) PreimagePair(int seed)
    {
        var preimage = new byte[32];
        Array.Fill(preimage, (byte)(seed & 0xff));
        return (Text.Hex(preimage), Text.Hex(SHA256.HashData(preimage)));
    }

    public static string MetadataHash(string metadata) => Text.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(metadata)));

    private static string AmountPart(BigInteger msat)
    {
        if ((msat % 100_000_000_000).IsZero)
        {
            return (msat / 100_000_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if ((msat % 100_000_000).IsZero)
        {
            return $"{msat / 100_000_000}m";
        }
        if ((msat % 100_000).IsZero)
        {
            return $"{msat / 100_000}u";
        }
        if ((msat % 100).IsZero)
        {
            return $"{msat / 100}n";
        }
        return $"{msat * 10}p";
    }

    /// <summary>A BOLT11 invoice of these fields (more tagged fields after the others: [tag, 5-bit words]).</summary>
    public static string MakeInvoice(
        string paymentHash,
        long timestamp,
        BigInteger? amountMsat = null,
        string network = "bc",
        string? descriptionHash = null,
        long? expirySeconds = null,
        IReadOnlyList<(int Tag, IReadOnlyList<int> Data)>? extra = null)
    {
        var hrp = $"ln{network}{(amountMsat is { } amount ? AmountPart(amount) : "")}";
        var words = new List<int>();
        words.AddRange(IntegerWords(timestamp, 7));
        words.AddRange(Field(1, BytesToWords(Text.FromHex(paymentHash))));
        if (descriptionHash is not null)
        {
            words.AddRange(Field(23, BytesToWords(Text.FromHex(descriptionHash))));
        }
        if (expirySeconds is { } expiry)
        {
            words.AddRange(Field(6, IntegerWords(expiry)));
        }
        foreach (var (tag, data) in extra ?? [])
        {
            words.AddRange(Field(tag, data));
        }
        words.AddRange(Enumerable.Repeat(0, 104));
        return EncodeBech32(hrp, words);
    }
}
