using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;
using Links = Sattleme.Checkout.Internal.Checkout;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// bitcoin-nodes.json (SPEC.md §31, "The merchant's Bitcoin node"; SPEC.md §30, "The record") through
/// the package's own functions, as PORTING.md says: its <c>urls</c> through the check of a node URL
/// and the URLs the node is read at, its <c>channels</c> through the reading of the channel, its
/// <c>reads</c> through the function that decides which explorers a read asks, and in what order,
/// its <c>writes</c> through the making of a checkout link's record, and its <c>records</c> through
/// the reading of a record, as a page reads it. End to end: BitcoinNodeTests.
/// </summary>
public sealed class BitcoinNodeVectorTests
{
    private const string File = "vectors/bitcoin-nodes.json";

    public static TheoryData<int, string> Urls => Vectors.Cases(File, "urls");

    [Theory]
    [MemberData(nameof(Urls))]
    public void A_node_url_and_where_the_node_is_read(int index, string name)
    {
        var vector = Vectors.Case(File, index, "urls");
        var url = NodeUrl.Parse(vector.S("url"));
        if (vector["expected"] is not JsonObject expected)
        {
            Assert.Null(url);
        }
        else
        {
            Assert.NotNull(url);
            Assert.Equal((vector.S("url"), expected.S("rest"), expected.S("webSocket")), (url.Url, url.Rest, url.WebSocket));
        }
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Channels => Vectors.Cases(File, "channels");

    /// <summary>
    /// An otherwise valid channel (the test merchant's, as its app writes it) whose
    /// <c>bitcoinNode</c> is the case's <c>value</c>, absent when the case has none, read by
    /// IntegrationChannel.Parse: valid either way, with the node the case expects, or none.
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public void The_channels_bitcoin_node(int index, string name)
    {
        var vector = Vectors.Case(File, index, "channels");
        var value = (JsonObject)TestMerchant.JsonOf(new TestMerchant().ChannelValue(100));
        Assert.False(value.Has("bitcoinNode"));
        if (vector.Has("value"))
        {
            value.Set("bitcoinNode", vector["value"]!);
        }
        var channel = IntegrationChannel.Parse(value, 100);
        Assert.NotNull(channel);
        Assert.False(channel.Removed);
        Assert.Equal("Sunrise Bakery", channel.BusinessName);
        if (vector["expected"] is not JsonObject expected)
        {
            Assert.Null(channel.BitcoinNode);
        }
        else
        {
            Assert.NotNull(channel.BitcoinNode);
            Assert.Equal(
                (expected.S("url"), expected.S("fallback"), JsonRead.Boolean(expected["payers"])),
                (channel.BitcoinNode.Url, BitcoinNodes.FallbackText(channel.BitcoinNode.Fallback), (bool?)channel.BitcoinNode.Payers));
        }
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Reads => Vectors.Cases(File, "reads");

    /// <summary>
    /// One read of the explorer (a REST read, the two reads of a check's step 1, or a WebSocket's
    /// connection: each goes through CallExplorer): which explorers it asks, in order
    /// (CallExplorer.ToAsk), then the read itself (CallExplorer.ReadAsync) over a node and
    /// mempool.space that answer or fail as the case says, the node having failed a read 1 s before
    /// in the same call when <c>failedRecently</c> (60 s later, it is asked first again).
    /// </summary>
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task One_read_of_the_explorer(int index, string name)
    {
        var vector = Vectors.Case(File, index, "reads");
        var node = vector["node"] as JsonObject;
        var expected = vector.O("expected");
        var fallback = node is null ? (NodeFallback?)null : node.S("fallback") == "mempool" ? NodeFallback.Mempool : NodeFallback.None;
        var failedRecently = node is not null && JsonRead.IsTrue(node["failedRecently"]);
        // The explorers it may ask, in order: those the case asks first, the next only after a failure.
        var order = CallExplorer.ToAsk(fallback, failedRecently).Select(NameOf).ToList();
        Assert.Equal(expected.Strings("asked"), order.Take(expected.Strings("asked").Count));
        if (expected.S("result") == "network")
        {
            Assert.Equal(order, expected.Strings("asked"));
        }

        long now = 1_791_378_000_000;
        var failures = new NodeFailures();
        const string Url = "http://192.168.1.10:3006";
        if (failedRecently)
        {
            failures.Failed(Url, now - 1000);
        }
        var explorer = new CallExplorer(fallback is { } f ? new BitcoinNode(Url, f, false) : null, failures, () => now);
        var asked = new List<string>();
        string result;
        try
        {
            result = await explorer.ReadAsync((source, _) =>
            {
                var explorerName = NameOf(source.Name);
                asked.Add(explorerName);
                Assert.Equal(source.Name == ExplorerName.Node ? $"{Url}/api" : Protocol.MempoolUrl, source.Rest);
                var answers = source.Name == ExplorerName.Node ? JsonRead.IsTrue(node!["answers"]) : JsonRead.IsTrue(vector["mempoolAnswers"]);
                return answers ? Task.FromResult(explorerName) : throw new NetworkException($"{explorerName} failed");
            }, TestContext.Current.CancellationToken);
        }
        catch (NetworkException)
        {
            result = "network";
        }
        Assert.Equal(expected.Strings("asked"), asked);
        Assert.Equal(expected.S("result"), result);
        // A node that failed this read is asked after mempool.space by the next one, for 60 s.
        if (fallback == NodeFallback.Mempool)
        {
            var failedNow = asked.Contains("node") && !JsonRead.IsTrue(node!["answers"]);
            var recently = failedNow || failedRecently;
            Assert.Equal(recently ? ExplorerName.Mempool : ExplorerName.Node, explorer.Sources()[0].Name);
            // Less than 60 s after this read's failure, still; at 60 s, the node first again.
            now += 59_999;
            Assert.Equal(failedNow ? ExplorerName.Mempool : ExplorerName.Node, explorer.Sources()[0].Name);
            now += 1;
            Assert.Equal(ExplorerName.Node, explorer.Sources()[0].Name);
        }
        Assert.NotNull(name);
    }

    private static string NameOf(ExplorerName name) => name == ExplorerName.Node ? "node" : "mempool";

    public static TheoryData<int, string> Records => Vectors.Cases(File, "records");

    /// <summary>A checkout link's record, as the page reads it (Checkout.ParseValue): valid every time, with the node the page reads, or none (mempool.space).</summary>
    [Theory]
    [MemberData(nameof(Records))]
    public void The_node_a_checkout_links_page_reads(int index, string name)
    {
        var vector = Vectors.Case(File, index, "records");
        var record = Links.ParseValue(vector["value"]);
        Assert.NotNull(record);
        AssertNode(vector["expected"], record.BitcoinNode);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Writes => Vectors.Cases(File, "writes");

    /// <summary>
    /// The record createInvoice writes for a checkout link (Checkout.Value) from the channel's
    /// <c>bitcoinNode</c> it read (BitcoinNodes.Of, then BitcoinNodes.RecordNodeFor, as the client
    /// passes it with an address): version 2 with an address, else version 1; its <c>bitcoinNode</c>
    /// the case's, or absent. Read back as the page reads it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Writes))]
    public void The_node_a_checkout_links_record_holds(int index, string name)
    {
        var vector = Vectors.Case(File, index, "writes");
        var template = Vectors.Case(File, 0, "records").O("value");
        var withAddress = JsonRead.IsTrue(vector["address"]);
        var node = BitcoinNodes.Of(vector["channel"]);
        var address = withAddress ? template.S("onchainAddress") : null;
        var value = Links.Value(new CheckoutValueInput(
            template.S("businessName"),
            withAddress ? null : V1Invoice.S("invoice"),
            withAddress ? null : V1Invoice.S("verifyUrl"),
            address,
            withAddress ? template.L("sats") : 21,
            template.L("createdAt"),
            template.L("expiresAt"),
            null,
            template.S("note"),
            template.S("redirectUrl"),
            null,
            address is null ? null : BitcoinNodes.RecordNodeFor(node)));
        Assert.Equal(withAddress ? 2 : 1, value.L("version"));
        if (vector["expected"] is null || JsonRead.IsNull(vector["expected"]))
        {
            Assert.False(value.Has("bitcoinNode"));
        }
        else
        {
            ConformanceTests.AssertJson(vector["expected"], value["bitcoinNode"]);
            // Never payers: url and fallback alone.
            Assert.Equal(["url", "fallback"], ((JsonObject)value["bitcoinNode"]!).Names);
        }
        var read = Links.ParseValue(value);
        Assert.NotNull(read);
        AssertNode(vector["expected"], read.BitcoinNode);
        Assert.NotNull(name);
    }

    /// <summary>A version 1 record of checkout-links.json, for its invoice and verify URL.</summary>
    private static JsonObject V1Invoice => Vectors.Read("vectors/checkout-links.json").A("records").Items.Cast<JsonObject>()
        .First(c => c["value"] is JsonObject v && JsonRead.IsNumber(v["version"], 1) && c["expected"] is JsonObject).O("value");

    private static void AssertNode(Json? expected, RecordNode? node)
    {
        if (expected is not JsonObject e)
        {
            Assert.Null(node);
            return;
        }
        Assert.NotNull(node);
        Assert.Equal((e.S("url"), e.S("fallback")), (node.Url, BitcoinNodes.FallbackText(node.Fallback)));
    }
}
