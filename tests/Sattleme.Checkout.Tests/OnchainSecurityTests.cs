using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// Attacks on on-chain payments (S1 to S6; SPEC.md §13, §21, §31), end to end against local relays
/// and fakes of the explorers, as node's test/onchain-security.test.ts. Each test states what must hold.
/// </summary>
public sealed class OnchainSecurityTests : MerchantTest
{
    private static readonly string[] Lot = [FakeChain.DepositAddress(1), FakeChain.DepositAddress(2), FakeChain.DepositAddress(3)];

    private Sale SaleOfRef(string reference) =>
        Derive.SaleOf(Merchant.IntegrationKey, Registry.Of(Text.Hex(Merchant.RegistryKey), Merchant.Reader), reference);

    /// <summary>Reproducible random bytes (node's <c>seeded</c>).</summary>
    private sealed class Seeded(int seed) : RandomNumberGenerator
    {
        private int _counter;

        public override void GetBytes(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            GetBytes(data.AsSpan());
        }

        public override void GetBytes(Span<byte> data)
        {
            for (var i = 0; i < data.Length; i += 32)
            {
                var block = SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}/{_counter++}"));
                block.AsSpan(0, Math.Min(32, data.Length - i)).CopyTo(data[i..]);
            }
        }
    }

    /// <summary>Zero bytes: the auxiliary random bytes of the junk's signatures.</summary>
    private sealed class Zeros : RandomNumberGenerator
    {
        public override void GetBytes(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            Array.Clear(data);
        }

        public override void GetBytes(Span<byte> data) => data.Clear();
    }

    /// <summary>The lease of <paramref name="address"/> by the sale of <paramref name="reference"/>, from <paramref name="createdAt"/> for <paramref name="seconds"/>.</summary>
    private JsonObject LeaseBy(string reference, string address, long? createdAt = null, long seconds = 900, RandomNumberGenerator? random = null)
    {
        var at = createdAt ?? Merchant.Now;
        return Leases.Event(
            SaleOfRef(reference),
            new LeaseTerms(address, 1000, null, null, at, at + seconds, new DeclaredPrice(1000, 0, "SAT"), reference, 0, null),
            at,
            random is null ? RandomSource.Secure : new RandomSource(random)).ToJson();
    }

    /// <summary>A record anybody writes at a registry address (it is public): a throwaway key signs it.</summary>
    private static JsonObject Junk(string d, long createdAt, int seed, string content = "x") =>
        Events.Sign(createdAt, 30078, [["d", d]], content, SHA256.HashData(Encoding.UTF8.GetBytes($"throwaway {seed}")), new RandomSource(new Zeros())).ToJson();

    /// <summary>Every relay of the key takes <paramref name="event"/>.</summary>
    private void Everywhere(JsonObject @event)
    {
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Take(@event);
        }
    }

    private List<LocalRelay> Relays() => [.. Merchant.KeyRelays.Select(url => Merchant.Net.Get(url))];

    private string D0 => Address.LeaseAddress(Merchant.RegistryKey, Lot[0]);

    private static Order Sats(string reference, long sats, int? durationSeconds = null) => new() { Ref = reference, Sats = sats, DurationSeconds = durationSeconds };

    // S5: a paged read of the leases misses a lease every relay holds.

    [Fact]
    public async Task S5_control_another_orders_lease_keeps_the_address()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Everywhere(LeaseBy("HOLDER", Lot[0]));
        Assert.Null((await Client().CreateInvoiceAsync(Sats("S5-0", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task S5_ties_a_page_of_records_of_the_leases_very_second_with_lower_ids()
    {
        Merchant.PublishLot([Lot[0]], 91);
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour { Cap = 500 };
        }
        // At equal created_at, the lowest id first (NIP-01; strfry: the last stored first).
        JsonObject lease;
        var seed = 0;
        do
        {
            lease = LeaseBy("HOLDER", Lot[0], random: new Seeded(seed++));
        }
        while (string.CompareOrdinal(lease.S("id"), "c") < 0);
        Everywhere(lease);
        for (int i = 0, made = 0; made < 500; i++)
        {
            var record = Junk(D0, lease.L("created_at"), i);
            if (string.CompareOrdinal(record.S("id"), lease.S("id")) < 0)
            {
                Everywhere(record);
                made++;
            }
        }
        Assert.Null((await Client().CreateInvoiceAsync(Sats("S5-1", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task S5_unusable_dates_a_page_of_records_dated_beyond_2_to_the_53()
    {
        Merchant.PublishLot([Lot[0]], 91);
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour { Cap = 500 };
        }
        Everywhere(LeaseBy("HOLDER", Lot[0]));
        for (var i = 0; i < 500; i++)
        {
            var record = Junk(D0, (1L << 53) + (2 * (i + 1)), i);
            // As a relay that keeps any date stores it (strfry refuses one more than 900 s ahead).
            foreach (var relay in Relays())
            {
                relay.Store(record);
            }
        }
        Assert.Null((await Client().CreateInvoiceAsync(Sats("S5-2", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task S5_volume_more_than_20_pages_of_records_newer_than_the_lease()
    {
        Merchant.PublishLot([Lot[0]], 91);
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour { Cap = 100 };
        }
        Everywhere(LeaseBy("HOLDER", Lot[0], Merchant.Now - 600));
        for (var i = 0; i < 2001; i++)
        {
            Everywhere(Junk(D0, Merchant.Now - 599 + (i % 500), i));
        }
        Assert.Null((await Client().CreateInvoiceAsync(Sats("S5-3", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task S5_order_a_relay_that_answers_a_filter_without_a_limit_oldest_first()
    {
        Merchant.PublishLot([Lot[0]], 91);
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour { OldestFirstWithoutLimit = true };
        }
        Everywhere(LeaseBy("HOLDER", Lot[0]));
        for (var i = 0; i < 1000; i++)
        {
            Everywhere(Junk(D0, Merchant.Now - 7000 + i, i));
        }
        Assert.Null((await Client().CreateInvoiceAsync(Sats("S5-4", 49_000), Ct)).OnchainAddress);
    }

    // S4: records of a newer format, signed by any key, hold every address.

    [Fact]
    public async Task S4_an_empty_content_at_each_registry_address_takes_onchain_away()
    {
        Merchant.PublishLot(Lot, 91);
        for (var i = 0; i < Lot.Length; i++)
        {
            Everywhere(Junk(Address.LeaseAddress(Merchant.RegistryKey, Lot[i]), Merchant.Now, 10_000 + i, ""));
        }
        Assert.NotNull((await Client().CreateInvoiceAsync(Sats("S4-1", 49_000), Ct)).OnchainAddress);
    }

    [Fact]
    public async Task S4_each_such_record_costs_no_signature_check()
    {
        Merchant.PublishLot([Lot[0]], 91);
        for (var i = 0; i < 1000; i++)
        {
            Everywhere(Junk(D0, Merchant.Now - i, 20_000 + i, "#"));
        }
        var verifications = SignatureCount.Start();
        await Client().CreateInvoiceAsync(Sats("S4-2", 49_000), Ct);
        // The channel, the lot, the order's own records: a handful. Never one per junk record.
        Assert.True(verifications.Value is > 0 and < 50, $"{verifications.Value} signatures checked");
    }

    [Fact]
    public async Task S4_a_lease_of_a_newer_format_sealed_with_the_registry_key_holds_its_address_and_is_warned_of()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var secret = SHA256.HashData("a sale of a newer version"u8);
        var author = Secp256k1.PublicKeyOf(secret);
        var newer = Records.Seal("registry-onchain", new JsonObject().Set("version", 2), secret, Derive.OuterKey(Merchant.RegistryKey, D0, author), D0,
            Merchant.Now - 60, RandomSource.Secure).ToJson();
        Everywhere(newer);
        var logger = new ListLogger();
        var invoice = await Client(setup => setup with { Logger = logger }).CreateInvoiceAsync(Sats("S4-3", 49_000), Ct);
        Assert.Null(invoice.OnchainAddress);
        Assert.Contains(logger.Messages, message => message.Contains("a lease of the integration's addresses has a newer format", StringComparison.Ordinal));
    }

    // S1: an earlier invoice whose lease was never confirmed is handed out again.

    private static string? HandedOut(object? again) => again switch
    {
        InvoicePendingException pending => pending.Invoice.OnchainAddress,
        Exception => null,
        Invoice invoice => invoice.OnchainAddress,
        _ => null,
    };

    private async Task<object?> CallAsync(Order order)
    {
        try
        {
            return await Client().CreateInvoiceAsync(order, Ct);
        }
        catch (SattlemeException error)
        {
            return error;
        }
    }

    [Fact]
    public async Task S1_an_order_paid_onchain_only_whose_lease_reached_one_relay()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var author = SaleOfRef("S1-R").Author;
        var start = Merchant.Now;
        // r1 takes the order's lease and nothing after it (its withdrawal is lost); r2 and r3 refuse.
        r1.Behaviour = new RelayBehaviour { RefuseEvent = e => e.S("pubkey") == author && e.L("created_at") > start ? "error: down" : null };
        r2.Behaviour = new RelayBehaviour { RefuseEvent = e => e.S("pubkey") == author ? "error: down" : null };
        r3.Behaviour = new RelayBehaviour { RefuseEvent = e => e.S("pubkey") == author ? "error: down" : null };
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("S1-R", 49_000), Ct));

        // Another order while r1 is slow: r2 and r3, which never got that lease, answer first.
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        r2.Behaviour = new RelayBehaviour();
        r3.Behaviour = new RelayBehaviour();
        var x = await CallAsync(Sats("S1-X", 49_000));
        var xHolds = x is Invoice invoice && invoice.OnchainAddress == Lot[0];

        // The first order again while r2 is slow: r1, which holds its lease, answers.
        r1.Behaviour = new RelayBehaviour();
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var again = await CallAsync(Sats("S1-R", 49_000));
        // Never both: the address handed out to this order while the other holds it.
        Assert.False(xHolds && HandedOut(again) == Lot[0]);
    }

    [Fact]
    public async Task S1_an_invoice_with_lightning_whose_declaration_failed_its_withdrawal_on_one_relay()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var author = SaleOfRef("S1-L").Author;
        var d = D0;
        var start = Merchant.Now;
        bool IsLeaseRecord(JsonObject e) => Records.DTagOf(e) == d;
        bool Mine(JsonObject e) => e.S("pubkey") == author;
        // r1: the lease and the declaration, not the withdrawal. r2: the lease and the withdrawal,
        // not the declaration. r3: the lease only.
        r1.Behaviour = new RelayBehaviour { RefuseEvent = e => Mine(e) && IsLeaseRecord(e) && e.L("created_at") > start ? "error: down" : null };
        r2.Behaviour = new RelayBehaviour { RefuseEvent = e => Mine(e) && !IsLeaseRecord(e) ? "error: down" : null };
        r3.Behaviour = new RelayBehaviour { RefuseEvent = e => Mine(e) && (!IsLeaseRecord(e) || e.L("created_at") > start) ? "error: down" : null };
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("S1-L", 49_000), Ct));

        // Another order while r1 is slow: r2's withdrawal frees the address.
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        r2.Behaviour = new RelayBehaviour();
        r3.Behaviour = new RelayBehaviour();
        var x = await Client().CreateInvoiceAsync(Sats("S1-X", 49_000), Ct);
        var xHolds = x.OnchainAddress == Lot[0];

        // The first order again while r2 is slow.
        r1.Behaviour = new RelayBehaviour();
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var again = await CallAsync(Sats("S1-L", 49_000));
        Assert.False(xHolds && HandedOut(again) == Lot[0]);
    }

    // S2: a transaction evicted, then broadcast again during a later lease, pays two orders.

    private static string Rfc3339(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public async Task S2_the_first_orders_witness_names_it()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var p = await client.CreateInvoiceAsync(Sats("S2-P", 49_000, 600), Ct);
        var address = p.OnchainAddress!;
        // Paid with a very low fee, seen while P's lease runs: P's witness.
        var t = FakeChain.Payment(FakeChain.Txid("S2 low fee"), address, 49_000);
        Merchant.Chain.Add(address, t);
        Assert.Equal(PaymentState.Unconfirmed, (await client.GetStatusAsync(p, Ct)).State);
        // Evicted from the mempools: the explorer lists nothing for the address.
        Merchant.Chain.Drop(address, t.Txid);
        Merchant.Now = p.ExpiresAt + 120 + 301;
        Assert.Equal("""{"state":"expired","received":"0"}""", (await client.GetStatusAsync(p, Ct)).ToJson());

        var n = await client.CreateInvoiceAsync(Sats("S2-N", 49_000, 600), Ct);
        // The payer's wallet broadcasts T again during N's lease; it is mined.
        Merchant.Chain.Add(address, t);
        if (n.OnchainAddress == address)
        {
            await client.GetStatusAsync(n, Ct);
        }
        Merchant.Chain.Confirm(address, t.Txid, Merchant.Chain.Height - 5);
        // The payer asks for P again: the shop checks P's earlier invoice.
        var pAgain = await CallAsync(Sats("S2-P", 49_000));
        var nPaid = n.OnchainAddress == address && (await client.GetStatusAsync(n, Ct)).State == PaymentState.Paid;
        var pPaid = pAgain is OrderPaidException;
        // One transaction, one order.
        Assert.False(nPaid && pPaid);
    }

    [Fact]
    public async Task S2_no_check_saw_it_while_the_first_lease_ran_blockcyphers_time()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client();
        var p = await client.CreateInvoiceAsync(Sats("S2-Q", 49_000, 600), Ct);
        var address = p.OnchainAddress!;
        var t = FakeChain.Payment(FakeChain.Txid("S2 unseen"), address, 49_000);
        // BlockCypher received it while P's lease ran; no check of P saw it; it is evicted.
        Merchant.Chain.Received[t.Txid] = Rfc3339(p.CreatedAt + 10);
        Merchant.Now = p.ExpiresAt + 120 + 301;
        Assert.Equal("""{"state":"expired","received":"0"}""", (await client.GetStatusAsync(p, Ct)).ToJson());

        var n = await client.CreateInvoiceAsync(Sats("S2-M", 49_000, 600), Ct);
        Assert.Equal(address, n.OnchainAddress);
        Merchant.Chain.Add(address, t);
        var unconfirmed = Assert.IsType<PaymentStatus.Unconfirmed>(await client.GetStatusAsync(n, Ct));
        Assert.Equal("49000", unconfirmed.Received);
        Merchant.Chain.Confirm(address, t.Txid, Merchant.Chain.Height - 5);
        var pAgain = await CallAsync(Sats("S2-Q", 49_000));
        var nPaid = (await client.GetStatusAsync(n, Ct)).State == PaymentState.Paid;
        Assert.False(nPaid && pAgain is OrderPaidException);
    }

    // S3: the witness of an earlier invoice of the order counts for a later one.

    [Fact]
    public async Task S3_an_underpayment_of_an_expired_invoice_counts_again_for_the_next_one()
    {
        Merchant.PublishLot([Lot[0]], 91);
        // On-chain only: no rest invoice is asked.
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("S3-R", 49_000, 600), Ct);
        var address = first.OnchainAddress!;
        var t = FakeChain.Payment(FakeChain.Txid("S3 part"), address, 30_000);
        Merchant.Chain.Add(address, t);
        Assert.Equal("30000", Assert.IsType<PaymentStatus.Open>(await client.GetStatusAsync(first, Ct)).Received);
        Merchant.Now = first.ExpiresAt + 121;
        // Underpaid for good: the merchant settles the 30 000 sats with the customer.
        Assert.Equal("""{"state":"expired","received":"30000"}""", (await client.GetStatusAsync(first, Ct)).ToJson());
        // T leaves the mempool (evicted).
        Merchant.Chain.Drop(address, t.Txid);
        Merchant.Now = first.ExpiresAt + 120 + 301;
        var second = await CallAsync(Sats("S3-R", 49_000, 600));
        if (second is Exception error)
        {
            // No address for it (the fix): nothing can count twice.
            Assert.IsType<OnchainUnavailableException>(error);
            return;
        }
        var invoice = (Invoice)second!;
        Assert.Equal(address, invoice.OnchainAddress);
        // T broadcast again after the second invoice's end: late, whatever its witness.
        Merchant.Now = invoice.ExpiresAt + 3600;
        Merchant.Chain.Add(address, t);
        Assert.Equal("""{"state":"expired","received":"0"}""", (await client.GetStatusAsync(invoice, Ct)).ToJson());
    }

    [Fact]
    public async Task S3_a_witness_of_the_earlier_invoice_made_after_the_later_one_leased_the_address()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var client = Client();
        var first = await client.CreateInvoiceAsync(Sats("S3-Q", 49_000, 600), Ct);
        var address = first.OnchainAddress!;
        var t = FakeChain.Payment(FakeChain.Txid("S3 unseen part"), address, 30_000);
        // Received by BlockCypher while the first lease ran; no check saw it; then evicted.
        Merchant.Chain.Received[t.Txid] = Rfc3339(first.CreatedAt + 10);
        // Beyond the reads of leases (7200 s), where the order's own records keep it off the address.
        Merchant.Now = first.CreatedAt + 7300;
        Assert.Equal("""{"state":"expired","received":"0"}""", (await client.GetStatusAsync(first, Ct)).ToJson());
        var second = await client.CreateInvoiceAsync(Sats("S3-Q", 49_000, 600), Ct);
        Assert.Equal(address, second.OnchainAddress);
        // T comes back after the second invoice's end; the first invoice is checked first.
        Merchant.Now = second.ExpiresAt + 3600;
        Merchant.Chain.Add(address, t);
        var firstStatus = await client.GetStatusAsync(first, Ct);
        var secondStatus = await client.GetStatusAsync(second, Ct);
        var counted = new[] { firstStatus, secondStatus }.Count(status => ((JsonObject)Json.Parse(status.ToJson())!).SOrNull("received") == "30000");
        // T was received once: it counts for one invoice at most.
        Assert.True(counted <= 1);
    }

    // S6: a hostile relay hides a lease from the majority that reads.

    [Fact]
    public async Task S6_the_lease_reached_h_and_r2_only_h_and_r1_answer_first()
    {
        // The confirmation reads on every relay (SPEC.md §13): r2, late but in time, shows the lease.
        Merchant.PublishLot([Lot[0]], 91);
        var (h, r2) = (Relays()[1], Relays()[2]);
        var lease = LeaseBy("S6-A", Lot[0]);
        // r1 refused it.
        h.Take(lease);
        r2.Take(lease);
        h.Behaviour = new RelayBehaviour { Hide = e => e.SOrNull("id") == lease.S("id") };
        // r2 answers its reads 1.5 s late, well within the timeout (4 s): H and r1 answer first,
        // whatever the load of the machine running the test.
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 1500 };
        var invoice = await Client(setup => setup with { RelayTimeoutMs = 4000 }).CreateInvoiceAsync(Sats("S6-B", 49_000), Ct);
        Assert.Null(invoice.OnchainAddress);
    }

    [Fact]
    public async Task A_relay_still_reading_when_the_confirmation_goes_on_has_not_answered()
    {
        // SPEC.md §13: "answered" counts the relays whose read ended, and nothing else. r3 is down;
        // r1's reads end incomplete (a second of more records than a page holds), each page 400 ms
        // late; r2 sends the first page of the confirmation and never its second. When r1's read
        // ends, a majority can no longer read completely: the read goes on, r2 still reading. Its
        // page is events, not an answer: one relay of three answered, `network` (not "no address").
        Merchant.PublishLot([Lot[0]], 91);
        var (r1, r2) = (Relays()[0], Relays()[1]);
        Merchant.Net.Down.Add(Merchant.KeyRelays[2]);
        for (var i = 0; i < 150; i++)
        {
            r1.Store(Junk(D0, Merchant.Now - 100, 30_000 + i));
        }
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 400 };
        var junk = Enumerable.Range(0, 150).Select(i => Junk(D0, Merchant.Now - 1000 + i, 31_000 + i)).ToList();
        var once = new Once();
        r2.Behaviour = new RelayBehaviour
        {
            // The lease arrived: from now on r2 holds a full page of records before it, at seconds of their own.
            OnEvent = (@event, relay) => once.Run(() => junk.ForEach(relay.Store)),
            MuteQuery = filter => filter.Until is not null && filter.D?.Contains(D0) == true,
        };
        await Assert.ThrowsAsync<NetworkException>(() => Client(setup => setup with { RelayTimeoutMs = 5000 }).CreateInvoiceAsync(Sats("S6-C", 49_000), Ct));
        Assert.True(once.Done);
        // The confirmation asked r2 for its second page, which never came.
        Assert.Contains(r2.Queries, filter => filter.Until is not null);
    }

    [Fact]
    public async Task Leases_no_address_an_event_of_the_seen_author_names_whether_or_not_it_opens_as_a_witness()
    {
        // SPEC.md §31, leasing step 3: an event of the seen author that checks out, with an
        // address's tag as an `o` tag, names that address, whether or not it opens as a witness.
        // One that does not check out names nothing.
        var seen = Witnesses.SeenOf(Merchant.IntegrationKey);
        Everywhere(Events.Sign(Merchant.Now - 60, 30078, [["d", new string('a', 64)], ["o", Witnesses.AddressTag(seen.AddressKey, Lot[0])]], "not a witness",
            seen.SecretKey, RandomSource.Secure).ToJson());
        Everywhere(Events.Sign(Merchant.Now - 60, 30078, [["d", new string('b', 64)], ["o", Witnesses.AddressTag(seen.AddressKey, Lot[1])]], "not a witness",
            seen.SecretKey, RandomSource.Secure).ToJson().Set("sig", string.Concat(Enumerable.Repeat("00", 64))));
        Merchant.PublishLot([Lot[0]], 91);
        Assert.Null((await Client().CreateInvoiceAsync(Sats("N-1", 49_000), Ct)).OnchainAddress);
        Merchant.PublishLot([Lot[1]], 92);
        Assert.Equal(Lot[1], (await Client().CreateInvoiceAsync(Sats("N-2", 49_000), Ct)).OnchainAddress);
    }

    // Absent is not null where SPEC.md says null.

    [Theory]
    [InlineData("invoice")]
    [InlineData("verifyUrl")]
    [InlineData("invoice verifyUrl")]
    public void Opens_no_lease_as_the_sales_whose_inside_lacks_its_invoice_or_verify_url(string absent)
    {
        // SPEC.md §31: `invoice` and `verifyUrl` both null for an order paid on-chain only.
        var sale = SaleOfRef("ABSENT");
        var at = Merchant.Now;
        var outerKey = Derive.OuterKey(sale.Registry.Key, D0, sale.Author);
        var lease = Leases.Event(sale, new LeaseTerms(Lot[0], 1000, null, null, at, at + 900, new DeclaredPrice(1000, 0, "SAT"), "ABSENT", 0, null), at, RandomSource.Secure);
        Assert.Equal(SaleLeaseKind.Lease, Leases.OpenSaleLease(lease.ToJson(), sale)?.Kind);
        var outside = ((JsonObject)Json.Parse(Nip44.Decrypt(lease.Content, outerKey))!).O("v");
        var inside = (JsonObject)Json.Parse(Nip44.Decrypt(outside.S("sealed"), sale.InnerKey))!;
        Assert.Equal((Json.Null, Json.Null), (inside["invoice"], inside["verifyUrl"]));
        var without = new JsonObject();
        foreach (var name in inside.Names.Where(name => !absent.Split(' ').Contains(name)))
        {
            without.Set(name, inside[name]!);
        }
        var changed = new JsonObject()
            .Set("version", 1)
            .Set("end", outside.L("end"))
            .Set("sealed", Nip44.Encrypt(without.Write(), sale.InnerKey, RandomSource.Secure));
        var @event = Records.Seal("registry-onchain", changed, sale.SecretKey, outerKey, D0, at, RandomSource.Secure).ToJson();
        Assert.Null(Leases.OpenSaleLease(@event, sale));
    }

    // Copies of a record under ids of their own: a read keeps none of them whole.

    /// <summary><paramref name="event"/> with another tag and date, its id recomputed, its signature left as it is.</summary>
    private static JsonObject CopyOf(JsonObject @event, int index, string filler)
    {
        var tags = @event.A("tags").Items.Cast<JsonArray>()
            .Select(tag => (IReadOnlyList<string>)[.. tag.Items.Select(item => JsonRead.String(item)!)])
            .Append(["x", filler])
            .ToList();
        var createdAt = @event.L("created_at") - 1 - index;
        var id = Text.Hex(Events.Hash(@event.S("pubkey"), createdAt, 30078, tags, @event.S("content")));
        return new NostrEvent(id, @event.S("pubkey"), createdAt, 30078, tags, @event.S("content"), @event.S("sig")).ToJson();
    }

    [Fact]
    public async Task A_lease_of_each_copy_only_its_id_author_date_and_signature_are_kept()
    {
        var lease = LeaseBy("OTHER", Lot[0], Merchant.Now - 60);
        Everywhere(lease);
        var filler = new string('y', 50_000);
        // Relays that keep them all (anybody can write at a lease's address): read on any majority.
        var copies = Enumerable.Range(0, 200).Select(i => CopyOf(lease, i, filler)).ToList();
        foreach (var relay in Relays())
        {
            foreach (var copy in copies)
            {
                relay.Store(copy);
            }
        }
        // 30 MB a read: a timeout that a loaded machine meets too.
        var pool = new RelayPool(Merchant.Net, 20_000, RandomSource.Secure, () => Merchant.Now, Ct);
        try
        {
            var read = await Leases.ReadAsync(pool, Merchant.RegistryKey, [Lot[0]], Merchant.KeyRelays, Merchant.Now, new RandomSource(new Seeded(1)), false, Ct);
            var records = read.Records[Lot[0]];
            // Every copy opens as the lease does (its id is its hash, its content decrypts).
            Assert.Equal(201, records.Count);
            // Of each: an id, an author, a date and a signature, and its outside's end; never its content nor its tags.
            Assert.All(records, record => Assert.Null(record.Outside.Sealed));
            Assert.True(records.Sum(record => record.Event.Id.Length + record.Event.Pubkey.Length + record.Event.Sig.Length) < 201 * 400);
            // Only the lease is signed: the walk still finds the address leased.
            Assert.Equal([lease.S("id")], records.Where(record => record.Signed()).Select(record => record.Event.Id));
            Assert.True(Leases.IsLeased(records, Merchant.Now));
        }
        finally
        {
            pool.Close();
        }
    }

    [Fact]
    public void A_signed_record_a_copy_is_not_kept_its_signature_does_not_check_out()
    {
        var (_, encryptionKey) = Derive.ChannelKeys(Merchant.IntegrationKey);
        var keep = Records.ThatOpen((_, author) => author == Merchant.Team ? encryptionKey : null);
        var channel = Merchant.ChannelEvent(Merchant.ChannelValue(100), 100).ToJson();
        // Its NIP-01 members, never the relay's own object.
        Assert.Equal(channel.Write(), Assert.IsType<JsonObject>(keep(channel)).Write());
        Assert.Null(keep(CopyOf(channel, 0, new string('z', 1000))));
        Assert.Null(keep(((JsonObject)Json.Parse(channel.Write())!).Set("sig", string.Concat(Enumerable.Repeat("00", 64)))));
        // Another key's: not opened, not kept.
        Assert.Null(keep(((JsonObject)Json.Parse(channel.Write())!).Set("pubkey", string.Concat(Enumerable.Repeat("ab", 32)))));
    }
}
