using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// CreateInvoiceAsync end to end (node's test/invoice.test.ts): the Lightning address, the invoice's
/// checks, the declaration on a majority of the relays, one order and one invoice at a time,
/// FindInvoicesAsync, the relays' connections and the rate sources by name.
/// </summary>
public sealed class InvoiceTests : MerchantTest
{
    private static Order Sats(string reference, long sats, int? durationSeconds = null, string? note = null) =>
        new() { Ref = reference, Sats = sats, DurationSeconds = durationSeconds, Note = note };

    private static Order Fiat(string reference, string amount, string currency, IReadOnlyList<RateSource>? sources = null, int? durationSeconds = null) =>
        new() { Ref = reference, Fiat = new Price(amount, currency), RateSources = sources, DurationSeconds = durationSeconds };

    private static Dictionary<string, string> Headers(Call call) => call.Headers.ToDictionary(StringComparer.Ordinal);

    // createInvoice

    [Fact]
    public async Task Keeps_the_callbacks_own_query_parameters_and_drops_its_fragment()
    {
        Merchant.Pay["callback"] = $"{TestMerchant.Callback}?k=1#tag";
        await Client().CreateInvoiceAsync(Sats("ORD-1", 1000), Ct);
        var callback = Merchant.Http.Calls.First(call => call.Url.AbsolutePath.EndsWith("/invoice", StringComparison.Ordinal));
        Assert.Equal("", callback.Url.Fragment);
        Assert.Equal(
            new Dictionary<string, string> { ["k"] = "1", ["amount"] = "1000000", ["expiry"] = "900", ["comment"] = "ORD-1" },
            callback.QueryParameters());
    }

    [Fact]
    public async Task Refuses_a_pay_request_whose_callback_is_not_an_https_url()
    {
        foreach (var callback in new[] { "https://10.0.0.1/cb", "https://pay.localhost/cb", "https://user@breez.tips/cb" })
        {
            Merchant.Pay["callback"] = callback;
            await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("ORD-1", 1000), Ct));
        }
        Assert.DoesNotContain(Merchant.Http.Calls, call => call.Url.AbsolutePath.EndsWith("/cb", StringComparison.Ordinal));
    }

    /// <summary>A pay request whose metadata holds a lone surrogate: valid JSON (an escape), a string, but no text (SPEC.md §6).</summary>
    internal const string LoneSurrogatePayRequest =
        $$"""{"tag":"payRequest","callback":"{{TestMerchant.Callback}}","minSendable":1000,"maxSendable":100000000000,"metadata":"[[\"text/plain\",\"Pay \ud800\"]]","commentAllowed":255}""";

    [Fact]
    public async Task Refuses_a_pay_request_whose_metadata_holds_a_lone_surrogate_it_has_no_utf8_to_hash()
    {
        // SPEC.md §16: the description hash is SHA-256 of the metadata's UTF-8, which a lone surrogate
        // does not have: invalid_invoice before the callback is asked, never the platform's encoding
        // error, and never U+FFFD hashed in its place.
        Merchant.Override = url => url.AbsoluteUri == TestMerchant.PayUrl ? Answer.Raw(LoneSurrogatePayRequest) : null;
        await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("ORD-1", 1000), Ct));
        Assert.DoesNotContain(Merchant.Http.Calls, call => call.Url.GetLeftPart(UriPartial.Path) == TestMerchant.Callback);
    }

    [Fact]
    public async Task Fails_with_a_network_error_on_a_callback_whose_host_cannot_be_read()
    {
        // An https URL by its rule (SPEC.md §15), but a punycode label that decodes to nothing.
        Merchant.Pay["callback"] = "https://xn--abc.example/cb";
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("ORD-1", 1000), Ct));
    }

    [Fact]
    public async Task Asks_checks_and_declares_the_invoice_of_an_order_in_sats()
    {
        var invoice = await Client().CreateInvoiceAsync(Sats("ORD-1042", 49_000, note: "Order 1042"), Ct);
        var made = Merchant.Invoices.Values.Single();
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("ref", "ORD-1042")
                .Set("bolt11", made.Pr)
                .Set("paymentHash", made.PaymentHash)
                .Set("verifyUrl", made.Verify)
                // Within the Lightning address's bounds, and no lot of addresses: Lightning only.
                .Set("onchainAddress", Json.Null)
                .Set("paymentUri", $"lightning:{made.Pr}")
                .Set("sats", "49000")
                .Set("fiat", Json.Null)
                .Set("rate", Json.Null)
                .Set("note", "Order 1042")
                .Set("createdAt", Merchant.Now)
                .Set("expiresAt", Merchant.Now + 900)
                // No checkout link was asked.
                .Set("checkoutUrl", Json.Null)
                .Set("redirectUrl", Json.Null),
            Json.Parse(invoice.ToJson()));
        // Its JSON as it is: an integrator stores it with the order.
        Assert.Equal(invoice.ToJson(), Invoice.FromJson(invoice.ToJson()).ToJson());
        Assert.Equal(invoice.ToJson(), System.Text.Json.JsonSerializer.Serialize(invoice));

        var callback = Merchant.Http.Calls.First(call => call.Url.AbsolutePath.EndsWith("/invoice", StringComparison.Ordinal));
        Assert.Equal(
            new Dictionary<string, string> { ["amount"] = "49000000", ["expiry"] = "900", ["comment"] = "Order 1042" },
            callback.QueryParameters());
        // Every request, with the User-Agent every implementation sends (SPEC.md §15).
        await Client().GetStatusAsync(invoice, Ct);
        Assert.True(Merchant.Http.Calls.Count >= 3);
        foreach (var call in Merchant.Http.Calls)
        {
            Assert.Equal(new Dictionary<string, string> { ["Accept"] = "application/json", ["User-Agent"] = "sattleme-Checkout/1" }, Headers(call));
        }

        // Declared on every relay of the account, signed by the order's sale.
        var events = await DeclarationsAsync(3);
        Assert.Equal(3, events.Count);
        var (saleKey, _, author) = Derive.SaleKeys(Merchant.IntegrationKey, "ORD-1042");
        Assert.NotNull(Events.Valid(events[0]));
        Assert.Equal(author, events[0].S("pubkey"));
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("version", 1)
                .Set("invoice", made.Pr)
                .Set("verifyUrl", made.Verify)
                .Set("sale", new JsonObject()
                    .Set("key", Text.Hex(saleKey))
                    .Set("fiat", new JsonObject().Set("minor", 49000).Set("digits", 0).Set("currency", "SAT"))
                    .Set("note", "Order 1042"))
                .Set("taker", Derive.TakerTag(Derive.TakerKey(Merchant.IntegrationKey), author)),
            Owner.OpenAsOwner(events[0], Merchant.RegistryKey, Merchant.ReaderSecret));
    }

    [Fact]
    public async Task Names_the_order_by_its_reference_without_a_note_and_comments_only_as_allowed()
    {
        await Client().CreateInvoiceAsync(Sats("A-1", 100), Ct);
        Merchant.Pay["commentAllowed"] = 2;
        await Client().CreateInvoiceAsync(Sats("A-2", 100, 60), Ct);
        Merchant.Pay.Remove("commentAllowed");
        await Client().CreateInvoiceAsync(Sats("A-3", 100, 3600), Ct);
        Assert.Equal(
            new (string?, long)[] { ("A-1", 900), (null, 60), (null, 3600) },
            Merchant.Invoices.Values.Select(made => (made.Comment, made.Expiry)));
        Assert.Equal("A-1", Owner.OpenAsOwner(Declarations()[0], Merchant.RegistryKey, Merchant.ReaderSecret).O("sale").S("note"));
    }

    /// <summary>Invalid orders (node's, but for what C#'s types already refuse: a number as a reference, a string as sats…).</summary>
    private static readonly (string Param, Func<Order> Order)[] InvalidOrders =
    [
        ("ref", () => new Order { Ref = null!, Sats = 1 }),
        ("ref", () => new Order { Ref = "", Sats = 1 }),
        ("ref", () => new Order { Ref = new string('x', 65), Sats = 1 }),
        ("ref", () => new Order { Ref = "CMD 1", Sats = 1 }),
        ("ref", () => new Order { Ref = "CMD/1", Sats = 1 }),
        ("ref", () => new Order { Ref = "Bestellung-ä", Sats = 1 }),
        ("sats", () => new Order { Ref = "A" }),
        ("sats", () => new Order { Ref = "A", Sats = 1, Fiat = new Price("1", "CHF") }),
        ("sats", () => new Order { Ref = "A", Sats = 0 }),
        ("sats", () => new Order { Ref = "A", Sats = -1 }),
        ("sats", () => new Order { Ref = "A", Sats = 9_007_199_254_740_992 }),
        ("sats", () => new Order { Ref = "A", Sats = 2_100_000_000_000_001 }),
        ("sats", () => new Order { Ref = "A", Sats = long.MaxValue }),
        ("durationSeconds", () => new Order { Ref = "A", Sats = 1, DurationSeconds = 59 }),
        ("durationSeconds", () => new Order { Ref = "A", Sats = 1, DurationSeconds = 3601 }),
        ("durationSeconds", () => new Order { Ref = "A", Sats = 1, DurationSeconds = 0 }),
        ("durationSeconds", () => new Order { Ref = "A", Sats = 1, DurationSeconds = int.MinValue }),
        ("note", () => new Order { Ref = "A", Sats = 1, Note = new string('n', 101) }),
        ("note", () => new Order { Ref = "A", Sats = 1, Note = "line\nbreak" }),
        ("note", () => new Order { Ref = "A", Sats = 1, Note = "lone \ud800 surrogate" }),
        ("fiat", () => new Order { Ref = "A", Fiat = new Price("24.5e0", "CHF") }),
        ("fiat", () => new Order { Ref = "A", Fiat = new Price("24.50", "SAT") }),
        ("fiat", () => new Order { Ref = "A", Fiat = null!, Sats = null }),
        ("rateSource", () => new Order { Ref = "A", Sats = 1, RateSources = [Price("1")] }),
        ("rateSource", () => new Order { Ref = "A", Sats = 1, RateSources = [RateSource.Kraken] }),
        ("rateSource", () => new Order { Ref = "A", Fiat = new Price("1", "CHF"), RateSources = ["bitstamp"] }),
        ("rateSource", () => new Order { Ref = "A", Fiat = new Price("1", "CHF"), RateSources = [] }),
        ("rateSource", () => new Order { Ref = "A", Fiat = new Price("1", "CHF"), RateSources = [null!] }),
        ("rateSource", () => new Order { Ref = "A", Fiat = new Price("1", "CHF"), RateSources = ["kraken", "kraken"] }),
        ("rateSource", () => new Order { Ref = "A", Fiat = new Price("1", "CHF"), RateSources = ["Kraken"] }),
        ("rateSource", () => new Order { Ref = "A", Sats = 1, RateSources = ["kraken", "coingecko"] }),
    ];

    public static TheoryData<int, string> Invalid()
    {
        var rows = new TheoryData<int, string>();
        for (var index = 0; index < InvalidOrders.Length; index++)
        {
            rows.Add(index, InvalidOrders[index].Param);
        }
        return rows;
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Refuses_an_invalid_order_before_any_request(int index, string param)
    {
        var order = InvalidOrders[index].Order();
        var expected = param == "fiat" && order.Fiat is null ? "sats" : param;
        var error = await Fails<InvalidOrderException>(() => Client().CreateInvoiceAsync(order, Ct));
        Assert.Equal(expected, error.Param);
        Assert.Equal("invalid_order", error.Code);
        Assert.False(error.Retryable);
        Assert.Empty(Merchant.Invoices);
        Assert.Empty(Declarations());
        Assert.Empty(Merchant.Http.Calls);
        Assert.All(Merchant.KeyRelays, url => Assert.Equal(0, Merchant.Net.ConnectionsOf(url)));
    }

    [Fact]
    public async Task Refuses_no_order()
    {
        var error = await Fails<InvalidOrderException>(() => Client().CreateInvoiceAsync(null!, Ct));
        Assert.Equal("order", error.Param);
    }

    [Fact]
    public async Task Accepts_the_edges_64_characters_100_for_the_note_60_and_3600_seconds()
    {
        var reference = $"{new string('A', 60)}.:_-";
        await Client().CreateInvoiceAsync(new Order { Ref = reference, Sats = 1, Note = new string('é', 100), DurationSeconds = 60 }, Ct);
        Assert.Equal(3, (await DeclarationsAsync(3)).Count);
        // 100 code points, whatever their UTF-16 units: one emoji is two.
        await Client().CreateInvoiceAsync(new Order { Ref = "B", Sats = 1, Note = string.Concat(Enumerable.Repeat("😀", 100)), DurationSeconds = 3600 }, Ct);
        Assert.Equal(6, (await DeclarationsAsync(6)).Count);
        await Fails<InvalidOrderException>(() =>
            Client().CreateInvoiceAsync(new Order { Ref = "C", Sats = 1, Note = string.Concat(Enumerable.Repeat("😀", 101)) }, Ct));
    }

    [Fact]
    public async Task Keeps_an_amount_within_the_lightning_addresss_bounds_rounded_inwards()
    {
        Merchant.Pay["minSendable"] = 10_001L;
        Merchant.Pay["maxSendable"] = 1_000_999L;
        var client = Client();
        var info = await client.GetMerchantAsync(Ct);
        Assert.Equal("11", info.MinSats);
        Assert.Equal("1000", info.MaxSats);
        var below = await Fails<InvalidOrderException>(() => client.CreateInvoiceAsync(Sats("B-10", 10), Ct));
        Assert.Equal("sats", below.Param);
        // From 1 000 sats on, on-chain only: no address without a lot.
        var above = await Fails<OnchainUnavailableException>(() => client.CreateInvoiceAsync(Sats("B-1001", 1001), Ct));
        Assert.True(above.Retryable);
        Assert.Equal("onchain_unavailable", above.Code);
        await client.CreateInvoiceAsync(Sats("B-11", 11), Ct);
        await client.CreateInvoiceAsync(Sats("B-1000", 1000), Ct);
        Assert.Equal(2, Merchant.Invoices.Count);
    }

    /// <summary>The invoices breez.tips might tamper with, by name.</summary>
    private static readonly string[] TamperedNames =
    [
        "an invoice of another network", "another amount", "no amount", "another merchant's invoice", "a longer expiry",
        "no expiry (3600 s)", "a date 5 minutes off", "a date in the future", "a verify URL in http", "a verify URL on another host",
        "not an invoice",
    ];

    public static TheoryData<int, string> Tampered()
    {
        var rows = new TheoryData<int, string>();
        for (var index = 0; index < TamperedNames.Length; index++)
        {
            rows.Add(index, TamperedNames[index]);
        }
        return rows;
    }

    private MadeInvoice Tamper(int index, MadeInvoice m)
    {
        var description = Lightning.MetadataHash(TestMerchant.Metadata);
        var now = Merchant.Now;
        return index switch
        {
            0 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now, m.AmountMsat, "tb", description, 900) },
            1 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now, m.AmountMsat - 1000, descriptionHash: description, expirySeconds: 900) },
            2 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now, null, descriptionHash: description, expirySeconds: 900) },
            3 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now, m.AmountMsat, descriptionHash: Lightning.MetadataHash("[]"), expirySeconds: 900) },
            4 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now, m.AmountMsat, descriptionHash: description, expirySeconds: 901) },
            5 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now, m.AmountMsat, descriptionHash: description) },
            6 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now - 301, m.AmountMsat, descriptionHash: description, expirySeconds: 900) },
            7 => m with { Pr = Lightning.MakeInvoice(m.PaymentHash, now + 301, m.AmountMsat, descriptionHash: description, expirySeconds: 900) },
            8 => m with { Verify = $"http://breez.tips/lnurlp/verify/{m.PaymentHash}" },
            9 => m with { Verify = $"https://evil.test/verify/{m.PaymentHash}" },
            _ => m with { Pr = "lnbc1nope" },
        };
    }

    [Theory]
    [MemberData(nameof(Tampered))]
    public async Task Refuses_a_tampered_invoice_and_declares_nothing(int index, string name)
    {
        Merchant.Tamper = made => Tamper(index, made);
        var error = await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("C-1", 1000), Ct));
        Assert.Equal("invalid_invoice", error.Code);
        Assert.Empty(Declarations());
        Assert.NotNull(name);
    }

    [Fact]
    public async Task Refuses_an_invoice_dated_within_5_minutes_but_already_over()
    {
        Merchant.Tamper = m => m with
        {
            Pr = Lightning.MakeInvoice(m.PaymentHash, Merchant.Now - 200, m.AmountMsat, descriptionHash: Lightning.MetadataHash(TestMerchant.Metadata), expirySeconds: 60),
        };
        await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("C-3", 1000, 60), Ct));
        Assert.Empty(Declarations());
    }

    [Fact]
    public async Task Refuses_a_valid_invoice_too_large_to_be_declared_as_an_invalid_invoice()
    {
        // 70 unknown fields of 1023 words: some 72 000 characters, more than a NIP-44 plaintext holds.
        Merchant.Tamper = m => m with
        {
            Pr = Lightning.MakeInvoice(m.PaymentHash, Merchant.Now, m.AmountMsat, descriptionHash: Lightning.MetadataHash(TestMerchant.Metadata), expirySeconds: 900,
                extra: [.. Enumerable.Range(0, 70).Select(_ => (31, (IReadOnlyList<int>)new int[1023]))]),
        };
        var error = await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("C-4", 1000), Ct));
        Assert.Contains("too large to be declared", error.Message, StringComparison.Ordinal);
        Assert.Empty(Declarations());
    }

    [Fact]
    public async Task Accepts_an_invoice_dated_within_5_minutes()
    {
        Merchant.Tamper = m => m with
        {
            Pr = Lightning.MakeInvoice(m.PaymentHash, Merchant.Now - 300, m.AmountMsat, descriptionHash: Lightning.MetadataHash(TestMerchant.Metadata), expirySeconds: 899),
        };
        var invoice = await Client().CreateInvoiceAsync(Sats("C-2", 1000), Ct);
        Assert.Equal(Merchant.Now - 300 + 899, invoice.ExpiresAt);
    }

    [Fact]
    public async Task Refuses_an_answer_without_an_invoice_or_the_services_refusal()
    {
        static bool IsCallback(Uri url) => url.AbsolutePath.EndsWith("/invoice", StringComparison.Ordinal);
        Merchant.Override = url => IsCallback(url) ? Answer.Json(new { verify = "https://breez.tips/v" }) : null;
        await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("D-1", 1), Ct));
        Merchant.Override = url => IsCallback(url) ? Answer.Json(new { status = "ERROR", reason = "Amount out of range" }, 400) : null;
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("D-2", 1), Ct));
        Merchant.Override = url => IsCallback(url) ? Answer.Json(new { }, 502) : null;
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("D-3", 1), Ct));
        Assert.Empty(Declarations());
    }

    [Fact]
    public async Task Gives_the_invoice_once_a_majority_of_the_relays_took_its_declaration()
    {
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        await Client().CreateInvoiceAsync(Sats("E-1", 1), Ct);
    }

    [Fact]
    public async Task Gives_no_invoice_without_a_majority_refusals_an_unreachable_relay()
    {
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour { Refuse = "error: internal error" };
        var error = await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("E-2", 1), Ct));
        Assert.True(error.Retryable);
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour();
        await Merchant.Net.RemoveAsync("wss://relay-c.test");
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("E-3", 1), Ct));
    }

    [Fact]
    public async Task Authenticates_to_a_relay_as_the_orders_sale()
    {
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { RequireAuth = true };
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour { RequireAuth = true };
        await Client().CreateInvoiceAsync(Sats("E-4", 1), Ct);
        var sale = Derive.SaleKeys(Merchant.IntegrationKey, "E-4").Author;
        await WaitUntilAsync(() => Merchant.Net.Get("wss://relay-b.test").Events.Any(e => e is JsonObject o && o.SOrNull("pubkey") == sale));
        Assert.Contains(sale, Merchant.Net.Get("wss://relay-b.test").Authenticated);
        Assert.Single(Merchant.Net.Get("wss://relay-b.test").Events, e => e is JsonObject o && o.SOrNull("pubkey") == sale);
    }

    [Fact]
    public async Task Declares_on_the_accounts_relays_the_channel_names()
    {
        var merchant = await NewMerchantAsync(new TestMerchant());
        merchant.Start(["wss://account-a.test", "wss://account-b.test"]);
        merchant.PublishChannel(
            merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = new[] { "wss://account-a.test", "wss://account-b.test" } }),
            100,
            [.. merchant.KeyRelays, "wss://account-a.test", "wss://account-b.test"]);
        await Client().CreateInvoiceAsync(Sats("E-5", 1), Ct);
        await WaitUntilAsync(() => merchant.Net.Get("wss://account-b.test").Events.Count == 2);
        Assert.Equal(2, merchant.Net.Get("wss://account-b.test").Events.Count);
        Assert.Empty(merchant.Net.Get("wss://relay-a.test").Received);
    }

    [Fact]
    public async Task Refuses_once_the_merchant_removed_the_integration()
    {
        Merchant.PublishChannel(new Dictionary<string, object?> { ["version"] = 1, ["status"] = "removed", ["updatedAt"] = 200 }, 200);
        var error = await Fails<RevokedException>(() => Client().CreateInvoiceAsync(Sats("F-1", 1), Ct));
        Assert.Equal("revoked", error.Code);
        Assert.Empty(Merchant.Http.Calls);
    }

    [Fact]
    public async Task Converts_a_price_in_a_currency_at_its_rate_and_declares_the_price()
    {
        var client = Client(setup => setup with { RateSources = [Price("69012")] });
        var invoice = await client.CreateInvoiceAsync(new Order { Ref = "G-1", Fiat = new Price("24.50", "CHF"), Note = "Order 1042" }, Ct);
        Assert.Equal("35502", invoice.Sats);
        ConformanceTests.AssertJson(
            new JsonObject().Set("amount", "24.50").Set("currency", "CHF").Set("minor", "2450").Set("digits", 2),
            Json.Parse(invoice.Fiat!.ToJson()));
        ConformanceTests.AssertJson(
            new JsonObject().Set("source", "custom").Set("currency", "CHF").Set("price", "69012").Set("fetchedAt", Merchant.Now).Set("time", Json.Null),
            Json.Parse(invoice.Rate!.ToJson()));
        Assert.Equal(new BigInteger(35_502_000), Merchant.Invoices.Values.Single().AmountMsat);
        ConformanceTests.AssertJson(
            new JsonObject().Set("minor", 2450).Set("digits", 2).Set("currency", "CHF"),
            Owner.OpenAsOwner(Declarations()[0], Merchant.RegistryKey, Merchant.ReaderSecret).O("sale")["fiat"]);
        // Another source for one invoice.
        var other = await client.CreateInvoiceAsync(Fiat("G-2", "1500", "JPY", [Price("15000000")]), Ct);
        Assert.Equal("10000", other.Sats);
        Assert.Equal("custom", other.Rate?.Source);
        Assert.Equal("15000000", other.Rate?.Price);
    }

    [Fact]
    public async Task Refuses_a_converted_amount_outside_the_bounds()
    {
        Merchant.Pay["minSendable"] = 100_000L;
        var client = Client(setup => setup with { RateSources = [Price("100000")] });
        var error = await Fails<InvalidOrderException>(() => client.CreateInvoiceAsync(Fiat("G-3", "0.05", "CHF"), Ct));
        Assert.Equal("fiat", error.Param);
    }

    // Nothing a call started runs on once it returned.

    /// <summary>Holds the requests <paramref name="held"/> gives true for until their cancellation: what the call does with them.</summary>
    private sealed class HoldingHandler(System.Net.Http.HttpMessageHandler inner, Func<Uri, bool> held) : System.Net.Http.DelegatingHandler(inner)
    {
        private int _held;
        private int _cancelled;

        public int Held => Volatile.Read(ref _held);

        public int Cancelled => Volatile.Read(ref _cancelled);

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (held(request.RequestUri!))
            {
                Interlocked.Increment(ref _held);
                using var registration = cancellationToken.Register(() => Interlocked.Increment(ref _cancelled));
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Stops_and_waits_for_the_rate_when_the_check_of_the_orders_earlier_invoice_fails_first()
    {
        // SPEC.md §4, §13: once a call returned, nothing it started runs on. The rate is asked while
        // the registry is read; when the order's earlier invoice may still be paid, the call fails
        // first: the rate's source is stopped, and has ended once the call returned. Left running, it
        // would fail afterwards, and the client would log it and ask the next source.
        var logger = new ListLogger();
        var client = Client(setup => setup with { Logger = logger });
        await client.CreateInvoiceAsync(Sats("H-9", 1), Ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0, stopped = 0, ended = 0, next = 0;
        var held = RateSource.Custom(async (_, token) =>
        {
            Interlocked.Increment(ref asked);
            try
            {
                await release.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref stopped);
                throw;
            }
            finally
            {
                Interlocked.Increment(ref ended);
            }
            throw new RateException("down");
        });
        var second = RateSource.Custom((_, _) =>
        {
            Interlocked.Increment(ref next);
            return Task.FromResult<RateQuote>("69012");
        });
        await Fails<InvoicePendingException>(() => client.CreateInvoiceAsync(Fiat("H-9", "24.50", "CHF", [held, second]), Ct));
        Assert.Equal((1, 1, 1), (Volatile.Read(ref asked), Volatile.Read(ref stopped), Volatile.Read(ref ended)));
        release.SetResult();
        await Task.Delay(300, Ct);
        Assert.Equal(0, Volatile.Read(ref next));
        Assert.Empty(logger.Messages);
    }

    [Fact]
    public async Task Stops_and_waits_for_the_lightning_addresss_pay_request_when_the_read_of_the_lot_fails_first()
    {
        // SPEC.md §4, §13: GetMerchantAsync asks the Lightning address while it reads the lot. When
        // fewer than a majority answer the lot's read, the call fails first: the pay request is
        // stopped (its handler's token cancelled), and has ended once the call returned.
        var lot = Derive.LotAddress(Merchant.IntegrationKey);
        foreach (var url in Merchant.KeyRelays.Skip(1))
        {
            Merchant.Net.Get(url).Behaviour.MuteQuery = filter => filter.D?.Contains(lot) == true;
        }
        var handler = new HoldingHandler(Merchant.Http, url => url.AbsolutePath.StartsWith("/.well-known/lnurlp/", StringComparison.Ordinal));
        var client = Client(setup => setup with { HttpHandler = handler, RelayTimeoutMs = 1000 });
        await Fails<NetworkException>(() => client.GetMerchantAsync(Ct));
        Assert.Equal((1, 1), (handler.Held, handler.Cancelled));
    }

    // One order, one invoice at a time.

    [Fact]
    public async Task Refuses_a_second_invoice_while_the_first_may_be_paid_then_allows_one()
    {
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("H-1", 1, 60), Ct);
        var pending = await Fails<InvoicePendingException>(() => client.CreateInvoiceAsync(Sats("H-1", 1), Ct));
        Assert.Equal(first.Bolt11, pending.Invoice.Bolt11);
        Assert.Equal(first.ExpiresAt, pending.Invoice.ExpiresAt);
        Assert.Equal("1", pending.Invoice.Sats);
        Assert.Null(pending.Invoice.Fiat);
        Assert.Equal("H-1", pending.Invoice.Note);
        Assert.Equal("invoice_pending", pending.Code);
        // Its end, then the 120 s a late payment may still be reported in.
        Merchant.Now = first.ExpiresAt + 119;
        await Fails<InvoicePendingException>(() => client.CreateInvoiceAsync(Sats("H-1", 1), Ct));
        Merchant.Now = first.ExpiresAt + 120;
        var second = await client.CreateInvoiceAsync(Sats("H-1", 1), Ct);
        Assert.NotEqual(first.Bolt11, second.Bolt11);
        // Another order is another sale.
        await client.CreateInvoiceAsync(Sats("H-2", 1), Ct);
    }

    [Fact]
    public async Task Refuses_a_new_invoice_for_an_order_already_paid()
    {
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("H-3", 1, 60), Ct);
        Merchant.PayInvoice(first.PaymentHash!);
        Merchant.Now = first.ExpiresAt + 600;
        var error = await Fails<OrderPaidException>(() => client.CreateInvoiceAsync(Sats("H-3", 1), Ct));
        Assert.Equal(Merchant.Invoices[first.PaymentHash!].Preimage, error.Preimage);
        Assert.Equal("order_paid", error.Code);
    }

    [Fact]
    public async Task Refuses_a_new_invoice_for_an_order_paid_while_its_invoice_may_still_be_paid_never_handing_it_out_again()
    {
        var client = Client();
        var first = await client.CreateInvoiceAsync(new Order { Ref = "H-4", Sats = 1, Checkout = false }, Ct);
        Merchant.PayInvoice(first.PaymentHash!);
        // Within its time: its payment checked even alone (SPEC.md §21, step 1).
        var error = await Fails<OrderPaidException>(() => client.CreateInvoiceAsync(Sats("H-4", 1), Ct));
        Assert.Equal(first.Bolt11, error.Invoice.Bolt11);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "lightning").Set("preimage", Merchant.Invoices[first.PaymentHash!].Preimage),
            Json.Parse(error.Status.ToJson()));
    }

    [Fact]
    public async Task Gives_the_error_of_the_payment_check_of_the_only_invoice_that_may_still_be_paid()
    {
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("H-5", 1), Ct);
        // Its Lightning address does not answer: it may have been paid.
        Merchant.Override = url => url.AbsoluteUri.StartsWith("https://breez.tips/lnurlp/verify/", StringComparison.Ordinal) ? new Answer(503) : null;
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("H-5", 1), Ct));
        Merchant.Override = null;
        var pending = await Fails<InvoicePendingException>(() => client.CreateInvoiceAsync(Sats("H-5", 1), Ct));
        Assert.Equal(first.Bolt11, pending.Invoice.Bolt11);
    }

    [Fact]
    public async Task Declares_a_pending_invoice_on_a_majority_again_before_handing_it_out()
    {
        var client = Client();
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("H-7", 1), Ct));
        var made = Merchant.Invoices.Values.Single();
        // Only relay-c holds its declaration. relay-a answers reads late: relay-b and relay-c are the
        // majority read, and the declaration found is not handed out while the others refuse it.
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no", QueryDelayMs = 300 };
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("H-7", 1), Ct));
        // Now a majority takes it again: then, and only then, it is handed out.
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { QueryDelayMs = 300 };
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour();
        var pending = await Fails<InvoicePendingException>(() => client.CreateInvoiceAsync(Sats("H-7", 1), Ct));
        Assert.Equal(made.Pr, pending.Invoice.Bolt11);
        var sale = Derive.SaleKeys(Merchant.IntegrationKey, "H-7").Author;
        await WaitUntilAsync(() => Merchant.KeyRelays.All(url => Merchant.Net.Get(url).Events.Any(e => e is JsonObject o && o.SOrNull("pubkey") == sale)));
        foreach (var url in Merchant.KeyRelays)
        {
            Assert.Single(Merchant.Net.Get(url).Events, e => e is JsonObject o && o.SOrNull("pubkey") == sale);
        }
        Assert.Single(Merchant.Invoices);
    }

    [Fact]
    public async Task May_make_another_invoice_when_the_majority_read_lacks_one_never_handed_out()
    {
        var client = Client();
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        // Declared on relay-c alone: "do not show this invoice".
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("H-10", 1), Ct));
        // relay-a and relay-b answer first, without it: a new invoice, declared on a majority.
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour();
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour();
        Merchant.Net.Get("wss://relay-c.test").Behaviour = new RelayBehaviour { QueryDelayMs = 300 };
        var second = await client.CreateInvoiceAsync(Sats("H-10", 1), Ct);
        Assert.Equal(2, Merchant.Invoices.Count);
        Assert.NotEqual(Merchant.Invoices.Values.First(made => made.Pr != second.Bolt11).Pr, second.Bolt11);
        Assert.Contains(Merchant.Invoices.Values, made => made.Pr == second.Bolt11);
    }

    [Fact]
    public async Task Refuses_a_new_invoice_for_a_paid_order_even_when_another_check_gets_no_answer()
    {
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("H-8", 1, 60), Ct);
        Merchant.Now = first.ExpiresAt + 120;
        var second = await client.CreateInvoiceAsync(Sats("H-8", 1, 60), Ct);
        Merchant.PayInvoice(second.PaymentHash!);
        Merchant.Now = second.ExpiresAt + 600;
        Merchant.Override = url => url.AbsolutePath.EndsWith(first.PaymentHash!, StringComparison.Ordinal) ? Answer.Json(new { }, 502) : null;
        var error = await Fails<OrderPaidException>(() => client.CreateInvoiceAsync(Sats("H-8", 1), Ct));
        Assert.Equal(second.Bolt11, error.Invoice.Bolt11);
        // Unpaid, one check without an answer: retry later.
        var other = await client.CreateInvoiceAsync(Sats("H-9", 1, 60), Ct);
        Merchant.Now = other.ExpiresAt + 120;
        Merchant.Override = url => url.AbsolutePath.EndsWith(other.PaymentHash!, StringComparison.Ordinal) ? Answer.Json(new { }, 502) : null;
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("H-9", 1), Ct));
    }

    [Fact]
    public async Task Makes_one_invoice_when_two_calls_for_one_order_race()
    {
        var client = Client();
        var calls = new[] { client.CreateInvoiceAsync(Sats("H-4", 1), Ct), client.CreateInvoiceAsync(Sats("H-4", 1), Ct) };
        try
        {
            await Task.WhenAll(calls);
        }
        catch (SattlemeException)
        {
            // One of the two, below.
        }
        Assert.Equal(new[] { "Faulted", "RanToCompletion" }, calls.Select(call => call.Status.ToString()).Order(StringComparer.Ordinal));
        Assert.IsType<InvoicePendingException>(calls.Single(call => call.IsFaulted).Exception!.InnerException);
        Assert.Single(Merchant.Invoices);
    }

    [Fact]
    public async Task Finds_the_invoices_declared_for_an_order_and_needs_a_majority_to()
    {
        var client = Client(setup => setup with { RateSources = [Price("69012")] });
        var first = await client.CreateInvoiceAsync(Fiat("H-5", "24.50", "CHF", durationSeconds: 60), Ct);
        Merchant.Now = first.ExpiresAt + 120;
        var second = await client.CreateInvoiceAsync(Sats("H-5", 7), Ct);
        var found = await client.FindInvoicesAsync("H-5", Ct);
        Assert.Equal([first.Bolt11, second.Bolt11], found.Select(invoice => invoice.Bolt11));
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("ref", "H-5")
                .Set("bolt11", first.Bolt11!)
                .Set("paymentHash", first.PaymentHash!)
                .Set("verifyUrl", first.VerifyUrl!)
                .Set("onchainAddress", Json.Null)
                .Set("paymentUri", $"lightning:{first.Bolt11}")
                .Set("sats", "35502")
                .Set("fiat", new JsonObject().Set("amount", "24.50").Set("currency", "CHF").Set("minor", "2450").Set("digits", 2))
                .Set("note", "H-5")
                .Set("createdAt", first.CreatedAt)
                .Set("expiresAt", first.ExpiresAt)
                .Set("declaredAt", first.CreatedAt),
            Json.Parse(found[0].ToJson()));
        Assert.Equal("7", found[1].Sats);
        Assert.Null(found[1].Fiat);
        Assert.Empty(await client.FindInvoicesAsync("H-6", Ct));
        await Merchant.Net.RemoveAsync("wss://relay-a.test");
        await Merchant.Net.RemoveAsync("wss://relay-b.test");
        await Fails<NetworkException>(() => client.FindInvoicesAsync("H-5", Ct));
    }

    [Fact]
    public async Task Finds_no_invoice_of_an_invalid_reference()
    {
        var error = await Fails<InvalidOrderException>(() => Client().FindInvoicesAsync("CMD 1", Ct));
        Assert.Equal("ref", error.Param);
        Assert.All(Merchant.KeyRelays, url => Assert.Equal(0, Merchant.Net.ConnectionsOf(url)));
    }

    // Relays: one connection each per call, a majority waited for.

    [Fact]
    public async Task Makes_an_invoice_over_one_connection_per_relay_earlier_invoices_read_included()
    {
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("R-1", 1, 60), Ct);
        Assert.Equal(new Dictionary<string, int> { ["wss://relay-a.test"] = 1, ["wss://relay-b.test"] = 1, ["wss://relay-c.test"] = 1 },
            Merchant.Net.Connections.ToDictionary(StringComparer.Ordinal));
        Merchant.Now = first.ExpiresAt + 120;
        // The channel, the order's declarations page after page, the new declaration: one connection.
        await client.CreateInvoiceAsync(Sats("R-1", 1, 60), Ct);
        Assert.Equal(new Dictionary<string, int> { ["wss://relay-a.test"] = 2, ["wss://relay-b.test"] = 2, ["wss://relay-c.test"] = 2 },
            Merchant.Net.Connections.ToDictionary(StringComparer.Ordinal));
        await WaitUntilAsync(() => Merchant.KeyRelays.All(url => Merchant.Net.Get(url).Server.Clients.Count == 0));
        foreach (var url in Merchant.KeyRelays)
        {
            var relay = Merchant.Net.Get(url);
            // Every subscription closed once read (or dropped: a relay past the majority), and every
            // connection once the call is done. A relay past the majority may have been asked none.
            Assert.Empty(relay.Subscriptions.Except(relay.ClosedSubscriptions, StringComparer.Ordinal));
            Assert.Empty(relay.Server.Clients);
        }
        // A majority read every request of the calls: their subscriptions.
        Assert.True(Merchant.KeyRelays.Count(url => Merchant.Net.Get(url).Subscriptions.Count > 0) >= 2);
    }

    [Theory]
    [InlineData("mute")]
    [InlineData("blackhole")]
    public async Task Is_not_slowed_by_a_relay_that_never_answers(string kind)
    {
        if (kind == "mute")
        {
            Merchant.Net.Get("wss://relay-c.test").Behaviour = new RelayBehaviour { Mute = true };
        }
        else
        {
            await Merchant.Net.RemoveAsync("wss://relay-c.test");
            Merchant.Net.AddBlackHole("wss://relay-c.test");
        }
        // The silent relay's 30 s are never waited for, whatever the load of the machine.
        var client = Client(setup => setup with { RelayTimeoutMs = 30_000 });
        var started = Stopwatch.StartNew();
        await client.CreateInvoiceAsync(Sats("R-2", 1), Ct);
        Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
        Assert.Single(await client.FindInvoicesAsync("R-2", Ct));
        Assert.True(started.ElapsedMilliseconds < 20_000, $"{started.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Stops_when_its_cancellation_is_requested_and_closes_its_connections()
    {
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour { QueryDelayMs = 30_000 };
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(100);
        var started = Stopwatch.StartNew();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Client(setup => setup with { RelayTimeoutMs = 60_000 }).CreateInvoiceAsync(Sats("R-3", 1), cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        // At once: the relays answer in 30 s, the timeout 60 s.
        Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
        // The relays see each connection close a moment later (a busy machine: a few seconds).
        await WaitUntilAsync(() => Merchant.KeyRelays.Sum(url => Merchant.Net.Get(url).Server.Clients.Count) == 0);
        foreach (var url in Merchant.KeyRelays)
        {
            Assert.Empty(Merchant.Net.Get(url).Server.Clients);
        }
        Assert.Empty(Merchant.Invoices);
    }

    [Fact]
    public async Task Is_cancelled_before_any_request_by_a_token_already_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().CreateInvoiceAsync(Sats("R-4", 1), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().GetMerchantAsync(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().FindInvoicesAsync("R-4", cancellation.Token));
        Assert.Empty(Merchant.Http.Calls);
        Assert.Empty(Merchant.Invoices);
    }

    // Rates by name.

    [Fact]
    public async Task Takes_a_source_by_its_name_coingecko_with_its_demo_key()
    {
        Merchant.Override = url => url.Host switch
        {
            "api.coingecko.com" => Answer.Json(new { bitcoin = new { chf = 69012, last_updated_at = Merchant.Now - 30 } }),
            "api.kraken.com" => Answer.Json(new { error = Array.Empty<string>(), result = new { XBTCHF = new { c = new[] { "70000.0", "0.1" } } } }),
            _ => null,
        };
        var client = Client(setup => setup with { RateSources = [RateSource.CoinGecko], CoinGeckoApiKey = "demo-key" });
        var invoice = await client.CreateInvoiceAsync(Fiat("S-1", "24.50", "CHF"), Ct);
        Assert.Equal("35502", invoice.Sats);
        Assert.Equal("coingecko", invoice.Rate?.Source);
        Assert.Equal("69012", invoice.Rate?.Price);
        var call = Merchant.Http.Calls.First(c => c.Url.Host == "api.coingecko.com");
        Assert.Equal("demo-key", call.Headers["x-cg-demo-api-key"]);
        var other = await client.CreateInvoiceAsync(Fiat("S-2", "7", "CHF", ["kraken"]), Ct);
        Assert.Equal("kraken", other.Rate?.Source);
        Assert.Equal("70000", other.Rate?.Price);
        // The key goes to CoinGecko alone.
        Assert.All(Merchant.Http.Calls.Where(c => c.Url.Host != "api.coingecko.com"), c => Assert.False(c.Headers.ContainsKey("x-cg-demo-api-key")));
    }

    [Fact]
    public void Refuses_an_unknown_source_when_the_client_is_made()
    {
        IReadOnlyList<RateSource>[] lists = [["bitstamp"], [], ["kraken", "kraken"], ["kraken", "bitstamp"], [null!], ["KRAKEN"]];
        foreach (var sources in lists)
        {
            var error = Assert.Throws<InvalidOptionException>(() => Client(setup => setup with { RateSources = sources }));
            Assert.Equal("rateSource", error.Param);
        }
        foreach (var key in new[] { "", "demo key", "clé", "\tkey" })
        {
            var error = Assert.Throws<InvalidOptionException>(() => Client(setup => setup with { CoinGeckoApiKey = key }));
            Assert.Equal("coingeckoApiKey", error.Param);
            Assert.DoesNotContain(key.Length > 0 ? key : "\u0000", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Without_rate_sources_asks_the_default_list_in_order_until_one_gives_a_price()
    {
        Merchant.Override = url => url.Host switch
        {
            "api.coingecko.com" => Answer.Json(new { status = new { error_code = 429 } }, 429),
            "mempool.space" => Answer.Json(new { time = Merchant.Now - 10, CHF = 69012 }),
            _ => null,
        };
        var logger = new ListLogger();
        var client = Client(setup => setup with { Logger = logger });
        var invoice = await client.CreateInvoiceAsync(Fiat("D-1", "24.50", "CHF"), Ct);
        Assert.Equal("35502", invoice.Sats);
        Assert.Equal("mempool", invoice.Rate?.Source);
        Assert.Equal("69012", invoice.Rate?.Price);
        var asked = Merchant.Http.Calls.Select(c => c.Url.Host).Where(host => !host.EndsWith("breez.tips", StringComparison.Ordinal));
        Assert.Equal(["api.coingecko.com", "mempool.space"], asked);
        // No key given: CoinGecko is asked without one.
        Assert.False(Merchant.Http.Calls.First(c => c.Url.Host == "api.coingecko.com").Headers.ContainsKey("x-cg-demo-api-key"));
        Assert.Equal(["Sattleme.Checkout: Rate source coingecko failed (network): coingecko answered HTTP 429; trying mempool"], logger.Messages);
    }

    [Fact]
    public async Task Asks_an_orders_list_in_its_order_and_only_that_list()
    {
        Merchant.Override = url => url.Host switch
        {
            "api.kraken.com" => Answer.Json(new { error = new[] { "EQuery:Unknown asset pair" } }),
            "api.coinbase.com" => Answer.Json(new { data = new { currency = "BTC", rates = new { CHF = "69012.00" } } }),
            _ => null,
        };
        var client = Client(setup => setup with { RateSources = [RateSource.CoinGecko] });
        var invoice = await client.CreateInvoiceAsync(Fiat("D-2", "24.50", "CHF", ["kraken", "coinbase"]), Ct);
        Assert.Equal("coinbase", invoice.Rate?.Source);
        Assert.Equal("69012", invoice.Rate?.Price);
        var hosts = Merchant.Http.Calls.Select(c => c.Url.Host).ToList();
        Assert.Contains("api.kraken.com", hosts);
        Assert.DoesNotContain("api.coingecko.com", hosts);
    }

    [Fact]
    public async Task Gives_the_last_network_or_rate_error_when_no_source_of_the_list_has_a_price()
    {
        Merchant.Override = url => url.Host switch
        {
            "api.kraken.com" => Answer.Json(new { error = new[] { "EQuery:Unknown asset pair" } }),
            "api.coinbase.com" => Answer.Json(new { }, 503),
            _ => null,
        };
        var client = Client();
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Fiat("D-3", "1", "CHF", ["coinbase", "kraken"]), Ct));
        // Only sources without the currency: unsupported_currency, naming them.
        var error = await Fails<UnsupportedCurrencyException>(() => client.CreateInvoiceAsync(Fiat("D-4", "1", "THB", ["kraken", "mempool"]), Ct));
        Assert.Equal("None of kraken, mempool has a price in THB", error.Message);
        Assert.Equal("THB", error.Currency);
        Assert.Empty(Merchant.Invoices);
    }

    [Fact]
    public async Task Puts_an_orders_pending_invoice_before_a_failing_rate_source()
    {
        await Client(setup => setup with { RateSources = [Price("69012")] }).CreateInvoiceAsync(Fiat("S-3", "1", "CHF"), Ct);
        var failing = Client(setup => setup with
        {
            RateSources = [RateSource.Custom((_, _) => Task.FromException<RateQuote>(new NetworkException("down")))],
        });
        await Fails<InvoicePendingException>(() => failing.CreateInvoiceAsync(Fiat("S-3", "1", "CHF"), Ct));
        await Fails<NetworkException>(() => failing.CreateInvoiceAsync(Fiat("S-4", "1", "CHF"), Ct));
        Assert.Single(Merchant.Invoices);
    }
}
