using System;
using System.Linq;
using System.Text.Json;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>The integration's secret key (SPEC.md §8), as the app wrote it (vectors/app/app.json).</summary>
public sealed class KeyTests
{
    private static readonly JsonObjectView App = new(Vectors.Read("vectors/app/app.json"));
    private static readonly string Key = App.Value.S("secretKey");
    private static readonly string[] Parts = Key["sattleme_ck_".Length..].Split('.');

    [Fact]
    public void Reads_the_key_the_app_made()
    {
        var parsed = IntegrationKey.Parse(Key);
        var expected = App.Value.O("parsed");
        Assert.Equal(expected.S("team"), parsed.TeamPublicKey);
        Assert.Equal(expected.S("integrationKey"), Text.Hex(parsed.Key));
        Assert.Equal(expected.Strings("relays"), parsed.Relays);
    }

    [Fact]
    public void Keeps_the_key_out_of_strings_JSON_and_the_debugger()
    {
        var parsed = IntegrationKey.Parse(Key);
        var keyHex = App.Value.O("parsed").S("integrationKey");
        Assert.DoesNotContain(Parts[1], parsed.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(keyHex, parsed.ToString(), StringComparison.Ordinal);
        var client = new SattlemeClient(new SattlemeClientOptions { Key = Key });
        foreach (var text in new[] { client.ToString(), JsonSerializer.Serialize(client), new SattlemeClientOptions { Key = Key }.ToString(), JsonSerializer.Serialize(new SattlemeClientOptions { Key = Key }) })
        {
            Assert.DoesNotContain(Parts[1], text, StringComparison.Ordinal);
            Assert.DoesNotContain(keyHex, text, StringComparison.Ordinal);
        }
        Assert.Contains(App.Value.O("parsed").S("team"), client.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Gives_nothing_of_the_key_nor_of_coingeckos_to_the_serializers_an_application_calls()
    {
        // SPEC.md §27: the client, its options and every object holding the key (or a key derived
        // from it, or the CoinGecko key) give nothing of it to System.Text.Json nor to Json.NET,
        // which an application may call on what it logs or returns.
        const string CoinGecko = "CG-secretDemoKey42";
        var keyHex = App.Value.O("parsed").S("integrationKey");
        var options = new SattlemeClientOptions { Key = Key, CoinGeckoApiKey = CoinGecko };
        var client = new SattlemeClient(options);
        var settings = new Newtonsoft.Json.JsonSerializerSettings { ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore };
        foreach (var value in new object[] { client, options })
        {
            foreach (var text in new[]
            {
                JsonSerializer.Serialize(value, value.GetType()),
                JsonSerializer.Serialize<object>(value),
                Newtonsoft.Json.JsonConvert.SerializeObject(value, settings),
            })
            {
                Assert.DoesNotContain(Parts[1], text, StringComparison.Ordinal);
                Assert.DoesNotContain(keyHex, text, StringComparison.Ordinal);
                Assert.DoesNotContain(CoinGecko, text, StringComparison.Ordinal);
            }
        }
        // The options still hold them for the client: it works with them.
        Assert.Contains(App.Value.O("parsed").S("team"), client.ToString(), StringComparison.Ordinal);
    }

    /// <summary><paramref name="part"/> (base64url of UTF-8) with a byte order mark before its text.</summary>
    private static string WithBom(string part) => Base64.ToBase64Url([0xef, 0xbb, 0xbf, .. Base64.FromBase64Url(part)!]);

    public static TheoryData<string, string> Damaged()
    {
        var (team, key, relays) = (Parts[0], Parts[1], Parts[2]);
        return new TheoryData<string, string>
        {
            { "empty", "" },
            { "another prefix", Key.Replace("sattleme_ck_", "sattleme_other_", StringComparison.Ordinal) },
            { "a later format's prefix", Key.Replace("sattleme_ck_", "sattleme_ck2_", StringComparison.Ordinal) },
            { "the prefix sattleme_ without ck_", Key.Replace("sattleme_ck_", "sattleme_", StringComparison.Ordinal) },
            { "no prefix", Key["sattleme_ck_".Length..] },
            { "a link holding its parts", $"https://pay.example/pay#{team}.{key}.{relays}" },
            { "a part missing", $"sattleme_ck_{team}.{key}" },
            { "a part too many", $"{Key}.{relays}" },
            { "a key cut short", Key[..^3] },
            { "a team cut short", $"sattleme_ck_{team[1..]}.{key}.{relays}" },
            { "a key too long", $"sattleme_ck_{team}.{key}AA.{relays}" },
            { "padding", $"sattleme_ck_{team}=.{key}.{relays}" },
            { "standard base64", $"sattleme_ck_+{team[1..]}.{key}.{relays}" },
            { "unused bits set", $"sattleme_ck_{team[..^1]}b.{key}.{relays}" },
            { "no relay", $"sattleme_ck_{team}.{key}." },
            { "a relay that is not one", $"sattleme_ck_{team}.{key}.bG9jYWxob3N0" },
            { "spaces", $" {Key}" },
            // Strict UTF-8 keeps it: "U+FEFF relay…" is no relay's host (SPEC.md §8, step 5).
            { "a relays part starting with a byte order mark", $"sattleme_ck_{team}.{key}.{WithBom(relays)}" },
        };
    }

    [Theory]
    [MemberData(nameof(Damaged))]
    public void Refuses_a_damaged_key_without_the_key_in_the_message(string name, string text)
    {
        var error = Assert.Throws<InvalidKeyException>(() => IntegrationKey.Parse(text));
        Assert.Equal("invalid_key", error.Code);
        Assert.False(error.Retryable, name);
        Assert.DoesNotContain(Parts[1], error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(App.Value.O("parsed").S("integrationKey"), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Parts[1], error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_a_key_at_construction()
    {
        Assert.Throws<InvalidKeyException>(() => new SattlemeClient(new SattlemeClientOptions { Key = "nope" }));
        Assert.Throws<InvalidKeyException>(() => new SattlemeClient(new SattlemeClientOptions { Key = null! }));
    }

    [Fact]
    public void Refuses_no_options() =>
        Assert.Equal("options", Assert.Throws<InvalidOptionException>(() => new SattlemeClient(null!)).Param);

    [Fact]
    public void The_debugger_shows_neither_the_key_nor_the_registry()
    {
        foreach (var type in new[] { typeof(IntegrationKey), typeof(SattlemeClient), typeof(SattlemeClientOptions) })
        {
            var display = type.GetCustomAttributes(typeof(System.Diagnostics.DebuggerDisplayAttribute), false)
                .Cast<System.Diagnostics.DebuggerDisplayAttribute>().Single();
            Assert.Equal("{ToString(),nq}", display.Value);
        }
    }
}

/// <summary>A vector file's root, read once.</summary>
internal sealed class JsonObjectView(JsonObject value)
{
    public JsonObject Value { get; } = value;
}
