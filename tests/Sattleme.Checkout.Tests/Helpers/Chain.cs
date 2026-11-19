using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>An input of an Esplora transaction.</summary>
internal sealed class EsploraInput
{
    [JsonPropertyName("txid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Txid { get; set; }

    [JsonPropertyName("vout")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Vout { get; set; }

    [JsonPropertyName("is_coinbase")]
    public bool IsCoinbase { get; set; }
}

/// <summary>An output of an Esplora transaction.</summary>
internal sealed class EsploraOutput
{
    [JsonPropertyName("value")]
    public long Value { get; set; }

    [JsonPropertyName("scriptpubkey_address")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Address { get; set; }
}

/// <summary>The status of an Esplora transaction.</summary>
internal sealed class EsploraStatus
{
    [JsonPropertyName("confirmed")]
    public bool Confirmed { get; set; }

    [JsonPropertyName("block_height")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? BlockHeight { get; set; }
}

/// <summary>A transaction as Esplora writes it.</summary>
internal sealed class EsploraTx
{
    [JsonPropertyName("txid")]
    public required string Txid { get; set; }

    [JsonPropertyName("vin")]
    public required List<EsploraInput> Vin { get; set; }

    [JsonPropertyName("vout")]
    public required List<EsploraOutput> Vout { get; set; }

    [JsonPropertyName("status")]
    public required EsploraStatus Status { get; set; }
}

/// <summary>
/// The blockchain for tests (node's test/helpers/chain.ts): deposit addresses (taproot, bech32m) made
/// from a seed, and fakes of the explorers (mempool.space and the merchant's Bitcoin node, Esplora REST), of
/// BlockCypher and of the explorer's WebSocket (mempool.space's <c>track-address</c>). Never the network.
/// </summary>
internal sealed class FakeChain
{
    private readonly object _gate = new();
    private readonly List<string> _asked = [];

    /// <summary>The chain's height.</summary>
    public long Height { get; set; } = 970_000;

    /// <summary>The transactions of each address, in the explorer's order (newest first).</summary>
    public Dictionary<string, List<EsploraTx>> Txs { get; } = new(StringComparer.Ordinal);

    /// <summary>When BlockCypher received each transaction it knows (RFC 3339).</summary>
    public Dictionary<string, string> Received { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The merchant's Bitcoin node (its URL, as the channel names it), which serves mempool.space's
    /// API at <c>&lt;url&gt;/api</c> and shows the same chain; null without one.
    /// </summary>
    public string? Node { get; set; }

    /// <summary>The node's height, when it is not mempool.space's (a node behind).</summary>
    public long? NodeHeight { get; set; }

    /// <summary>
    /// Services that fail: with HTTP 5xx ("explorer", mempool.space; "node"; "blockcypher"), or
    /// without an answer ("unreachable": the node, from a server outside the merchant's network).
    /// </summary>
    public HashSet<string> Down { get; } = new(StringComparer.Ordinal);

    /// <summary>What was asked, by URL.</summary>
    public IReadOnlyList<string> Asked
    {
        get
        {
            lock (_gate)
            {
                return [.. _asked];
            }
        }
    }

    /// <summary>The deposit address (<c>bc1p…</c>) of a 32-byte program derived from <paramref name="seed"/>.</summary>
    public static string DepositAddress(object seed)
    {
        var program = SHA256.HashData(Encoding.UTF8.GetBytes($"deposit address {seed}"));
        var words = new List<int> { 1 };
        words.AddRange(Lightning.BytesToWords(program));
        return Lightning.EncodeBech32("bc", words, Internal.Lightning.Bech32.Bech32mConstant);
    }

    /// <summary>A txid made from <paramref name="seed"/>.</summary>
    public static string Txid(object seed) => Text.Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"transaction {seed}")));

    /// <summary>A transaction paying <paramref name="address"/> <paramref name="sats"/>, spending <paramref name="coins"/> (<c>&lt;txid&gt;:&lt;vout&gt;</c>), and some change.</summary>
    public static EsploraTx Payment(string id, string address, long sats, IReadOnlyList<string>? coins = null, long? height = null) => new()
    {
        Txid = id,
        Vin = [.. (coins ?? [$"{Txid($"coin of {id}")}:0"]).Select(coin =>
        {
            var parts = coin.Split(':');
            return new EsploraInput { Txid = parts[0], Vout = long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), IsCoinbase = false };
        })],
        Vout =
        [
            new EsploraOutput { Value = sats, Address = address },
            new EsploraOutput { Value = 5000, Address = DepositAddress("change") },
        ],
        Status = height is null ? new EsploraStatus { Confirmed = false } : new EsploraStatus { Confirmed = true, BlockHeight = height },
    };

    /// <summary>Adds <paramref name="tx"/> to the transactions of <paramref name="address"/>, first (the explorer lists the newest first).</summary>
    public void Add(string address, EsploraTx tx)
    {
        lock (_gate)
        {
            var list = Txs.TryGetValue(address, out var known) ? known : [];
            Txs[address] = [tx, .. list];
        }
    }

    /// <summary>Drops <paramref name="id"/> from the mempool (replaced, or dropped).</summary>
    public void Drop(string address, string id)
    {
        lock (_gate)
        {
            Txs[address] = [.. (Txs.TryGetValue(address, out var known) ? known : []).Where(tx => tx.Txid != id)];
        }
    }

    /// <summary>Confirms <paramref name="id"/> at <paramref name="height"/>.</summary>
    public void Confirm(string address, string id, long height)
    {
        lock (_gate)
        {
            foreach (var tx in Txs.TryGetValue(address, out var known) ? known : [])
            {
                if (tx.Txid == id)
                {
                    tx.Status = new EsploraStatus { Confirmed = true, BlockHeight = height };
                }
            }
        }
    }

    /// <summary>The answer to <paramref name="url"/>, or null when it is not an explorer's.</summary>
    public Answer? Route(Uri url)
    {
        var href = url.AbsoluteUri;
        var node = Node is { } nodeUrl && href.StartsWith($"{nodeUrl}/api/", StringComparison.Ordinal);
        if (node || href.StartsWith(Protocol.MempoolUrl + "/", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                _asked.Add(href);
                if (node && Down.Contains("unreachable"))
                {
                    throw new HttpRequestException("fetch failed: no route to the merchant's network");
                }
                if (Down.Contains(node ? "node" : "explorer"))
                {
                    return new Answer(503, "down");
                }
                var path = href[(node ? $"{Node}/api" : Protocol.MempoolUrl).Length..];
                if (path == "/blocks/tip/height")
                {
                    return new Answer(200, (node ? NodeHeight ?? Height : Height).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                if (path.StartsWith("/address/", StringComparison.Ordinal) && path.EndsWith("/txs", StringComparison.Ordinal))
                {
                    var address = path["/address/".Length..^"/txs".Length];
                    return Answer.Json(Txs.TryGetValue(address, out var txs) ? txs : []);
                }
                return new Answer(404, "Not found");
            }
        }
        if (href.StartsWith(Protocol.BlockCypherUrl, StringComparison.Ordinal))
        {
            lock (_gate)
            {
                _asked.Add(href);
                if (Down.Contains("blockcypher"))
                {
                    return Answer.Json(new { error = "down" }, 500);
                }
                var id = url.AbsolutePath.Split('/')[^1];
                return Received.TryGetValue(id, out var received)
                    ? Answer.Json(new { hash = id, received, confirmations = 0 })
                    : Answer.Json(new { error = $"Transaction {id} not found." }, 404);
            }
        }
        return null;
    }

    /// <summary>The URLs of mempool.space asked.</summary>
    public IReadOnlyList<string> MempoolAsked => [.. Asked.Where(href => href.StartsWith($"{Protocol.MempoolUrl}/", StringComparison.Ordinal))];

    /// <summary>The URLs of the node asked.</summary>
    public IReadOnlyList<string> NodeAsked => Node is { } node ? [.. Asked.Where(href => href.StartsWith($"{node}/api/", StringComparison.Ordinal))] : [];

    /// <summary>The URLs of BlockCypher asked.</summary>
    public IReadOnlyList<string> BlockCypherAsked => [.. Asked.Where(href => href.StartsWith(Protocol.BlockCypherUrl, StringComparison.Ordinal))];
}

/// <summary>An explorer's WebSocket for tests (mempool.space's, or a node's): records what each client sends, and pushes what a test says changed.</summary>
internal sealed class FakeExplorerSocket
{
    private readonly List<string> _messages = [];
    private int _connections;

    internal FakeExplorerSocket(RelayNet net, string url = Protocol.MempoolWebSocketUrl)
    {
        Server = net.AddServer(url, async connection =>
        {
            System.Threading.Interlocked.Increment(ref _connections);
            await connection.ReadAllAsync(text =>
            {
                lock (_messages)
                {
                    _messages.Add(text);
                }
                return Task.CompletedTask;
            });
        });
    }

    public WsServer Server { get; }

    /// <summary>What the clients sent, as JSON text.</summary>
    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    public int Connections => System.Threading.Volatile.Read(ref _connections);

    /// <summary>Pushes <paramref name="message"/> (JSON text) to every client.</summary>
    public async Task PushAsync(string message)
    {
        foreach (var client in Server.Clients)
        {
            await client.SendAsync(message);
        }
    }

    /// <summary>Drops every client's connection.</summary>
    public void Drop() => Server.TerminateAll();
}
