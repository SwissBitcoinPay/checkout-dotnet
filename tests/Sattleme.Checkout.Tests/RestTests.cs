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
/// The rest of an on-chain underpayment (SPEC.md §31, "The rest of an underpayment"), end to end
/// against local relays and fakes of breez.tips and of the explorers, as node's test/rest.test.ts:
/// the invoice of the rest asked by a payment check, declared with <c>rest</c> and published in a
/// rest record that a checkout link's page reads; asked once, never without time left nor outside
/// the Lightning address's bounds; a failure only logged; what the rest invoices paid counted with
/// the on-chain payment (<c>mixed</c>).
/// </summary>
public sealed class RestTests : MerchantTest
{
    private const string Origin = "https://pay.example";
    private static readonly string AddressOne = FakeChain.DepositAddress(1);
    private readonly ListLogger _logger = new();
    private SattlemeClient _client = null!;
    private Invoice _invoice = null!;

    public override async ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishChannel(
            Merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays, ["checkout"] = new { origin = Origin } }),
            100);
        Merchant.PublishLot([AddressOne], 90);
        _client = Client();
        _invoice = await _client.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = 49_000, DurationSeconds = 600, Note = "Order 1", Checkout = true }, Ct);
        Assert.Equal(AddressOne, _invoice.OnchainAddress);
    }

    private SattlemeClient Client() => Client(setup => setup with { Logger = _logger });

    private IReadOnlyList<string> Warnings => _logger.Messages;

    /// <summary>The events the first relay holds now.</summary>
    private List<JsonObject> Held() => [.. Merchant.Net.Get(Merchant.KeyRelays[0]).Events.OfType<JsonObject>()];

    private Sale SaleOfRef(string reference) =>
        Derive.SaleOf(Merchant.IntegrationKey, Registry.Of(Text.Hex(Merchant.RegistryKey), Merchant.Reader), reference);

    /// <summary>The declarations of the sale of <paramref name="reference"/> the first relay holds, opened as the sale.</summary>
    private List<OpenedDeclaration> DeclarationsOf(string reference)
    {
        var sale = SaleOfRef(reference);
        return [.. Held().Select(e => Internal.Declarations.Open(e, sale)).OfType<OpenedDeclaration>()];
    }

    /// <summary>The rest records of the invoice the first relay holds, as a checkout link's page opens them.</summary>
    private List<RestInvoice> RestRecords()
    {
        var keys = Derive.RestKeys(Merchant.IntegrationKey, _invoice.Ref, _invoice.OnchainAddress!, _invoice.ExpiresAt);
        var terms = new RestLinkTerms(long.Parse(_invoice.Sats, System.Globalization.CultureInfo.InvariantCulture), _invoice.CreatedAt, _invoice.ExpiresAt);
        return [.. Held().Select(e => Rests.OpenRecord(e, keys, terms)).Where(opened => opened is { Newer: false }).Select(opened => opened!.Invoice!)];
    }

    /// <summary>The invoices breez.tips made of <paramref name="sats"/>.</summary>
    private List<MadeInvoice> MadeOf(long sats) => [.. Merchant.Invoices.Values.Where(made => made.AmountMsat == new BigInteger(sats) * 1000)];

    private static PaymentStatus.Open Open(PaymentStatus status) => Assert.IsType<PaymentStatus.Open>(status);

    private void AddPart(long sats, string seed = "part") => Merchant.Chain.Add(AddressOne, FakeChain.Payment(FakeChain.Txid(seed), AddressOne, sats));

    // An on-chain underpayment.

    [Fact]
    public async Task Asks_an_invoice_of_the_rest_declares_it_with_rest_and_publishes_its_record()
    {
        Merchant.Now += 60;
        AddPart(20_000);
        var status = await _client.GetStatusAsync(_invoice, Ct);
        var made = Assert.Single(MadeOf(29_000));
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "open")
                .Set("expiresAt", _invoice.ExpiresAt)
                .Set("received", "20000")
                .Set("rest", new JsonObject()
                    .Set("sats", "29000")
                    .Set("bolt11", made.Pr)
                    .Set("paymentUri", $"bitcoin:{AddressOne}?amount=0.00029&lightning={made.Pr}")),
            Json.Parse(status.ToJson()));
        // Until the invoice's end, with the order's note.
        Assert.Equal(_invoice.ExpiresAt - Merchant.Now, made.Expiry);
        Assert.Equal("Order 1", made.Comment);
        // Declared for the order's sale, with the order's price and note, marked as a rest.
        await WaitUntilAsync(() => DeclarationsOf("R-1").Any(d => d.Invoice == made.Pr));
        Assert.Contains(DeclarationsOf("R-1"), d => d.Invoice == made.Pr && d.Note == "Order 1" && d.Rest == new RestOf(AddressOne, _invoice.ExpiresAt));
        // Its record, which the checkout link's page reads with the keys its link's record carries.
        await WaitUntilAsync(() => RestRecords().Count == 1);
        var record = Assert.Single(RestRecords());
        Assert.Equal((made.Pr, 29_000L, made.Verify), (record.Bolt11, record.Sats, record.VerifyUrl));
        var link = Links.ParseFragment(_invoice.CheckoutUrl![_invoice.CheckoutUrl!.IndexOf('#', StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, link.Status);
        var (linkAddress, encryptionKey) = Links.Keys(link.LinkKey!);
        await WaitUntilAsync(() => Held().Any(e => Records.DTagOf(e) == linkAddress));
        var @event = Held().First(e => Records.DTagOf(e) == linkAddress);
        var value = ((JsonObject)Json.Parse(Nip44.Decrypt(@event.S("content"), encryptionKey))!)["v"];
        var rest = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        var shown = Links.ParseValue(value);
        Assert.Equal(rest.Author, shown?.Rest?.Author);
        Assert.Equal(rest.Key, shown?.Rest?.Key);
        // The rest invoice is no invoice of the order.
        var found = Assert.Single(await _client.FindInvoicesAsync("R-1", Ct));
        Assert.Equal((_invoice.Bolt11, AddressOne), (found.Bolt11, found.OnchainAddress));
        Assert.Empty(Warnings);
    }

    [Fact]
    public async Task Is_asked_by_create_invoices_check_of_the_orders_pending_invoice_before_invoice_pending()
    {
        Merchant.Now += 60;
        AddPart(20_000);
        // Its payment checked, alone (SPEC.md §21 step 1): as any payment check, it asks for the rest.
        var pending = await Fails<InvoicePendingException>(() => _client.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = 49_000, Checkout = true }, Ct));
        Assert.Equal(AddressOne, pending.Invoice.OnchainAddress);
        var made = Assert.Single(MadeOf(29_000));
        await WaitUntilAsync(() => DeclarationsOf("R-1").Any(d => d.Invoice == made.Pr));
        Assert.Contains(DeclarationsOf("R-1"), d => d.Invoice == made.Pr && d.Rest == new RestOf(AddressOne, _invoice.ExpiresAt));
        // Its record, for the pages of the order's checkout links (the new one included).
        await WaitUntilAsync(() => RestRecords().Count == 1);
        Assert.Equal(made.Pr, Assert.Single(RestRecords()).Bolt11);
        // Shown by the next check, never asked again.
        Assert.Equal(made.Pr, Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Assert.Equal([made], MadeOf(29_000));
        Assert.Empty(Warnings);
    }

    [Fact]
    public async Task Asks_it_once_and_again_for_a_new_rest()
    {
        AddPart(20_000);
        var first = await _client.GetStatusAsync(_invoice, Ct);
        Assert.Equal(first.ToJson(), (await Client().GetStatusAsync(_invoice, Ct)).ToJson());
        Assert.Single(MadeOf(29_000));
        // More sent on-chain: a new rest, a new invoice of it.
        AddPart(10_000, "more");
        var second = Open(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(("30000", "19000"), (second.Received, second.Rest?.Sats));
        Assert.Single(MadeOf(19_000));
        await WaitUntilAsync(() => RestRecords().Count == 2);
        Assert.Equal([19_000L, 29_000L], RestRecords().Select(record => record.Sats).Order());
    }

    [Fact]
    public async Task Is_lightning_only_below_1000_sats()
    {
        AddPart(48_500);
        var status = Open(await _client.GetStatusAsync(_invoice, Ct));
        var made = Assert.Single(MadeOf(500));
        Assert.Equal(("48500", "500", made.Pr, $"lightning:{made.Pr}"), (status.Received, status.Rest?.Sats, status.Rest?.Bolt11, status.Rest?.PaymentUri));
    }

    [Fact]
    public async Task Asks_none_with_less_than_a_minute_left_nor_outside_the_lightning_addresss_bounds()
    {
        AddPart(20_000);
        Merchant.Now = _invoice.ExpiresAt - 59;
        var late = Open(await _client.GetStatusAsync(_invoice, Ct)).Rest;
        Assert.Equal(("29000", (string?)null, $"bitcoin:{AddressOne}?amount=0.00029"), (late?.Sats, late?.Bolt11, late?.PaymentUri));
        Merchant.Now = _invoice.ExpiresAt - 600;
        Merchant.Pay["maxSendable"] = 28_000_000L;
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Merchant.Pay["maxSendable"] = 100_000_000_000L;
        Merchant.Pay["minSendable"] = 29_001_000L;
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Assert.Empty(MadeOf(29_000));
        Assert.Empty(Warnings);
        // Past the end, no rest at all.
        Merchant.Now = _invoice.ExpiresAt;
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest);
    }

    [Fact]
    public async Task Logs_a_lightning_address_that_fails_and_asks_again_at_the_next_check()
    {
        AddPart(20_000);
        Merchant.Override = url => url.GetLeftPart(UriPartial.Path) == TestMerchant.Callback ? Answer.Json(new { oops = true }, 500) : null;
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        var warning = Assert.Single(Warnings);
        Assert.Contains("no Lightning invoice of the rest", warning, StringComparison.Ordinal);
        Merchant.Override = null;
        var again = Open(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(MadeOf(29_000)[^1].Pr, again.Rest?.Bolt11);
    }

    [Fact]
    public async Task Logs_a_pay_request_whose_metadata_holds_a_lone_surrogate_and_gives_the_status()
    {
        // SPEC.md §31: a rest invoice that cannot be asked is logged, never the check's error; the
        // pay request's metadata has no UTF-8 to hash (§16): invalid_invoice, never the platform's
        // encoding error, which the status check would throw at every check.
        AddPart(20_000);
        Merchant.Override = url => url.AbsoluteUri == TestMerchant.PayUrl ? Answer.Raw(InvoiceTests.LoneSurrogatePayRequest) : null;
        var status = Open(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(("20000", "29000"), (status.Received, status.Rest?.Sats));
        Assert.Null(status.Rest?.Bolt11);
        var warning = Assert.Single(Warnings);
        Assert.Contains("no Lightning invoice of the rest", warning, StringComparison.Ordinal);
        Assert.Empty(MadeOf(29_000));
    }

    [Fact]
    public async Task Refuses_an_invoice_that_does_not_pay_the_merchant_logged()
    {
        AddPart(20_000);
        Merchant.Tamper = made => made with { Pr = made.Pr[..^8] + "qqqqqqqq" };
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Assert.Single(Warnings);
        Assert.DoesNotContain(DeclarationsOf("R-1"), d => d.Rest is not null);
    }

    [Fact]
    public async Task Checks_an_invoice_of_the_rest_another_check_asked_meanwhile()
    {
        AddPart(20_000);
        // Paid as soon as it is made: the check that waited for the other finds it paid.
        Merchant.Tamper = made =>
        {
            Merchant.PayInvoice(made.PaymentHash);
            return made;
        };
        var results = await Task.WhenAll(_client.GetStatusAsync(_invoice, Ct), _client.GetStatusAsync(_invoice, Ct));
        var made = Assert.Single(MadeOf(29_000));
        var open = results.OfType<PaymentStatus.Open>().Single();
        Assert.Equal(made.Pr, open.Rest?.Bolt11);
        var unconfirmed = results.OfType<PaymentStatus.Unconfirmed>().Single();
        Assert.Equal("49000", unconfirmed.Received);
    }

    [Fact]
    public async Task Declares_again_on_a_majority_an_invoice_of_the_rest_a_minority_holds_before_it_is_used()
    {
        AddPart(20_000);
        var sale = SaleOfRef("R-1");
        var (a, b, c) = (Merchant.Net.Get(Merchant.KeyRelays[0]), Merchant.Net.Get(Merchant.KeyRelays[1]), Merchant.Net.Get(Merchant.KeyRelays[2]));
        string? Refuse(JsonObject e) => e.S("pubkey") == sale.Author ? "blocked" : null;
        // Its declaration reaches one relay of three: not to be shown.
        b.Behaviour.RefuseEvent = Refuse;
        c.Behaviour.RefuseEvent = Refuse;
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Assert.Single(Warnings);
        var made = Assert.Single(MadeOf(29_000));
        // Still refused: read on the relay that holds it (the third one slow, the majority read is
        // the first two), it cannot be declared on a majority, so nothing is told of the rest (and
        // no other invoice of it is asked).
        c.Behaviour.QueryDelayMs = 300;
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal([made], MadeOf(29_000));
        // Taken again, the third relay slow: read on the first two, declared on a majority, shown.
        b.Behaviour.RefuseEvent = null;
        c.Behaviour.RefuseEvent = null;
        c.Behaviour.QueryDelayMs = 500;
        Assert.Equal(made.Pr, Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        bool Declared(LocalRelay relay) => relay.Events.OfType<JsonObject>().Any(e =>
            e.SOrNull("pubkey") == sale.Author && Internal.Declarations.Open(e, sale)?.Decoded.PaymentHash == made.PaymentHash);
        await WaitUntilAsync(() => new[] { a, b, c }.Count(Declared) >= 2);
        Assert.True(new[] { a, b, c }.Count(Declared) >= 2);
        // Paid, then read without the first relay: still counted, never asked again.
        Merchant.PayInvoice(made.PaymentHash);
        c.Behaviour.QueryDelayMs = 0;
        a.Behaviour.QueryDelayMs = 500;
        var paid = Assert.IsType<PaymentStatus.Unconfirmed>(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal("49000", paid.Received);
        Assert.Equal([made], MadeOf(29_000));
    }

    [Fact]
    public async Task Shows_an_invoice_of_the_rest_only_once_its_record_is_on_a_majority_of_the_relays()
    {
        AddPart(20_000);
        var author = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt).Author;
        var relays = Merchant.KeyRelays.Select(url => Merchant.Net.Get(url)).ToList();
        int RecordedOn() => relays.Count(relay => relay.Events.OfType<JsonObject>().Any(e => e.SOrNull("pubkey") == author));
        // Its record taken by one relay of three: a checkout link's page reading the other two would
        // not see it, nor its payment. Declared, never shown.
        foreach (var relay in relays.Skip(1))
        {
            relay.Behaviour.RefuseEvent = e => e.S("pubkey") == author ? "blocked: not now" : null;
        }
        var rest = Open(await _client.GetStatusAsync(_invoice, Ct)).Rest;
        Assert.Equal(("29000", (string?)null, $"bitcoin:{AddressOne}?amount=0.00029"), (rest?.Sats, rest?.Bolt11, rest?.PaymentUri));
        await WaitUntilAsync(() => RecordedOn() == 1);
        Assert.Equal(1, RecordedOn());
        Assert.Contains("record of an invoice of the rest was not published", Warnings[0], StringComparison.Ordinal);
        // Still refused: still not shown, never asked again.
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        var made = Assert.Single(MadeOf(29_000));
        // Taken: published again on a majority at the next check, shown.
        foreach (var relay in relays)
        {
            relay.Behaviour.RefuseEvent = null;
        }
        Assert.Equal(made.Pr, Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        await WaitUntilAsync(() => RecordedOn() >= 2);
        Assert.True(RecordedOn() >= 2);
        Assert.Equal([made], MadeOf(29_000));
    }

    [Fact]
    public async Task Decides_asks_and_dates_an_invoice_of_the_rest_at_the_time_read_in_the_orders_critical_section()
    {
        // The decision, the invoice's expiry, its checks and its records use the time read when
        // deciding, inside the order's critical section: never one read before, nor another one after.
        // The Lightning address's pay request takes 7 s to answer.
        Merchant.Now += 60;
        AddPart(20_000);
        long? decided = null;
        Merchant.Override = url =>
        {
            if (url.AbsolutePath.StartsWith("/.well-known/lnurlp/", StringComparison.Ordinal) && decided is null)
            {
                decided = Merchant.Now;
                Merchant.Now += 7;
            }
            return null;
        };
        var status = Open(await _client.GetStatusAsync(_invoice, Ct));
        var made = Assert.Single(MadeOf(29_000));
        Assert.Equal(made.Pr, status.Rest?.Bolt11);
        Assert.NotNull(decided);
        Assert.Equal(_invoice.ExpiresAt - decided, made.Expiry);
        await WaitUntilAsync(() => RestRecords().Count == 1 && DeclarationsOf("R-1").Any(d => d.Invoice == made.Pr));
        Assert.Equal(decided, DeclarationsOf("R-1").Single(d => d.Invoice == made.Pr).Event.CreatedAt);
        var keys = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        Assert.Equal(decided, Held().Single(e => Records.DTagOf(e) == Derive.RestRecordAddress(keys.Key, made.PaymentHash)).L("created_at"));
        Assert.Empty(Warnings);
    }

    [Fact]
    public async Task Writes_no_rest_record_over_one_of_a_newer_format_at_its_address()
    {
        // SPEC.md §12: a rest record of a newer format at a rest invoice's record address holds that
        // address: a newer version recorded it. Never written over, and it counts as known: the
        // invoice is shown. And it is logged.
        AddPart(20_000);
        var keys = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt);
        var relays = Merchant.KeyRelays.Select(url => Merchant.Net.Get(url)).ToList();
        foreach (var relay in relays)
        {
            relay.Behaviour.RefuseEvent = e => e.S("pubkey") == keys.Author ? "blocked: not now" : null;
        }
        Assert.Null(Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        var made = Assert.Single(MadeOf(29_000));
        var d = Derive.RestRecordAddress(keys.Key, made.PaymentHash);
        int WrittenThere() => relays.Sum(relay => relay.Received.Count(e => Records.DTagOf(e) == d));
        // Refused everywhere, twice (asked, then published again): every write in, the third relay's too.
        await WaitUntilAsync(() => relays.All(relay => relay.Received.Count(e => Records.DTagOf(e) == d) == 2));
        Assert.Equal(6, WrittenThere());
        // Meanwhile a newer version of the integration recorded it, in a format of its own.
        var newer = Events.Sign(
            Merchant.Now,
            30078,
            [["d", d], ["expiration", (_invoice.ExpiresAt + 604_800).ToString(System.Globalization.CultureInfo.InvariantCulture)]],
            "#",
            keys.SecretKey!,
            RandomSource.Secure).ToJson();
        foreach (var relay in relays)
        {
            relay.Behaviour.RefuseEvent = null;
            relay.Take(newer);
        }
        Assert.Equal(made.Pr, Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Assert.Equal(6, WrittenThere());
        Assert.All(relays, relay => Assert.Contains(relay.Events, e => ((JsonObject)e).SOrNull("id") == newer.S("id")));
        Assert.Contains(Warnings, warning => warning.Contains("rest", StringComparison.Ordinal) && warning.Contains("newer format", StringComparison.Ordinal));
        Assert.Equal([made], MadeOf(29_000));
    }

    [Fact]
    public async Task Shows_an_invoice_of_the_rest_whose_record_a_majority_took_in_the_check_though_fewer_than_a_majority_answer_the_read_of_rest_records()
    {
        AddPart(20_000);
        var author = Derive.RestKeys(Merchant.IntegrationKey, "R-1", AddressOne, _invoice.ExpiresAt).Author;
        // Two relays of three take its record, then stall on the read of the rest records.
        foreach (var url in Merchant.KeyRelays.Skip(1))
        {
            Merchant.Net.Get(url).Behaviour.MuteQuery = filter => filter.Authors?.Contains(author) == true && filter.D is null;
        }
        var status = Open(await _client.GetStatusAsync(_invoice, Ct));
        var made = Assert.Single(MadeOf(29_000));
        Assert.Equal(("29000", made.Pr), (status.Rest?.Sats, status.Rest?.Bolt11));
        await WaitUntilAsync(() => RestRecords().Count == 1);
        Assert.Single(RestRecords());
        int RecordsSent() => Merchant.KeyRelays.Sum(url => Merchant.Net.Get(url).Received.Count(e => e.SOrNull("pubkey") == author));
        await WaitUntilAsync(() => RecordsSent() == 3);
        var sent = RecordsSent();
        // The next check, which took nothing, cannot tell: not shown until a majority answers, and
        // nothing published again (what the relays that did not answer hold cannot be told). Nor is
        // a second invoice of the rest asked: one of exactly the rest, unpaid and running, exists,
        // whatever its record (SPEC.md §31).
        var again = Open(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal([made], MadeOf(29_000));
        Assert.Null(again.Rest?.Bolt11);
        await Task.Delay(200, Ct);
        Assert.Equal(sent, RecordsSent());
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Behaviour.MuteQuery = null;
        }
        Assert.Equal(made.Pr, Open(await _client.GetStatusAsync(_invoice, Ct)).Rest?.Bolt11);
        Assert.Equal([made], MadeOf(29_000));
    }

    // A mixed payment.

    private async Task<(EsploraTx Tx, MadeInvoice Made)> UnderpaidAsync()
    {
        var tx = FakeChain.Payment(FakeChain.Txid("part"), AddressOne, 20_000);
        Merchant.Chain.Add(AddressOne, tx);
        var status = Open(await _client.GetStatusAsync(_invoice, Ct));
        Assert.NotNull(status.Rest?.Bolt11);
        return (tx, Merchant.Invoices[Assert.Single(MadeOf(29_000)).PaymentHash]);
    }

    [Fact]
    public async Task Is_unconfirmed_once_the_rest_is_paid_then_paid_on_both_explorers_with_the_preimage()
    {
        var (tx, rest) = await UnderpaidAsync();
        Merchant.PayInvoice(rest.PaymentHash);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "unconfirmed").Set("received", "49000").Set("confirmations", 0).Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            Json.Parse((await _client.GetStatusAsync(_invoice, Ct)).ToJson()));
        Merchant.Chain.Confirm(AddressOne, tx.Txid, Merchant.Chain.Height - 2);
        Merchant.Now = _invoice.ExpiresAt + 3600;
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "paid")
                .Set("method", "mixed")
                .Set("received", "49000")
                .Set("txids", new JsonArray().Add(Json.Of(tx.Txid)))
                .Set("preimages", new JsonArray().Add(Json.Of(rest.Preimage))),
            Json.Parse((await _client.GetStatusAsync(_invoice, Ct)).ToJson()));
        // The order is paid: its next invoice is refused, without the preimage of its own invoice.
        var error = await Fails<OrderPaidException>(() => _client.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = 49_000 }, Ct));
        Assert.Null(error.Preimage);
        Assert.Equal(PaymentMethod.Mixed, error.Status.Method);
    }

    [Fact]
    public async Task Counts_a_rest_paid_when_the_onchain_payment_is_gone_and_expires_with_all_received()
    {
        var (tx, rest) = await UnderpaidAsync();
        Merchant.PayInvoice(rest.PaymentHash);
        Merchant.Chain.Drop(AddressOne, tx.Txid);
        var open = Open(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(("29000", "20000"), (open.Received, open.Rest?.Sats));
        Merchant.Now = _invoice.ExpiresAt + 3600;
        Assert.Equal("""{"state":"expired","received":"29000"}""", (await _client.GetStatusAsync(_invoice, Ct)).ToJson());
    }

    [Fact]
    public async Task Never_leases_the_address_again_for_the_order_once_a_witness_names_it_its_payment_gone()
    {
        var (tx, rest) = await UnderpaidAsync();
        Merchant.PayInvoice(rest.PaymentHash);
        // The on-chain payment gone, the explorer shows nothing paid the address; its witness does
        // (SPEC.md §31, "Leasing an address"): the earlier invoice's 29 000 never counts for a new one.
        Merchant.Chain.Drop(AddressOne, tx.Txid);
        Merchant.Now = _invoice.ExpiresAt + 421;
        Assert.Equal("""{"state":"expired","received":"29000"}""", (await _client.GetStatusAsync(_invoice, Ct)).ToJson());
        var next = await _client.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = 49_000, DurationSeconds = 600 }, Ct);
        Assert.Null(next.OnchainAddress);
        Assert.NotEqual(_invoice.Bolt11, next.Bolt11);
    }

    [Fact]
    public async Task Lets_the_order_get_a_new_invoice_once_the_invoice_and_its_rest_ended_unpaid()
    {
        await UnderpaidAsync();
        Merchant.Now = _invoice.ExpiresAt + 100;
        await Fails<InvoicePendingException>(() => _client.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = 49_000 }, Ct));
        // The rest invoice ended with the invoice: both final 120 s later.
        Merchant.Now = _invoice.ExpiresAt + 200;
        var next = await _client.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = 49_000 }, Ct);
        Assert.NotEqual(_invoice.Bolt11, next.Bolt11);
        // The address was paid: never leased again.
        Assert.Null(next.OnchainAddress);
    }

    [Fact]
    public async Task Is_paid_by_wait_for_payment_once_the_rest_is_paid_without_a_push_of_the_explorer()
    {
        Merchant.StartExplorerSocket();
        var (tx, rest) = await UnderpaidAsync();
        Merchant.Chain.Confirm(AddressOne, tx.Txid, Merchant.Chain.Height - 2);
        var statuses = new List<PaymentStatus>();
        PaymentStatus? Last()
        {
            lock (statuses)
            {
                return statuses.Count == 0 ? null : statuses[^1];
            }
        }
        var waiting = _client.WaitForPaymentAsync(_invoice, new WaitOptions
        {
            IntervalMs = 250,
            OnStatus = status =>
            {
                lock (statuses)
                {
                    statuses.Add(status);
                }
            },
        }, Ct);
        await WaitUntilAsync(() => Last() is not null);
        var first = Open(Last()!);
        Assert.Equal("29000", first.Rest?.Sats);
        Merchant.PayInvoice(rest.PaymentHash);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "paid")
                .Set("method", "mixed")
                .Set("received", "49000")
                .Set("txids", new JsonArray().Add(Json.Of(tx.Txid)))
                .Set("preimages", new JsonArray().Add(Json.Of(rest.Preimage))),
            Json.Parse((await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ToJson()));
    }

    [Fact]
    public async Task Never_ends_wait_for_payment_on_what_was_due_before_the_rest_was_paid()
    {
        var (tx, rest) = await UnderpaidAsync();
        Merchant.Chain.Confirm(AddressOne, tx.Txid, Merchant.Chain.Height - 2);
        // The rest paid in time, its verify URL failing once past the grace period: the full check
        // (no push of the explorer here, the next one is 60 s later) judges the on-chain part against
        // the whole amount, final, and cannot tell the rest.
        Merchant.PayInvoice(rest.PaymentHash);
        Merchant.Now = _invoice.ExpiresAt + 121;
        var failures = 1;
        Merchant.Override = url => url.AbsoluteUri == rest.Verify && failures-- > 0 ? Answer.Json(new { oops = true }, 500) : null;
        var statuses = new List<PaymentStatus>();
        // The rest seen paid by the next Lightning check: only a full check, with the 20 000 on-chain
        // all that is due, gives the status (never "expired" with 49 000 received).
        var final = await _client.WaitForPaymentAsync(_invoice, new WaitOptions
        {
            IntervalMs = 250,
            OnStatus = status =>
            {
                lock (statuses)
                {
                    statuses.Add(status);
                }
            },
        }, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "paid")
                .Set("method", "mixed")
                .Set("received", "49000")
                .Set("txids", new JsonArray().Add(Json.Of(tx.Txid)))
                .Set("preimages", new JsonArray().Add(Json.Of(rest.Preimage))),
            Json.Parse(final.ToJson()));
        // Failed once, then read by the Lightning check and by the full check it started.
        Assert.Equal(-2, failures);
        lock (statuses)
        {
            Assert.DoesNotContain(statuses, status => status.State == PaymentState.Expired);
        }
    }
}
