using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;
using Links = Sattleme.Checkout.Internal.Checkout;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// What the tolerance tests share (node's test/tolerance.test.ts): the merchant's tolerance of
/// on-chain underpayments (SPEC.md §31, "The merchant's tolerance", "Acceptance records"), its lot,
/// the order's records as the merchant's app and a checkout link's page read them.
/// </summary>
public abstract class ToleranceTest : MerchantTest
{
    private protected const string Origin = "https://pay.example";
    private protected static readonly string AddressOne = FakeChain.DepositAddress(1);

    /// <summary>5 %: of 49 000 sats, 2 450 may be missing, 46 550 pay the order.</summary>
    private protected const int Tolerance = 500;
    private protected const long Sats = 49_000;
    private protected const long Least = 46_550;

    private protected readonly ListLogger Logger = new();
    private SattlemeClient? _client;

    private protected SattlemeClient TheClient => _client ??= Client(setup => setup with { Logger = Logger, RelayTimeoutMs = RelayTimeoutMs });

    /// <summary>The client's relay timeout: the merchant's, 5 s, unless a test class says.</summary>
    private protected virtual int RelayTimeoutMs => 5000;

    public override ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishLot([AddressOne], 90);
        return ValueTask.CompletedTask;
    }

    /// <summary>Publishes the channel with <paramref name="tolerance"/> (absent: no <c>onchainTolerance</c>), dated <paramref name="createdAt"/>.</summary>
    private protected void PublishChannel(bool present, object? tolerance, long createdAt)
    {
        var extra = new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays, ["checkout"] = new { origin = Origin } };
        if (present)
        {
            extra["onchainTolerance"] = tolerance;
        }
        Merchant.PublishChannel(Merchant.ChannelValue(createdAt, extra), createdAt);
    }

    private protected List<JsonObject> Held(string? relay = null) => [.. Merchant.Net.Get(relay ?? Merchant.KeyRelays[0]).Events.OfType<JsonObject>()];

    private protected Sale SaleOfRef(string reference) =>
        Derive.SaleOf(Merchant.IntegrationKey, Registry.Of(Text.Hex(Merchant.RegistryKey), Merchant.Reader), reference);

    /// <summary>The inside of the sale of <paramref name="reference"/>'s lease the first relay holds.</summary>
    private protected JsonObject LeaseInside(string reference)
    {
        var sale = SaleOfRef(reference);
        var leases = new List<OpenedLease>();
        foreach (var @event in Held())
        {
            try
            {
                if (Leases.OpenSaleLease(@event, sale) is { Kind: SaleLeaseKind.Lease, Lease: { } lease })
                {
                    leases.Add(lease);
                }
            }
            catch (NewerRecordException)
            {
                // Not a lease of this version.
            }
        }
        return Assert.Single(leases).Inside;
    }

    /// <summary>The acceptance records of <paramref name="invoice"/> the relay holds, as a checkout link's page opens them.</summary>
    private protected List<OpenedAcceptance> AcceptancesOf(Invoice invoice, string? relay = null)
    {
        var keys = Derive.RestKeys(Merchant.IntegrationKey, invoice.Ref, invoice.OnchainAddress!, invoice.ExpiresAt);
        var sats = long.Parse(invoice.Sats, System.Globalization.CultureInfo.InvariantCulture);
        return [.. Held(relay).Select(e => Acceptances.OpenRecord(e, keys, sats)).Where(opened => opened is { Newer: false }).Select(opened => opened!)];
    }

    /// <summary>The invoices breez.tips made of <paramref name="sats"/>.</summary>
    private protected List<MadeInvoice> MadeOf(long sats) => [.. Merchant.Invoices.Values.Where(made => made.AmountMsat == new BigInteger(sats) * 1000)];

    private protected async Task<Invoice> CreateInvoiceAsync(string reference = "R-1")
    {
        var invoice = await TheClient.CreateInvoiceAsync(new Order { Ref = reference, Sats = Sats, DurationSeconds = 600, Note = "Order 1", Checkout = true }, Ct);
        Assert.Equal(AddressOne, invoice.OnchainAddress);
        return invoice;
    }

    private protected void Pay(string seed, long sats, IReadOnlyList<string>? coins = null) =>
        Merchant.Chain.Add(AddressOne, FakeChain.Payment(FakeChain.Txid(seed), AddressOne, sats, coins));
}

/// <summary>The order's tolerance, and the tolerance of the order's creation.</summary>
public sealed class ToleranceTests : ToleranceTest
{
    [Fact]
    public async Task Is_the_channels_kept_in_the_orders_lease_never_in_what_the_shop_gets()
    {
        PublishChannel(true, Tolerance, 100);
        var invoice = await CreateInvoiceAsync();
        var inside = LeaseInside("R-1");
        Assert.Equal((Sats, (long)Tolerance), (inside.L("sats"), inside.L("tolerance")));
        // Neither the Invoice nor the checkout link's record (the customer reads it) holds it.
        Assert.Equal(
            ["bolt11", "checkoutUrl", "createdAt", "expiresAt", "fiat", "note", "onchainAddress", "paymentHash", "paymentUri", "rate", "redirectUrl", "ref", "sats", "verifyUrl"],
            ((JsonObject)Json.Parse(invoice.ToJson())!).Names.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("toleran", invoice.ToJson(), StringComparison.OrdinalIgnoreCase);
        var fragment = Links.ParseFragment(new Uri(invoice.CheckoutUrl!).Fragment);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        var (_, encryptionKey) = Links.Keys(fragment.LinkKey!);
        // On a majority when the call returned; on the first relay a moment later, if not then.
        await WaitUntilAsync(() => Held().Any(e => e.S("pubkey") == fragment.Author));
        var link = Held().First(e => e.S("pubkey") == fragment.Author);
        var plaintext = Nip44.Decrypt(link.S("content"), encryptionKey);
        Assert.DoesNotContain("toleran", plaintext, StringComparison.OrdinalIgnoreCase);
        var record = (JsonObject)Json.Parse(plaintext)!;
        Assert.Equal("checkout", record.S("t"));
        Assert.NotNull(Links.ParseValue(record["v"]));
    }

    public static TheoryData<string> NoTolerances => ["absent", "0", "a fraction", "a string", "negative", "above 10 %", "null", "an object"];

    [Theory]
    [MemberData(nameof(NoTolerances))]
    public async Task Is_none_when_the_channels_is_not_one_the_lease_holds_none(string kind)
    {
        object? value = kind switch
        {
            "0" => 0,
            "a fraction" => 2.5,
            "a string" => "500",
            "negative" => -1,
            "above 10 %" => 1001,
            "an object" => new { bp = 500 },
            _ => null,
        };
        PublishChannel(kind != "absent", value, 100);
        await CreateInvoiceAsync();
        Assert.False(LeaseInside("R-1").Has("tolerance"));
    }

    [Fact]
    public async Task Is_10_percent_at_most()
    {
        PublishChannel(true, 1000, 100);
        await CreateInvoiceAsync();
        Assert.Equal(1000, LeaseInside("R-1").L("tolerance"));
    }

    [Fact]
    public async Task Still_judges_its_payment_when_the_channels_is_lowered()
    {
        PublishChannel(true, Tolerance, 100);
        var invoice = await CreateInvoiceAsync();
        PublishChannel(true, 0, 200);
        Merchant.Now += 60;
        Pay("least", Least);
        Assert.Equal(PaymentState.Unconfirmed, (await TheClient.GetStatusAsync(invoice, Ct)).State);
    }

    [Fact]
    public async Task Never_judges_a_payment_of_an_order_created_without_one()
    {
        PublishChannel(false, null, 100);
        var invoice = await CreateInvoiceAsync();
        PublishChannel(true, Tolerance, 200);
        Merchant.Now += 60;
        Pay("least", Least);
        var open = Assert.IsType<PaymentStatus.Open>(await TheClient.GetStatusAsync(invoice, Ct));
        Assert.Equal((Least.ToString(System.Globalization.CultureInfo.InvariantCulture), (Sats - Least).ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (open.Received, open.Rest?.Sats));
        // Past its end, for good: never paid by a tolerance set afterwards.
        Merchant.Now = invoice.ExpiresAt + 3600;
        Assert.Equal($$"""{"state":"expired","received":"{{Least}}"}""", (await TheClient.GetStatusAsync(invoice, Ct)).ToJson());
    }
}

/// <summary>A payment within the tolerance (node's "a payment within the tolerance").</summary>
public sealed class ToleratedPaymentTests : ToleranceTest
{
    private Invoice _invoice = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        PublishChannel(true, Tolerance, 100);
        _invoice = await CreateInvoiceAsync();
        Merchant.Now += 60;
    }

    [Fact]
    public async Task Pays_the_order_being_confirmed_then_paid_on_both_explorers_without_a_rest()
    {
        var tx = FakeChain.Payment(FakeChain.Txid("least"), AddressOne, Least);
        Merchant.Chain.Add(AddressOne, tx);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "unconfirmed").Set("received", "46550").Set("confirmations", 0).Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            Json.Parse((await TheClient.GetStatusAsync(_invoice, Ct)).ToJson()));
        Assert.Empty(MadeOf(Sats - Least));
        Merchant.Chain.Confirm(AddressOne, tx.Txid, Merchant.Chain.Height - 2);
        Merchant.Now = _invoice.ExpiresAt + 3600;
        var paid = new JsonObject().Set("state", "paid").Set("method", "onchain").Set("received", "46550").Set("txids", new JsonArray().Add(Json.Of(tx.Txid)));
        ConformanceTests.AssertJson(paid, Json.Parse((await TheClient.GetStatusAsync(_invoice, Ct)).ToJson()));
        // The order is paid: no new invoice for it.
        var error = await Fails<OrderPaidException>(() => TheClient.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = Sats }, Ct));
        ConformanceTests.AssertJson(paid, Json.Parse(error.Status.ToJson()));
        Assert.Null(error.Preimage);
    }

    [Fact]
    public async Task Asks_the_whole_rest_of_a_payment_short_by_more()
    {
        Pay("short", Least - 1);
        var status = await TheClient.GetStatusAsync(_invoice, Ct);
        var made = Assert.Single(MadeOf(Sats - Least + 1));
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "open")
                .Set("expiresAt", _invoice.ExpiresAt)
                .Set("received", "46549")
                .Set("rest", new JsonObject()
                    .Set("sats", "2451")
                    .Set("bolt11", made.Pr)
                    .Set("paymentUri", $"bitcoin:{AddressOne}?amount=0.00002451&lightning={made.Pr}")),
            Json.Parse(status.ToJson()));
        Assert.Empty(AcceptancesOf(_invoice));
    }

    [Fact]
    public async Task Is_reached_by_a_second_payment_after_an_underpayment()
    {
        Pay("first", 44_100);
        var open = Assert.IsType<PaymentStatus.Open>(await TheClient.GetStatusAsync(_invoice, Ct));
        Assert.Equal(("44100", "4900"), (open.Received, open.Rest?.Sats));
        Pay("second", 2450);
        var unconfirmed = Assert.IsType<PaymentStatus.Unconfirmed>(await TheClient.GetStatusAsync(_invoice, Ct));
        Assert.Equal("46550", unconfirmed.Received);
    }

    [Fact]
    public async Task With_an_invoice_of_the_rest_paid_needs_onchain_only_what_the_tolerance_leaves()
    {
        var tx = FakeChain.Payment(FakeChain.Txid("part"), AddressOne, 20_000);
        Merchant.Chain.Add(AddressOne, tx);
        await TheClient.GetStatusAsync(_invoice, Ct);
        var rest = Assert.Single(MadeOf(29_000));
        Merchant.PayInvoice(rest.PaymentHash);
        Merchant.Chain.Confirm(AddressOne, tx.Txid, Merchant.Chain.Height - 2);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "paid")
                .Set("method", "mixed")
                .Set("received", "49000")
                .Set("txids", new JsonArray().Add(Json.Of(tx.Txid)))
                .Set("preimages", new JsonArray().Add(Json.Of(rest.Preimage))),
            Json.Parse((await TheClient.GetStatusAsync(_invoice, Ct)).ToJson()));
    }

    [Fact]
    public async Task Is_waited_for_by_wait_for_payment_until_paid()
    {
        Merchant.StartExplorerSocket();
        var tx = FakeChain.Payment(FakeChain.Txid("least"), AddressOne, Least);
        Merchant.Chain.Add(AddressOne, tx);
        Merchant.Chain.Confirm(AddressOne, tx.Txid, Merchant.Chain.Height - 2);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "onchain").Set("received", "46550").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            Json.Parse((await TheClient.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ToJson()));
    }
}

/// <summary>The acceptance record (node's "the acceptance record").</summary>
public sealed class AcceptanceRecordTests : ToleranceTest
{
    private Invoice _invoice = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        PublishChannel(true, Tolerance, 100);
        _invoice = await CreateInvoiceAsync();
        Merchant.Now += 60;
    }

    [Fact]
    public async Task Tells_the_checkout_links_page_what_was_received_on_every_relay_once()
    {
        Pay("least", 47_000);
        await TheClient.GetStatusAsync(_invoice, Ct);
        await WaitUntilAsync(() => Merchant.KeyRelays.All(relay => AcceptancesOf(_invoice, relay).Count == 1));
        foreach (var relay in Merchant.KeyRelays)
        {
            Assert.Equal([47_000L], AcceptancesOf(_invoice, relay).Select(opened => opened.Received));
        }
        // Its address, from the invoice's rest key, and its life, the links'.
        var keys = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        var @event = AcceptancesOf(_invoice)[0].Event;
        Assert.Equal(keys.Author, @event.Pubkey);
        Assert.Equal(
            [["d", Derive.AcceptanceRecordAddress(keys.Key)], ["expiration", Numbers.Decimal(_invoice.ExpiresAt + 604_800)]],
            @event.Tags.Select(tag => tag.ToArray()).ToArray());
        // What was received, never the tolerance.
        ConformanceTests.AssertJson(
            new JsonObject().Set("t", "checkout-accepted").Set("v", new JsonObject().Set("version", 1).Set("received", 47_000)),
            Json.Parse(Nip44.Decrypt(@event.Content, keys.EncryptionKey)));
        var sent = Merchant.Net.Get(Merchant.KeyRelays[0]).Received.Count;
        await TheClient.GetStatusAsync(_invoice, Ct);
        // Known on a majority: not published again.
        Assert.Equal(sent, Merchant.Net.Get(Merchant.KeyRelays[0]).Received.Count);
    }

    [Fact]
    public async Task Is_published_again_of_less_when_a_replacement_lowers_what_was_received()
    {
        var first = FakeChain.Payment(FakeChain.Txid("first"), AddressOne, 48_000);
        Merchant.Chain.Add(AddressOne, first);
        await TheClient.GetStatusAsync(_invoice, Ct);
        Merchant.Now += 1;
        Merchant.Chain.Drop(AddressOne, first.Txid);
        // A fee bump of the same coin, paying less.
        Pay("bump", 47_000, [.. first.Vin.Select(input => $"{input.Txid}:{input.Vout}")]);
        var status = Assert.IsType<PaymentStatus.Unconfirmed>(await TheClient.GetStatusAsync(_invoice, Ct));
        Assert.Equal("47000", status.Received);
        await WaitUntilAsync(() => AcceptancesOf(_invoice).OrderByDescending(opened => opened.Event.CreatedAt).FirstOrDefault()?.Received == 47_000);
        Assert.Equal(47_000, AcceptancesOf(_invoice).OrderByDescending(opened => opened.Event.CreatedAt).First().Received);
    }

    [Fact]
    public async Task Is_never_published_for_a_payment_of_the_whole_amount()
    {
        Pay("whole", Sats);
        Assert.Equal(PaymentState.Unconfirmed, (await TheClient.GetStatusAsync(_invoice, Ct)).State);
        Assert.Empty(AcceptancesOf(_invoice));
    }

    [Fact]
    public async Task Writes_no_acceptance_record_over_one_of_a_newer_format_and_logs_it()
    {
        // SPEC.md §12: a relay sent a record of a newer format at the acceptance record address (its
        // event checks out): never written over, and logged. Two relays of three hold one: any
        // majority that answers holds one.
        var keys = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        var d = Derive.AcceptanceRecordAddress(keys.Key);
        var newer = Events.Sign(
            Merchant.Now - 10,
            30078,
            [["d", d], ["expiration", Numbers.Decimal(_invoice.ExpiresAt + 604_800)]],
            "#",
            keys.SecretKey!,
            RandomSource.Secure).ToJson();
        foreach (var url in Merchant.KeyRelays.Skip(1))
        {
            Merchant.Net.Get(url).Take(newer);
        }
        Pay("least", 47_000);
        Assert.Equal(PaymentState.Unconfirmed, (await TheClient.GetStatusAsync(_invoice, Ct)).State);
        Assert.DoesNotContain(Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Received), e => Records.DTagOf(e) == d);
        var warning = Assert.Single(Logger.Messages);
        Assert.Contains("acceptance record", warning, StringComparison.Ordinal);
        Assert.Contains("newer format", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publishes_no_acceptance_record_when_fewer_than_a_majority_answer_its_read_and_logs_it()
    {
        // SPEC.md §13: fewer than a majority answered is no answer, never an absence (a relay that did
        // not answer may hold a record of a newer format, never written over). Logged; the next check
        // publishes it.
        var keys = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        var d = Derive.AcceptanceRecordAddress(keys.Key);
        var mute = true;
        foreach (var url in Merchant.KeyRelays.Skip(1))
        {
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour { MuteQuery = filter => mute && filter.D?.Contains(d) == true };
        }
        Pay("least", 47_000);
        Assert.Equal(PaymentState.Unconfirmed, (await TheClient.GetStatusAsync(_invoice, Ct)).State);
        Assert.DoesNotContain(Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Received), e => Records.DTagOf(e) == d);
        var warning = Assert.Single(Logger.Messages);
        Assert.Contains("the acceptance record of a payment was not published", warning, StringComparison.Ordinal);
        mute = false;
        await TheClient.GetStatusAsync(_invoice, Ct);
        await WaitUntilAsync(() => AcceptancesOf(_invoice).Count == 1);
        Assert.Equal([47_000L], AcceptancesOf(_invoice).Select(opened => opened.Received));
    }

    [Fact]
    public async Task Logs_a_failed_publication_never_the_checks_error_and_publishes_at_the_next_check()
    {
        var keys = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        var d = Derive.AcceptanceRecordAddress(keys.Key);
        var refusing = true;
        foreach (var relay in Merchant.KeyRelays)
        {
            Merchant.Net.Get(relay).Behaviour = new RelayBehaviour { RefuseEvent = e => refusing && Records.DTagOf(e) == d ? "blocked: no" : null };
        }
        Pay("least", Least);
        var status = Assert.IsType<PaymentStatus.Unconfirmed>(await TheClient.GetStatusAsync(_invoice, Ct));
        Assert.Equal("46550", status.Received);
        var warning = Assert.Single(Logger.Messages);
        Assert.Contains("the acceptance record of a payment was not published", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("toleran", warning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("500", warning, StringComparison.Ordinal);
        Assert.Empty(AcceptancesOf(_invoice));
        refusing = false;
        await TheClient.GetStatusAsync(_invoice, Ct);
        await WaitUntilAsync(() => AcceptancesOf(_invoice).Count == 1);
        Assert.Equal([Least], AcceptancesOf(_invoice).Select(opened => opened.Received));
    }
}
