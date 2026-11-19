using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// More attacks on on-chain payments (F1, F2, G3, G4, H1, H2, I1, L1 to L3, R6, R7, and S6 for
/// witnesses), end to end against local relays and fakes of the explorers, as node's
/// test/onchain-security-review.test.ts. Each test states what must hold.
/// </summary>
public sealed class OnchainSecurityReviewTests : MerchantTest
{
    private static readonly string[] Lot = [FakeChain.DepositAddress(1), FakeChain.DepositAddress(2), FakeChain.DepositAddress(3)];

    private Sale SaleOfRef(string reference) =>
        Derive.SaleOf(Merchant.IntegrationKey, Registry.Of(Text.Hex(Merchant.RegistryKey), Merchant.Reader), reference);

    private JsonObject LeaseBy(string reference, string address, long? createdAt = null, long seconds = 900)
    {
        var at = createdAt ?? Merchant.Now;
        return Leases.Event(
            SaleOfRef(reference),
            new LeaseTerms(address, 1000, null, null, at, at + seconds, new DeclaredPrice(1000, 0, "SAT"), reference, 0, null),
            at,
            RandomSource.Secure).ToJson();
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

    private static JsonObject Junk(string d, long createdAt, int seed, string content = "x") =>
        Events.Sign(createdAt, 30078, [["d", d]], content, SHA256.HashData(Encoding.UTF8.GetBytes($"throwaway {seed}")), new RandomSource(new Zeros())).ToJson();

    private void Everywhere(JsonObject @event)
    {
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Take(@event);
        }
    }

    private List<LocalRelay> Relays() => [.. Merchant.KeyRelays.Select(url => Merchant.Net.Get(url))];

    private string DOf(string address) => Address.LeaseAddress(Merchant.RegistryKey, address);

    private static Order Sats(string reference, long sats, int? durationSeconds = null) => new() { Ref = reference, Sats = sats, DurationSeconds = durationSeconds };

    /// <summary>The kinds of the records of <paramref name="author"/> at <paramref name="d"/> a relay holds: "lease" or "withdrawn".</summary>
    private List<string> LeaseKinds(LocalRelay relay, string d, string author) =>
        [.. relay.Events.OfType<JsonObject>()
            .Where(e => e.SOrNull("pubkey") == author && Records.DTagOf(e) == d)
            .Select(e => Leases.OpenRecord(e, Merchant.RegistryKey, d)?.Outside.Kind switch
            {
                OutsideKind.Lease => "lease",
                OutsideKind.Withdrawn => "withdrawn",
                OutsideKind.Newer => "newer",
                _ => "unopened",
            })];

    private static async Task<object?> CallAsync(SattlemeClient client, Order order)
    {
        try
        {
            return await client.CreateInvoiceAsync(order, Ct);
        }
        catch (SattlemeException error)
        {
            return error;
        }
    }

    private Task<object?> CallAsync(Order order) => CallAsync(Client(), order);

    // F1, F2: leases withdrawn or confirmed.

    [Fact]
    public async Task F1_a_withdrawal_on_one_relay_only_frees_the_address_there_for_another_order()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var start = Merchant.Now;
        var d = DOf(Lot[0]);
        var author = SaleOfRef("F1-R").Author;
        bool AtD(JsonObject e) => e.S("pubkey") == author && Records.DTagOf(e) == d;
        // Another server's short lease of the address reaches every relay right after R's: R's lease
        // is not confirmed. R's withdrawal of it reaches r1 only.
        var raced = new Once();
        foreach (var relay in Relays())
        {
            var taken = 0;
            var current = relay;
            relay.Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    if (e.S("pubkey") == author)
                    {
                        raced.Run(() => Everywhere(LeaseBy("F1-C", Lot[0], start, 60)));
                    }
                },
                RefuseEvent = e => current != r1 && AtD(e) && Interlocked.Increment(ref taken) > 1 ? "blocked: rate-limited" : null,
            };
        }
        await Fails<OnchainUnavailableException>(() => Client().CreateInvoiceAsync(Sats("F1-R", 49_000), Ct));
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour();
        }
        await WaitUntilAsync(() => LeaseKinds(r1, d, author).SequenceEqual(["withdrawn"]));
        Assert.Equal(["withdrawn"], LeaseKinds(r1, d, author));
        Assert.Equal(["lease"], LeaseKinds(r2, d, author));
        Assert.Equal(["lease"], LeaseKinds(r3, d, author));
        // The other lease over; R's still running on r2 and r3.
        Merchant.Now = start + 600;
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var again = await CallAsync(Sats("F1-R", 49_000));
        // R's lease was never confirmed: it gives R no address, and still holds it where it is.
        Assert.IsType<OnchainUnavailableException>(again);
        r1.Behaviour = new RelayBehaviour();
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var other = await CallAsync(Sats("F1-D", 49_000));
        // Read on r1 and r3, R's withdrawal is its newest record: the address is free for D.
        Assert.Equal(Lot[0], (other as Invoice)?.OnchainAddress);
    }

    [Fact]
    public async Task F2_an_invoice_shown_and_paid_keeps_its_address_when_the_order_asks_again()
    {
        Merchant.PublishLot([Lot[0], Lot[1]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var r1 = Relays()[0];
        var client = Client();
        var a = await client.CreateInvoiceAsync(Sats("F2-A", 49_000, 900), Ct);
        var x = a.OnchainAddress!;
        Merchant.Chain.Add(x, FakeChain.Payment(FakeChain.Txid("F2 pays"), x, 49_000));
        var status = Assert.IsType<PaymentStatus.Unconfirmed>(await client.GetStatusAsync(a, Ct));
        Assert.Equal("49000", status.Received);
        // Another server's lease of x, its withdrawal on r1 only (a blip).
        var b = SaleOfRef("F2-B");
        Everywhere(LeaseBy("F2-B", x, Merchant.Now + 1));
        r1.Take(Leases.WithdrawalEvent(b, x, Merchant.Now + 2, RandomSource.Secure).ToJson());
        Merchant.Now += 30;
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var again = await CallAsync(client, Sats("F2-A", 49_000, 900));
        Assert.Equal(x, Assert.IsType<InvoicePendingException>(again).Invoice.OnchainAddress);
    }

    // G3: a flood at a lease's d tag keeps the address only while it lasts.

    [Fact]
    public async Task G3_the_lease_the_flood_kept_from_being_confirmed_is_withdrawn()
    {
        Merchant.PublishLot([Lot[0]], 91);
        // On-chain only: no address, no invoice.
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var d = DOf(Lot[0]);
        var author = SaleOfRef("G3-1").Author;
        // Whoever watches the relays sees the new lease, and fills its d tag at once: 101 records of
        // one second, so that no read of it is complete (signed beforehand: in at once).
        var junk = Enumerable.Range(0, 101).Select(i => Junk(d, Merchant.Now, i)).ToList();
        var flooded = new Once();
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    if (e.S("pubkey") == author)
                    {
                        flooded.Run(() => junk.ForEach(Everywhere));
                    }
                },
            };
        }
        // Time enough for every relay to page through the flood however busy the machine: one that
        // ran out of time would leave fewer than a majority answered (NetworkException), not this.
        var client = Client(setup => setup with { RelayTimeoutMs = 4000 });
        await Fails<OnchainUnavailableException>(() => client.CreateInvoiceAsync(Sats("G3-1", 49_000), Ct));
        Assert.True(flooded.Done);
        await WaitUntilAsync(() => Relays().All(relay => LeaseKinds(relay, d, author).SequenceEqual(["withdrawn"])));
        foreach (var relay in Relays())
        {
            Assert.Equal(["withdrawn"], LeaseKinds(relay, d, author));
        }
        // The flood over (its records gone): the address is free at once, not at the lease's end.
        var junkAuthors = Relays()[0].Events.OfType<JsonObject>()
            .Where(e => Records.DTagOf(e) == d)
            .Select(e => e.S("pubkey"))
            .Where(pubkey => pubkey != author)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour { Hide = e => junkAuthors.Contains(e.SOrNull("pubkey") ?? "") };
        }
        Assert.Equal(Lot[0], (await client.CreateInvoiceAsync(Sats("G3-2", 49_000), Ct)).OnchainAddress);
    }

    // G4: a mark a minority took brings back an invoice never shown.

    [Fact]
    public async Task G4_of_two_invoices_that_may_still_be_paid_the_one_shown_and_paid_wins()
    {
        Merchant.PublishLot([Lot[0], Lot[1]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var author = SaleOfRef("G4-R").Author;
        // The lease's mark (its second record) reaches r1 only: NetworkError, nothing shown.
        string? first = null;
        var gate = new object();
        foreach (var relay in new[] { r2, r3 })
        {
            var taken = 0;
            relay.Behaviour = new RelayBehaviour
            {
                RefuseEvent = e =>
                {
                    if (e.S("pubkey") != author)
                    {
                        return null;
                    }
                    var d = Records.DTagOf(e) ?? "";
                    lock (gate)
                    {
                        first ??= d;
                        return d == first && taken++ > 0 ? "blocked: rate-limited" : null;
                    }
                },
            };
        }
        var client = Client();
        await Fails<NetworkException>(() => client.CreateInvoiceAsync(Sats("G4-R", 49_000), Ct));
        // Asked again while r1 is slow: its lease reads as not confirmed, so another invoice is made,
        // shown and paid.
        r2.Behaviour = new RelayBehaviour();
        r3.Behaviour = new RelayBehaviour();
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var shown = await client.CreateInvoiceAsync(Sats("G4-R", 49_000), Ct);
        Assert.NotNull(shown.OnchainAddress);
        r1.Behaviour = new RelayBehaviour();
        var t = FakeChain.Payment(FakeChain.Txid("G4 shown"), shown.OnchainAddress!, 49_000);
        Merchant.Chain.Add(shown.OnchainAddress!, t);
        Assert.Equal(PaymentState.Unconfirmed, (await client.GetStatusAsync(shown, Ct)).State);
        Merchant.Chain.Confirm(shown.OnchainAddress!, t.Txid, Merchant.Chain.Height - 5);
        // Asked again, every relay answering: the first invoice is confirmed on r1, older, and may
        // still be paid; the order was paid with the one shown.
        var again = await CallAsync(client, Sats("G4-R", 49_000));
        Assert.Equal(shown.OnchainAddress, Assert.IsType<OrderPaidException>(again).Invoice.OnchainAddress);
    }

    // H1: two calls of one order at once (its lock failed).

    /// <summary>The merchant's relays, each EVENT this client writes reaching them 300 ms late.</summary>
    private sealed class SlowWrites(IWebSocketFactory inner) : IWebSocketFactory
    {
        public async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
            new SlowSocket(await inner.ConnectAsync(uri, cancellationToken));
    }

    private sealed class SlowSocket(WebSocket inner) : WebSocket
    {
        private readonly SemaphoreSlim _sending = new(1, 1);

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override WebSocketState State => inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose()
        {
            inner.Dispose();
            _sending.Dispose();
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var copy = buffer.ToArray();
            if (Encoding.UTF8.GetString(copy).StartsWith("[\"EVENT\"", StringComparison.Ordinal))
            {
                // Sent later, as node's setTimeout: the write returns at once.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300, CancellationToken.None);
                    await SendNowAsync(copy, messageType, endOfMessage);
                }, CancellationToken.None);
                return ValueTask.CompletedTask;
            }
            return new ValueTask(SendNowAsync(copy, messageType, endOfMessage));
        }

        private async Task SendNowAsync(byte[] bytes, WebSocketMessageType messageType, bool endOfMessage)
        {
            await _sending.WaitAsync();
            try
            {
                await inner.SendAsync(bytes, messageType, endOfMessage, CancellationToken.None);
            }
            catch (Exception)
            {
                // Closed meanwhile.
            }
            finally
            {
                _sending.Release();
            }
        }
    }

    [Fact]
    public async Task H1_the_call_that_loses_never_ends_the_lease_of_the_one_that_won()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var d = DOf(Lot[0]);
        var author = SaleOfRef("H1-R").Author;
        var c = Merchant.Now;
        // Once the winner's mark (created_at c + 1) is kept, two seconds pass.
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    if (e.S("pubkey") == author && e.L("created_at") == c + 1 && Records.DTagOf(e) == d)
                    {
                        Merchant.Now = c + 2;
                    }
                },
            };
        }
        // The loser's writes reach the relays 300 ms late.
        var slow = new ClientSetup(Merchant.Key, Merchant.Http, new SlowWrites(Merchant.Net), Merchant.Clock) { RelayTimeoutMs = 5000, Logger = new ListLogger() }.Build();
        var results = await Task.WhenAll(CallAsync(slow, Sats("H1-R", 49_000)), CallAsync(Client(), Sats("H1-R", 49_000)));
        var (loser, winner) = (results[0], results[1]);
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour();
        }
        // The loser finds the address leased (node, single-threaded, always does); on a loaded
        // machine its read may come after the winner's declaration: the winner's invoice, pending.
        Assert.True(
            loser is OnchainUnavailableException || (loser is InvoicePendingException pending && pending.Invoice.OnchainAddress == Lot[0]),
            $"{loser}");
        Assert.Equal(Lot[0], Assert.IsType<Invoice>(winner).OnchainAddress);
        // The winner's mark stays the order's newest record there, on every relay, the loser's
        // late writes (300 ms) landed.
        await Task.Delay(2000, Ct);
        foreach (var relay in Relays())
        {
            Assert.Equal(["lease"], LeaseKinds(relay, d, author));
        }
        Merchant.Now = c + 30;
        // Another order gets no address; the order's invoice is still the one handed out.
        await Fails<OnchainUnavailableException>(() => Client().CreateInvoiceAsync(Sats("H1-D", 49_000), Ct));
        var again = await CallAsync(Sats("H1-R", 49_000));
        Assert.Equal(Lot[0], Assert.IsType<InvoicePendingException>(again).Invoice.OnchainAddress);
    }

    // H2: of two invoices that may still be paid, the one shown is handed out.

    /// <summary>
    /// Call 1 (its server's clock <paramref name="skew"/> s ahead): its mark reaches r1 only,
    /// NetworkError. Call 2 (r1 slow) makes and shows another invoice. Call 3 (r2 slow) reads both.
    /// </summary>
    private async Task TwoPendingAsync(long skew)
    {
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var (x, y) = (Lot[0], Lot[1]);
        Merchant.PublishLot([x], 91);
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var author = SaleOfRef("H2-R").Author;
        var c1 = Merchant.Now + skew;
        RelayBehaviour Refuse() => new() { RefuseEvent = e => e.S("pubkey") == author && e.L("created_at") > c1 ? "error: down" : null };
        r2.Behaviour = Refuse();
        r3.Behaviour = Refuse();
        var ahead = (Merchant.Setup() with { Clock = new TestClock(() => Merchant.Now + skew) }).Build();
        await Fails<NetworkException>(() => ahead.CreateInvoiceAsync(Sats("H2-R", 49_000), Ct));
        Merchant.PublishLot([x, y], 92);
        r2.Behaviour = new RelayBehaviour();
        r3.Behaviour = new RelayBehaviour();
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var shown = await Client().CreateInvoiceAsync(Sats("H2-R", 49_000), Ct);
        Assert.Equal(y, shown.OnchainAddress);
        r1.Behaviour = new RelayBehaviour();
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 500 };
        var again = await CallAsync(Sats("H2-R", 49_000));
        Assert.Equal(shown.OnchainAddress, Assert.IsType<InvoicePendingException>(again).Invoice.OnchainAddress);
    }

    [Fact]
    public Task H2_the_failed_calls_servers_clock_3_s_ahead() => TwoPendingAsync(3);

    [Fact]
    public Task H2_both_of_one_second_the_one_never_shown_sorting_last() => TwoPendingAsync(0);

    // I1: a relay counts for a record only with a copy of it.

    [Fact]
    public async Task I1_an_object_that_only_carries_the_id_of_the_mark_never_shown_counts_for_nothing()
    {
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var (x, y) = (Lot[0], Lot[1]);
        Merchant.PublishLot([x], 91);
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var author = SaleOfRef("I1-R").Author;
        var c = Merchant.Now;
        // Call 1: its mark reaches r1 only, NetworkError.
        RelayBehaviour Later() => new() { RefuseEvent = e => e.S("pubkey") == author && e.L("created_at") > c ? "error: down" : null };
        r2.Behaviour = Later();
        r3.Behaviour = Later();
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("I1-R", 49_000), Ct));
        // Call 2: r1 slow and refusing the order's records; its invoice, on y, is shown.
        Merchant.PublishLot([x, y], 92);
        Merchant.Now = c + 30;
        r2.Behaviour = new RelayBehaviour();
        r3.Behaviour = new RelayBehaviour();
        r1.Behaviour = new RelayBehaviour { QueryDelayMs = 500, RefuseEvent = e => e.S("pubkey") == author ? "error: down" : null };
        var shown = await Client().CreateInvoiceAsync(Sats("I1-R", 49_000), Ct);
        Assert.Equal(y, shown.OnchainAddress);
        JsonObject At(LocalRelay relay, string address) =>
            relay.Events.OfType<JsonObject>().First(e => e.SOrNull("pubkey") == author && Records.DTagOf(e) == DOf(address));
        var markX = At(r1, x);
        await WaitUntilAsync(() => r2.Events.OfType<JsonObject>().Any(e => e.SOrNull("pubkey") == author && Records.DTagOf(e) == DOf(y)));
        var markY = At(r2, y);
        // Call 3: r3 hides y's mark, and sends an object that only carries x's mark's id. r3 answers
        // last (as node's relays answer in their order): the first read, on a majority, sees both
        // invoices (were r1 and r3 first, x alone would be seen and handed out); the read on every
        // relay then waits for r3, whose object must count for nothing.
        r1.Behaviour = new RelayBehaviour();
        r3.Behaviour = new RelayBehaviour { Hide = e => e.SOrNull("id") == markY.S("id"), QueryDelayMs = 300 };
        r3.Store(((JsonObject)Json.Parse(markX.Write())!).Set("content", "not the event").Set("sig", string.Concat(Enumerable.Repeat("00", 64))));
        Merchant.Now = c + 60;
        // Time enough for every relay to answer the read on every relay however busy the machine.
        var again = await CallAsync(Client(setup => setup with { RelayTimeoutMs = 4000 }), Sats("I1-R", 49_000));
        Assert.Equal(y, Assert.IsType<InvoicePendingException>(again).Invoice.OnchainAddress);
    }

    // S6 (witnesses): a relay hides another order's witness.

    [Fact]
    public async Task S6_the_witnesses_read_again_on_every_relay_still_show_it_the_transaction_counts_for_nothing()
    {
        Merchant.PublishLot([Lot[0]], 91);
        var client = Client(setup => setup with { RelayTimeoutMs = 4000 });
        var p = await client.CreateInvoiceAsync(Sats("W6-P", 49_000), Ct);
        var x = p.OnchainAddress!;
        var t = FakeChain.Payment(FakeChain.Txid("W6 paid once"), x, 49_000);
        // Another order's witness of t, in time for it: on r1 (which hides it) and r2 (late), not r3.
        var seen = Witnesses.SeenOf(Merchant.IntegrationKey);
        var other = SaleOfRef("W6-N").Author;
        var witness = Records.Seal(
            "integration-onchain-seen",
            new JsonObject()
                .Set("version", 1)
                .Set("address", x)
                .Set("txid", t.Txid)
                .Set("sale", other)
                .Set("sats", 49_000)
                .Set("inputs", new JsonArray(t.Vin.Select(input => (Json)Json.Of($"{input.Txid}:{input.Vout}"))))
                .Set("replacement", false)
                .Set("expiresAt", p.ExpiresAt),
            seen.SecretKey,
            seen.EncryptionKey,
            Witnesses.WitnessAddress(seen.AddressKey, x, t.Txid, other),
            Merchant.Now,
            RandomSource.Secure,
            [["o", Witnesses.OrderTag(seen.AddressKey, x, other)], ["o", Witnesses.AddressTag(seen.AddressKey, x)]]).ToJson();
        var (r1, r2) = (Relays()[0], Relays()[1]);
        r1.Take(witness);
        r2.Take(witness);
        r1.Behaviour = new RelayBehaviour { Hide = e => e.SOrNull("id") == witness.S("id") };
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 1500 };
        Merchant.Chain.Add(x, t);
        // The first read (r1 and r3) misses it, so this check publishes its own witness; read again
        // on every relay, r2 shows the other's: t is another invoice's, and counts for nothing here.
        var status = Assert.IsType<PaymentStatus.Open>(await client.GetStatusAsync(p, Ct));
        Assert.Equal("0", status.Received);
    }

    // R6: a relay that failed is waited for once per call.

    [Fact]
    public async Task R6_two_confirmations_on_every_relay_one_relay_mute_one_timeout_in_all()
    {
        Merchant.PublishLot([Lot[0], Lot[1]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        var author = SaleOfRef("R6-R").Author;
        // Each lease of the order meets another server's lease of its address at once: not confirmed.
        var competing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relay in new[] { r1, r2 })
        {
            relay.Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    var d = Records.DTagOf(e);
                    // Held while the other lease is made: neither relay acknowledges before both hold it.
                    lock (competing)
                    {
                        if (e.S("pubkey") != author || d is null || !competing.Add(d))
                        {
                            return;
                        }
                        var address = Lot.First(a => DOf(a) == d);
                        var otherLease = LeaseBy($"R6-OTHER-{address}", address);
                        r1.Take(otherLease);
                        r2.Take(otherLease);
                    }
                },
            };
        }
        r3.Behaviour = new RelayBehaviour { Mute = true };
        var started = Stopwatch.StartNew();
        await Fails<OnchainUnavailableException>(() => Client(setup => setup with { RelayTimeoutMs = 5000 }).CreateInvoiceAsync(Sats("R6-R", 49_000), Ct));
        var ms = started.ElapsedMilliseconds;
        Assert.Equal(2, competing.Count);
        // The first confirmation waits for r3 until its timeout (5 s); the second counts it failed at
        // once: one timeout in all, never two (10 s).
        Assert.True(ms < 9000, $"{ms} ms");
    }

    // R7: a read on every relay keeps the pages a relay sent before the cut.

    [Fact]
    public async Task R7_a_relay_that_holds_the_lease_still_paging_at_the_cut_still_shows_it()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var d = DOf(Lot[0]);
        var (h, r2) = (Relays()[1], Relays()[2]);
        // Anybody's records at the address's d tag, older than the lease: 20 pages to read.
        for (var i = 0; i < 1950; i++)
        {
            Everywhere(Junk(d, Merchant.Now - 10 - i, i));
        }
        var lease = LeaseBy("R7-A", Lot[0]);
        // r1 missed the lease; h hides it; r2 answers each page in 600 ms, its 20 pages (12 s)
        // outlasting the one timeout (4 s) the read waits after a majority.
        h.Take(lease);
        r2.Take(lease);
        h.Behaviour = new RelayBehaviour { Hide = e => e.SOrNull("id") == lease.S("id") };
        r2.Behaviour = new RelayBehaviour { QueryDelayMs = 600 };
        await Fails<OnchainUnavailableException>(() => Client(setup => setup with { RelayTimeoutMs = 4000 }).CreateInvoiceAsync(Sats("R7-D", 49_000), Ct));
    }

    // L1, L2: a lease not confirmed beside another call's mark (the order's lock failed).

    /// <summary>The mark of another call of the order <paramref name="reference"/>: its lease of <paramref name="address"/> at <paramref name="c"/>, confirmed at c + 1.</summary>
    private JsonObject MarkOf(string reference, string address, long c) => Leases.Event(
        SaleOfRef(reference),
        new LeaseTerms(address, 49_000, null, null, c, c + 900, new DeclaredPrice(49_000, 0, "SAT"), reference, 0, true),
        c + 1,
        RandomSource.Secure).ToJson();

    /// <summary>The withdrawals of <paramref name="author"/> at <paramref name="d"/> the relays received.</summary>
    private List<JsonObject> Withdrawals(string d, string author) =>
        [.. Relays().SelectMany(relay => relay.Received.Where(e =>
            e.S("pubkey") == author && Leases.OpenRecord(e, Merchant.RegistryKey, d)?.Outside.Kind == OutsideKind.Withdrawn))];

    [Fact]
    public async Task L1_fewer_than_a_majority_answer_the_confirmation_the_minority_showing_the_mark_not_withdrawn()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var d = DOf(Lot[0]);
        var author = SaleOfRef("L1-R").Author;
        var mark = MarkOf("L1-R", Lot[0], Merchant.Now);
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        // Once this call's lease is taken, the other call's mark is everywhere, and r2 and r3 answer
        // no read (their writes at once).
        var marked = new Once();
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    if (e.S("pubkey") == author)
                    {
                        marked.Run(() =>
                        {
                            Everywhere(mark);
                            r2.Behaviour = new RelayBehaviour { MuteQuery = _ => true };
                            r3.Behaviour = new RelayBehaviour { MuteQuery = _ => true };
                        });
                    }
                },
            };
        }
        await Fails<NetworkException>(() => Client().CreateInvoiceAsync(Sats("L1-R", 49_000), Ct));
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour();
        }
        // r1 showed the mark: no withdrawal, which could have replaced it (same second, a lower id).
        await Task.Delay(200, Ct);
        Assert.Empty(Withdrawals(d, author));
        foreach (var relay in new[] { r1, r2, r3 })
        {
            Assert.Equal(["lease"], LeaseKinds(relay, d, author));
        }
        Merchant.Now += 30;
        await Fails<OnchainUnavailableException>(() => Client().CreateInvoiceAsync(Sats("L1-D", 49_000), Ct));
    }

    [Fact]
    public async Task L2_a_copy_of_the_mark_with_a_damaged_signature_sent_first_hides_no_valid_copy()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var d = DOf(Lot[0]);
        var author = SaleOfRef("L2-R").Author;
        var mark = MarkOf("L2-R", Lot[0], Merchant.Now);
        var sig = mark.S("sig");
        var damaged = ((JsonObject)Json.Parse(mark.Write())!).Set("sig", (sig[0] == '0' ? "1" : "0") + sig[1..]);
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        // r1 sends the damaged copy alone, first; r2 and r3 the valid one, 100 ms later.
        var marked = new Once();
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour
            {
                OnEvent = (e, _) =>
                {
                    if (e.S("pubkey") == author)
                    {
                        marked.Run(() =>
                        {
                            Everywhere(mark);
                            r1.Store(damaged);
                            r1.Behaviour = new RelayBehaviour { Hide = x => x.SOrNull("id") == mark.S("id") && x.SOrNull("sig") == sig };
                            r2.Behaviour = new RelayBehaviour { QueryDelayMs = 100 };
                            r3.Behaviour = new RelayBehaviour { QueryDelayMs = 100 };
                        });
                    }
                },
            };
        }
        await Fails<OnchainUnavailableException>(() => Client().CreateInvoiceAsync(Sats("L2-R", 49_000), Ct));
        foreach (var relay in Relays())
        {
            relay.Behaviour = new RelayBehaviour();
        }
        await Task.Delay(200, Ct);
        Assert.Empty(Withdrawals(d, author));
        foreach (var relay in new[] { r2, r3 })
        {
            Assert.Equal(["lease"], LeaseKinds(relay, d, author));
        }
    }

    // R8: a relay still reading when a read on every relay ends has not answered.

    [Fact]
    public async Task R8_one_relay_failed_one_read_incompletely_one_still_reading_fewer_than_a_majority_answered()
    {
        Merchant.PublishLot([Lot[0]], 91);
        Merchant.Pay["maxSendable"] = 1_000_000L;
        var d = DOf(Lot[0]);
        var (r1, r2, r3) = (Relays()[0], Relays()[1], Relays()[2]);
        // Anybody's records at the address's d tag: a full first page, older than the lease.
        for (var i = 0; i < 150; i++)
        {
            Everywhere(Junk(d, Merchant.Now - 10 - i, i));
        }
        // r2 fails (it never answers). Once they hold the order's lease, r1 and r3 never answer a
        // second page of the address's leases; r3 answers each query 2 s late. At the lease's
        // confirmation, r2 failed already, r1 stops incomplete one timeout (4 s) after its first
        // page, while r3 still waits for a page (it would stop 2 s later): a majority can no longer
        // read completely, and only r1 answered.
        var author = SaleOfRef("R8").Author;
        Func<Filter, bool> Second(LocalRelay relay) => filter => filter.D?.Contains(d) == true && filter.Until is not null
            && relay.Events.OfType<JsonObject>().Any(e => e.SOrNull("pubkey") == author && Records.DTagOf(e) == d);
        r1.Behaviour = new RelayBehaviour { MuteQuery = Second(r1) };
        r2.Behaviour = new RelayBehaviour { Mute = true };
        r3.Behaviour = new RelayBehaviour { MuteQuery = Second(r3), QueryDelayMs = 2000 };
        await Fails<NetworkException>(() => Client(setup => setup with { RelayTimeoutMs = 4000 }).CreateInvoiceAsync(Sats("R8", 49_000), Ct));
        // Its lease was published, then confirmed by no majority: withdrawn.
        Assert.Contains(r1.Received, e => e.S("pubkey") == author && Records.DTagOf(e) == d);
    }

    // L3: a complete read, a full page whose only new event has no usable date.

    [Fact]
    public void L3_asks_the_page_again_once_then_stops_incomplete()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<object>();
        static List<Entry> Page(IEnumerable<(string Id, double CreatedAt)> events) =>
            [.. events.Select(e => Entry.Of(new JsonObject().Set("id", e.Id).Set("created_at", new JsonNumber(e.CreatedAt)), value => value))];
        var first = Enumerable.Range(0, 100).Select(i => ($"a{i.ToString(CultureInfo.InvariantCulture)}", 1000d)).ToList();
        Assert.Equal(((long?)1000, false), RelayPool.AfterCompletePage(Page(first), seen, kept, 1));
        var second = first.Take(99).Append(("new", Math.Pow(2, 60))).ToList();
        // SPEC.md §13: a new event, undated, lets the read go on from the dated ones.
        Assert.Equal(((long?)1000, false), RelayPool.AfterCompletePage(Page(second), seen, kept, 2));
        // The same page again brings nothing new: incomplete, never a loop.
        Assert.Equal(((long?)null, false), RelayPool.AfterCompletePage(Page(second), seen, kept, 3));
        // Kept all the same, once.
        Assert.Equal(101, kept.Count);
    }
}
