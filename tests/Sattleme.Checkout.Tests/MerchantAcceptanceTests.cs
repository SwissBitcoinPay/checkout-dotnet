using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// What the tests of the merchant's acceptance share (node's test/merchant-acceptance.test.ts): the
/// merchant's acceptance (SPEC.md §31, "The merchant's acceptance"), end to end against local relays
/// and fakes of breez.tips and of the explorers. The team's record, read on every relay with the
/// witnesses, pays an order underpaid on-chain down to what the merchant accepted, only when a
/// majority of the merchant's relays hold it, whichever majority answers; the pages of the order's
/// checkout links told by an acceptance record (the server's); the check publishing nothing of it.
/// An order of 49 000 sats, with no tolerance, created; 30 000 sats paying its address a minute later.
/// </summary>
public abstract class MerchantAcceptanceTest : ToleranceTest
{
    /// <summary>What came on-chain, and what the merchant accepted.</summary>
    private protected const long Came = 30_000;

    private protected Invoice TheInvoice { get; set; } = null!;

    private protected EsploraTx Tx { get; set; } = null!;

    private protected override int RelayTimeoutMs => 1000;

    /// <summary>The channel's tolerance; none by default.</summary>
    private protected virtual int? ChannelTolerance => null;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        PublishChannel(ChannelTolerance is not null, ChannelTolerance, 100);
        TheInvoice = await CreateInvoiceAsync();
        Merchant.Now += 60;
        Tx = FakeChain.Payment(FakeChain.Txid("came"), AddressOne, Came);
        Merchant.Chain.Add(AddressOne, Tx);
    }

    /// <summary>Where the merchant's acceptance of <paramref name="invoice"/> is (or of what the others change of it).</summary>
    private protected string AddressOf(Invoice invoice, string? reference = null, string? address = null, long? expiresAt = null) =>
        Derive.MerchantAcceptanceAddress(Merchant.IntegrationKey, SaleOfRef(reference ?? invoice.Ref).Author, address ?? invoice.OnchainAddress!, expiresAt ?? invoice.ExpiresAt);

    /// <summary>What sets a merchant's acceptance apart from the one of the invoice, as the app makes it.</summary>
    private protected sealed record Made(long? CreatedAt = null, byte[]? Signer = null, Json? Value = null, string? Reference = null, string? Address = null, long? ExpiresAt = null);

    /// <summary>
    /// The merchant's acceptance of <paramref name="invoice"/> at <paramref name="received"/>, as the
    /// merchant's app makes it: sealed with the channel's key, signed by the team (or another
    /// signer), dated a minute ago (or another date), of another value when given.
    /// </summary>
    private protected JsonObject Acceptance(Invoice invoice, long received, Made? made = null) =>
        Records.Seal(
            Protocol.MerchantAcceptanceRecordType,
            made?.Value ?? new JsonObject().Set("version", 1).Set("received", received),
            made?.Signer ?? Merchant.TeamSecret,
            Derive.ChannelKeys(Merchant.IntegrationKey).EncryptionKey,
            AddressOf(invoice, made?.Reference, made?.Address, made?.ExpiresAt),
            made?.CreatedAt ?? Merchant.Now - 60,
            RandomSource.Secure).ToJson();

    /// <summary>The relays at <paramref name="indexes"/> of the key's (all without) take <paramref name="event"/>, as a relay keeps it.</summary>
    private protected void Hold(JsonObject @event, params int[] indexes)
    {
        foreach (var index in indexes.Length == 0 ? [0, 1, 2] : indexes)
        {
            Merchant.Net.Get(Merchant.KeyRelays[index]).Take(@event);
        }
    }

    /// <summary>The relays at <paramref name="indexes"/> never answer the read of the merchant's acceptance of the invoice; the others do.</summary>
    private protected void MuteRead(params int[] indexes)
    {
        var address = AddressOf(TheInvoice);
        for (var index = 0; index < Merchant.KeyRelays.Count; index++)
        {
            Merchant.Net.Get(Merchant.KeyRelays[index]).Behaviour = indexes.Contains(index)
                ? new RelayBehaviour { MuteQuery = filter => filter.D?.Contains(address) == true }
                : new RelayBehaviour();
        }
    }

    /// <summary>What the checks sent the relays of the team's, or at the merchant's acceptance's address.</summary>
    private protected List<JsonObject> SentOfTheTeam()
    {
        var address = AddressOf(TheInvoice);
        return [.. Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Received.Where(e =>
            e.S("pubkey") == Merchant.Team || e.A("tags").Items.Any(tag => tag is JsonArray { Count: > 1 } items && JsonRead.String(items[1]) == address)))];
    }

    /// <summary>The status of the order with 30 000 in time and the rest asked of 19 000.</summary>
    private protected Json Underpaid()
    {
        var rest = MadeOf(Sats - Came).First();
        return new JsonObject()
            .Set("state", "open")
            .Set("expiresAt", TheInvoice.ExpiresAt)
            .Set("received", "30000")
            .Set("rest", new JsonObject()
                .Set("sats", "19000")
                .Set("bolt11", rest.Pr)
                .Set("paymentUri", $"bitcoin:{AddressOne}?amount=0.00019&lightning={rest.Pr}"));
    }

    /// <summary>Whether <paramref name="status"/> is <see cref="Underpaid"/>, of the rest invoice asked by then.</summary>
    private protected void AssertUnderpaid(Json status) => ConformanceTests.AssertJson(Underpaid(), status);

    /// <summary>Being confirmed, with <paramref name="received"/> by <see cref="Tx"/>.</summary>
    private protected Json Unconfirmed(long received = Came) => new JsonObject()
        .Set("state", "unconfirmed")
        .Set("received", Numbers.Decimal(received))
        .Set("confirmations", 0)
        .Set("txids", new JsonArray().Add(Json.Of(Tx.Txid)));

    private protected async Task<Json> StatusAsync() => Json.Parse((await TheClient.GetStatusAsync(TheInvoice, Ct)).ToJson())!;

    /// <summary>The <c>received</c> of the acceptance records of the invoice each relay holds, once each holds one.</summary>
    private protected async Task<List<List<long>>> AcceptanceRecordsAsync()
    {
        await WaitUntilAsync(() => Merchant.KeyRelays.All(url => AcceptancesOf(TheInvoice, url).Count > 0));
        return [.. Merchant.KeyRelays.Select(url => AcceptancesOf(TheInvoice, url).Select(opened => opened.Received).ToList())];
    }

    private protected List<string> NewerWarnings() =>
        [.. Logger.Messages.Where(message => message.Contains("a merchant's acceptance of this order has a newer format", StringComparison.Ordinal))];
}

/// <summary>A merchant's acceptance a majority of the relays hold (node's "a merchant's acceptance a majority of the relays hold").</summary>
public sealed class MerchantAcceptanceOfAMajorityTests : MerchantAcceptanceTest
{
    [Fact]
    public async Task Pays_the_order_down_to_it_unconfirmed_then_paid_the_pages_told_nothing_published_of_it()
    {
        Hold(Acceptance(TheInvoice, Came), 0, 1);
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
        // No rest asked: the order is paid.
        Assert.Empty(MadeOf(Sats - Came));
        // The acceptance record (the server's, for the pages of the order's checkout links), on every
        // relay: what was received, nothing of the merchant's acceptance itself.
        Assert.All(await AcceptanceRecordsAsync(), held => Assert.Equal([Came], held));
        // The merchant's acceptance never published again, nor anything of the team's.
        Assert.Empty(SentOfTheTeam());
        Assert.DoesNotContain(Held(Merchant.KeyRelays[2]), e => e.S("pubkey") == Merchant.Team && Records.DTagOf(e) == AddressOf(TheInvoice));

        Merchant.Chain.Confirm(AddressOne, Tx.Txid, Merchant.Chain.Height - 2);
        Merchant.Now = TheInvoice.ExpiresAt + 3600;
        var paid = new JsonObject().Set("state", "paid").Set("method", "onchain").Set("received", "30000").Set("txids", new JsonArray().Add(Json.Of(Tx.Txid)));
        ConformanceTests.AssertJson(paid, await StatusAsync());
        var error = await Fails<OrderPaidException>(() => TheClient.CreateInvoiceAsync(new Order { Ref = "R-1", Sats = Sats }, Ct));
        ConformanceTests.AssertJson(paid, Json.Parse(error.Status.ToJson()));
        Assert.Empty(Logger.Messages);
    }

    public static TheoryData<string, int[], int[]> Majorities => new()
    {
        { "the third failing", [0, 1], [2] },
        { "the first failing, the 2 others holding it", [1, 2], [0] },
        { "every relay answering", [0, 1], [] },
    };

    [Theory]
    [MemberData(nameof(Majorities))]
    public async Task Counts_whichever_majority_answers(string name, int[] holders, int[] failing)
    {
        Hold(Acceptance(TheInvoice, Came), holders);
        MuteRead(failing);
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
        Assert.NotNull(name);
    }

    [Fact]
    public async Task Waits_for_a_relay_that_holds_it_and_answers_late()
    {
        Hold(Acceptance(TheInvoice, Came), 0, 1);
        Merchant.Net.Get(Merchant.KeyRelays[0]).Behaviour = new RelayBehaviour { QueryDelayMs = 400 };
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
    }

    [Fact]
    public async Task Counts_one_made_before_the_end_after_the_leases_end_never_expired()
    {
        AssertUnderpaid(await StatusAsync());
        Hold(Acceptance(TheInvoice, Came, new Made(CreatedAt: TheInvoice.ExpiresAt - 60)), 1, 2);
        Merchant.Now = TheInvoice.ExpiresAt + 3600;
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
    }

    [Fact]
    public async Task Counts_one_of_less_than_what_came_what_came_pays()
    {
        Hold(Acceptance(TheInvoice, 20_000));
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
        Assert.All(await AcceptanceRecordsAsync(), held => Assert.Equal([Came], held));
    }

    [Fact]
    public async Task Asks_the_whole_rest_of_one_of_more_than_what_came()
    {
        Hold(Acceptance(TheInvoice, 35_000));
        AssertUnderpaid(await StatusAsync());
        Assert.Empty(AcceptancesOf(TheInvoice));
    }
}

/// <summary>A merchant's acceptance only a minority of the relays holds (node's "a merchant's acceptance only a minority of the relays holds").</summary>
public sealed class MerchantAcceptanceOfAMinorityTests : MerchantAcceptanceTest
{
    [Fact]
    public async Task Never_counts_whichever_relays_answer_the_rest_asked_then_expired()
    {
        Hold(Acceptance(TheInvoice, Came), 0);
        AssertUnderpaid(await StatusAsync());
        // The relay that holds it and one that does not answer: still a minority's.
        MuteRead(2);
        AssertUnderpaid(await StatusAsync());
        MuteRead();
        Merchant.Now = TheInvoice.ExpiresAt + 60;
        var open = Assert.IsType<PaymentStatus.Open>(await TheClient.GetStatusAsync(TheInvoice, Ct));
        Assert.Null(open.Rest);
        Merchant.Now = TheInvoice.ExpiresAt + 3600;
        ConformanceTests.AssertJson(new JsonObject().Set("state", "expired").Set("received", "30000"), await StatusAsync());
        Assert.Empty(AcceptancesOf(TheInvoice));
    }

    [Fact]
    public async Task Is_what_remains_when_a_relay_that_holds_it_fails_and_the_others_that_do_are_a_minority()
    {
        // SPEC.md §27: that check does not count it; a later one, which that relay answers, does.
        Hold(Acceptance(TheInvoice, Came), 0, 1);
        MuteRead(0);
        AssertUnderpaid(await StatusAsync());
        MuteRead();
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
    }

    [Fact]
    public async Task Counts_a_relay_once_whatever_copies_of_it_it_sends()
    {
        var @event = Acceptance(TheInvoice, Came);
        // The same event under another signature (BIP-340: any of them verifies): the same record.
        var resigned = ((JsonObject)Json.Parse(@event.Write())!)
            .Set("sig", Text.Hex(Secp256k1.Sign(Text.FromHex(@event.S("id")), Merchant.TeamSecret, TestMerchant.Bytes(77))));
        Assert.NotEqual(@event.S("sig"), resigned.S("sig"));
        var relay = Merchant.Net.Get(Merchant.KeyRelays[0]);
        relay.Store(@event);
        relay.Store(@event);
        relay.Store(resigned);
        AssertUnderpaid(await StatusAsync());
        // The count itself, of what the relays sent (the pool already reads a relay's copies of one
        // id once): one relay, whatever copies it sent; then a second one, a majority.
        var keys = MerchantAcceptances.KeysOf(Merchant.IntegrationKey, Merchant.Team, SaleOfRef(TheInvoice.Ref).Author, AddressOne, TheInvoice.ExpiresAt);
        var terms = new AcceptedInvoice(Sats, TheInvoice.ExpiresAt);
        var mixed = ((JsonObject)Json.Parse(@event.Write())!).Set("sig", resigned.S("sig"));
        List<List<Json>> answers = [[@event, @event, resigned, mixed], [], []];
        Assert.Equal(new MerchantAcceptance(null, false), MerchantAcceptances.Of(answers, keys, terms, 3));
        answers[1] = [resigned];
        Assert.Equal(new MerchantAcceptance(Came, false), MerchantAcceptances.Of(answers, keys, terms, 3));
    }
}

/// <summary>A record that is not this invoice's merchant's acceptance (node's "a record that is not this invoice's merchant's acceptance").</summary>
public sealed class NotTheMerchantsAcceptanceTests : MerchantAcceptanceTest
{
    public static TheoryData<string> Others =>
    [
        "of another invoice of the order (another expiresAt)",
        "of another order",
        "of another address",
        "of another team",
        "of the whole amount",
        "of 0 sats",
        "without a version",
    ];

    [Theory]
    [MemberData(nameof(Others))]
    public async Task Is_not_counted(string kind)
    {
        var made = kind switch
        {
            "of another invoice of the order (another expiresAt)" => new Made(ExpiresAt: TheInvoice.ExpiresAt + 3600),
            "of another order" => new Made(Reference: "R-2"),
            "of another address" => new Made(Address: FakeChain.DepositAddress(2)),
            "of another team" => new Made(Signer: TestMerchant.Bytes(9)),
            "of the whole amount" => new Made(Value: new JsonObject().Set("version", 1).Set("received", Sats)),
            "of 0 sats" => new Made(Value: new JsonObject().Set("version", 1).Set("received", 0)),
            _ => new Made(Value: new JsonObject().Set("received", Came)),
        };
        Hold(Acceptance(TheInvoice, Came, made));
        AssertUnderpaid(await StatusAsync());
        Assert.Empty(Logger.Messages);
    }

    [Fact]
    public async Task Is_not_counted_with_a_damaged_signature()
    {
        var @event = Acceptance(TheInvoice, Came);
        var sig = @event.S("sig");
        @event.Set("sig", sig[..^1] + (sig.EndsWith('0') ? "1" : "0"));
        foreach (var url in Merchant.KeyRelays)
        {
            Merchant.Net.Get(url).Store(@event);
        }
        AssertUnderpaid(await StatusAsync());
    }

    // Dated after now: its created_at is never compared with now, only with the lease's end.
    [Theory]
    [InlineData("at the lease's end: counted", 120, true)]
    [InlineData("a second after the lease's end: not counted", 121, false)]
    public async Task Dated(string name, long after, bool counted)
    {
        Hold(Acceptance(TheInvoice, Came, new Made(CreatedAt: TheInvoice.ExpiresAt + after)));
        var status = await StatusAsync();
        ConformanceTests.AssertJson(counted ? Unconfirmed() : Underpaid(), status);
        Assert.NotNull(name);
    }
}

/// <summary>A merchant's acceptance of a newer format (node's "a merchant's acceptance of a newer format").</summary>
public sealed class NewerMerchantsAcceptanceTests : MerchantAcceptanceTest
{
    /// <summary>A record of version 2, dated <paramref name="createdAt"/>, on every relay with <paramref name="others"/> (relays send both).</summary>
    private void NewerWith(long createdAt, params JsonObject[] others)
    {
        var newer = Acceptance(TheInvoice, Came, new Made(CreatedAt: createdAt, Value: new JsonObject().Set("version", 2)));
        foreach (var url in Merchant.KeyRelays)
        {
            foreach (var @event in others.Append(newer))
            {
                Merchant.Net.Get(url).Store(@event);
            }
        }
    }

    [Fact]
    public async Task Newer_than_a_valid_one_leaves_the_order_without_one_and_is_warned_of()
    {
        NewerWith(Merchant.Now - 30, Acceptance(TheInvoice, Came, new Made(CreatedAt: Merchant.Now - 60)));
        AssertUnderpaid(await StatusAsync());
        Assert.Single(NewerWarnings());
    }

    [Fact]
    public async Task Older_than_a_valid_one_leaves_it_counted_and_is_warned_of()
    {
        NewerWith(Merchant.Now - 90, Acceptance(TheInvoice, Came, new Made(CreatedAt: Merchant.Now - 60)));
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
        Assert.Single(NewerWarnings());
    }

    [Fact]
    public async Task Dated_after_the_leases_end_is_set_aside_and_warned_of()
    {
        NewerWith(TheInvoice.ExpiresAt + 121, Acceptance(TheInvoice, Came));
        ConformanceTests.AssertJson(Unconfirmed(), await StatusAsync());
        Assert.Single(NewerWarnings());
    }
}

/// <summary>A merchant's acceptance with rest invoices, the Lightning part, the wait (node's "a merchant's acceptance with rest invoices, the tolerance, the Lightning part").</summary>
public sealed class MerchantAcceptanceWithTheOtherPartsTests : MerchantAcceptanceTest
{
    [Fact]
    public async Task Takes_what_rest_invoices_paid_from_it_once_unconfirmed_then_paid_mixed()
    {
        // 40 000 on-chain: a rest invoice of 9 000, paid; then the transaction replaced (RBF) by one
        // paying 21 000: 30 000 in all, 19 000 asked.
        Merchant.Chain.Drop(AddressOne, Tx.Txid);
        var first = FakeChain.Payment(FakeChain.Txid("first"), AddressOne, 40_000);
        Merchant.Chain.Add(AddressOne, first);
        await TheClient.GetStatusAsync(TheInvoice, Ct);
        var rest = Assert.Single(MadeOf(9000));
        Merchant.PayInvoice(rest.PaymentHash);
        Merchant.Now += 1;
        Merchant.Chain.Drop(AddressOne, first.Txid);
        var bump = FakeChain.Payment(FakeChain.Txid("bump"), AddressOne, 21_000, [.. first.Vin.Select(input => $"{input.Txid}:{input.Vout}")]);
        Merchant.Chain.Add(AddressOne, bump);
        var open = Assert.IsType<PaymentStatus.Open>(await TheClient.GetStatusAsync(TheInvoice, Ct));
        Assert.Equal(("30000", "19000"), (open.Received, open.Rest?.Sats));
        // The merchant accepts what came: 21 000 due on-chain (30 000 less the 9 000 of the rest).
        Hold(Acceptance(TheInvoice, Came));
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "unconfirmed").Set("received", "30000").Set("confirmations", 0).Set("txids", new JsonArray().Add(Json.Of(bump.Txid))),
            await StatusAsync());
        Assert.All(await AcceptanceRecordsAsync(), held => Assert.Equal([30_000L], held));
        Merchant.Chain.Confirm(AddressOne, bump.Txid, Merchant.Chain.Height - 2);
        Merchant.Now = TheInvoice.ExpiresAt + 3600;
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("state", "paid")
                .Set("method", "mixed")
                .Set("received", "30000")
                .Set("txids", new JsonArray().Add(Json.Of(bump.Txid)))
                .Set("preimages", new JsonArray().Add(Json.Of(rest.Preimage))),
            await StatusAsync());
    }

    [Fact]
    public async Task Changes_nothing_once_the_lightning_invoice_is_paid()
    {
        Hold(Acceptance(TheInvoice, Came));
        Merchant.PayInvoice(TheInvoice.PaymentHash!);
        var paid = Assert.IsType<PaymentStatus.Paid>(await TheClient.GetStatusAsync(TheInvoice, Ct));
        Assert.Equal(PaymentMethod.Lightning, paid.Method);
    }

    [Fact]
    public async Task Is_network_when_fewer_than_a_majority_answer_its_read()
    {
        // A first check published the witness and asked the rest: the next one publishes nothing
        // before it reads (the relays that fail its read fail every later read on every relay too).
        AssertUnderpaid(await StatusAsync());
        Hold(Acceptance(TheInvoice, Came));
        MuteRead(1, 2);
        await Fails<NetworkException>(() => TheClient.GetStatusAsync(TheInvoice, Ct));
        // Its Lightning invoice paid: paid all the same.
        Merchant.PayInvoice(TheInvoice.PaymentHash!);
        var paid = Assert.IsType<PaymentStatus.Paid>(await TheClient.GetStatusAsync(TheInvoice, Ct));
        Assert.Equal(PaymentMethod.Lightning, paid.Method);
    }

    [Fact]
    public async Task Is_seen_by_wait_for_payment_at_its_next_check_of_the_on_chain_part_the_rest_given_till_then()
    {
        var socket = Merchant.StartExplorerSocket();
        var statuses = new List<Json>();
        List<Json> Statuses()
        {
            lock (statuses)
            {
                return [.. statuses];
            }
        }
        // The full checks so far: each asks the explorer for the address's transactions once.
        var asked = Merchant.Chain.Asked.Count;
        int FullChecks() => Merchant.Chain.Asked.Skip(asked).Count(url => url.EndsWith("/txs", StringComparison.Ordinal));
        var waiting = TheClient.WaitForPaymentAsync(TheInvoice, new WaitOptions
        {
            IntervalMs = 250,
            OnStatus = status =>
            {
                lock (statuses)
                {
                    statuses.Add(Json.Parse(status.ToJson())!);
                }
            },
        }, Ct);
        // The first full check, and the one the socket's connection starts, ended.
        await WaitUntilAsync(() => socket.Messages.Count == 2 && FullChecks() == 2);
        await Task.Delay(500, Ct);
        ConformanceTests.AssertJson(Underpaid(), Statuses()[^1]);
        // The merchant accepts: no message of the explorer, no check of the on-chain part; the checks
        // of the Lightning invoices give the status with its rest still.
        Hold(Acceptance(TheInvoice, Came));
        var seen = Statuses().Count;
        await WaitUntilAsync(() => Statuses().Count > seen + 1);
        Assert.Equal(2, FullChecks());
        Assert.True(Statuses().Count > seen + 1);
        Assert.All(Statuses().Skip(seen), status => ConformanceTests.AssertJson(Underpaid(), status));
        // The next check of the on-chain part (a block here; every 60 s at least) counts it.
        await socket.PushAsync(new JsonObject().Set("block", new JsonObject().Set("height", Merchant.Chain.Height)).Write());
        await WaitUntilAsync(() => JsonRead.String(((JsonObject)Statuses()[^1])["state"]) == "unconfirmed");
        ConformanceTests.AssertJson(Unconfirmed(), Statuses()[^1]);
        Merchant.Chain.Confirm(AddressOne, Tx.Txid, Merchant.Chain.Height - 2);
        await socket.PushAsync(new JsonObject().Set("block", new JsonObject().Set("height", Merchant.Chain.Height)).Write());
        var final = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "onchain").Set("received", "30000").Set("txids", new JsonArray().Add(Json.Of(Tx.Txid))),
            Json.Parse(final.ToJson()));
        Assert.All(await AcceptanceRecordsAsync(), held => Assert.Equal([Came], held));
    }
}

/// <summary>A merchant's acceptance and a tolerance of 5 % (node's "with the tolerance, judges with the lower").</summary>
public sealed class MerchantAcceptanceAndToleranceTests : MerchantAcceptanceTest
{
    private protected override int? ChannelTolerance => Tolerance;

    [Theory]
    [InlineData("the merchant's acceptance's, lower", Came, Came)]
    [InlineData("the tolerance's, lower", 48_000, Least)]
    public async Task Judges_with_the_lower(string name, long accepted, long came)
    {
        // What came instead of the 30 000 of every other test.
        Merchant.Chain.Drop(AddressOne, Tx.Txid);
        Tx = FakeChain.Payment(FakeChain.Txid("came"), AddressOne, came);
        Merchant.Chain.Add(AddressOne, Tx);
        Hold(Acceptance(TheInvoice, accepted));
        ConformanceTests.AssertJson(Unconfirmed(came), await StatusAsync());
        Assert.All(await AcceptanceRecordsAsync(), held => Assert.Equal([came], held));
        Assert.NotNull(name);
    }
}
