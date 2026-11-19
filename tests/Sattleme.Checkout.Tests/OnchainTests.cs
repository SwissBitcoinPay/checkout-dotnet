using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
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
/// What the on-chain tests share (node's test/onchain.test.ts): the merchant's channel with a web
/// app, its lot of three deposit addresses, and the records the merchant's app reads.
/// </summary>
public abstract class OnchainTest : MerchantTest
{
    private protected const string Origin = "https://pay.example";

    private protected static readonly string[] Lot = [FakeChain.DepositAddress(1), FakeChain.DepositAddress(2), FakeChain.DepositAddress(3)];

    public override ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishChannel(
            Merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays, ["checkout"] = new { origin = Origin } }),
            100);
        Merchant.PublishLot(Lot, 90);
        return ValueTask.CompletedTask;
    }

    /// <summary>The records the first relay holds now.</summary>
    private protected List<JsonObject> Held() => [.. Merchant.Net.Get(Merchant.KeyRelays[0]).Events.OfType<JsonObject>()];

    /// <summary>The leases and withdrawals of <paramref name="address"/> the first relay received, opened by the merchant.</summary>
    private protected List<(LeaseRecord Record, JsonObject Event)> LeasesOf(string address)
    {
        var d = Address.LeaseAddress(Merchant.RegistryKey, address);
        return [.. Merchant.Net.Get(Merchant.KeyRelays[0]).Received
            .Select(e => (Record: Leases.OpenRecord(e, Merchant.RegistryKey, d), Event: e))
            .Where(pair => pair.Record is not null)
            .Select(pair => (pair.Record!, pair.Event))];
    }

    /// <summary>The inside of a lease, as the merchant's app opens it (registry key and reading key), with its outside's end.</summary>
    private protected JsonObject OpenAsMerchant(JsonObject @event)
    {
        var d = Records.DTagOf(@event)!;
        var outside = (JsonObject)Json.Parse(Nip44.Decrypt(@event.S("content"), Derive.OuterKey(Merchant.RegistryKey, d, @event.S("pubkey"))))!;
        Assert.Equal("registry-onchain", outside.S("t"));
        var inside = (JsonObject)Json.Parse(Nip44.Decrypt(outside.O("v").S("sealed"), Nip44.ConversationKey(Merchant.ReaderSecret, @event.S("pubkey"))))!;
        var opened = new JsonObject().Set("end", outside.O("v").L("end"));
        foreach (var name in inside.Names)
        {
            opened.Set(name, inside[name]!);
        }
        return opened;
    }

    /// <summary>The witnesses the relays hold, as the merchant's app reads them (by the seen author), with their date.</summary>
    private protected List<(Witness Witness, long SeenAt)> WitnessesHeld()
    {
        var seen = Witnesses.SeenOf(Merchant.IntegrationKey);
        return [.. Held()
            .Select(e => Witnesses.Open(e, seen))
            .Where(opened => opened is { Newer: false, Witness: not null })
            .Select(opened => (opened!.Witness!, opened.Event.CreatedAt))];
    }

    /// <summary>The sale of <paramref name="reference"/>, in the merchant's registry.</summary>
    private protected Sale SaleOfRef(string reference) =>
        Derive.SaleOf(Merchant.IntegrationKey, Registry.Of(Text.Hex(Merchant.RegistryKey), Merchant.Reader), reference);

    private protected static Order Sats(string reference, long sats, int? durationSeconds = null, string? note = null) =>
        new() { Ref = reference, Sats = sats, DurationSeconds = durationSeconds, Note = note };

    private protected static JsonObject JsonOf(PaymentStatus status) => (JsonObject)Json.Parse(status.ToJson())!;

    private protected static JsonObject Status(string state) => new JsonObject().Set("state", state);
}

/// <summary>On-chain payments end to end (SPEC.md §31): the methods of an order, leasing an address, waitForPayment with the explorer's WebSocket, checkout links, BlockCypher's times.</summary>
public sealed class OnchainTests : OnchainTest
{
    // The methods of an order by its amount.

    [Fact]
    public async Task Leases_an_address_from_1000_sats_before_the_invoice_is_declared()
    {
        var invoice = await Client().CreateInvoiceAsync(Sats("ORD-1", 49_000, note: "Order 1"), Ct);
        Assert.Contains(invoice.OnchainAddress, Lot);
        var address = invoice.OnchainAddress!;
        Assert.StartsWith("lnbc", invoice.Bolt11, StringComparison.Ordinal);
        Assert.Equal($"bitcoin:{address}?amount=0.00049&lightning={invoice.Bolt11}", invoice.PaymentUri);
        // The explorer was asked whether the address was paid already.
        Assert.Contains($"{Protocol.MempoolUrl}/address/{address}/txs", Merchant.Chain.Asked);
        // The lease first, then its mark once confirmed, then the declaration: an address is never
        // shown before its lease is confirmed.
        var sale = Derive.SaleKeys(Merchant.IntegrationKey, "ORD-1");
        await WaitUntilAsync(() => Merchant.Net.Get(Merchant.KeyRelays[0]).Received.Count == 3);
        var received = Merchant.Net.Get(Merchant.KeyRelays[0]).Received;
        Assert.Equal(0, received.ToList().FindIndex(e => Records.DTagOf(e) == Address.LeaseAddress(Merchant.RegistryKey, address)));
        Assert.Equal(3, received.Count);
        Assert.All(received, e => Assert.Equal(sale.Author, e.S("pubkey")));
        Assert.True(received[1].L("created_at") > received[0].L("created_at"));
        Assert.True(JsonRead.Boolean(OpenAsMerchant(received[0])["confirmed"]) == false);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("end", invoice.ExpiresAt + 120)
                .Set("version", 1)
                .Set("address", address)
                .Set("sats", 49000)
                .Set("invoice", invoice.Bolt11!)
                .Set("verifyUrl", invoice.VerifyUrl!)
                .Set("createdAt", invoice.CreatedAt)
                .Set("expiresAt", invoice.ExpiresAt)
                .Set("sale", new JsonObject()
                    .Set("key", Text.Hex(sale.Key))
                    .Set("fiat", new JsonObject().Set("minor", 49000).Set("digits", 0).Set("currency", "SAT"))
                    .Set("note", "Order 1"))
                .Set("taker", SaleOfRef("ORD-1").Taker)
                .Set("confirmed", true),
            OpenAsMerchant(received[1]));
    }

    [Fact]
    public async Task Is_lightning_only_below_1000_sats_the_lot_is_not_even_read()
    {
        var invoice = await Client().CreateInvoiceAsync(Sats("ORD-2", 999), Ct);
        Assert.Null(invoice.OnchainAddress);
        Assert.Equal($"lightning:{invoice.Bolt11}", invoice.PaymentUri);
        Assert.Empty(Merchant.Chain.Asked);
    }

    [Fact]
    public async Task Is_onchain_only_above_the_lightning_addresss_maximum()
    {
        Merchant.Pay["maxSendable"] = 4_000_000_000L;
        var invoice = await Client().CreateInvoiceAsync(Sats("ORD-3", 150_000_000, 600), Ct);
        Assert.Null(invoice.Bolt11);
        Assert.Null(invoice.PaymentHash);
        Assert.Null(invoice.VerifyUrl);
        Assert.Equal("150000000", invoice.Sats);
        Assert.Equal(Merchant.Now, invoice.CreatedAt);
        Assert.Equal(Merchant.Now + 600, invoice.ExpiresAt);
        Assert.Equal($"bitcoin:{invoice.OnchainAddress}?amount=1.5", invoice.PaymentUri);
        // No invoice asked, nothing declared: the lease alone, then its mark.
        Assert.Empty(Merchant.Invoices);
        await WaitUntilAsync(() => Merchant.Net.Get(Merchant.KeyRelays[0]).Received.Count == 2);
        var received = Merchant.Net.Get(Merchant.KeyRelays[0]).Received;
        Assert.Equal(2, received.Count);
        var mark = OpenAsMerchant(received[1]);
        Assert.True(JsonRead.IsTrue(mark["confirmed"]));
        Assert.True(JsonRead.IsNull(mark["invoice"]));
        Assert.True(JsonRead.IsNull(mark["verifyUrl"]));
        Assert.Equal(Merchant.Now, mark.L("createdAt"));
        Assert.Equal(Merchant.Now + 600, mark.L("expiresAt"));
        Assert.Equal(Merchant.Now + 720, mark.L("end"));
        ConformanceTests.AssertJson(
            Status("open").Set("expiresAt", invoice.ExpiresAt).Set("received", "0").Set("rest", Json.Null),
            JsonOf(await Client().GetStatusAsync(invoice, Ct)));
    }

    [Fact]
    public async Task Is_lightning_only_without_a_lot_and_fails_onchain_only()
    {
        foreach (var relay in Merchant.KeyRelays)
        {
            Merchant.Net.Get(relay).Clear();
        }
        Merchant.PublishChannel(Merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays }), 100);
        var client = Client();
        Assert.Equal(0, (await client.GetMerchantAsync(Ct)).OnchainAddresses);
        Assert.Null((await client.CreateInvoiceAsync(Sats("ORD-4", 49_000), Ct)).OnchainAddress);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        await Fails<OnchainUnavailableException>(() => client.CreateInvoiceAsync(Sats("ORD-5", 49_000), Ct));
        // Nothing published for that order.
        Assert.Single(Merchant.Invoices);
    }

    [Fact]
    public async Task Is_lightning_only_when_the_explorer_does_not_answer_and_a_network_error_onchain_only()
    {
        Merchant.Chain.Down.Add("explorer");
        var logger = new ListLogger();
        var client = Client(setup => setup with { Logger = logger });
        Assert.Null((await client.CreateInvoiceAsync(Sats("ORD-6", 49_000), Ct)).OnchainAddress);
        Assert.Contains(logger.Messages, message => message.Contains("no deposit address leased", StringComparison.Ordinal));
        Merchant.Pay["maxSendable"] = 1_000_000L;
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("ORD-7", 49_000), Ct));
    }

    [Fact]
    public async Task Refuses_more_than_21_million_bitcoins() =>
        await Fails<InvalidOrderException>(() => Client().CreateInvoiceAsync(Sats("ORD-8", 2_100_000_000_000_001), Ct));

    [Fact]
    public async Task Counts_the_lots_addresses_in_the_merchant() =>
        Assert.Equal(3, (await Client().GetMerchantAsync(Ct)).OnchainAddresses);

    // Leasing an address.

    [Fact]
    public async Task Never_leases_an_address_another_order_holds_until_its_lease_ended()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("L-1", 49_000, 60), Ct);
        Assert.Equal(Lot[0], first.OnchainAddress);
        Assert.Null((await client.CreateInvoiceAsync(Sats("L-2", 49_000), Ct)).OnchainAddress);
        // Its lease ends 120 s after the invoice's end; another server's clock may be 300 s behind.
        Merchant.Now = first.ExpiresAt + 120 + 300;
        Assert.Null((await client.CreateInvoiceAsync(Sats("L-3", 49_000), Ct)).OnchainAddress);
        Merchant.Now += 1;
        Assert.Equal(Lot[0], (await client.CreateInvoiceAsync(Sats("L-4", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task Skips_an_address_paid_already_and_publishes_its_witness_none()
    {
        var paid = FakeChain.Payment(FakeChain.Txid("old"), Lot[0], 20_000, height: 960_000);
        Merchant.Chain.Add(Lot[0], paid);
        Merchant.PublishLot([Lot[0], Lot[1]], 91);
        var invoice = await Client().CreateInvoiceAsync(Sats("L-5", 49_000), Ct);
        Assert.Equal(Lot[1], invoice.OnchainAddress);
        // Whichever was tried first: the paid one is never leased.
        Assert.Empty(LeasesOf(Lot[0]));
        Merchant.PublishLot([Lot[0]], 92);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        await Fails<OnchainUnavailableException>(() => Client().CreateInvoiceAsync(Sats("L-6", 49_000), Ct));
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        var (witness, seenAt) = Assert.Single(WitnessesHeld());
        Assert.Equal(Lot[0], witness.Address);
        Assert.Equal(paid.Txid, witness.Txid);
        Assert.Null(witness.Sale);
        Assert.Equal(20_000, witness.Sats);
        Assert.Equal([$"{FakeChain.Txid($"coin of {paid.Txid}")}:0"], witness.Inputs);
        Assert.False(witness.Replacement);
        Assert.Null(witness.ExpiresAt);
        Assert.Equal(Merchant.Now, seenAt);
    }

    [Fact]
    public async Task Withdraws_its_lease_unconfirmed_when_another_server_leased_the_address_at_once()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var d = Address.LeaseAddress(Merchant.RegistryKey, Lot[0]);
        var other = SaleOfRef("ANOTHER-SERVER");
        var raced = new Once();
        // Another server's lease of the same address reaches every relay right after this one's.
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    if (Records.DTagOf(e) != d)
                    {
                        return;
                    }
                    raced.Run(() =>
                    {
                        var competing = Leases.Event(
                            other,
                            new LeaseTerms(Lot[0], 1000, null, null, Merchant.Now, Merchant.Now + 900, new DeclaredPrice(1000, 0, "SAT"), "Another order", 0, null),
                            Merchant.Now,
                            RandomSource.Secure).ToJson();
                        foreach (var relay in Merchant.KeyRelays)
                        {
                            Merchant.Net.Get(relay).Take(competing);
                        }
                    });
                },
            };
        }
        var invoice = await Client().CreateInvoiceAsync(Sats("L-7", 49_000), Ct);
        // It saw the other lease after its own was on a majority: not confirmed, Lightning only. Its
        // lease, unmarked, is withdrawn: it gives the invoice no address.
        Assert.Null(invoice.OnchainAddress);
        await WaitUntilAsync(() => LeasesOf(Lot[0]).Count(pair => pair.Event.S("pubkey") != other.Author) == 2);
        var records = LeasesOf(Lot[0]).Where(pair => pair.Event.S("pubkey") != other.Author).ToList();
        Assert.Equal([OutsideKind.Lease, OutsideKind.Withdrawn], records.Select(pair => pair.Record.Outside.Kind));
        Assert.True(JsonRead.Boolean(OpenAsMerchant(records[0].Event)["confirmed"]) == false);
        Assert.True(records[1].Event.L("created_at") > records[0].Event.L("created_at"));
        var found = (await Client().FindInvoicesAsync("L-7", Ct))[0];
        Assert.Equal(invoice.Bolt11, found.Bolt11);
        Assert.Null(found.OnchainAddress);
    }

    /// <summary>The invoice <paramref name="made"/> with <paramref name="words"/> 5-bit words more (unknown tagged fields, as routing hints would be: every reader skips them).</summary>
    private static string Padded(MadeInvoice made, long now, int words)
    {
        var extra = new List<(int, IReadOnlyList<int>)>();
        for (var left = words; left > 0; left -= 1023)
        {
            extra.Add((31, new int[Math.Min(1023, left)]));
        }
        return Lightning.MakeInvoice(made.PaymentHash, now, made.AmountMsat, descriptionHash: Lightning.MetadataHash(TestMerchant.Metadata), expirySeconds: 900, extra: extra);
    }

    /// <summary>Whether <paramref name="seal"/> makes its record: a NIP-44 plaintext holds it.</summary>
    private static bool Fits(Action seal)
    {
        try
        {
            seal();
            return true;
        }
        catch (TooLargeException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Refuses_an_invoice_its_lease_cannot_hold_before_anything_is_published()
    {
        // SPEC.md §5, §17: the lease seals the invoice twice, as the declaration does, with some 150
        // bytes more. The longest invoice whose declaration fits a NIP-44 plaintext (about 40 600
        // characters: the Lightning address writes it, routing hints included) does not fit a lease.
        var sale = SaleOfRef("BIG-1");
        var price = new DeclaredPrice(49_000, 0, "SAT");
        var hash = Lightning.PreimagePair(99).PaymentHash;
        // As the fake breez.tips writes them: the lengths of the order's own invoice.
        var probe = new MadeInvoice("", $"https://breez.tips/lnurlp/verify/{hash}", hash, "", 49_000_000, 900, null);
        bool DeclarationFits(int words) => Fits(() => Internal.Declarations.Event(sale, Padded(probe, Merchant.Now, words), probe.Verify, hash, price, "BIG-1", Merchant.Now, null, RandomSource.Secure));
        bool LeaseFits(int words) => Fits(() => Leases.Event(
            sale, new LeaseTerms(Lot[0], 49_000, Padded(probe, Merchant.Now, words), probe.Verify, Merchant.Now, Merchant.Now + 900, price, "BIG-1", 0, false), Merchant.Now, RandomSource.Secure));
        int low = 0, high = 80_000;
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            (DeclarationFits(middle) ? ref low : ref high) = middle;
        }
        Assert.True(DeclarationFits(low));
        Assert.False(LeaseFits(low));

        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Tamper = made => made with { Pr = Padded(made, Merchant.Now, low) };
        var sent = Merchant.KeyRelays.Select(url => Merchant.Net.Get(url).Received.Count).ToList();
        var error = await Fails<InvalidInvoiceException>(() => Client().CreateInvoiceAsync(Sats("BIG-1", 49_000), Ct));
        Assert.Contains("lease of an address", error.Message, StringComparison.Ordinal);
        // The order's invoice is of the probe's length: its declaration fits, its lease does not.
        Assert.Equal(Padded(probe, Merchant.Now, low).Length, Merchant.Invoices.Values.Single().Pr.Length);
        // Nothing published: no lease, no declaration.
        Assert.Equal(sent, Merchant.KeyRelays.Select(url => Merchant.Net.Get(url).Received.Count));
    }

    [Fact]
    public async Task Measures_the_lease_as_first_published_unconfirmed_and_leaves_the_random_bytes_alone()
    {
        // SPEC.md §17 step 6: the lease is measured as first published, with "confirmed": false, the
        // longer of its two forms, and with any deposit address (all of one length). An invoice
        // whose lease fits with "confirmed": true but not with false is invalid_invoice before
        // anything is asked (the lot, the explorer) or published; and the measure draws none of the
        // client's random bytes: after the Lightning address made the invoice, the client draws
        // those of its declaration alone.
        var sale = SaleOfRef("EDGE-1");
        var price = new DeclaredPrice(49_000, 0, "SAT");
        var hash = Lightning.PreimagePair(98).PaymentHash;
        var probe = new MadeInvoice("", $"https://breez.tips/lnurlp/verify/{hash}", hash, "", 49_000_000, 900, null);
        bool LeaseFits(int words, bool confirmed) => Fits(() => Leases.Event(
            sale, new LeaseTerms(Lot[0], 49_000, Padded(probe, Merchant.Now, words), probe.Verify, Merchant.Now, Merchant.Now + 900, price, "EDGE-1", 0, confirmed), Merchant.Now, RandomSource.Secure));
        int low = 0, high = 80_000;
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            (LeaseFits(middle, confirmed: false) ? ref low : ref high) = middle;
        }
        var words = low + 1;
        Assert.True(LeaseFits(words, confirmed: true));
        Assert.False(LeaseFits(words, confirmed: false));
        Assert.True(Fits(() => Internal.Declarations.Event(sale, Padded(probe, Merchant.Now, words), probe.Verify, hash, price, "EDGE-1", Merchant.Now, null, RandomSource.Secure)));
        // The draws of one declaration (two sealings and a signature, whatever their lengths).
        var declaring = new CountingRandom();
        _ = Internal.Declarations.Event(sale, Padded(probe, Merchant.Now, words), probe.Verify, hash, price, "EDGE-1", Merchant.Now, null, new RandomSource(declaring));

        Merchant.PublishLot([Lot[0]], 91);
        var random = new CountingRandom();
        var client = Client(setup => setup with { Random = random });
        var drawnBefore = 0;
        Merchant.Tamper = made =>
        {
            drawnBefore = random.Calls;
            return made with { Pr = Padded(made, Merchant.Now, words) };
        };
        var lot = Derive.LotAddress(Merchant.IntegrationKey);
        var sent = Merchant.KeyRelays.Select(url => Merchant.Net.Get(url).Received.Count).ToList();
        var error = await Fails<InvalidInvoiceException>(() => client.CreateInvoiceAsync(Sats("EDGE-1", 49_000), Ct));
        Assert.Contains("lease of an address", error.Message, StringComparison.Ordinal);
        Assert.Equal(Padded(probe, Merchant.Now, words).Length, Merchant.Invoices.Values.Single().Pr.Length);
        // Nothing asked: the lot, the explorer; nothing published.
        Assert.DoesNotContain(Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Queries), query => query.D?.Contains(lot) == true);
        Assert.Empty(Merchant.Chain.Asked);
        Assert.Equal(sent, Merchant.KeyRelays.Select(url => Merchant.Net.Get(url).Received.Count));
        Assert.Equal(declaring.Calls, random.Calls - drawnBefore);
    }

    [Fact]
    public async Task Leaves_its_lease_confirmed_when_the_declaration_fails_it_holds_the_address()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var d = Address.LeaseAddress(Merchant.RegistryKey, Lot[0]);
        foreach (var url in Merchant.KeyRelays.Take(2))
        {
            // Leases and withdrawals are taken, declarations refused.
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour { RefuseEvent = e => Records.DTagOf(e) == d ? null : "blocked: no" };
        }
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("L-8", 49_000), Ct));
        // The lease and its mark: never withdrawn.
        await Task.Delay(100, Ct);
        Assert.Equal([OutsideKind.Lease, OutsideKind.Lease], LeasesOf(Lot[0]).Select(pair => pair.Record.Outside.Kind));
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour();
        }
        // It holds the address until its end: another order gets none.
        Assert.Null((await Client().CreateInvoiceAsync(Sats("L-9", 49_000), Ct)).OnchainAddress);
    }

    [Theory]
    [InlineData("mark")]
    [InlineData("link")]
    public async Task Leaves_its_lease_confirmed_when_its_mark_or_its_link_fails_it_holds_the_address(string failing)
    {
        // SPEC.md §31: a lease once confirmed is never withdrawn, whatever fails after it (its mark,
        // the checkout link, the declaration): a withdrawal some relays took and others not would
        // leave them disagreeing on whether an address that may be the order's is held.
        Merchant.PublishLot([Lot[0]], 91);
        var d = Address.LeaseAddress(Merchant.RegistryKey, Lot[0]);
        var author = SaleOfRef("L-10").Author;
        foreach (var url in Merchant.KeyRelays.Take(2))
        {
            var relay = Merchant.Net.Get(url);
            relay.Behaviour = new RelayBehaviour
            {
                RefuseEvent = failing == "mark"
                    // The sale's records at the address after its first, the lease: its mark.
                    ? e => Records.DTagOf(e) == d && relay.Received.Count(r => r.S("pubkey") == author && Records.DTagOf(r) == d) > 1 ? "blocked: no" : null
                    // The checkout link (its expiration tag).
                    : e => e.A("tags").Items.Cast<JsonArray>().Any(tag => JsonRead.String(tag[0]) == "expiration") ? "blocked: no" : null,
            };
        }
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(new Order { Ref = "L-10", Sats = 49_000, Checkout = failing == "link" }, Ct));
        // Confirmed (its mark sent to every relay): never withdrawn.
        await WaitUntilAsync(() => Merchant.Net.Get(Merchant.KeyRelays[2]).Received.Count(e => e.S("pubkey") == author && Records.DTagOf(e) == d) == 2);
        await Task.Delay(500, Ct);
        foreach (var url in Merchant.KeyRelays)
        {
            Assert.Equal(
                [OutsideKind.Lease, OutsideKind.Lease],
                Merchant.Net.Get(url).Received
                    .Where(e => e.S("pubkey") == author)
                    .Select(e => Leases.OpenRecord(e, Merchant.RegistryKey, d)?.Outside.Kind)
                    .OfType<OutsideKind>());
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour();
        }
        // It holds the address until its end: another order gets none.
        Assert.Null((await Client().CreateInvoiceAsync(Sats("L-11", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task Publishes_nothing_but_its_withdrawal_when_the_lease_does_not_reach_a_majority()
    {
        Merchant.PublishLot([Lot[0]], 91);
        foreach (var url in Merchant.KeyRelays.Take(2))
        {
            Merchant.Net.Get(url).Behaviour = new RelayBehaviour { Refuse = "blocked: no" };
        }
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("L-10", 49_000), Ct));
        // The lease, then its withdrawal: no mark, no declaration, no link.
        var d = Address.LeaseAddress(Merchant.RegistryKey, Lot[0]);
        var third = Merchant.Net.Get(Merchant.KeyRelays[2]);
        await WaitUntilAsync(() => third.Received.Count == 2);
        Assert.Equal(
            new OutsideKind?[] { OutsideKind.Lease, OutsideKind.Withdrawn },
            third.Received.Select(e => Leases.OpenRecord(e, Merchant.RegistryKey, d)?.Outside.Kind));
    }

    // WaitForPaymentAsync of an invoice with an address.

    [Fact]
    public async Task Checks_the_onchain_part_when_the_explorers_websocket_says_something_changed()
    {
        var socket = Merchant.StartExplorerSocket();
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var invoice = await client.CreateInvoiceAsync(Sats("W-1", 49_000), Ct);
        var address = invoice.OnchainAddress!;
        var statuses = new List<PaymentStatus>();
        PaymentStatus? Last()
        {
            lock (statuses)
            {
                return statuses.Count == 0 ? null : statuses[^1];
            }
        }
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions
        {
            // Lightning checked once a minute: what moves here is the socket.
            IntervalMs = 60_000,
            OnStatus = status =>
            {
                lock (statuses)
                {
                    statuses.Add(status);
                }
            },
        }, Ct);
        await WaitUntilAsync(() => socket.Messages.Count == 2 && Last() is not null);
        ConformanceTests.AssertJson(
            new JsonArray()
                .Add(new JsonObject().Set("action", "want").Set("data", new JsonArray().Add(Json.Of("blocks"))))
                .Add(new JsonObject().Set("track-address", address)),
            new JsonArray(socket.Messages.Select(message => Json.Parse(message)!)));
        Assert.Equal(PaymentState.Open, Last()?.State);
        // The explorer's handshake carries the User-Agent of every request too (SPEC.md §15).
        Assert.All(socket.Server.Handshakes, handshake => Assert.Equal("sattleme-Checkout/1", handshake.Header("user-agent")));
        Assert.All(socket.Server.Handshakes, handshake => Assert.Null(handshake.Header("sec-websocket-extensions")));
        Assert.NotEmpty(socket.Server.Handshakes);

        var tx = FakeChain.Payment(FakeChain.Txid("watched"), address, 49_000);
        Merchant.Chain.Add(address, tx);
        await socket.PushAsync(new JsonObject().Set("address-transactions", TestMerchant.JsonOf(new[] { tx })).Write());
        await WaitUntilAsync(() => Last()?.State == PaymentState.Unconfirmed);
        Assert.Equal(PaymentState.Unconfirmed, Last()?.State);

        Merchant.Chain.Confirm(address, tx.Txid, Merchant.Chain.Height - 2);
        await socket.PushAsync(new JsonObject().Set("block", new JsonObject().Set("height", Merchant.Chain.Height)).Write());
        var final = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        ConformanceTests.AssertJson(
            Status("paid").Set("method", "onchain").Set("received", "49000").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            JsonOf(final));
        // Closed once done.
        await WaitUntilAsync(() => socket.Server.Clients.Count == 0);
        Assert.Empty(socket.Server.Clients);
    }

    [Fact]
    public async Task Waiting_for_an_invoice_with_an_address_stops_when_its_cancellation_is_requested()
    {
        var socket = Merchant.StartExplorerSocket();
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var invoice = await client.CreateInvoiceAsync(Sats("W-2", 49_000), Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = client.WaitForPaymentAsync(invoice, null, cancellation.Token);
        cancellation.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await WaitUntilAsync(() => socket.Server.Clients.Count == 0);
        Assert.Empty(socket.Server.Clients);
    }

    /// <summary>The merchant's HTTP, whose requests for an address's transactions wait for <see cref="Gate"/> while it is set: honouring their cancellation, or not.</summary>
    private sealed class GateHandler(System.Net.Http.HttpMessageHandler inner, bool honour) : System.Net.Http.DelegatingHandler(inner)
    {
        public volatile TaskCompletionSource? Gate;
        public int Held;

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Gate is { } gate && request.RequestUri!.AbsolutePath.EndsWith("/txs", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Held);
                // An integrator's handler may hold an answer whatever the token says.
                await (honour ? gate.Task.WaitAsync(cancellationToken) : gate.Task);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaves_nothing_running_once_it_returned_a_check_it_started_stops(bool honour)
    {
        // SPEC.md §1, §23 (checkout-node a5fd5f5): a full check waits for the explorer's answer while
        // the Lightning invoice is paid, and the wait returns; then the explorer answers, a part of
        // the amount listed: the check it held publishes no witness, asks no invoice of the rest.
        var socket = Merchant.StartExplorerSocket();
        Merchant.PublishLot([Lot[0]], 91);
        var handler = new GateHandler(Merchant.Http, honour);
        var client = Client(setup => setup with { HttpHandler = handler });
        var invoice = await client.CreateInvoiceAsync(Sats("W-5", 49_000), Ct);
        var address = invoice.OnchainAddress!;
        var statuses = 0;
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 250, OnStatus = _ => Interlocked.Increment(ref statuses) }, Ct);
        await WaitUntilAsync(() => socket.Messages.Count == 2 && Volatile.Read(ref statuses) > 0);
        // A block: a full check starts, and waits for the explorer's answer.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Gate = gate;
        await socket.PushAsync(new JsonObject().Set("block", new JsonObject().Set("height", Merchant.Chain.Height)).Write());
        await WaitUntilAsync(() => Volatile.Read(ref handler.Held) > 0);
        Assert.True(Volatile.Read(ref handler.Held) > 0, "no full check asked the explorer");
        Merchant.PayInvoice(invoice.PaymentHash!);
        Assert.Equal(PaymentState.Paid, (await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct)).State);

        var sent = Merchant.KeyRelays.Select(url => Merchant.Net.Get(url).Received.Count).ToList();
        var made = Merchant.Invoices.Count;
        Merchant.Chain.Add(address, FakeChain.Payment(FakeChain.Txid("late part"), address, 10_000));
        handler.Gate = null;
        gate.SetResult();
        await Task.Delay(1500, Ct);
        Assert.Equal(sent, Merchant.KeyRelays.Select(url => Merchant.Net.Get(url).Received.Count));
        Assert.Equal(made, Merchant.Invoices.Count);
    }

    /// <summary>
    /// The WebSockets of <paramref name="inner"/>, the explorer's slow to stop: a receive ends 300 ms
    /// after its cancellation. Records each explorer socket it gave.
    /// </summary>
    private sealed class SlowToStopExplorer(IWebSocketFactory inner) : IWebSocketFactory
    {
        private readonly List<SlowToStop> _sockets = [];

        public IReadOnlyList<SlowToStop> Sockets
        {
            get
            {
                lock (_sockets)
                {
                    return [.. _sockets];
                }
            }
        }

        public async Task<System.Net.WebSockets.WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            var socket = await inner.ConnectAsync(uri, cancellationToken);
            if (uri.OriginalString != Protocol.MempoolWebSocketUrl)
            {
                return socket;
            }
            var slow = new SlowToStop(socket);
            lock (_sockets)
            {
                _sockets.Add(slow);
            }
            return slow;
        }
    }

    /// <summary>A WebSocket whose receive ends 300 ms after its cancellation; whether it was disposed.</summary>
    private sealed class SlowToStop(System.Net.WebSockets.WebSocket inner) : System.Net.WebSockets.WebSocket
    {
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) == 1;

        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override System.Net.WebSockets.WebSocketState State => inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            inner.Dispose();
        }

        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);

        public override async Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var receiving = inner.ReceiveAsync(buffer, CancellationToken.None);
            _ = receiving.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            try
            {
                return await receiving.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await Task.Delay(300, CancellationToken.None);
                throw;
            }
        }
    }

    [Fact]
    public async Task Returns_once_what_it_started_ended_its_watch_of_the_explorers_websocket_too()
    {
        // SPEC.md §23: when the wait returns, nothing it started runs on: what it started is stopped
        // first, and has ended once it returned. Its watch of the explorer's WebSocket, here a socket
        // that ends a moment after it is told to (300 ms), has closed its socket by then.
        var socket = Merchant.StartExplorerSocket();
        Merchant.PublishLot([Lot[0]], 91);
        var factory = new SlowToStopExplorer(Merchant.Net);
        var client = Client(setup => setup with { WebSocketFactory = factory });
        var invoice = await client.CreateInvoiceAsync(Sats("W-6", 49_000), Ct);
        var statuses = 0;
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 250, OnStatus = _ => Interlocked.Increment(ref statuses) }, Ct);
        await WaitUntilAsync(() => socket.Messages.Count == 2 && Volatile.Read(ref statuses) > 0);
        var watched = Assert.Single(factory.Sockets);
        Merchant.PayInvoice(invoice.PaymentHash!);
        Assert.Equal(PaymentState.Paid, (await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct)).State);
        Assert.True(watched.Disposed, "the explorer's socket is still open once the wait returned");
    }

    [Fact]
    public async Task Connects_less_and_less_often_to_an_explorers_websocket_that_drops_each_connection_before_a_message()
    {
        // An explorer that takes each connection and drops it before it says anything (a rate limit,
        // a bot protection, a broken proxy): each connection starts a full check (the relays, the
        // explorers), so each loss doubles the delay (SPEC.md §31): connections at 0, 1, 3 and 7 s,
        // never one a second. A slower machine connects less often, never more.
        var connections = 0;
        Merchant.Net.AddServer(Protocol.MempoolWebSocketUrl, async connection =>
        {
            Interlocked.Increment(ref connections);
            await Task.Delay(50);
            connection.Terminate();
        });
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var invoice = await client.CreateInvoiceAsync(Sats("W-4", 49_000), Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 60_000 }, cancellation.Token);
        await Task.Delay(7_500, Ct);
        var seen = Volatile.Read(ref connections);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(seen is >= 1 and <= 4, $"{seen} connections in 7.5 s");
    }

    [Fact]
    public async Task Waits_on_the_explorers_rest_api_alone_when_its_websocket_does_not_answer()
    {
        // No server at the explorer's WebSocket: its connection fails, the checks go on.
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var invoice = await client.CreateInvoiceAsync(Sats("W-3", 49_000), Ct);
        var tx = FakeChain.Payment(FakeChain.Txid("rest only"), invoice.OnchainAddress!, 49_000, height: Merchant.Chain.Height - 5);
        Merchant.Chain.Add(invoice.OnchainAddress!, tx);
        var final = await client.WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = 250 }, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(PaymentState.Paid, final.State);
    }

    [Fact]
    public async Task Once_the_integration_is_removed_checks_an_invoice_with_an_address_revoked_unless_its_lightning_invoice_is_paid()
    {
        // SPEC.md §14: a removed integration stops every call that reads the channel, the on-chain
        // part of a check included (it reads the merchant's relays): the check of an invoice with an
        // address, and the wait for it, is revoked unless its Lightning invoice is paid. The check
        // of an invoice without an address reads no relay and goes on.
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var withAddress = await client.CreateInvoiceAsync(Sats("RV-1", 49_000), Ct);
        var lightningOnly = await client.CreateInvoiceAsync(Sats("RV-2", 500), Ct);
        Assert.NotNull(withAddress.OnchainAddress);
        Assert.Null(lightningOnly.OnchainAddress);
        Merchant.PublishChannel(new Dictionary<string, object?> { ["version"] = 1, ["status"] = "removed", ["updatedAt"] = 200 }, 200);
        await Fails<RevokedException>(() => client.CreateInvoiceAsync(Sats("RV-3", 49_000), Ct));
        await Fails<RevokedException>(() => client.FindInvoicesAsync("RV-1", Ct));
        await Fails<RevokedException>(() => client.GetMerchantAsync(Ct));
        Assert.IsType<PaymentStatus.Open>(await client.GetStatusAsync(lightningOnly, Ct));
        await Fails<RevokedException>(() => client.GetStatusAsync(withAddress, Ct));
        await Fails<RevokedException>(() => client.WaitForPaymentAsync(withAddress, new WaitOptions { IntervalMs = 250 }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        // Paid by its own Lightning invoice: found paid all the same, and the wait ends paid.
        Merchant.PayInvoice(withAddress.PaymentHash!);
        Assert.Equal(PaymentMethod.Lightning, Assert.IsType<PaymentStatus.Paid>(await client.GetStatusAsync(withAddress, Ct)).Method);
        Assert.Equal(PaymentState.Paid, (await client.WaitForPaymentAsync(withAddress, new WaitOptions { IntervalMs = 250 }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct)).State);
        Merchant.PayInvoice(lightningOnly.PaymentHash!);
        Assert.Equal(PaymentState.Paid, (await client.GetStatusAsync(lightningOnly, Ct)).State);
    }

    // A checkout link to an invoice with an address.

    [Fact]
    public async Task A_checkout_link_to_an_invoice_with_an_address_is_a_record_of_version_2()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var invoice = await Client().CreateInvoiceAsync(new Order { Ref = "C-1", Sats = 49_000, Checkout = true, RedirectUrl = "https://shop.example/thanks" }, Ct);
        var url = invoice.CheckoutUrl!;
        var fragment = Links.ParseFragment(url[url.IndexOf('#', StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        var (linkAddress, encryptionKey) = Links.Keys(fragment.LinkKey!);
        // On a majority when the call returned; on the first relay a moment later, if not then.
        await WaitUntilAsync(() => Held().Any(e => Records.DTagOf(e) == linkAddress));
        var @event = Held().First(e => Records.DTagOf(e) == linkAddress);
        var value = ((JsonObject)Json.Parse(Nip44.Decrypt(@event.S("content"), encryptionKey))!).O("v");
        var rest = Derive.RestKeys(Merchant.IntegrationKey, "C-1", invoice.OnchainAddress!, invoice.ExpiresAt);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("version", 2)
                .Set("businessName", "Sunrise Bakery")
                .Set("invoice", invoice.Bolt11!)
                .Set("verifyUrl", invoice.VerifyUrl!)
                .Set("onchainAddress", invoice.OnchainAddress!)
                .Set("sats", 49000)
                .Set("createdAt", invoice.CreatedAt)
                .Set("expiresAt", invoice.ExpiresAt)
                .Set("fiat", Json.Null)
                .Set("note", "C-1")
                .Set("redirectUrl", "https://shop.example/thanks")
                // The rest records of this invoice of the order: written by the integration key alone.
                .Set("restAuthor", rest.Author)
                .Set("restKey", Text.Hex(rest.Key)),
            value);
        var record = Links.ParseValue(value);
        Assert.Equal(invoice.OnchainAddress, record?.OnchainAddress);
        Assert.Equal(49_000, record?.Sats);
        Assert.Equal(invoice.ExpiresAt, record?.ExpiresAt);
        Assert.Equal(rest.Author, record?.Rest?.Author);
        Assert.Equal(rest.Key, record?.Rest?.Key);
    }

    // BlockCypher's times.

    [Fact]
    public void Reads_blockcyphers_times_as_it_writes_them_the_fraction_past_milliseconds_dropped_and_refuses_anything_else()
    {
        static long Utc(int year, int month, int day, int hour, int minute, int second, int millisecond = 0) =>
            new DateTimeOffset(year, month, day, hour, minute, second, millisecond, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(Utc(2026, 10, 10, 13, 5, 12, 345), Explorer.BlockCypherMilliseconds("2026-10-10T13:05:12.345Z"));
        Assert.Equal(Utc(2026, 10, 10, 13, 5, 12, 910), Explorer.BlockCypherMilliseconds("2026-10-10T13:05:12.91Z"));
        Assert.Equal(Utc(2026, 10, 10, 13, 5, 12), Explorer.BlockCypherMilliseconds("2026-10-10T13:05:12Z"));
        // Dropped, never rounded (SPEC.md §31, Explorers).
        Assert.Equal(Utc(2026, 10, 10, 13, 5, 12, 345), Explorer.BlockCypherMilliseconds("2026-10-10T13:05:12.345999999Z"));
        // Year 75, not 1975: before 1970, never a time in a lease.
        Assert.True(Explorer.BlockCypherMilliseconds("0075-01-01T00:00:00Z") < 0);
        foreach (var text in new[]
        {
            "2026-02-30T00:00:00Z", "2026-13-01T00:00:00Z", "2026-10-10T24:00:00Z", "2026-12-31T23:59:60Z", "2026-10-10 13:05:12Z",
            "2026-10-10T13:05:12", "2026-10-10t13:05:12z", "2026-10-10T15:05:12+02:00", "2026-10-10T13:05:12.Z", "2026-10-10T13:05:12.0000000000Z",
            "２０２６-10-10T13:05:12Z", "",
        })
        {
            Assert.Null(Explorer.BlockCypherMilliseconds(text));
        }
    }
}

/// <summary>The payment of an invoice with an address (node's "the payment of an invoice with an address").</summary>
public sealed class OnchainPaymentTests : OnchainTest
{
    private SattlemeClient _client = null!;
    private Invoice _invoice = null!;
    private string _address = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Merchant.PublishLot([Lot[0]], 91);
        _client = Client();
        _invoice = await _client.CreateInvoiceAsync(Sats("P-1", 49_000, 600), Ct);
        _address = _invoice.OnchainAddress!;
    }

    private string SaleAuthor => Derive.SaleKeys(Merchant.IntegrationKey, "P-1").Author;

    /// <summary><paramref name="value"/> without the members <paramref name="names"/>.</summary>
    private static JsonObject Without(JsonObject value, params string[] names)
    {
        var copy = new JsonObject();
        foreach (var name in value.Names.Where(name => !names.Contains(name)))
        {
            copy.Set(name, value[name]!);
        }
        return copy;
    }

    private static string Rfc3339(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Is_unconfirmed_once_enough_is_sent_its_witness_published_then_paid_at_3_confirmations()
    {
        ConformanceTests.AssertJson(
            Status("open").Set("expiresAt", _invoice.ExpiresAt).Set("received", "0").Set("rest", Json.Null),
            JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        var tx = FakeChain.Payment(FakeChain.Txid("pay"), _address, 49_000);
        Merchant.Chain.Add(_address, tx);
        ConformanceTests.AssertJson(
            Status("unconfirmed").Set("received", "49000").Set("confirmations", 0).Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        // Seen while the lease runs: the witness of the order's sale, which the merchant's app reads.
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        var (witness, _) = Assert.Single(WitnessesHeld());
        Assert.Equal((_address, tx.Txid, SaleAuthor, 49_000L, false), (witness.Address, witness.Txid, witness.Sale, witness.Sats, witness.Replacement));
        Merchant.Chain.Confirm(_address, tx.Txid, Merchant.Chain.Height - 1);
        var two = Assert.IsType<PaymentStatus.Unconfirmed>(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(2, two.Confirmations);
        Merchant.Chain.Confirm(_address, tx.Txid, Merchant.Chain.Height - 2);
        // 3 confirmations on the explorer read (mempool.space): paid, no other explorer asked.
        ConformanceTests.AssertJson(
            Status("paid").Set("method", "onchain").Set("received", "49000").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        Assert.All(Merchant.Chain.Asked, href => Assert.StartsWith($"{Protocol.MempoolUrl}/", href, StringComparison.Ordinal));
        // Long after the invoice's end: the witness says it came in time.
        Merchant.Now = _invoice.ExpiresAt + 3600;
        ConformanceTests.AssertJson(
            Status("paid").Set("method", "onchain").Set("received", "49000").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        // One witness: a check that finds it adds nothing.
        Assert.Single(WitnessesHeld());
        Assert.Empty(Merchant.Chain.BlockCypherAsked);
    }

    [Fact]
    public async Task Is_open_while_underpaid_then_expired_with_what_was_received()
    {
        Merchant.Chain.Add(_address, FakeChain.Payment(FakeChain.Txid("part"), _address, 20_000, height: 969_990));
        // Its rest, asked in Lightning too (RestTests).
        var open = Assert.IsType<PaymentStatus.Open>(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal((_invoice.ExpiresAt, "20000", "29000"), (open.ExpiresAt, open.Received, open.Rest?.Sats));
        Merchant.Now = _invoice.ExpiresAt + 121;
        ConformanceTests.AssertJson(Status("expired").Set("received", "20000"), JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
    }

    [Fact]
    public async Task Is_expired_for_a_payment_no_check_saw_received_late_by_blockcyphers_time()
    {
        Merchant.Now = _invoice.ExpiresAt + 3600;
        var tx = FakeChain.Payment(FakeChain.Txid("late"), _address, 49_000);
        Merchant.Chain.Add(_address, tx);
        Merchant.Chain.Received[tx.Txid] = Rfc3339(_invoice.ExpiresAt + 121);
        ConformanceTests.AssertJson(Status("expired").Set("received", "0"), JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        Assert.Equal([$"{Protocol.BlockCypherUrl}/txs/{tx.Txid}?limit=1&includeHex=false"], Merchant.Chain.BlockCypherAsked);
        // Of no order: a witness none, so that the merchant's app takes the address out of the lot.
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        var (witness, _) = Assert.Single(WitnessesHeld());
        Assert.Equal((tx.Txid, (string?)null), (witness.Txid, witness.Sale));
    }

    /// <summary>An explorer's transaction of one output of 1000 sats, its <c>scriptpubkey_address</c> as given (absent when null).</summary>
    private static string ExplorerTx(string? address)
    {
        var output = address is null ? """{"value":1000}""" : $$"""{"value":1000,"scriptpubkey_address":{{address}}}""";
        return $$"""{"txid":"{{FakeChain.Txid("output")}}","vin":[{"txid":"{{FakeChain.Txid("coin")}}","vout":0}],"vout":[""" + output + """],"status":{"confirmed":false}}""";
    }

    [Fact]
    public async Task Fails_with_a_network_error_on_an_explorer_output_whose_address_is_null()
    {
        // SPEC.md §31, "Explorers": `scriptpubkey_address` a string when present (an output without
        // one, as OP_RETURN's, pays no address); null is a failure, as anything else.
        Assert.NotNull(Explorer.ParseTransaction(Json.Parse(ExplorerTx(null))));
        Assert.NotNull(Explorer.ParseTransaction(Json.Parse(ExplorerTx("\"bc1qxyz\""))));
        Assert.Null(Explorer.ParseTransaction(Json.Parse(ExplorerTx("null"))));
        Assert.Null(Explorer.ParseTransaction(Json.Parse(ExplorerTx("1"))));
        var answer = ExplorerTx(null);
        Merchant.Override = url => url.AbsolutePath.EndsWith($"/address/{_address}/txs", StringComparison.Ordinal) ? Answer.Raw($"[{answer}]") : null;
        Assert.IsType<PaymentStatus.Open>(await _client.GetStatusAsync(_invoice, Ct));
        answer = ExplorerTx("null");
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
    }

    [Fact]
    public async Task Fails_with_a_network_error_on_an_explorer_transaction_whose_outputs_hold_more_than_every_bitcoin()
    {
        // SPEC.md §31, "Explorers": outputs that together hold more than 2 100 000 000 000 000 sats
        // (each a safe integer) are no transaction: the answer is a failure, never a witness of such
        // sats (one no reader opens), never an error of the platform.
        string Transaction(long toAddress, long elsewhere) =>
            $$$"""{"txid":"{{{FakeChain.Txid("every bitcoin")}}}","vin":[{"txid":"{{{FakeChain.Txid("coin")}}}","vout":0}],"vout":[{"value":{{{toAddress}}},"scriptpubkey_address":"{{{_address}}}"},{"value":{{{elsewhere}}}}],"status":{"confirmed":false}}""";
        Assert.NotNull(Explorer.ParseTransaction(Json.Parse(Transaction(Protocol.MaxSats - 1, 1))));
        Assert.Null(Explorer.ParseTransaction(Json.Parse(Transaction(Protocol.MaxSats - 1, 2))));
        Assert.Null(Explorer.ParseTransaction(Json.Parse(Transaction(Protocol.MaxSafeInteger, Protocol.MaxSafeInteger))));
        var answer = Transaction(Protocol.MaxSats - 1, 2);
        Merchant.Override = url => url.AbsolutePath.EndsWith($"/address/{_address}/txs", StringComparison.Ordinal) ? Answer.Raw($"[{answer}]") : null;
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
        Assert.Empty(WitnessesHeld());
    }

    [Fact]
    public async Task Judges_a_payment_at_the_time_the_explorer_listed_it()
    {
        // SPEC.md §31, step 3.4: "listed now, it was broadcast by now" needs a now read after the
        // listing. The lease ends while the explorer is asked: by the time read before, the payment
        // it lists would be in time; listed after the end, it is late (BlockCypher does not know it
        // yet: received after now, so after the end).
        var end = _invoice.ExpiresAt + 120;
        Merchant.Now = end;
        var tx = FakeChain.Payment(FakeChain.Txid("listed after the end"), _address, 49_000);
        Merchant.Chain.Add(_address, tx);
        Merchant.Override = url =>
        {
            if (url.AbsolutePath.EndsWith($"/address/{_address}/txs", StringComparison.Ordinal))
            {
                Merchant.Now = end + 1;
            }
            return null;
        };
        ConformanceTests.AssertJson(Status("expired").Set("received", "0"), JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        Assert.Equal([$"{Protocol.BlockCypherUrl}/txs/{tx.Txid}?limit=1&includeHex=false"], Merchant.Chain.BlockCypherAsked);
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        var (witness, _) = Assert.Single(WitnessesHeld());
        Assert.Equal((tx.Txid, (string?)null), (witness.Txid, witness.Sale));
    }

    [Fact]
    public async Task Writes_no_witness_none_over_a_witness_of_a_newer_format_naming_a_late_payment()
    {
        // SPEC.md §12: a record of a newer format is never written over. One at the witness address
        // of (A, T, none) names T: no witness none of T is published there. And it is logged.
        Merchant.Now = _invoice.ExpiresAt + 3600;
        var tx = FakeChain.Payment(FakeChain.Txid("late"), _address, 49_000);
        Merchant.Chain.Add(_address, tx);
        Merchant.Chain.Received[tx.Txid] = Rfc3339(_invoice.ExpiresAt + 121);
        var seen = Witnesses.SeenOf(Merchant.IntegrationKey);
        var d = Witnesses.WitnessAddress(seen.AddressKey, _address, tx.Txid, null);
        var newer = Events.Sign(
            Merchant.Now - 60,
            30078,
            [["d", d], ["o", Witnesses.OrderTag(seen.AddressKey, _address, null)], ["o", Witnesses.AddressTag(seen.AddressKey, _address)]],
            "#",
            seen.SecretKey,
            RandomSource.Secure).ToJson();
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Take(newer);
        }
        var logger = new ListLogger();
        var client = Client(setup => setup with { Logger = logger });
        ConformanceTests.AssertJson(Status("expired").Set("received", "0"), JsonOf(await client.GetStatusAsync(_invoice, Ct)));
        // Late all the same (BlockCypher was asked); nothing written at that witness address.
        Assert.Single(Merchant.Chain.BlockCypherAsked);
        Assert.DoesNotContain(Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Received), e => Records.DTagOf(e) == d);
        Assert.All(Merchant.KeyRelays, url => Assert.Contains(Merchant.Net.Get(url).Events, e => ((JsonObject)e).SOrNull("id") == newer.S("id")));
        Assert.Contains(logger.Messages, message => message.Contains("witness", StringComparison.Ordinal) && message.Contains("newer format", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Counts_a_payment_no_check_saw_that_blockcypher_received_in_time()
    {
        Merchant.Now = _invoice.ExpiresAt + 3600;
        var tx = FakeChain.Payment(FakeChain.Txid("in time"), _address, 49_000);
        Merchant.Chain.Add(_address, tx);
        Merchant.Chain.Received[tx.Txid] = Rfc3339(_invoice.ExpiresAt + 100);
        var status = Assert.IsType<PaymentStatus.Unconfirmed>(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal("49000", status.Received);
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        var (witness, _) = Assert.Single(WitnessesHeld());
        Assert.Equal((tx.Txid, SaleAuthor, false), (witness.Txid, witness.Sale, witness.Replacement));
        // Its witness spares the next check the question.
        await _client.GetStatusAsync(_invoice, Ct);
        Assert.Single(Merchant.Chain.BlockCypherAsked);
    }

    [Fact]
    public async Task Counts_a_fee_bump_after_the_leases_end_of_a_payment_seen_in_time()
    {
        var first = FakeChain.Payment(FakeChain.Txid("first"), _address, 49_000);
        Merchant.Chain.Add(_address, first);
        await _client.GetStatusAsync(_invoice, Ct);
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        Merchant.Now = _invoice.ExpiresAt + 3600;
        Merchant.Chain.Drop(_address, first.Txid);
        var bump = FakeChain.Payment(FakeChain.Txid("bump"), _address, 49_000,
            [.. first.Vin.Select(input => $"{input.Txid}:{input.Vout}"), $"{FakeChain.Txid("fee")}:1"]);
        Merchant.Chain.Add(_address, bump);
        var status = Assert.IsType<PaymentStatus.Unconfirmed>(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(("49000", new[] { bump.Txid }), (status.Received, status.Txids.ToArray()), new TupleComparer());
        await WaitUntilAsync(() => WitnessesHeld().Any(pair => pair.Witness.Txid == bump.Txid));
        Assert.Contains(WitnessesHeld(), pair => pair.Witness.Txid == bump.Txid && pair.Witness.Sale == SaleAuthor && pair.Witness.Replacement);
        // Nothing to ask BlockCypher: all of it stands for the payment it replaces.
        Assert.Empty(Merchant.Chain.BlockCypherAsked);
    }

    /// <summary>Compares a received amount and txids.</summary>
    private sealed class TupleComparer : IEqualityComparer<(string, string[])>
    {
        public bool Equals((string, string[]) x, (string, string[]) y) => x.Item1 == y.Item1 && x.Item2.SequenceEqual(y.Item2);

        public int GetHashCode((string, string[]) obj) => obj.Item1.GetHashCode(StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fails_with_a_network_error_when_the_explorer_does_not_answer_unless_lightning_was_paid()
    {
        Merchant.Chain.Down.Add("explorer");
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
        Merchant.PayInvoice(_invoice.PaymentHash!);
        var paid = Assert.IsType<PaymentStatus.Paid>(await _client.GetStatusAsync(_invoice, Ct));
        Assert.Equal(PaymentMethod.Lightning, paid.Method);
    }

    [Fact]
    public async Task Is_paid_by_its_lightning_invoice_when_the_merchants_relays_do_not_answer()
    {
        // SPEC.md §14: a paid Lightning invoice wins over every failure of the on-chain part, not
        // only revoked. The merchant's relays down, the channel is unread (network): the check of the
        // invoice with an address fails so, until its Lightning invoice is paid; then it is paid, and
        // so is the wait.
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Down.Add(url);
        }
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
        Merchant.PayInvoice(_invoice.PaymentHash!);
        Assert.Equal(PaymentMethod.Lightning, Assert.IsType<PaymentStatus.Paid>(await _client.GetStatusAsync(_invoice, Ct)).Method);
        var final = await _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(PaymentMethod.Lightning, Assert.IsType<PaymentStatus.Paid>(final).Method);
    }

    [Fact]
    public async Task Is_paid_by_its_lightning_invoice_when_the_integrations_channel_is_not_found()
    {
        // SPEC.md §14: the channel gone from the merchant's relays (channel_not_found), the check of
        // the invoice with an address fails so, until its Lightning invoice is paid; then it is paid,
        // and so is the wait.
        var channel = Derive.ChannelKeys(Merchant.IntegrationKey).Address;
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).RemoveWhere(e => Records.DTagOf(e) == channel);
        }
        await Fails<ChannelNotFoundException>(() => _client.GetStatusAsync(_invoice, Ct));
        Merchant.PayInvoice(_invoice.PaymentHash!);
        Assert.Equal(PaymentMethod.Lightning, Assert.IsType<PaymentStatus.Paid>(await _client.GetStatusAsync(_invoice, Ct)).Method);
        var final = await _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(PaymentMethod.Lightning, Assert.IsType<PaymentStatus.Paid>(final).Method);
    }

    [Fact]
    public async Task Is_found_by_the_orders_next_invoice_pending_while_confirmed_then_paid()
    {
        var tx = FakeChain.Payment(FakeChain.Txid("order"), _address, 49_000);
        Merchant.Chain.Add(_address, tx);
        await _client.GetStatusAsync(_invoice, Ct);
        await WaitUntilAsync(() => WitnessesHeld().Count == 1);
        Merchant.Now = _invoice.ExpiresAt + 600;
        var pending = await Fails<InvoicePendingException>(() => _client.CreateInvoiceAsync(Sats("P-1", 49_000), Ct));
        Assert.Equal(_invoice.Bolt11, pending.Invoice.Bolt11);
        Assert.Equal(_address, pending.Invoice.OnchainAddress);
        Merchant.Chain.Confirm(_address, tx.Txid, Merchant.Chain.Height - 5);
        var paid = await Fails<OrderPaidException>(() => _client.CreateInvoiceAsync(Sats("P-1", 49_000), Ct));
        Assert.Null(paid.Preimage);
        ConformanceTests.AssertJson(
            Status("paid").Set("method", "onchain").Set("received", "49000").Set("txids", new JsonArray().Add(Json.Of(tx.Txid))),
            Json.Parse(paid.Status.ToJson()));
    }

    [Fact]
    public async Task Is_found_by_find_invoices_with_its_address_an_order_paid_onchain_only_too()
    {
        Merchant.Pay["maxSendable"] = 1_000_000L;
        Merchant.PublishLot([Lot[1]], 92);
        var onchainOnly = await _client.CreateInvoiceAsync(Sats("P-2", 2_000_000, note: "Big"), Ct);
        var found = (await _client.FindInvoicesAsync("P-1", Ct))[0];
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("ref", "P-1")
                .Set("bolt11", _invoice.Bolt11!)
                .Set("paymentHash", _invoice.PaymentHash!)
                .Set("verifyUrl", _invoice.VerifyUrl!)
                .Set("onchainAddress", _address)
                .Set("paymentUri", _invoice.PaymentUri)
                .Set("sats", "49000")
                .Set("fiat", Json.Null)
                .Set("note", "P-1")
                .Set("createdAt", _invoice.CreatedAt)
                .Set("expiresAt", _invoice.ExpiresAt)
                .Set("declaredAt", Merchant.Now),
            Json.Parse(found.ToJson()));
        var big = Assert.Single(await _client.FindInvoicesAsync("P-2", Ct));
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("ref", "P-2")
                .Set("bolt11", Json.Null)
                .Set("paymentHash", Json.Null)
                .Set("verifyUrl", Json.Null)
                .Set("onchainAddress", onchainOnly.OnchainAddress!)
                .Set("paymentUri", onchainOnly.PaymentUri)
                .Set("sats", "2000000")
                .Set("fiat", Json.Null)
                .Set("note", "Big")
                .Set("createdAt", onchainOnly.CreatedAt)
                .Set("expiresAt", onchainOnly.ExpiresAt)
                // Its confirmed lease: marked a second after the lease.
                .Set("declaredAt", onchainOnly.CreatedAt + 1),
            Json.Parse(big.ToJson()));
        // Pending: its declaration and its lease published again, nothing else made.
        var before = Merchant.Invoices.Count;
        await Fails<InvoicePendingException>(() => _client.CreateInvoiceAsync(Sats("P-2", 2_000_000), Ct));
        Assert.Equal(before, Merchant.Invoices.Count);
    }

    [Fact]
    public async Task Refuses_a_stored_invoice_with_an_address_but_no_reference()
    {
        var json = Without((JsonObject)Json.Parse(_invoice.ToJson())!, "ref");
        await Fails<InvalidOrderException>(() => _client.GetStatusAsync(InvoiceToCheck.FromJson(json.Write()), Ct));
        var other = (JsonObject)Json.Parse(_invoice.ToJson())!;
        other.Set("onchainAddress", "bc1qnotanaddress");
        await Fails<InvalidOrderException>(() => _client.GetStatusAsync(Invoice.FromJson(other.Write()), Ct));
    }

    [Fact]
    public async Task Reads_an_invoice_without_an_address_field_as_lightning_only()
    {
        var json = Without((JsonObject)Json.Parse(_invoice.ToJson())!, "onchainAddress", "paymentUri");
        Merchant.Chain.Down.Add("explorer");
        var status = Assert.IsType<PaymentStatus.Open>(await _client.GetStatusAsync(InvoiceToCheck.FromJson(json.Write()), Ct));
        Assert.Equal("0", status.Received);
    }
}
