using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;
using Links = Sattleme.Checkout.Internal.Checkout;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The merchant's Bitcoin node (SPEC.md §31, "The merchant's Bitcoin node"), end to end against
/// local relays and fakes of breez.tips, of mempool.space and of a node on the merchant's network
/// (REST and WebSocket), as checkout-node's test/bitcoin-node.test.ts and PORTING.md step 5 list:
/// every read of an address and of the chain's height asked of the node and never of mempool.space
/// while it answers; its <c>fallback</c> when it does not; the 60 s after a failure; a check's two
/// reads of one explorer; an invalid <c>bitcoinNode</c> read as none.
/// </summary>
public abstract class BitcoinNodeTest : MerchantTest
{
    private protected const string Origin = "https://pay.example";
    private protected const string Node = "http://192.168.1.10:3006";
    private protected const string NodeWebSocket = "ws://192.168.1.10:3006/api/v1/ws";
    private protected const string InternetNode = "https://mempool.shop.example";
    private protected static readonly string Address = FakeChain.DepositAddress(1);

    public override ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishLot([Address], 90);
        return ValueTask.CompletedTask;
    }

    /// <summary>Publishes the channel (at 100) naming <paramref name="bitcoinNode"/> (null: without the field), served by the fake.</summary>
    private protected void PublishChannel(object? bitcoinNode)
    {
        var extra = new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays, ["checkout"] = new { origin = Origin } };
        if (bitcoinNode is not null)
        {
            extra["bitcoinNode"] = bitcoinNode;
        }
        Merchant.PublishChannel(Merchant.ChannelValue(100, extra), 100);
        Merchant.Chain.Node = JsonRead.String((TestMerchant.JsonOf(bitcoinNode) as JsonObject)?["url"]);
    }

    /// <summary>A client of the merchant, a relay timeout of 1 s (as node's).</summary>
    private protected SattlemeClient NodeClient(Func<ClientSetup, ClientSetup>? change = null) =>
        Client(setup => change is null ? setup with { RelayTimeoutMs = 1000 } : change(setup with { RelayTimeoutMs = 1000 }));

    /// <summary>Above the Lightning address's bounds: an order paid on-chain only.</summary>
    private protected void OnchainOnly() => Merchant.Pay["maxSendable"] = 1_000_000L;

    private protected static Order Sats(string reference, long sats, bool checkout = false) => new() { Ref = reference, Sats = sats, Checkout = checkout };

    /// <summary>What a link's record holds, as its page opens it: its value (the copy of the first relay that holds it).</summary>
    private protected async Task<JsonObject> RecordOfAsync(string url)
    {
        var fragment = Links.ParseFragment(url[url.IndexOf('#', StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        var (address, encryptionKey) = Links.Keys(fragment.LinkKey!);
        JsonObject? Copy() => fragment.Relays!.Select(relay => Merchant.Net.Get(relay).Events.OfType<JsonObject>()
            .FirstOrDefault(value => value.SOrNull("pubkey") == fragment.Author && Records.DTagOf(value) == address)).FirstOrDefault(copy => copy is not null);
        await WaitUntilAsync(() => Copy() is not null);
        var record = (JsonObject)Json.Parse(Nip44.Decrypt(Copy()!.S("content"), encryptionKey))!;
        Assert.Equal("checkout", record.S("t"));
        return record.O("v");
    }

    /// <summary>Which explorer each URL of <paramref name="asked"/> is of: "node" or "mempool" (BlockCypher left out).</summary>
    private protected static List<string> Kinds(IEnumerable<string> asked) =>
        [.. asked.Where(href => !href.StartsWith(Protocol.BlockCypherUrl, StringComparison.Ordinal))
            .Select(href => href.StartsWith($"{Node}/", StringComparison.Ordinal) ? "node" : "mempool")];
}

/// <summary>A node that answers.</summary>
public sealed class BitcoinNodeAnsweringTests : BitcoinNodeTest
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        PublishChannel(new { url = Node, fallback = "mempool", payers = false });
    }

    [Fact]
    public async Task Is_the_only_explorer_asked_the_lease_every_check_paid_at_3_confirmations()
    {
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("N-1", 49_000), Ct);
        Assert.Equal(Address, invoice.OnchainAddress);
        // The lease: whether the address was paid already, of the node.
        Assert.Equal([$"{Node}/api/address/{Address}/txs"], Merchant.Chain.NodeAsked);
        var tx = FakeChain.Payment(FakeChain.Txid("node"), Address, 49_000);
        Merchant.Chain.Add(Address, tx);
        Assert.IsType<PaymentStatus.Unconfirmed>(await client.GetStatusAsync(invoice, Ct));
        Merchant.Chain.Confirm(Address, tx.Txid, Merchant.Chain.Height - 2);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "onchain").Set("received", "49000").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            Json.Parse((await client.GetStatusAsync(invoice, Ct)).ToJson()));
        Assert.Empty(Merchant.Chain.MempoolAsked);
        Assert.Equal([$"{Node}/api/blocks/tip/height", $"{Node}/api/blocks/tip/height"], Merchant.Chain.NodeAsked.Where(href => href.EndsWith("/blocks/tip/height", StringComparison.Ordinal)));
        // Over http, with the User-Agent of every request (SPEC.md §15).
        var calls = Merchant.Http.Calls.Where(call => call.Url.AbsoluteUri.StartsWith($"{Node}/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Equal(("http", Protocol.UserAgent), (call.Url.Scheme, call.Headers["User-Agent"])));
    }

    [Fact]
    public async Task Follows_no_redirect_of_the_node_a_failure_mempool_space_then_asked()
    {
        var invoice = await NodeClient().CreateInvoiceAsync(Sats("N-2", 49_000), Ct);
        var before = Merchant.Chain.MempoolAsked.Count;
        Merchant.Override = url => url.AbsoluteUri.StartsWith($"{Node}/", StringComparison.Ordinal)
            ? new Answer(302, "", Headers: new Dictionary<string, string> { ["Location"] = $"{Protocol.MempoolUrl}/x" })
            : null;
        Assert.IsType<PaymentStatus.Open>(await NodeClient().GetStatusAsync(invoice, Ct));
        // The node's answer was a redirect: the read, both of its requests, of mempool.space.
        Assert.Equal(2, Merchant.Chain.MempoolAsked.Count - before);
        Assert.DoesNotContain(Merchant.Chain.MempoolAsked, href => href == $"{Protocol.MempoolUrl}/x");
    }
}

/// <summary>A node that does not answer, with <c>fallback</c> <c>"mempool"</c>.</summary>
public sealed class BitcoinNodeFallbackMempoolTests : BitcoinNodeTest
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        PublishChannel(new { url = Node, fallback = "mempool", payers = false });
        // A server outside the merchant's network: no answer.
        Merchant.Chain.Down.Add("unreachable");
    }

    [Fact]
    public async Task Reads_mempool_space_instead_and_network_when_both_fail()
    {
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("F-1", 49_000), Ct);
        Assert.Equal(Address, invoice.OnchainAddress);
        var tx = FakeChain.Payment(FakeChain.Txid("fallback"), Address, 49_000, height: Merchant.Chain.Height - 2);
        Merchant.Chain.Add(Address, tx);
        var paid = Assert.IsType<PaymentStatus.Paid>(await client.GetStatusAsync(invoice, Ct));
        Assert.Equal(PaymentMethod.Onchain, paid.Method);
        Merchant.Chain.Down.Add("explorer");
        var error = await Fails<NetworkException>(() => client.GetStatusAsync(invoice, Ct));
        Assert.Contains("Neither the merchant's Bitcoin node nor mempool.space answered", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Asks_the_node_after_mempool_space_for_60_s_once_it_failed_in_the_same_call()
    {
        // Two addresses: the first paid already (skipped), the second leased. The node fails the
        // first's read: the second's is asked of mempool.space first.
        var second = FakeChain.DepositAddress(2);
        Merchant.PublishLot([Address, second], 91);
        Merchant.Chain.Add(Address, FakeChain.Payment(FakeChain.Txid("earlier"), Address, 1000, height: 1));
        var invoice = await NodeClient(setup => setup with { Random = new LotOrder() }).CreateInvoiceAsync(Sats("F-2", 49_000), Ct);
        Assert.Equal(second, invoice.OnchainAddress);
        Assert.Equal(
            [$"node {Address}/txs", $"mempool {Address}/txs", $"mempool {second}/txs"],
            Merchant.Chain.Asked.Select(href => (href.StartsWith(Node, StringComparison.Ordinal) ? "node " : "mempool ") + href.Split("/address/")[1]));
    }

    [Fact]
    public async Task Asks_the_node_first_again_in_a_new_call()
    {
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("F-4", 49_000), Ct);
        Assert.Equal(["node", "mempool"], Kinds(Merchant.Chain.Asked));
        var before = Merchant.Chain.Asked.Count;
        // Failures are of one call alone: the next one asks the node first (its other request
        // stopped once one failed, maybe before it was sent), then mempool.space both.
        Assert.IsType<PaymentStatus.Open>(await client.GetStatusAsync(invoice, Ct));
        var kinds = Kinds(Merchant.Chain.Asked.Skip(before));
        Assert.Equal("node", kinds[0]);
        Assert.Equal(["mempool", "mempool"], kinds.SkipWhile(kind => kind == "node"));
    }

    /// <summary>Random bytes that keep the lot's order (every draw of the shuffle at its highest); the CSPRNG's otherwise.</summary>
    private sealed class LotOrder : RandomNumberGenerator
    {
        public override void GetBytes(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            GetBytes(data.AsSpan());
        }

        public override void GetBytes(Span<byte> data)
        {
            if (data.Length == 4)
            {
                data.Fill(255);
            }
            else
            {
                Fill(data);
            }
        }
    }
}

/// <summary>A node that does not answer, with <c>fallback</c> <c>"none"</c>: never mempool.space.</summary>
public sealed class BitcoinNodeFallbackNoneTests : BitcoinNodeTest
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        PublishChannel(new { url = Node, fallback = "none", payers = false });
        Merchant.Chain.Down.Add("unreachable");
    }

    [Fact]
    public async Task Leases_no_address_network_for_an_order_paid_onchain_only_lightning_only_otherwise()
    {
        OnchainOnly();
        await Fails<NetworkException>(() => NodeClient().CreateInvoiceAsync(Sats("X-1", 2_000_000), Ct));
        Merchant.Pay["maxSendable"] = 100_000_000_000L;
        var invoice = await NodeClient().CreateInvoiceAsync(Sats("X-2", 49_000), Ct);
        Assert.Null(invoice.OnchainAddress);
        Assert.StartsWith("lnbc", invoice.Bolt11, StringComparison.Ordinal);
        Assert.Empty(Merchant.Chain.MempoolAsked);
    }

    [Fact]
    public async Task Is_network_never_expired_however_long_the_node_is_down_then_paid_once_it_answers()
    {
        Merchant.Chain.Down.Remove("unreachable");
        OnchainOnly();
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("X-3", 2_000_000), Ct);
        Assert.Equal(Address, invoice.OnchainAddress);
        Merchant.Chain.Down.Add("unreachable");
        // Paid while the lease ran, which no check saw: BlockCypher tells it in time.
        var tx = FakeChain.Payment(FakeChain.Txid("unseen"), Address, 2_000_000, height: Merchant.Chain.Height - 5);
        Merchant.Chain.Add(Address, tx);
        Merchant.Chain.Received[tx.Txid] = DateTimeOffset.FromUnixTimeSeconds(invoice.CreatedAt + 60).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        // Long after the lease's end, at every check: network, never expired nor final underpaid.
        foreach (var after in new long[] { 3600, 86_400, 30 * 86_400 })
        {
            Merchant.Now = invoice.ExpiresAt + after;
            await Fails<NetworkException>(() => client.GetStatusAsync(invoice, Ct));
        }
        // A new invoice of the order: refused while its earlier one cannot be told.
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("X-3", 2_000_000), Ct));
        Assert.Empty(Merchant.Chain.MempoolAsked);
        Merchant.Chain.Down.Remove("unreachable");
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "onchain").Set("received", "2000000").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            Json.Parse((await client.GetStatusAsync(invoice, Ct)).ToJson()));
        Assert.Empty(Merchant.Chain.MempoolAsked);
    }

    [Fact]
    public async Task Is_network_with_a_node_that_answers_5xx_too()
    {
        Merchant.Chain.Down.Remove("unreachable");
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("X-5", 49_000), Ct);
        Merchant.Chain.Down.Add("node");
        Merchant.Now = invoice.ExpiresAt + 3600;
        await Fails<NetworkException>(() => client.GetStatusAsync(invoice, Ct));
        Assert.Empty(Merchant.Chain.MempoolAsked);
    }
}

/// <summary>One explorer for a check's two reads (SPEC.md §31, step 1).</summary>
public sealed class BitcoinNodeOneExplorerTests : BitcoinNodeTest
{
    [Theory]
    [InlineData("/blocks/tip/height")]
    [InlineData("/txs")]
    public async Task Asks_both_of_mempool_space_when_the_node_fails_either(string failing)
    {
        PublishChannel(new { url = Node, fallback = "mempool", payers = false });
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("O-1", 49_000), Ct);
        // The node gives one of the two, and fails the other.
        var tx = FakeChain.Payment(FakeChain.Txid("one"), Address, 49_000, height: Merchant.Chain.Height - 2);
        Merchant.Chain.Add(Address, tx);
        // The node 10 blocks behind: its height with mempool.space's transactions would leave the
        // payment 1 confirmation deep, unconfirmed.
        Merchant.Chain.NodeHeight = Merchant.Chain.Height - 10;
        Merchant.Override = url => url.AbsoluteUri.StartsWith($"{Node}/", StringComparison.Ordinal) && url.AbsoluteUri.EndsWith(failing, StringComparison.Ordinal)
            ? new Answer(500, "down")
            : null;
        var before = Merchant.Chain.Asked.Count;
        Assert.IsType<PaymentStatus.Paid>(await client.GetStatusAsync(invoice, Ct));
        var asked = Merchant.Chain.Asked.Skip(before).ToList();
        Assert.Contains($"{Protocol.MempoolUrl}/address/{Address}/txs", asked);
        Assert.Contains($"{Protocol.MempoolUrl}/blocks/tip/height", asked);
    }
}

/// <summary>An invalid <c>bitcoinNode</c>: none, the channel still valid.</summary>
public sealed class BitcoinNodeInvalidTests : BitcoinNodeTest
{
    public static TheoryData<string, string> Invalid => new()
    {
        { "http to a public host", """{"url":"http://node.example","fallback":"mempool","payers":false}""" },
        { "a fallback of another spelling", """{"url":"http://192.168.1.10:3006","fallback":"Mempool","payers":false}""" },
        { "payers absent", """{"url":"http://192.168.1.10:3006","fallback":"none"}""" },
        { "payers not a boolean", """{"url":"https://mempool.shop.example","fallback":"none","payers":"true"}""" },
        { "payers true for a local node", """{"url":"http://192.168.1.10:3006","fallback":"none","payers":true}""" },
        { "an IPv4 address in 127.0.0.0/8", """{"url":"http://127.0.0.1:3006","fallback":"none","payers":false}""" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Reads_mempool_space_the_channel_still_valid(string name, string bitcoinNode)
    {
        using var parsed = System.Text.Json.JsonDocument.Parse(bitcoinNode);
        PublishChannel(parsed.RootElement.Clone());
        var invoice = await NodeClient().CreateInvoiceAsync(Sats("I-1", 49_000, checkout: true), Ct);
        Assert.Equal(Address, invoice.OnchainAddress);
        Assert.Empty(Merchant.Chain.NodeAsked);
        Assert.Equal([$"{Protocol.MempoolUrl}/address/{Address}/txs"], Merchant.Chain.MempoolAsked);
        // Nothing asked at the URL the channel names, nor written in the link's record.
        Assert.DoesNotContain(Merchant.Http.Calls, call => !call.Url.AbsoluteUri.StartsWith("https://", StringComparison.Ordinal));
        var record = await RecordOfAsync(invoice.CheckoutUrl!);
        Assert.Equal(2, record.L("version"));
        Assert.False(record.Has("bitcoinNode"));
        Assert.NotNull(name);
    }
}

/// <summary>
/// HTTP to the node (SPEC.md §15, §31): its URL follows its own rule, every other URL the package
/// asks stays an https URL.
/// </summary>
public sealed class BitcoinNodeHttpTests
{
    [Theory]
    [InlineData("http://192.168.1.10:3006/api/blocks/tip/height")]
    [InlineData("http://8.8.8.8/api/blocks/tip/height")]
    [InlineData("ws://192.168.1.10:3006/api/blocks/tip/height")]
    public async Task Asks_no_http_url_but_the_nodes(string url)
    {
        var handler = new FakeHttp(_ => new Answer(200, "970000"));
        var http = new Http(handler, 1000);
        var error = await Assert.ThrowsAsync<NetworkException>(() => http.GetTextAsync(url, TestContext.Current.CancellationToken));
        Assert.Contains("cannot be asked", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<NetworkException>(() => http.GetJsonAsync(url, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Asks_the_node_over_http_through_the_handler_given()
    {
        var handler = new FakeHttp(_ => new Answer(200, "970000"));
        var http = new Http(handler, 1000);
        var answer = await http.GetTextAsync("http://192.168.1.10:3006/api/blocks/tip/height", TestContext.Current.CancellationToken, node: true);
        Assert.Equal((200, "970000"), (answer.Status, answer.Text));
        var call = Assert.Single(handler.Calls);
        Assert.Equal(("http://192.168.1.10:3006/api/blocks/tip/height", Protocol.UserAgent), (call.Url.AbsoluteUri, call.Headers["User-Agent"]));
        // Never another scheme, even for the node.
        await Assert.ThrowsAsync<NetworkException>(() => http.GetTextAsync("ftp://192.168.1.10/api/blocks/tip/height", TestContext.Current.CancellationToken, node: true));
        Assert.Single(handler.Calls);
    }
}

/// <summary>WaitForPaymentAsync's WebSocket: the node's, with its fallback and the 60 s of the call.</summary>
public sealed class BitcoinNodeWebSocketTests : BitcoinNodeTest
{
    /// <summary>The statuses WaitForPaymentAsync gives, as they come.</summary>
    private sealed class Statuses
    {
        private readonly List<PaymentStatus> _all = [];

        public void Add(PaymentStatus status)
        {
            lock (_all)
            {
                _all.Add(status);
            }
        }

        public int Count
        {
            get
            {
                lock (_all)
                {
                    return _all.Count;
                }
            }
        }

        public PaymentStatus? Last
        {
            get
            {
                lock (_all)
                {
                    return _all.Count == 0 ? null : _all[^1];
                }
            }
        }
    }

    private static string Block(long height) => new JsonObject().Set("block", new JsonObject().Set("height", height)).Write();

    [Fact]
    public async Task Is_watched_on_the_nodes_websocket_never_mempool_spaces()
    {
        PublishChannel(new { url = Node, fallback = "mempool", payers = false });
        var node = new FakeExplorerSocket(Merchant.Net, NodeWebSocket);
        var mempool = Merchant.StartExplorerSocket();
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("N-3", 49_000), Ct);
        var statuses = new Statuses();
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 60_000, OnStatus = statuses.Add }, Ct);
        await WaitUntilAsync(() => node.Messages.Count == 2 && statuses.Count > 0);
        ConformanceTests.AssertJson(
            new JsonArray()
                .Add(new JsonObject().Set("action", "want").Set("data", new JsonArray().Add(Json.Of("blocks"))))
                .Add(new JsonObject().Set("track-address", Address)),
            new JsonArray(node.Messages.Select(message => Json.Parse(message)!)));
        // Its handshake carries the User-Agent and offers no compression (SPEC.md §15).
        Assert.All(node.Server.Handshakes, handshake => Assert.Equal(Protocol.UserAgent, handshake.Header("user-agent")));
        Assert.All(node.Server.Handshakes, handshake => Assert.Null(handshake.Header("sec-websocket-extensions")));
        var tx = FakeChain.Payment(FakeChain.Txid("watched"), Address, 49_000, height: Merchant.Chain.Height - 2);
        Merchant.Chain.Add(Address, tx);
        await node.PushAsync(new JsonObject().Set("address-transactions", TestMerchant.JsonOf(new[] { tx })).Write());
        var paid = Assert.IsType<PaymentStatus.Paid>(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(PaymentMethod.Onchain, paid.Method);
        Assert.Equal(0, mempool.Connections);
        Assert.Equal(0, Merchant.Net.ConnectionsOf(Protocol.MempoolWebSocketUrl));
        Assert.Empty(Merchant.Chain.MempoolAsked);
        // Closed once done.
        await WaitUntilAsync(() => node.Server.Clients.Count == 0);
        Assert.Empty(node.Server.Clients);
    }

    [Fact]
    public async Task Goes_to_mempool_spaces_websocket_when_the_nodes_fails_and_is_woken_by_it()
    {
        PublishChannel(new { url = Node, fallback = "mempool", payers = false });
        var mempool = Merchant.StartExplorerSocket();
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("W-1", 49_000), Ct);
        var statuses = new Statuses();
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 60_000, OnStatus = statuses.Add }, Ct);
        // The node's WebSocket refuses the connection: mempool.space's at once.
        await WaitUntilAsync(() => mempool.Messages.Count == 2 && statuses.Count > 0);
        Assert.Equal(1, Merchant.Net.ConnectionsOf(NodeWebSocket));
        var tx = FakeChain.Payment(FakeChain.Txid("socket"), Address, 49_000, height: Merchant.Chain.Height - 2);
        Merchant.Chain.Add(Address, tx);
        await mempool.PushAsync(new JsonObject().Set("address-transactions", TestMerchant.JsonOf(new[] { tx })).Write());
        var paid = Assert.IsType<PaymentStatus.Paid>(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(PaymentMethod.Onchain, paid.Method);
    }

    [Fact]
    public async Task With_fallback_none_is_watched_on_the_nodes_websocket_alone_connected_again_while_it_is_down()
    {
        PublishChannel(new { url = Node, fallback = "none", payers = false });
        var mempool = Merchant.StartExplorerSocket();
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("X-4", 49_000), Ct);
        Merchant.Chain.Down.Add("unreachable");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 250 }, cancellation.Token);
        // No node's WebSocket listens: refused, tried again after 1 s.
        await WaitUntilAsync(() => Merchant.Net.ConnectionsOf(NodeWebSocket) >= 2);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(Merchant.Net.ConnectionsOf(NodeWebSocket) >= 2);
        Assert.Equal(0, mempool.Connections);
        Assert.Equal(0, Merchant.Net.ConnectionsOf(Protocol.MempoolWebSocketUrl));
        Assert.Empty(Merchant.Chain.MempoolAsked);
    }

    [Fact]
    public async Task Asks_the_node_after_mempool_space_within_60_s_in_every_check_of_one_wait()
    {
        PublishChannel(new { url = Node, fallback = "mempool", payers = false });
        var client = NodeClient();
        var invoice = await client.CreateInvoiceAsync(Sats("F-3", 49_000), Ct);
        Merchant.Chain.Down.Add("unreachable");
        var mempool = Merchant.StartExplorerSocket();
        var statuses = new Statuses();
        var mark = Merchant.Chain.Asked.Count;
        List<string> Asked()
        {
            var all = Merchant.Chain.Asked;
            var kinds = Kinds(all.Skip(mark));
            mark = all.Count;
            return kinds;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 60_000, OnStatus = statuses.Add }, cancellation.Token);
        // The first check and the WebSocket start at once, once the channel was read: whichever
        // meets the node's failure first (its REST read, or its WebSocket refused) has the other ask
        // mempool.space first. The first check: the node (its other request stopped once one
        // failed), then mempool.space, or mempool.space alone; the WebSocket: the node's refused
        // then mempool.space's, or mempool.space's alone, connected, which starts a check, of
        // mempool.space first and alone.
        await WaitUntilAsync(() => statuses.Count == 2);
        Assert.Equal(2, statuses.Count);
        Assert.Equal(Enumerable.Repeat("mempool", 4), Asked().SkipWhile(kind => kind == "node"));
        Assert.InRange(Merchant.Net.ConnectionsOf(NodeWebSocket), 0, 1);
        Assert.Equal(1, mempool.Connections);
        // mempool.space failing within the 60 s: the node after it, which answers.
        Merchant.Chain.Down.Add("explorer");
        Merchant.Chain.Down.Remove("unreachable");
        await mempool.PushAsync(Block(Merchant.Chain.Height));
        await WaitUntilAsync(() => statuses.Count == 3);
        var second = Asked();
        Assert.Equal("mempool", second[0]);
        Assert.Equal(["node", "node"], second.SkipWhile(kind => kind == "mempool"));
        Assert.IsType<PaymentStatus.Open>(statuses.Last);
        // 60 s after its failure: the node first again.
        Merchant.Now += 60;
        Merchant.Chain.Down.Remove("explorer");
        await mempool.PushAsync(Block(Merchant.Chain.Height));
        await WaitUntilAsync(() => statuses.Count == 4);
        Assert.Equal(["node", "node"], Asked());
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }
}

/// <summary>The record of a checkout link (SPEC.md §30): the node its page reads, with <c>payers</c> true.</summary>
public sealed class BitcoinNodeCheckoutLinkTests : BitcoinNodeTest
{
    [Fact]
    public async Task Holds_the_nodes_url_and_fallback_never_payers_with_payers_true()
    {
        PublishChannel(new { url = InternetNode, fallback = "none", payers = true, name = "Shop node" });
        Merchant.Chain.Node = InternetNode;
        var invoice = await NodeClient().CreateInvoiceAsync(Sats("L-1", 49_000, checkout: true), Ct);
        Assert.Equal(Address, invoice.OnchainAddress);
        var record = await RecordOfAsync(invoice.CheckoutUrl!);
        Assert.Equal((2, Address), (record.L("version"), record.S("onchainAddress")));
        ConformanceTests.AssertJson(new JsonObject().Set("url", InternetNode).Set("fallback", "none"), record["bitcoinNode"]);
        Assert.Equal(new RecordNodeOf(InternetNode, "none"), RecordNodeOf.Of(Links.ParseValue(record)!.BitcoinNode));
        // The link made again by InvoicePendingException holds it too.
        var pending = await Fails<InvoicePendingException>(() => NodeClient().CreateInvoiceAsync(Sats("L-1", 49_000, checkout: true), Ct));
        Assert.NotNull(pending.CheckoutUrl);
        Assert.NotEqual(invoice.CheckoutUrl, pending.CheckoutUrl);
        ConformanceTests.AssertJson(new JsonObject().Set("url", InternetNode).Set("fallback", "none"), (await RecordOfAsync(pending.CheckoutUrl!))["bitcoinNode"]);
    }

    public static TheoryData<string, string?> NoNode => new()
    {
        { "payers false", """{"url":"https://mempool.shop.example","fallback":"mempool","payers":false}""" },
        { "payers false, a local node", """{"url":"http://192.168.1.10:3006","fallback":"none","payers":false}""" },
        { "no node", null },
    };

    [Theory]
    [MemberData(nameof(NoNode))]
    public async Task Holds_no_node(string name, string? bitcoinNode)
    {
        using var parsed = bitcoinNode is null ? null : System.Text.Json.JsonDocument.Parse(bitcoinNode);
        PublishChannel(parsed?.RootElement.Clone());
        var invoice = await NodeClient().CreateInvoiceAsync(Sats("L-2", 49_000, checkout: true), Ct);
        var record = await RecordOfAsync(invoice.CheckoutUrl!);
        Assert.Equal(2, record.L("version"));
        Assert.False(record.Has("bitcoinNode"));
        Assert.NotNull(name);
    }

    [Fact]
    public async Task Holds_no_node_in_version_1_an_order_without_an_address()
    {
        PublishChannel(new { url = InternetNode, fallback = "mempool", payers = true });
        // Below the on-chain floor: Lightning only.
        var invoice = await NodeClient().CreateInvoiceAsync(Sats("L-3", 999, checkout: true), Ct);
        Assert.Null(invoice.OnchainAddress);
        var record = await RecordOfAsync(invoice.CheckoutUrl!);
        Assert.Equal(1, record.L("version"));
        Assert.False(record.Has("bitcoinNode"));
    }

    /// <summary>A record's node, for comparisons.</summary>
    private sealed record RecordNodeOf(string Url, string Fallback)
    {
        public static RecordNodeOf? Of(Internal.Onchain.RecordNode? node) =>
            node is null ? null : new RecordNodeOf(node.Url, Internal.Onchain.BitcoinNodes.FallbackText(node.Fallback));
    }
}
