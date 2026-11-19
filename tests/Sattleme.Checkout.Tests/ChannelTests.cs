using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>Reading the integration's channel (SPEC.md §14), as node's test/channel.test.ts.</summary>
public sealed class ChannelTests
{
    private static readonly JsonObject App = Vectors.Read("vectors/app/app.json");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Reads the channel of <paramref name="access"/> over a pool of its own, closed once it is done.</summary>
    private static async Task<IntegrationChannel> ReadOnAsync(IntegrationKey access, IWebSocketFactory net, int timeoutMs, ListLogger? logger = null)
    {
        var pool = new RelayPool(net, timeoutMs, RandomSource.Secure, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Ct);
        try
        {
            return await Channels.ReadAsync(pool, access, RandomSource.Secure, new Warnings(logger ?? new ListLogger()), Ct);
        }
        finally
        {
            pool.Close();
        }
    }

    private static Task<IntegrationChannel> ReadAsync(TestMerchant merchant, int timeoutMs = 10_000, ListLogger? logger = null) =>
        ReadOnAsync(IntegrationKey.Parse(merchant.Key), merchant.Net, timeoutMs, logger);

    private static Dictionary<string, object?> Removed(long at) => new() { ["version"] = 1, ["status"] = "removed", ["updatedAt"] = at };

    [Fact]
    public async Task Reads_the_channel_of_the_apps_vectors_with_its_key_alone()
    {
        await using var net = new RelayNet();
        var relay = net.Add("wss://relay.example");
        relay.Store(App.O("channel")["event"]!);
        var channel = await ReadOnAsync(IntegrationKey.Parse(App.S("secretKey")), net, 10_000);
        Assert.False(channel.Removed);
        Assert.Equal("Sunrise Bakery", channel.BusinessName);
        Assert.Equal("sattleme02c6047f94@breez.tips", channel.LightningAddress);
        Assert.Equal(App.O("channel").O("value").O("v").S("registryKey"), channel.RegistryKey);
        Assert.Equal(["wss://relay.example"], channel.Relays);
        var query = Assert.Single(relay.Queries);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("kinds", new JsonArray().Add(Json.Of(30078)))
                .Set("authors", new JsonArray().Add(Json.Of(App.O("parsed").S("team"))))
                .Set("#d", new JsonArray().Add(Json.Of(App.O("derived").S("channelAddress")))),
            query.Json);
    }

    [Fact]
    public async Task Keeps_the_newest_copy_and_ignores_one_signed_by_another_key()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100), 100);
        merchant.PublishChannel(
            merchant.ChannelValue(200, new Dictionary<string, object?>
            {
                ["profile"] = new { businessName = "Old", lightningAddress = "a@b.test", currency = "CHF" },
            }),
            200,
            // On a majority, as the app publishes it: any majority that answers holds it.
            ["wss://relay-a.test", "wss://relay-b.test"]);
        // Newer, but by another author: whoever saw the address could publish there.
        merchant.PublishChannel(merchant.ChannelValue(300, new Dictionary<string, object?> { ["status"] = "removed" }), 300, merchant.KeyRelays, TestMerchant.Bytes(66));
        var channel = await ReadAsync(merchant);
        Assert.Equal("Old", channel.BusinessName);
        Assert.Equal(200, channel.UpdatedAt);
    }

    [Fact]
    public async Task Ignores_a_copy_whose_updated_at_is_not_its_date_or_that_is_damaged()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100), 100);
        merchant.PublishChannel(merchant.ChannelValue(150), 200);
        var relay = merchant.Net.Get("wss://relay-b.test");
        var good = merchant.ChannelEvent(merchant.ChannelValue(300), 300).ToJson();
        var content = good.S("content");
        relay.Store(Copy(good).Set("content", "B" + content[1..]));
        relay.Store(Copy(good).Set("sig", string.Concat(Enumerable.Repeat("00", 64))));
        var channel = await ReadAsync(merchant);
        Assert.Equal(100, channel.UpdatedAt);
    }

    private static JsonObject Copy(JsonObject value) => (JsonObject)Json.Parse(value.Write())!;

    [Fact]
    public async Task Ignores_a_channel_whose_lightning_address_is_on_an_ip_address_or_under_localhost_or_whose_name_holds_a_lone_surrogate()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100), 100);
        var changes = new (long At, string Name, string Value)[]
        {
            (200, "lightningAddress", "shop@10.0.0.1"),
            (201, "lightningAddress", "shop@pay.localhost"),
            (202, "businessName", "Sunrise \ud800"),
        };
        foreach (var (at, name, value) in changes)
        {
            // The package's JSON: a lone surrogate written as its escape, as JSON.stringify writes it.
            var changed = (JsonObject)TestMerchant.JsonOf(merchant.ChannelValue(at));
            changed.O("profile").Set(name, value);
            Assert.Equal(name == "businessName", changed.Write().Contains("\\ud800", StringComparison.Ordinal));
            merchant.PublishChannel(changed, at);
        }
        var channel = await ReadAsync(merchant);
        Assert.Equal(100, channel.UpdatedAt);
    }

    [Fact]
    public async Task Throws_revoked_when_the_integration_was_removed()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100), 100);
        merchant.PublishChannel(Removed(200), 200);
        await Assert.ThrowsAsync<RevokedException>(() => ReadAsync(merchant));
    }

    [Fact]
    public async Task Warns_of_a_newer_format_and_ignores_it()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100), 100);
        merchant.PublishChannel(merchant.ChannelValue(200, new Dictionary<string, object?> { ["version"] = 2 }), 200);
        var logger = new ListLogger();
        var channel = await ReadAsync(merchant, logger: logger);
        Assert.Equal(100, channel.UpdatedAt);
        Assert.Single(logger.Messages);
        Assert.StartsWith("Sattleme.Checkout: ", logger.Messages[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reports_a_channel_of_a_newer_format_alone_as_not_found_with_newer_format()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(200, new Dictionary<string, object?> { ["version"] = 2 }), 200);
        var error = await Assert.ThrowsAsync<ChannelNotFoundException>(() => ReadAsync(merchant));
        Assert.True(error.NewerFormat);
        Assert.Equal("channel_not_found", error.Code);
    }

    [Fact]
    public async Task Follows_the_accounts_relays_where_the_channel_moved_3_times_at_most()
    {
        await using var merchant = new TestMerchant();
        List<string>[] lists =
        [
            merchant.KeyRelays,
            ["wss://second.test"],
            ["wss://third.test", "wss://third-b.test"],
            ["wss://fourth.test"],
            ["wss://fifth.test"],
        ];
        merchant.Start(lists.Skip(1).SelectMany(list => list));
        for (var i = 0; i < lists.Length; i++)
        {
            var next = i + 1 < lists.Length ? lists[i + 1] : lists[i];
            merchant.PublishChannel(
                merchant.ChannelValue(100 + i, new Dictionary<string, object?>
                {
                    ["relays"] = next,
                    ["profile"] = new { businessName = $"List {i}", lightningAddress = TestMerchant.LightningAddress, currency = "CHF" },
                }),
                100 + i,
                lists[i]);
        }
        var channel = await ReadAsync(merchant);
        Assert.Equal("List 3", channel.BusinessName);
        // Read on the fourth list; what it names (where declarations go) is never read.
        Assert.NotEmpty(merchant.Net.Get("wss://fourth.test").Queries);
        Assert.Equal(["wss://fifth.test"], channel.Relays);
        Assert.Equal(0, merchant.Net.ConnectionsOf("wss://fifth.test"));
    }

    [Fact]
    public async Task Sees_a_removal_on_the_list_the_channel_moved_to()
    {
        await using var merchant = new TestMerchant().Start(["wss://new.test"]);
        merchant.PublishChannel(merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = new[] { "wss://new.test" } }), 100);
        merchant.PublishChannel(Removed(200), 200, ["wss://new.test"]);
        await Assert.ThrowsAsync<RevokedException>(() => ReadAsync(merchant));
    }

    [Fact]
    public async Task Keeps_the_channel_read_when_the_list_it_moved_to_does_not_hold_it_yet()
    {
        await using var merchant = new TestMerchant().Start(["wss://new.test"]);
        merchant.PublishChannel(merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = new[] { "wss://new.test" } }), 100);
        var channel = await ReadAsync(merchant);
        Assert.Equal(100, channel.UpdatedAt);
        Assert.Equal(["wss://new.test"], channel.Relays);
    }

    [Fact]
    public async Task Throws_a_network_error_when_the_list_the_channel_moved_to_does_not_answer()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = new[] { "wss://gone.test" } }), 100);
        await Assert.ThrowsAsync<NetworkException>(() => ReadAsync(merchant));
    }

    [Fact]
    public async Task Throws_channel_not_found_when_the_relays_answer_without_it()
    {
        await using var merchant = new TestMerchant().Start();
        var error = await Assert.ThrowsAsync<ChannelNotFoundException>(() => ReadAsync(merchant));
        Assert.False(error.NewerFormat);
    }

    [Fact]
    public async Task Goes_on_once_a_majority_answered_past_a_silent_relay_and_one_asking_to_authenticate()
    {
        await using var merchant = new TestMerchant().Start(null, new Dictionary<string, RelayBehaviour>
        {
            ["wss://relay-a.test"] = new() { Mute = true },
            ["wss://relay-b.test"] = new() { RequireAuth = true },
        });
        merchant.PublishChannel(merchant.ChannelValue(100), 100, ["wss://relay-b.test"]);
        var started = Stopwatch.StartNew();
        // relay-b and relay-c are a majority: the silent relay's 30 s are not waited for.
        var channel = await ReadAsync(merchant, 30_000);
        Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
        Assert.Equal(100, channel.UpdatedAt);
        // A key of this read alone: never the team's nor a sale's.
        var authKey = Assert.Single(merchant.Net.Get("wss://relay-b.test").Authenticated);
        Assert.NotEqual(merchant.Team, authKey);
    }

    [Fact]
    public async Task Closes_a_relay_that_never_completes_the_handshake_without_an_unobserved_error()
    {
        await using var merchant = new TestMerchant().Start();
        var hole = merchant.Net.AddBlackHole("wss://hole.test");
        merchant.PublishChannel(merchant.ChannelValue(100), 100, ["wss://relay-b.test"]);
        var unobserved = new List<Exception>();
        void Listener(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.ToString().Contains("Sattleme.Checkout.Internal", StringComparison.Ordinal))
            {
                lock (unobserved)
                {
                    unobserved.Add(e.Exception);
                }
            }
        }
        TaskScheduler.UnobservedTaskException += Listener;
        try
        {
            IntegrationKey Relays(params string[] list) => IntegrationKey.Parse(TestMerchant.FormatKey(merchant.Team, merchant.IntegrationKey, list));
            // Read on the two others, a majority of three; the hole's connection closed meanwhile.
            var channel = await ReadOnAsync(Relays("wss://hole.test", "wss://relay-b.test", "wss://relay-c.test"), merchant.Net, 3000);
            Assert.Equal(100, channel.UpdatedAt);
            // One of two is no majority: no answer is no absence.
            await Assert.ThrowsAsync<NetworkException>(() => ReadOnAsync(Relays("wss://hole.test", "wss://relay-b.test"), merchant.Net, 3000));
            Assert.Equal(2, hole.Handshakes.Count);
            await MerchantTest.WaitUntilAsync(() => hole.HolesClosed == 2);
            Assert.Equal(2, hole.HolesClosed);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (unobserved)
            {
                Assert.Empty(unobserved);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Listener;
        }
    }

    [Fact]
    public async Task Throws_a_network_error_not_an_absence_when_no_relay_answers()
    {
        await using var merchant = new TestMerchant().Start(null, new Dictionary<string, RelayBehaviour> { ["wss://relay-a.test"] = new() { Mute = true } });
        await merchant.Net.RemoveAsync("wss://relay-b.test");
        await merchant.Net.RemoveAsync("wss://relay-c.test");
        var started = Stopwatch.StartNew();
        await Assert.ThrowsAsync<NetworkException>(() => ReadAsync(merchant, 300));
        // One timeout, never a hang.
        Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Reads_the_merchant_at_every_call_as_json_and_keeps_nothing_open()
    {
        await using var merchant = new TestMerchant().Start();
        merchant.PublishChannel(merchant.ChannelValue(100), 100);
        var client = new SattlemeClient(new SattlemeClientOptions
        {
            Key = merchant.Key,
            HttpHandler = merchant.Http,
            WebSocketFactory = merchant.Net,
            Logger = new ListLogger(),
        });
        var found = await client.GetMerchantAsync(Ct);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("businessName", "Sunrise Bakery")
                .Set("minSats", "1")
                .Set("maxSats", "100000000")
                // No lot of addresses yet: no on-chain payment.
                .Set("onchainAddresses", 0),
            Json.Parse(found.ToJson()));
        Assert.Equal(found.ToJson(), Merchant.FromJson(found.ToJson()).ToJson());
        Assert.Equal(found.ToJson(), System.Text.Json.JsonSerializer.Serialize(found));
        // Nothing kept: a removal stops the very next call.
        merchant.PublishChannel(Removed(200), 200);
        await Assert.ThrowsAsync<RevokedException>(() => client.GetMerchantAsync(Ct));
        Assert.Equal(2, merchant.Net.ConnectionsOf("wss://relay-a.test"));
        await MerchantTest.WaitUntilAsync(() => merchant.KeyRelays.All(url => merchant.Net.Get(url).Server.Clients.Count == 0));
        foreach (var url in merchant.KeyRelays)
        {
            Assert.Empty(merchant.Net.Get(url).Server.Clients);
        }
    }
}
