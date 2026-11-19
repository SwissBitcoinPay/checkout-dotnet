using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>An invoice the fake breez.tips made, with what pays it.</summary>
internal sealed record MadeInvoice(string Pr, string Verify, string PaymentHash, string Preimage, BigInteger AmountMsat, long Expiry, string? Comment);

/// <summary>
/// A merchant for tests, as the app would set it up (node's test/helpers/merchant.ts): a team, an
/// integration's key, the channel the team publishes on local relays, the registry, and a Lightning
/// address (breez.tips) answered by a fake HTTP that makes real-looking invoices.
/// </summary>
internal sealed class TestMerchant : IAsyncDisposable
{
    public const string LightningAddress = "sattleme02c6047f94@breez.tips";
    public const string PayUrl = "https://breez.tips/.well-known/lnurlp/sattleme02c6047f94";
    public const string Callback = "https://breez.tips/lnurlp/sattleme02c6047f94/invoice";

    public static readonly string Metadata = JsonSerializer.Serialize(new[]
    {
        new[] { "text/identifier", LightningAddress },
        new[] { "text/plain", "Pay to Sunrise Bakery" },
    });

    private readonly object _gate = new();
    private int _seed = 10;

    public TestMerchant()
    {
        Team = Secp256k1.PublicKeyOf(TeamSecret);
        Reader = Secp256k1.PublicKeyOf(ReaderSecret);
        Http = new FakeHttp(url => Route(url));
        Pay = new Dictionary<string, object?>
        {
            ["tag"] = "payRequest",
            ["callback"] = Callback,
            ["minSendable"] = 1000L,
            ["maxSendable"] = 100_000_000_000L,
            ["metadata"] = Metadata,
            ["commentAllowed"] = 255,
        };
    }

    public RelayNet Net { get; } = new();

    public byte[] TeamSecret { get; } = Bytes(1);

    public string Team { get; }

    public byte[] IntegrationKey { get; } = Bytes(2);

    public byte[] RegistryKey { get; } = Bytes(3);

    public byte[] ReaderSecret { get; } = Bytes(4);

    public string Reader { get; }

    public List<string> KeyRelays { get; set; } = ["wss://relay-a.test", "wss://relay-b.test", "wss://relay-c.test"];

    /// <summary>Unix seconds: the clock of the test.</summary>
    public long Now { get; set; } = 1_791_378_000;

    /// <summary>The invoices breez.tips made, by payment hash.</summary>
    public Dictionary<string, MadeInvoice> Invoices { get; } = new(StringComparer.Ordinal);

    /// <summary>Payment hashes paid.</summary>
    public HashSet<string> Paid { get; } = new(StringComparer.Ordinal);

    /// <summary>What breez.tips's pay request says.</summary>
    public Dictionary<string, object?> Pay { get; set; }

    /// <summary>Changes the invoice breez.tips gives (a test of a check).</summary>
    public Func<MadeInvoice, MadeInvoice>? Tamper { get; set; }

    /// <summary>The explorers and BlockCypher.</summary>
    public FakeChain Chain { get; } = new();

    /// <summary>Overrides the answer of a URL.</summary>
    public Func<Uri, Answer?>? Override { get; set; }

    public FakeHttp Http { get; }

    /// <summary>Fixed bytes: tests are reproducible.</summary>
    public static byte[] Bytes(int seed, int length = 32)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)seed);
        return bytes;
    }

    /// <summary>The text of an integration key, as the merchant's app writes it.</summary>
    public static string FormatKey(string team, byte[] key, IReadOnlyList<string> relays) =>
        Protocol.IntegrationKeyPrefix + string.Join('.',
            Base64.ToBase64Url(Text.FromHex(team)),
            Base64.ToBase64Url(key),
            Internal.Relays.EncodeList(relays));

    public string Key => FormatKey(Team, IntegrationKey, KeyRelays);

    /// <summary>The clock of the test, for the client.</summary>
    public TestClock Clock => new(() => Now);

    /// <summary>
    /// A client of this merchant: its HTTP, its relays, its clock; a relay timeout of 5 s, time
    /// enough for a local relay on a busy machine (a test that needs a relay to fail in time says so).
    /// </summary>
    public ClientSetup Setup() => new(Key, Http, Net, Clock) { RelayTimeoutMs = 5000, Logger = new ListLogger() };

    public SattlemeClient Client() => Setup().Build();

    /// <summary>Starts the key's relays (and <paramref name="others"/>).</summary>
    public TestMerchant Start(IEnumerable<string>? others = null, IReadOnlyDictionary<string, RelayBehaviour>? behaviours = null)
    {
        foreach (var url in KeyRelays.Concat(others ?? []).Distinct())
        {
            Net.Add(url, behaviours?.GetValueOrDefault(url) ?? new RelayBehaviour());
        }
        return this;
    }

    public ValueTask DisposeAsync() => Net.DisposeAsync();

    /// <summary>The channel's value, active, as the merchant's app writes it.</summary>
    public Dictionary<string, object?> ChannelValue(long createdAt, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var value = new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["status"] = "active",
            ["name"] = "Shopify store",
            ["role"] = "integration",
            ["profile"] = new Dictionary<string, object?>
            {
                ["businessName"] = "Sunrise Bakery",
                ["lightningAddress"] = LightningAddress,
                ["currency"] = "CHF",
                ["onchain"] = true,
                ["logo"] = null,
            },
            ["registryKey"] = Text.Hex(RegistryKey),
            ["registryReader"] = Reader,
            ["linkOwner"] = string.Concat(Enumerable.Repeat("ab", 32)),
            ["updatedAt"] = createdAt,
        };
        foreach (var (name, extraValue) in extra ?? new Dictionary<string, object?>())
        {
            value[name] = extraValue;
        }
        return value;
    }

    /// <summary>The channel's event, signed by <paramref name="signer"/> (the team by default).</summary>
    internal NostrEvent ChannelEvent(object value, long createdAt, byte[]? signer = null)
    {
        var (address, encryptionKey) = Derive.ChannelKeys(IntegrationKey);
        return Records.Seal("team-channel", JsonOf(value), signer ?? TeamSecret, encryptionKey, address, createdAt, RandomSource.Secure);
    }

    /// <summary>Publishes the channel on <paramref name="relays"/> (the key's by default).</summary>
    internal NostrEvent PublishChannel(object value, long createdAt, IReadOnlyList<string>? relays = null, byte[]? signer = null)
    {
        var @event = ChannelEvent(value, createdAt, signer);
        foreach (var relay in relays ?? KeyRelays)
        {
            Net.Get(relay).Store(@event);
        }
        return @event;
    }

    /// <summary>Publishes the integration's lot of deposit addresses on <paramref name="relays"/>, as the merchant's app does.</summary>
    internal NostrEvent PublishLot(IReadOnlyList<string> addresses, long createdAt, IReadOnlyList<string>? relays = null)
    {
        var @event = Records.Seal(
            "integration-onchain-lot",
            JsonOf(new Dictionary<string, object?> { ["version"] = 1, ["addresses"] = addresses, ["updatedAt"] = createdAt }),
            TeamSecret,
            Derive.ChannelKeys(IntegrationKey).EncryptionKey,
            Derive.LotAddress(IntegrationKey),
            createdAt,
            RandomSource.Secure);
        foreach (var relay in relays ?? KeyRelays)
        {
            Net.Get(relay).Store(@event);
        }
        return @event;
    }

    /// <summary>Starts the explorer's WebSocket (wss://mempool.space/api/v1/ws).</summary>
    public FakeExplorerSocket StartExplorerSocket() => new(Net);

    /// <summary>Marks an invoice paid on breez.tips.</summary>
    public void PayInvoice(string paymentHash)
    {
        lock (_gate)
        {
            Paid.Add(paymentHash);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// <paramref name="value"/> (anonymous objects, dictionaries, lists) as the package's JSON; the
    /// package's JSON as it is (System.Text.Json cannot write a lone surrogate, the package's JSON can).
    /// </summary>
    internal static Json JsonOf(object? value) => value is Json json ? json : Json.Parse(JsonSerializer.Serialize(value, JsonOptions))!;

    private Answer Route(Uri url)
    {
        if (Override?.Invoke(url) is { } overridden)
        {
            return overridden;
        }
        if (Chain.Route(url) is { } onchain)
        {
            return onchain;
        }
        var href = url.AbsoluteUri;
        if (href == PayUrl)
        {
            return Answer.Json(Pay);
        }
        var call = new Call(url, new Dictionary<string, string>());
        if (url.GetLeftPart(UriPartial.Path) == Callback)
        {
            var amount = BigInteger.Parse(call.Query("amount")!, System.Globalization.CultureInfo.InvariantCulture);
            var expiry = long.Parse(call.Query("expiry") ?? "3600", System.Globalization.CultureInfo.InvariantCulture);
            MadeInvoice made;
            lock (_gate)
            {
                var (preimage, paymentHash) = Lightning.PreimagePair(_seed++);
                made = new MadeInvoice(
                    Lightning.MakeInvoice(paymentHash, Now, amount, descriptionHash: Lightning.MetadataHash(Metadata), expirySeconds: expiry),
                    $"https://breez.tips/lnurlp/verify/{paymentHash}",
                    paymentHash,
                    preimage,
                    amount,
                    expiry,
                    call.Query("comment"));
                if (Tamper is not null)
                {
                    made = Tamper(made);
                }
                Invoices[made.PaymentHash] = made;
            }
            return Answer.Json(new { pr = made.Pr, verify = made.Verify, routes = Array.Empty<object>() });
        }
        if (href.StartsWith("https://breez.tips/lnurlp/verify/", StringComparison.Ordinal))
        {
            var hash = url.AbsolutePath.Split('/')[^1];
            lock (_gate)
            {
                if (!Invoices.TryGetValue(hash, out var made))
                {
                    return Answer.Json(new { status = "ERROR", reason = "Not found" });
                }
                var settled = Paid.Contains(hash);
                return Answer.Json(new { status = "OK", settled, preimage = settled ? made.Preimage : null, pr = made.Pr });
            }
        }
        throw new HttpRequestException($"fetch failed: {href}");
    }
}

/// <summary>The clock of a test: the seconds it gives, as a <see cref="TimeProvider"/> (its timers are the system's).</summary>
internal sealed class TestClock(Func<long> seconds) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(seconds());
}

/// <summary>A logger that keeps the warnings it gets.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly List<string> _messages = [];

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

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        lock (_messages)
        {
            _messages.Add(formatter(state, exception));
        }
    }
}

/// <summary>
/// Random bytes from a counter (node's fixedRandom): the same bytes at every run. Not a CSPRNG: for
/// reproducible tests only.
/// </summary>
internal sealed class FixedRandom(string label) : RandomNumberGenerator
{
    private readonly byte[] _label = System.Text.Encoding.UTF8.GetBytes(label);
    private int _counter;

    public override void GetBytes(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        GetBytes(data.AsSpan());
    }

    public override void GetBytes(Span<byte> data)
    {
        for (var filled = 0; filled < data.Length; filled += 32)
        {
            var block = SHA256.HashData([.. _label, (byte)_counter++]);
            block.AsSpan(0, Math.Min(32, data.Length - filled)).CopyTo(data[filled..]);
        }
    }
}

/// <summary>The CSPRNG, counting the times it is asked: what a test says of the client's random bytes.</summary>
internal sealed class CountingRandom : RandomNumberGenerator
{
    private int _calls;

    /// <summary>How many times random bytes were asked.</summary>
    public int Calls => Volatile.Read(ref _calls);

    public override void GetBytes(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        GetBytes(data.AsSpan());
    }

    public override void GetBytes(Span<byte> data)
    {
        Interlocked.Increment(ref _calls);
        Fill(data);
    }
}

/// <summary>What a test client is made of: <c>with</c> changes one option.</summary>
internal sealed record ClientSetup(string Key, HttpMessageHandler HttpHandler, IWebSocketFactory WebSocketFactory, TimeProvider Clock)
{
    public int? RelayTimeoutMs { get; init; }

    public int? HttpTimeoutMs { get; init; }

    public ILogger? Logger { get; init; }

    public IReadOnlyList<RateSource>? RateSources { get; init; }

    public string? CoinGeckoApiKey { get; init; }

    public RandomNumberGenerator? Random { get; init; }

    public SattlemeClient Build() => new(new SattlemeClientOptions
    {
        Key = Key,
        HttpHandler = HttpHandler,
        WebSocketFactory = WebSocketFactory,
        TimeProvider = Clock,
        RelayTimeoutMs = RelayTimeoutMs,
        HttpTimeoutMs = HttpTimeoutMs,
        Logger = Logger,
        RateSources = RateSources,
        CoinGeckoApiKey = CoinGeckoApiKey,
        Random = Random,
    });
}
