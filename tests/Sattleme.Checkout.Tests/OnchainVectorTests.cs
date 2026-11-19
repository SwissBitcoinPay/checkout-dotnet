using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Lightning;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The package against the on-chain conformance vectors (SPEC.md §31) of the pinned copy of the
/// specification (node's test/onchain-vectors.test.ts): deposit addresses, the methods of an order,
/// leases, witnesses, replacements, the statuses of an invoice with an address, complete reads,
/// tolerances and an order's earlier invoices.
/// </summary>
public sealed class OnchainVectorTests
{
    private static readonly JsonObject App = Vectors.Read("vectors/app/app.json");

    private static void AssertJson(Json? expected, Json? actual) => ConformanceTests.AssertJson(expected, actual);

    [Fact]
    public void Opens_the_lot_the_merchants_app_made_with_the_integration_key_alone()
    {
        var vector = Vectors.Read("vectors/app/onchain-lot.json");
        var access = IntegrationKey.Parse(vector.S("secretKey"));
        var (_, encryptionKey) = Derive.ChannelKeys(access.Key);
        Assert.Equal(vector.S("team"), access.TeamPublicKey);
        Assert.Equal(vector.S("lotAddress"), Derive.LotAddress(access.Key));
        Assert.Equal(vector.S("channelEncryptionKey"), Text.Hex(encryptionKey));
        var lot = vector.O("lot");
        var opened = Records.Open(lot["event"], lot.O("value").S("t"), encryptionKey, vector.S("lotAddress"), vector.S("team"),
            (value, @event) => Lot.Parse(value, @event.CreatedAt));
        Assert.NotNull(opened);
        Assert.False(opened.Newer);
        Assert.Equal(lot.O("value").O("v").Strings("addresses"), opened.Value!.Addresses);
    }

    // app/merchant-acceptance.json

    private static readonly JsonObject MerchantAcceptanceVector = Vectors.Read("vectors/app/merchant-acceptance.json");

    [Fact]
    public void The_merchants_acceptances_are_of_the_team_and_the_channels_key_of_their_integration_key()
    {
        var access = IntegrationKey.Parse(MerchantAcceptanceVector.S("secretKey"));
        Assert.Equal(MerchantAcceptanceVector.S("team"), access.TeamPublicKey);
        Assert.Equal(MerchantAcceptanceVector.S("channelEncryptionKey"), Text.Hex(Derive.ChannelKeys(access.Key).EncryptionKey));
        // made: by a team of its own, for the same integration.
        var made = MerchantAcceptanceVector.O("made");
        var madeAccess = IntegrationKey.Parse(made.S("secretKey"));
        Assert.Equal(made.S("team"), madeAccess.TeamPublicKey);
        Assert.Equal(Text.Hex(access.Key), Text.Hex(madeAccess.Key));
        Assert.Equal(made.S("team"), Secp256k1.PublicKeyOf(Vectors.Hex(made.S("teamSecret"))));
    }

    public static TheoryData<int, string> MerchantAcceptanceInvoices => Vectors.Cases("vectors/app/merchant-acceptance.json", "invoices");

    [Theory]
    [MemberData(nameof(MerchantAcceptanceInvoices))]
    public void The_merchants_acceptance_address_of_an_invoice(int index, string name)
    {
        var access = IntegrationKey.Parse(MerchantAcceptanceVector.S("secretKey"));
        var invoice = (JsonObject)MerchantAcceptanceVector.A("invoices").Items[index];
        var (saleKey, _, author) = Derive.SaleKeys(access.Key, invoice.S("ref"));
        Assert.Equal(invoice.S("saleKey"), Text.Hex(saleKey));
        Assert.Equal(invoice.S("sale"), author);
        Assert.Equal(invoice.S("acceptanceAddress"), Derive.MerchantAcceptanceAddress(access.Key, invoice.S("sale"), invoice.S("onchainAddress"), invoice.L("expiresAt")));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> MerchantAcceptanceRecords => Vectors.Cases("vectors/app/merchant-acceptance.json", "records");

    public static TheoryData<int, string> MadeMerchantAcceptanceRecords => Vectors.NestedCases("vectors/app/merchant-acceptance.json", "made", "records");

    [Theory]
    [MemberData(nameof(MerchantAcceptanceRecords))]
    public void A_merchants_acceptance_the_app_made(int index, string name)
    {
        ReadsAMerchantsAcceptance((JsonObject)MerchantAcceptanceVector.A("records").Items[index], MerchantAcceptanceVector.S("secretKey"));
        Assert.NotNull(name);
    }

    [Theory]
    [MemberData(nameof(MadeMerchantAcceptanceRecords))]
    public void A_merchants_acceptance_the_app_is_not_asked_to_make(int index, string name)
    {
        var made = MerchantAcceptanceVector.O("made");
        ReadsAMerchantsAcceptance((JsonObject)made.A("records").Items[index], made.S("secretKey"));
        Assert.NotNull(name);
    }

    /// <summary>
    /// <paramref name="c"/> read as a check reads it for its invoice, with the integration key
    /// <paramref name="secretKey"/>: through the reading of one record (MerchantAcceptances.Open), and
    /// through the count of a read on every relay where each of 3 relays sent it (MerchantAcceptances.Of).
    /// </summary>
    private static void ReadsAMerchantsAcceptance(JsonObject c, string secretKey)
    {
        var access = IntegrationKey.Parse(secretKey);
        var invoice = (JsonObject)MerchantAcceptanceVector.A("invoices").Items[(int)c.L("invoice")];
        var keys = MerchantAcceptances.KeysOf(access.Key, access.TeamPublicKey, invoice.S("sale"), invoice.S("onchainAddress"), invoice.L("expiresAt"));
        var terms = new AcceptedInvoice(long.Parse(invoice.S("sats"), System.Globalization.CultureInfo.InvariantCulture), invoice.L("expiresAt"));
        var opened = MerchantAcceptances.Open(c["event"], keys, terms);
        Json actual = opened switch
        {
            null or { Format: MerchantAcceptanceFormat.NewerSetAside } => Json.Null,
            { Format: MerchantAcceptanceFormat.Newer } => Json.Of("newer"),
            _ => new JsonObject().Set("received", opened.Received).Set("createdAt", opened.Event.CreatedAt),
        };
        AssertJson(c["expected"], actual);
        var counted = MerchantAcceptances.Of([[c["event"]!], [c["event"]!], [c["event"]!]], keys, terms, 3);
        Assert.Equal(c["expected"] is JsonObject expected ? expected.L("received") : null, counted.Received);
        // One of a newer format is told, whatever its date; a valid one is not.
        if (c["expected"] is JsonString)
        {
            Assert.True(counted.Newer);
        }
        else if (c["expected"] is JsonObject)
        {
            Assert.False(counted.Newer);
        }
    }

    public static TheoryData<int, string> Addresses => Vectors.Cases("vectors/onchain-addresses.json", "addresses");

    [Theory]
    [MemberData(nameof(Addresses))]
    public void Deposit_addresses(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-addresses.json", index, "addresses");
        Assert.True(Address.IsDepositAddress(vector.S("address")) == JsonRead.IsTrue(vector["valid"]), name);
    }

    public static TheoryData<int, string> RegistryAddresses => Vectors.NestedCases("vectors/onchain-addresses.json", "registry", "cases");

    [Theory]
    [MemberData(nameof(RegistryAddresses))]
    public void Registry_addresses_of_deposit_addresses(int index, string name)
    {
        var registry = Vectors.Read("vectors/onchain-addresses.json").O("registry");
        var vector = Vectors.NestedCase("vectors/onchain-addresses.json", index, "registry", "cases");
        Assert.Equal(vector.S("registryAddress"), Address.LeaseAddress(Vectors.Hex(registry.S("registryKey")), vector.S("address")));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Uris => Vectors.Cases("vectors/onchain-addresses.json", "uris");

    [Theory]
    [MemberData(nameof(Uris))]
    public void Payment_uris(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-addresses.json", index, "uris");
        Assert.Equal(vector.S("uri"), Address.PaymentUri(vector.SOrNull("address"), long.Parse(vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture), vector.SOrNull("bolt11")));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Amounts => Vectors.Cases("vectors/onchain-addresses.json", "amounts");

    [Theory]
    [MemberData(nameof(Amounts))]
    public void Amounts_in_bitcoins(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-addresses.json", index, "amounts");
        Assert.Equal(vector.S("btc"), Address.BtcAmount(long.Parse(vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture)));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> MethodCases => Vectors.Cases("vectors/payment-methods.json");

    [Theory]
    [MemberData(nameof(MethodCases))]
    public void Methods_of_an_order(int index, string name)
    {
        var vector = Vectors.Case("vectors/payment-methods.json", index);
        var sendable = vector.O("sendable");
        var outcome = vector.S("address") switch
        {
            "explorer_failed" => new LeaseOutcome(LeaseOutcomeStatus.ExplorerFailed, new NetworkException("The explorer did not answer")),
            "none" => LeaseOutcome.None,
            _ => LeaseOutcome.Leased,
        };
        var actual = ConformanceTests.Outcome(() =>
        {
            var order = OrderChecks.Check(new Order { Ref = "A-1", Sats = long.Parse(vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture) }, []);
            var methods = PaymentMethods.With(
                PaymentMethods.Of(order.Sats!.Value, (long.Parse(sendable.S("min"), System.Globalization.CultureInfo.InvariantCulture), long.Parse(sendable.S("max"), System.Globalization.CultureInfo.InvariantCulture)), "sats"),
                outcome);
            var names = new JsonArray();
            if (methods.Lightning)
            {
                names.Add(Json.Of("lightning"));
            }
            if (methods.Onchain)
            {
                names.Add(Json.Of("onchain"));
            }
            return new JsonObject().Set("methods", names);
        });
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    // onchain-leases.json

    private static readonly JsonObject LeaseVectors = Vectors.Read("vectors/onchain-leases.json");

    /// <summary>The sale of vectors/app/app.json's declaration, in the leases' registry.</summary>
    private static Sale LeaseSale() => Derive.SaleOf(
        Vectors.Hex(App.O("parsed").S("integrationKey")),
        Registry.Of(LeaseVectors.S("registryKey"), LeaseVectors.S("registryReader")),
        App.O("declaration").S("ref"));

    [Fact]
    public void Leases_are_of_the_sale_of_the_apps_declaration()
    {
        var sale = LeaseSale();
        Assert.Equal(LeaseVectors.S("saleAuthor"), sale.Author);
        Assert.Equal(LeaseVectors.S("saleSecret"), Text.Hex(sale.SecretKey));
        Assert.Equal(LeaseVectors.S("innerConversationKey"), Text.Hex(sale.InnerKey));
    }

    public static TheoryData<int, string> LeaseDerivations => Vectors.Cases("vectors/onchain-leases.json", "derived");

    [Theory]
    [MemberData(nameof(LeaseDerivations))]
    public void The_keys_of_a_leased_address(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-leases.json", index, "derived");
        var registryKey = Vectors.Hex(LeaseVectors.S("registryKey"));
        var d = Address.LeaseAddress(registryKey, vector.S("address"));
        Assert.Equal(vector.S("registryAddress"), d);
        Assert.Equal(vector.S("outerKey"), Text.Hex(Derive.OuterKey(registryKey, d, LeaseSale().Author)));
        Assert.NotNull(name);
    }

    private static Json OutsideOf((LeaseEvent Event, LeaseOutside Outside)? opened) => opened switch
    {
        null => Json.Null,
        { Outside.Kind: OutsideKind.Newer } => Json.Of("newer"),
        { Outside.Kind: OutsideKind.Withdrawn } => new JsonObject().Set("version", 1).Set("withdrawn", true),
        { } lease => new JsonObject().Set("version", 1).Set("end", lease.Outside.End).Set("sealed", lease.Outside.Sealed!),
    };

    public static TheoryData<int, string> LeaseEvents => Vectors.Cases("vectors/onchain-leases.json", "events");

    [Theory]
    [MemberData(nameof(LeaseEvents))]
    public void Lease_events(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-leases.json", index, "events");
        var registryKey = Vectors.Hex(LeaseVectors.S("registryKey"));
        var sale = LeaseSale();
        var eventJson = vector.O("event");
        var d = Address.LeaseAddress(registryKey, vector.S("address"));
        var record = Leases.OpenRecord(eventJson, registryKey, d);
        var whole = Leases.OpenOutside(eventJson, registryKey, d);
        AssertJson(vector["outside"], OutsideOf(whole));
        // A read keeps of it only its id, author, date and signature, and its outside's end.
        if (whole is null)
        {
            Assert.Null(record);
        }
        else
        {
            Assert.Equal(new LeaseEvent(eventJson.S("id"), eventJson.S("pubkey"), eventJson.L("created_at"), eventJson.S("sig")), record!.Event);
            Assert.Null(record.Outside.Sealed);
        }
        // Opening it checks no signature; the record checks it when asked.
        var signature = vector["signature"] is JsonBool { Value: false } ? false : true;
        Assert.Equal(signature, Events.SignatureChecks(eventJson.S("id"), eventJson.S("pubkey"), eventJson.S("sig")));
        if (record is not null)
        {
            Assert.Equal(signature, record.Signed());
        }
        var opened = whole is { Outside.Kind: OutsideKind.Lease } lease ? Leases.OpenInside(lease.Outside, d, sale) : null;
        AssertJson(vector["inside"], opened?.Inside ?? (Json)Json.Null);
        // The order's tolerance it gives: absent, or not one, none.
        var hasInside = vector["inside"] is JsonObject;
        Assert.Equal(hasInside ? JsonRead.SafeInteger(vector["tolerance"]) ?? 0 : (long?)null, opened?.Terms.Tolerance);
        // Confirmed: `confirmed` true alone (the vector's field, absent: true).
        Assert.Equal(hasInside ? JsonRead.Boolean(vector["confirmed"]) ?? true : (bool?)null, opened?.Terms.IsConfirmed);
        Assert.NotNull(name);
    }

    /// <summary>
    /// The leases the package could make: those with an inside whose tolerance, if any, is an
    /// integer (the package's tolerance is the channel's, an integer, SPEC.md §31). A tolerance in
    /// a fraction is another writer's: the package opens it (as none), never makes it.
    /// </summary>
    public static TheoryData<int, string> LeasesToMake => Vectors.Cases("vectors/onchain-leases.json", "events",
        c => c["inside"] is JsonObject inside && (!inside.Has("tolerance") || JsonRead.SafeInteger(inside["tolerance"]) is not null));

    [Fact]
    public void Every_lease_but_one_with_a_fractional_tolerance_is_made_again()
    {
        var all = Vectors.Read("vectors/onchain-leases.json").A("events").Items.Cast<JsonObject>().Count(c => c["inside"] is JsonObject);
        Assert.Equal(all - 1, LeasesToMake.Count);
    }

    [Theory]
    [MemberData(nameof(LeasesToMake))]
    public void Makes_a_lease_again(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-leases.json", index, "events");
        var inside = vector.O("inside");
        var sale = LeaseSale();
        var registryKey = Vectors.Hex(LeaseVectors.S("registryKey"));
        var address = vector.S("address");
        var saleValue = inside.O("sale");
        var price = DeclaredPrice.Parse(saleValue["fiat"], 0)!;
        var terms = new LeaseTerms(
            address,
            inside.L("sats"),
            inside.SOrNull("invoice"),
            inside.SOrNull("verifyUrl"),
            inside.L("createdAt"),
            inside.L("expiresAt"),
            price,
            saleValue.S("note"),
            (int)(JsonRead.SafeInteger(inside["tolerance"]) ?? 0),
            inside.Has("confirmed") ? JsonRead.Boolean(inside["confirmed"]) : null);
        var made = Leases.Event(sale, terms, vector.O("event").L("created_at"), RandomSource.Secure);
        var d = Address.LeaseAddress(registryKey, address);
        Assert.Equal([["d", d]], made.Tags.Select(tag => tag.ToArray()).ToArray());
        Assert.Equal(LeaseVectors.S("saleAuthor"), made.Pubkey);
        var derived = LeaseVectors.A("derived").Items.Cast<JsonObject>().First(item => item.S("address") == address);
        var plaintext = Nip44.Decrypt(made.Content, Vectors.Hex(derived.S("outerKey")));
        Assert.Equal(0, Text.Utf8Length(plaintext) % 256);
        var record = (JsonObject)Json.Parse(plaintext)!;
        Assert.Equal("registry-onchain", record.S("t"));
        Assert.Equal(vector.O("outside").L("end"), record.O("v").L("end"));
        var sealedText = Nip44.Decrypt(record.O("v").S("sealed"), Vectors.Hex(LeaseVectors.S("innerConversationKey")));
        Assert.Equal(inside.Write(), sealedText);
        Assert.Equal(LeaseVectors.S("innerConversationKey"), Text.Hex(Nip44.ConversationKey(sale.SecretKey, LeaseVectors.S("registryReader"))));
        Assert.NotNull(name);
    }

    /// <summary>The records of a vector, as opened (one whose id is not its hash never is), their signature checks counted.</summary>
    private static List<LeaseRecord> RecordsOf(JsonArray records, List<int>? checkedSignatures = null)
    {
        var list = new List<LeaseRecord>();
        for (var index = 0; index < records.Count; index++)
        {
            var record = (JsonObject)records[index];
            if (record["id"] is JsonBool { Value: false })
            {
                continue;
            }
            var outside = record["outside"] switch
            {
                JsonString { Value: "newer" } => new LeaseOutside(OutsideKind.Newer),
                JsonObject o when JsonRead.IsTrue(o["withdrawn"]) => new LeaseOutside(OutsideKind.Withdrawn),
                JsonObject o => new LeaseOutside(OutsideKind.Lease, o.L("end")),
                _ => throw new InvalidOperationException("an outside of the vectors"),
            };
            var signature = record["signature"] is not JsonBool { Value: false };
            var at = index;
            var id = record.SOrNull("eventId") ?? Numbers.Decimal(index).PadLeft(64, '0');
            list.Add(new LeaseRecord(new LeaseEvent(id, record.S("author"), record.L("createdAt"), ""), "", outside, _ =>
            {
                checkedSignatures?.Add(at);
                return signature;
            }));
        }
        return list;
    }

    public static TheoryData<int, string> Leased => Vectors.Cases("vectors/onchain-leases.json", "leased");

    [Theory]
    [MemberData(nameof(Leased))]
    public void Whether_an_address_is_leased(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-leases.json", index, "leased");
        var asked = new List<int>();
        Assert.Equal(JsonRead.IsTrue(vector["expected"]), Leases.IsLeased(RecordsOf(vector.A("records"), asked), vector.L("t")));
        // The signatures checked: those of the records that would end an older one's hold.
        asked.Sort();
        Assert.Equal(vector.A("checked").Items.Select(item => (int)JsonRead.SafeInteger(item)!.Value), asked);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Confirmed => Vectors.Cases("vectors/onchain-leases.json", "confirmed");

    [Theory]
    [MemberData(nameof(Confirmed))]
    public void Whether_a_lease_is_confirmed(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-leases.json", index, "confirmed");
        var read = RecordsOf(vector.A("records"));
        // This lease, or one that is not among the records read.
        var own = JsonRead.SafeInteger(vector["lease"]) is { } lease
            ? read.First(record => record.Event.Id == Numbers.Decimal(lease).PadLeft(64, '0')).Event
            : new LeaseEvent(new string('f', 64), vector.S("sale"), vector.L("t"), "");
        Assert.Equal(JsonRead.IsTrue(vector["expected"]), JsonRead.IsTrue(vector["complete"]) && Leases.IsConfirmed(read, own, vector.L("t")));
        Assert.NotNull(name);
    }

    // onchain-witnesses.json

    private static readonly JsonObject WitnessVectors = Vectors.Read("vectors/onchain-witnesses.json");

    private static SeenKeys Seen => Witnesses.SeenOf(Vectors.Hex(WitnessVectors.S("integrationKey")));

    [Fact]
    public void Derives_the_seen_keys()
    {
        var (secret, author, addressKey) = Derive.SeenKeys(Vectors.Hex(WitnessVectors.S("integrationKey")));
        var derived = WitnessVectors.O("derived");
        Assert.Equal(derived.S("seenSecret"), Text.Hex(secret));
        Assert.Equal(derived.S("seenAuthor"), author);
        Assert.Equal(derived.S("seenAddressKey"), Text.Hex(addressKey));
        Assert.Equal(WitnessVectors.S("channelEncryptionKey"), Text.Hex(Seen.EncryptionKey));
    }

    [Fact]
    public void Witness_addresses_order_tags_and_address_tags()
    {
        foreach (JsonObject c in WitnessVectors.A("addresses").Items)
        {
            Assert.Equal(c.S("witnessAddress"), Witnesses.WitnessAddress(Seen.AddressKey, c.S("address"), c.S("txid"), c.SOrNull("sale")));
        }
        foreach (JsonObject c in WitnessVectors.A("orderTags").Items)
        {
            Assert.Equal(c.S("orderTag"), Witnesses.OrderTag(Seen.AddressKey, c.S("address"), c.SOrNull("sale")));
        }
        foreach (JsonObject c in WitnessVectors.A("addressTags").Items)
        {
            Assert.Equal(c.S("addressTag"), Witnesses.AddressTag(Seen.AddressKey, c.S("address")));
        }
    }

    private static Json ValueOf(Json @event)
    {
        var opened = Witnesses.Open(@event, Seen);
        if (opened is null)
        {
            return Json.Null;
        }
        if (opened.Newer)
        {
            return Json.Of("newer");
        }
        var witness = opened.Witness!;
        return new JsonObject()
            .Set("version", 1)
            .Set("address", witness.Address)
            .Set("txid", witness.Txid)
            .Set("sale", Json.OfNullable(witness.Sale))
            .Set("sats", witness.Sats)
            .Set("inputs", StoredJson.ArrayOf(witness.Inputs))
            .Set("replacement", witness.Replacement)
            .Set("expiresAt", Json.OfNullable(witness.ExpiresAt));
    }

    public static TheoryData<int, string> WitnessEvents => Vectors.Cases("vectors/onchain-witnesses.json", "events");

    [Theory]
    [MemberData(nameof(WitnessEvents))]
    public void Witness_events(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-witnesses.json", index, "events");
        AssertJson(vector["value"], ValueOf(vector["event"]!));
        Assert.NotNull(name);
    }

    /// <summary>
    /// The addresses an event names when an address is leased (SPEC.md §31, "Leasing an address",
    /// step 3), as Witnesses.ReadNamedAddressesAsync keeps them: of the addresses of
    /// <c>addressTags</c>, by their tags.
    /// </summary>
    [Theory]
    [MemberData(nameof(WitnessEvents))]
    public void The_addresses_a_witness_event_names(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-witnesses.json", index, "events");
        var byTag = WitnessVectors.A("addressTags").Items.Cast<JsonObject>()
            .ToDictionary(c => Witnesses.AddressTag(Seen.AddressKey, c.S("address")), c => c.S("address"), StringComparer.Ordinal);
        Assert.Equal(byTag.Keys.Order(StringComparer.Ordinal), WitnessVectors.A("addressTags").Items.Cast<JsonObject>().Select(c => c.S("addressTag")).Order(StringComparer.Ordinal));
        var named = Witnesses.NamedBy(vector["event"], WitnessVectors.O("derived").S("seenAuthor"), byTag,
            withId => Events.SignatureChecks(withId.Id, withId.Pubkey, withId.Sig));
        Assert.Equal(vector.Strings("names").Order(StringComparer.Ordinal), named.Order(StringComparer.Ordinal));
        Assert.NotNull(name);
    }

    [Theory]
    [MemberData(nameof(WitnessEvents))]
    public void Makes_a_witness_again(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-witnesses.json", index, "events");
        if (vector["value"] is not JsonObject value)
        {
            return;
        }
        var witness = new Witness(value.S("address"), value.S("txid"), value.SOrNull("sale"), value.L("sats"), value.Strings("inputs"),
            JsonRead.IsTrue(value["replacement"]), JsonRead.SafeInteger(value["expiresAt"]));
        var eventJson = vector.O("event");
        var made = Witnesses.Event(Seen, witness, eventJson.L("created_at"), RandomSource.Secure);
        Assert.Equal(WitnessVectors.O("derived").S("seenAuthor"), made.Pubkey);
        var expectedTags = eventJson.A("tags").Items.Cast<JsonArray>()
            .Where(tag => JsonRead.String(tag[0]) is "d" or "o")
            .Select(tag => tag.Items.Select(item => JsonRead.String(item)!).ToArray())
            .ToArray();
        Assert.Equal(expectedTags, made.Tags.Select(tag => tag.ToArray()).ToArray());
        AssertJson(value, ValueOf(made.ToJson()));
        Assert.NotNull(name);
    }

    // onchain-replacements.json

    public static TheoryData<int, string> ReplacementCases => Vectors.Cases("vectors/onchain-replacements.json");

    [Theory]
    [MemberData(nameof(ReplacementCases))]
    public void Parts_of_replaced_transactions(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-replacements.json", index);
        var txs = vector.A("txs").Items.Cast<JsonObject>().Select(tx => new PaymentTx(
            tx.S("txid"),
            long.Parse(tx.S("sats"), System.Globalization.CultureInfo.InvariantCulture),
            tx.Strings("inputs"),
            JsonRead.SafeInteger(tx["order"]),
            JsonRead.IsTrue(tx["listed"])));
        var made = Replacements.PaymentParts(txs);
        var actual = new JsonObject();
        foreach (var (txid, parts) in made)
        {
            actual.Set(txid, new JsonArray(parts.Select(part => (Json)new JsonObject().Set("sats", Numbers.Decimal(part.Sats)).Set("root", part.Root))));
        }
        AssertJson(vector["parts"], actual);
        Assert.NotNull(name);
    }

    // onchain-payments.json

    public static TheoryData<int, string> PaymentCases => Vectors.Cases("vectors/onchain-payments.json");

    private static SattlemeException ErrorOf(string code) => code switch
    {
        "network" => new NetworkException("The Lightning address did not answer"),
        "invalid_invoice" => new InvalidInvoiceException("Not this invoice"),
        _ => new SattlemeException(code, code),
    };

    private static LightningPart LightningOf(JsonObject value) => JsonRead.String(value["state"]) switch
    {
        "paid" => LightningPart.PaidWith(value.S("preimage")),
        "expired" => LightningPart.Expired,
        _ => LightningPart.Open,
    };

    public static TheoryData<int, string> MerchantAcceptedCases => Vectors.Cases("vectors/onchain-payments.json", "cases", c => c.Has("merchantAccepted"));

    private static readonly JsonObject PaymentInvoice = Vectors.Read("vectors/onchain-payments.json").O("invoice");

    // The merchant's acceptances (the team's records, SPEC.md §31, "The merchant's acceptance"),
    // made by a team of merchant-acceptance.json's own (`made`: its secret is in the vector) for the
    // app's integration key, so that they check out: at the address of the invoice of the order's sale.
    private static readonly MerchantAcceptanceKeys MerchantKeys = MerchantAcceptances.KeysOf(
        IntegrationKey.Parse(MerchantAcceptanceVector.O("made").S("secretKey")).Key,
        IntegrationKey.Parse(MerchantAcceptanceVector.O("made").S("secretKey")).TeamPublicKey,
        App.O("declaration").S("saleAuthor"),
        PaymentInvoice.S("onchainAddress"),
        PaymentInvoice.L("expiresAt"));

    private static AcceptedInvoice PaymentTerms =>
        new(long.Parse(PaymentInvoice.S("sats"), System.Globalization.CultureInfo.InvariantCulture), PaymentInvoice.L("expiresAt"));

    /// <summary>The merchant's relays of the vector: 3, of which 2 are a majority.</summary>
    private static readonly string[] MerchantRelays = ["wss://merchant-1.test", "wss://merchant-2.test", "wss://merchant-3.test"];

    /// <summary>
    /// The events of a case's merchant's acceptances, sealed and signed by the team as the app makes
    /// them (Records.Seal): of its <c>received</c> (a JSON number, whatever it is), or of version 2 for
    /// one of a newer format, dated its <c>createdAt</c>. Where the vector gives two of one date ids,
    /// made again (other random bytes) until their ids sort as the vector's do (the lowest counts).
    /// </summary>
    private static List<Json> MerchantAcceptanceEvents(JsonArray records)
    {
        var teamSecret = Vectors.Hex(MerchantAcceptanceVector.O("made").S("teamSecret"));
        var items = records.Items.Cast<JsonObject>().ToList();
        while (true)
        {
            var events = items.Select(record => Records.Seal(
                Protocol.MerchantAcceptanceRecordType,
                JsonRead.IsTrue(record["newer"])
                    ? new JsonObject().Set("version", Protocol.MerchantAcceptanceVersion + 1)
                    : new JsonObject().Set("version", Protocol.MerchantAcceptanceVersion)
                        .Set("received", long.Parse(record.S("received"), System.Globalization.CultureInfo.InvariantCulture)),
                teamSecret,
                MerchantKeys.EncryptionKey,
                MerchantKeys.Address,
                record.L("createdAt"),
                RandomSource.Secure)).ToList();
            var sorted = true;
            for (var i = 0; i < items.Count; i++)
            {
                for (var j = 0; j < items.Count; j++)
                {
                    if (items[i].SOrNull("id") is { } a && items[j].SOrNull("id") is { } b
                        && string.CompareOrdinal(a, b) < 0 != string.CompareOrdinal(events[i].Id, events[j].Id) < 0)
                    {
                        sorted = false;
                    }
                }
            }
            if (sorted)
            {
                return [.. events.Select(@event => @event.ToJson())];
            }
        }
    }

    /// <summary>What each of the 3 relays holds: each record on the first <c>sentBy</c> of them (absent: all 3); null for "unreadable".</summary>
    private static List<List<Json>>? HeldByRelay(JsonObject c)
    {
        if (c["merchantAccepted"] is JsonString { Value: "unreadable" })
        {
            return null;
        }
        var records = c["merchantAccepted"] as JsonArray ?? new JsonArray();
        var events = MerchantAcceptanceEvents(records);
        return [.. MerchantRelays.Select((_, relay) => events
            .Where((_, i) => relay < (JsonRead.SafeInteger(((JsonObject)records.Items[i])["sentBy"]) ?? MerchantRelays.Length))
            .ToList())];
    }

    [Fact]
    public void Makes_merchants_acceptances_that_check_out_with_the_apps_integration_key()
    {
        Assert.Equal(App.O("parsed").S("integrationKey"), Text.Hex(IntegrationKey.Parse(MerchantAcceptanceVector.O("made").S("secretKey")).Key));
        var records = new JsonArray();
        records.Add(new JsonObject().Set("received", "30000").Set("createdAt", 1_791_378_300));
        var opened = MerchantAcceptances.Open(MerchantAcceptanceEvents(records)[0], MerchantKeys, PaymentTerms);
        Assert.Equal(MerchantAcceptanceFormat.Valid, opened?.Format);
        Assert.Equal(30_000, opened!.Received);
    }

    /// <summary>
    /// Each case through the package's payment check (Payments.CheckOnchainPartAsync,
    /// Payments.Combine), the merchant's acceptance read through the package's count of what each of
    /// the 3 relays sent (MerchantAcceptances.Of), each relay answering with what it holds;
    /// "unreadable": fewer than a majority answered (network, as MerchantAcceptances.ReadAsync throws).
    /// </summary>
    [Theory]
    [MemberData(nameof(PaymentCases))]
    public Task On_chain_statuses(int index, string name)
    {
        var c = Vectors.Case("vectors/onchain-payments.json", index);
        Assert.NotNull(name);
        return OnChainStatusAsync(c, () => HeldByRelay(c) is { } held
            ? Task.FromResult(MerchantAcceptances.Of(held, MerchantKeys, PaymentTerms, MerchantRelays.Length))
            : Task.FromException<MerchantAcceptance>(new NetworkException("Fewer than a majority of the merchant's relays answered")));
    }

    /// <summary>
    /// The cases with merchant's acceptances again, end to end: the merchant's 3 relays, local, each
    /// storing the events it holds as they are (several at one address included), the check reading
    /// them on every relay (MerchantAcceptances.ReadAsync on a RelayPool). The first, which holds
    /// every record, answers 150 ms after the others: a read that went on with the first majority to
    /// answer would miss what it holds. "unreadable": the 2 others never answer the read.
    /// </summary>
    [Theory]
    [MemberData(nameof(MerchantAcceptedCases))]
    public async Task On_chain_statuses_end_to_end_on_3_local_relays(int index, string name)
    {
        var c = Vectors.Case("vectors/onchain-payments.json", index);
        var held = HeldByRelay(c);
        await using var net = new RelayNet();
        for (var relay = 0; relay < MerchantRelays.Length; relay++)
        {
            var local = net.Add(MerchantRelays[relay], held is null && relay > 0 ? new RelayBehaviour { Mute = true }
                : relay == 0 ? new RelayBehaviour { QueryDelayMs = 150 } : null);
            foreach (var @event in held?[relay] ?? [])
            {
                local.Store(@event);
            }
        }
        // Every relay answers when the vector holds records (the first after 150 ms): a long
        // bound, so that a slow CI runner never turns a late answer into `network`. Without
        // records the other two are mute and the read must time out: a short bound keeps those
        // cases quick.
        var timeoutMs = held is null ? 500 : 10_000;
        var pool = new RelayPool(net, timeoutMs, RandomSource.Secure, () => c.L("now"), TestContext.Current.CancellationToken);
        try
        {
            await OnChainStatusAsync(c, () =>
                MerchantAcceptances.ReadAsync(pool, MerchantKeys, PaymentTerms, MerchantRelays, RandomSource.Secure, TestContext.Current.CancellationToken));
        }
        finally
        {
            pool.Close();
        }
        // Nothing published there: a check never publishes a merchant's acceptance, nor again.
        foreach (var url in MerchantRelays)
        {
            Assert.Empty(net.Get(url).Received);
        }
        // Read on every relay, as the check reads it: each relay asked once, by its address alone.
        if (held is not null && MerchantRelays.Any(url => net.Get(url).Queries.Count > 0))
        {
            foreach (var url in MerchantRelays)
            {
                var query = Assert.Single(net.Get(url).Queries);
                AssertJson(
                    new JsonObject()
                        .Set("kinds", new JsonArray([Json.Of(Protocol.RecordKind)]))
                        .Set("authors", new JsonArray([Json.Of(MerchantKeys.Team)]))
                        .Set("#d", new JsonArray([Json.Of(MerchantKeys.Address)])),
                    query.Json);
            }
        }
        Assert.NotNull(name);
    }

    /// <summary>
    /// One case of onchain-payments.json through the package's payment check
    /// (Payments.CheckOnchainPartAsync, Payments.Combine), with <paramref name="readMerchantAcceptance"/>
    /// as the check's read of the merchant's acceptance; then the acceptance record it publishes.
    /// </summary>
    private static async Task OnChainStatusAsync(JsonObject c, Func<Task<MerchantAcceptance>> readMerchantAcceptance)
    {
        var invoice = PaymentInvoice;
        var address = invoice.S("onchainAddress");
        var sats = long.Parse(invoice.S("sats"), System.Globalization.CultureInfo.InvariantCulture);
        var expiresAt = invoice.L("expiresAt");
        var sale = App.O("declaration").S("saleAuthor");
        var seen = Witnesses.SeenOf(Vectors.Hex(App.O("parsed").S("integrationKey")));
        string WitnessAt(string txid, string? of) => Witnesses.WitnessAddress(seen.AddressKey, address, txid, of);
        var asked = new List<string>();
        var published = new List<Json>();
        var logger = new ListLogger();
        var readIt = false;
        var explorer = c.O("explorer");
        var blockcypher = c.O("blockcypher");
        var http = new FakeHttp(url =>
        {
            var path = url.AbsoluteUri;
            if (path == $"{Protocol.MempoolUrl}/address/{address}/txs")
            {
                return explorer.Has("error") ? new Answer(500, "down") : Answer.Raw(explorer["txs"]!.Write());
            }
            if (path == $"{Protocol.MempoolUrl}/blocks/tip/height")
            {
                return explorer.Has("error") ? new Answer(500, "down") : new Answer(200, explorer["height"]!.Write());
            }
            if (url.Host == "api.blockcypher.com")
            {
                var txid = url.AbsolutePath.Split('/')[^1];
                lock (asked)
                {
                    asked.Add(txid);
                }
                if (blockcypher.Has("error"))
                {
                    return Answer.Json(new { error = "down" }, 500);
                }
                // The time as the vector writes it: a string, or (to be refused) another value.
                return blockcypher[txid] is { } received
                    ? Answer.Raw(new JsonObject().Set("hash", txid).Set("received", received).Set("confirmations", 0).Write())
                    : Answer.Json(new { error = $"Transaction {txid} not found." }, 404);
            }
            throw new InvalidOperationException($"Not asked in this vector: {path}");
        });
        // Another order's deposit address, and another sale.
        var otherAddress = FakeChain.DepositAddress("another order");
        var otherSale = Derive.SaleKeys(Vectors.Hex(App.O("parsed").S("integrationKey")), "ANOTHER-ORDER").Author;
        // The event of a witness of the vector, as a relay sends it: made by the seen secret as the
        // client makes witnesses (Witnesses.Event), at the invoice's address or, `address` "other",
        // at another order's; for the order's sale ("this", with the `expiresAt` of the invoice it is
        // of), another sale (with the invoice's `expiresAt`: nothing here depends on it) or none. One
        // of a newer format: a record of the seen secret at the witness address of its txid and the
        // order's sale ("newer") or none ("newer none"), with that address's `o` tags, dated
        // `newerAt` (the vector gives no date of it).
        Json EventOf(JsonObject w, long newerAt)
        {
            var at = w.SOrNull("address") == "other" ? otherAddress : address;
            if (w["sale"] is JsonString { Value: "newer" or "newer none" } newer)
            {
                var of = newer.Value == "newer" ? sale : null;
                return Records.Seal(
                    Protocol.WitnessRecordType,
                    new JsonObject().Set("version", Protocol.WitnessVersion + 1),
                    seen.SecretKey,
                    seen.EncryptionKey,
                    Witnesses.WitnessAddress(seen.AddressKey, at, w.S("txid"), of),
                    newerAt,
                    RandomSource.Secure,
                    [[Protocol.OrderTag, Witnesses.OrderTag(seen.AddressKey, at, of)], [Protocol.OrderTag, Witnesses.AddressTag(seen.AddressKey, at)]]).ToJson();
            }
            var saleOf = JsonRead.String(w["sale"]) switch
            {
                "this" => sale,
                "other" => otherSale,
                _ => null,
            };
            var witness = new Witness(at, w.S("txid"), saleOf, w.L("sats"), w.Strings("inputs"), JsonRead.IsTrue(w["replacement"]),
                saleOf is null ? null : JsonRead.SafeInteger(w["expiresAt"]) ?? expiresAt);
            return Witnesses.Event(seen, witness, w.L("seenAt"), RandomSource.Secure).ToJson();
        }
        // The witnesses the check published, as the relays then hold them.
        var publishedEvents = new List<Json>();
        var reads = 0;
        Task<OrderWitnesses> ReadWitnesses(bool everyRelay)
        {
            // The first read, then those after publishing: the vector's witnesses again, unless it
            // says, and those the check published.
            var again = Interlocked.Increment(ref reads) > 1;
            var held = again ? c["witnessesAgain"] ?? c["witnesses"] : c["witnesses"];
            if (held is JsonString { Value: "unreadable" })
            {
                return Task.FromException<OrderWitnesses>(new NetworkException("Fewer than a majority of the merchant's relays answered"));
            }
            // What the relays sent to the read (`address` "other": of no invoice of the read, which a
            // relay sent anyway), read as Witnesses.ReadOrderWitnessesAsync reads it.
            var sent = ((JsonArray)held!).Items.Cast<JsonObject>().Select(w => EventOf(w, c.L("now") - 1)).ToList();
            if (again && c["witnessesAgain"] is null)
            {
                lock (publishedEvents)
                {
                    sent.AddRange(publishedEvents);
                }
            }
            return Task.FromResult(Witnesses.OrderWitnessesOf(sent, seen, address, sale, expiresAt));
        }
        // The rest part: the invoices of the rest the relays hold, and the Lightning part of each.
        RestPart? rests = null;
        if (c["rests"] is JsonArray restsJson)
        {
            var invoices = new List<RestInvoice>();
            var results = new List<Settled<LightningPart>>();
            foreach (JsonObject rest in restsJson.Items)
            {
                var decoded = Bolt11.Decode(rest.S("invoice"))!;
                // What the vector writes of it is the invoice's own.
                Assert.Equal(rest.S("paymentHash"), decoded.PaymentHash);
                Assert.Equal(rest.S("sats"), Numbers.Decimal(decoded.AmountMsat!.Value / 1000));
                Assert.Equal(rest.L("createdAt"), decoded.Timestamp);
                Assert.Equal(rest.L("expiresAt"), decoded.Timestamp + decoded.ExpirySeconds);
                invoices.Add(new RestInvoice(rest.S("invoice"), decoded.PaymentHash, $"https://breez.tips/lnurlp/verify/{decoded.PaymentHash}",
                    decoded.AmountMsat.Value / 1000, decoded.Timestamp, decoded.Timestamp + decoded.ExpirySeconds));
                var lightningOfRest = rest.O("lightning");
                results.Add(lightningOfRest.Has("error")
                    ? Settled<LightningPart>.Failed(ErrorOf(lightningOfRest.S("error")))
                    : Settled<LightningPart>.Of(LightningOf(lightningOfRest)));
            }
            rests = new RestPart(invoices, results);
        }
        var onchain = await Settled<OnchainPart>.OfAsync(Payments.CheckOnchainPartAsync(new OnchainCheck
        {
            Address = address,
            Sats = sats,
            ExpiresAt = expiresAt,
            Sale = sale,
            Clock = () => c.L("now"),
            // No node: mempool.space (bitcoin-nodes.json and BitcoinNodeTests read the node).
            Explorer = new CallExplorer(null, new NodeFailures(), () => c.L("now") * 1000),
            Http = new Http(http, 1000),
            ReadWitnesses = ReadWitnesses,
            WitnessAddress = WitnessAt,
            Publish = witness =>
            {
                if (JsonRead.IsTrue(c["publishFails"]))
                {
                    return Task.FromException(new NetworkException("Fewer than a majority took the witness"));
                }
                Assert.Equal(address, witness.Address);
                // Of this invoice: its expiresAt; of none: null.
                Assert.Equal(witness.Sale is null ? null : expiresAt, witness.ExpiresAt);
                lock (published)
                {
                    published.Add(new JsonObject().Set("txid", witness.Txid).Set("sale", witness.Sale is null ? Json.Null : Json.Of("this")).Set("replacement", witness.Replacement));
                }
                lock (publishedEvents)
                {
                    publishedEvents.Add(Witnesses.Event(seen, witness, c.L("now"), RandomSource.Secure).ToJson());
                }
                return Task.CompletedTask;
            },
            Warnings = new Warnings(logger),
            PaidByRests = Task.FromResult(Payments.Summarize(rests).Paid),
            Tolerance = Task.FromResult(Tolerance.Of(c["tolerance"])),
            ReadMerchantAcceptance = () =>
            {
                readIt = true;
                return readMerchantAcceptance();
            },
            CancellationToken = TestContext.Current.CancellationToken,
        }), TestContext.Current.CancellationToken);
        Settled<LightningPart>? lightning = c["lightning"] switch
        {
            JsonObject l when l.Has("error") => Settled<LightningPart>.Failed(ErrorOf(l.S("error"))),
            JsonObject l => Settled<LightningPart>.Of(LightningOf(l)),
            _ => null,
        };
        Json status;
        PaymentStatus? paymentStatus = null;
        try
        {
            paymentStatus = Payments.Combine(new InvoiceTerms(sats, expiresAt, address), c.L("now"), lightning, onchain, rests);
            status = paymentStatus.ToJsonValue();
        }
        catch (SattlemeException error)
        {
            status = new JsonObject().Set("error", error.Code);
        }
        AssertJson(c["expected"], status);
        var expectedError = c.O("expected").Has("error");
        if (!expectedError)
        {
            AssertJson(c["published"], new JsonArray(published));
        }
        AssertJson(c["asked"], StoredJson.ArrayOf(asked));
        // The acceptance record the check publishes, unless the relays hold one of what it received
        // or less (SPEC.md §31, "Acceptance records"): as the package reads them, on local relays
        // that hold the vector's record, if any.
        var toPublish = paymentStatus is null ? null : Acceptances.ToPublish(paymentStatus, sats, expiresAt, c.L("now"));
        var accepted = c.SOrNull("accepted") is { } value ? long.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : (long?)null;
        string? acceptance = null;
        if (toPublish is { } received && !await AcceptanceKnownAsync(address, sats, expiresAt, c.L("now"), accepted, received))
        {
            acceptance = Numbers.Decimal(received);
        }
        Assert.Equal(c.SOrNull("acceptance"), acceptance);
        // A merchant's acceptance of a newer format is logged when the check read it, whatever its
        // date and how many relays sent it.
        var newer = c["merchantAccepted"] is JsonArray records && records.Items.Any(record => JsonRead.IsTrue(((JsonObject)record)["newer"]));
        Assert.Equal(newer && readIt ? 1 : 0,
            logger.Messages.Count(message => message.Contains("merchant's acceptance", StringComparison.Ordinal) && message.Contains("newer format", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Whether the merchant's relays hold an acceptance record of the invoice of <paramref name="received"/>
    /// or less (Acceptances.KnownAsync, as a check reads them): three local relays, each holding a
    /// record of <paramref name="held"/> when given.
    /// </summary>
    private static async Task<bool> AcceptanceKnownAsync(string address, long sats, long expiresAt, long now, long? held, long received)
    {
        var keys = Derive.RestKeys(Vectors.Hex(App.O("parsed").S("integrationKey")), "ORD-1", address, expiresAt);
        string[] relays = ["wss://relay-1.test", "wss://relay-2.test", "wss://relay-3.test"];
        await using var net = new RelayNet();
        foreach (var url in relays)
        {
            var relay = net.Add(url);
            if (held is { } value)
            {
                relay.Store(Acceptances.RecordEvent(keys, value, expiresAt, now, RandomSource.Secure));
            }
        }
        var pool = new RelayPool(net, 10_000, RandomSource.Secure, () => now, TestContext.Current.CancellationToken);
        try
        {
            return await Acceptances.KnownAsync(pool, keys, sats, received, relays, RandomSource.Secure, new Warnings(new ListLogger()), TestContext.Current.CancellationToken);
        }
        finally
        {
            pool.Close();
        }
    }

    // relay-reads.json

    private static readonly JsonObject ReadVectors = Vectors.Read("vectors/relay-reads.json");

    [Fact]
    public void Has_the_pages_limit_and_the_pages_of_a_read()
    {
        Assert.Equal(Protocol.CompleteReadLimit, ReadVectors.L("limit"));
        Assert.Equal(Protocol.MaxPages, ReadVectors.L("pages"));
    }

    public static TheoryData<int, string> ReadCases => Vectors.Cases("vectors/relay-reads.json");

    /// <summary>What RelayPool reads of one relay: each page through AfterCompletePage; a page that fails ends the read incomplete, the first one the relay's failure.</summary>
    [Theory]
    [MemberData(nameof(ReadCases))]
    public void Complete_reads_page_after_page(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index);
        var pages = vector.A("pages");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<object>();
        var untils = new JsonArray().Add(Json.Null);
        bool? answered = null;
        bool? complete = null;
        for (var page = 1; answered is null; page++)
        {
            var answer = pages[page - 1];
            if (answer is JsonString { Value: "fails" })
            {
                answered = page > 1;
                complete = false;
                break;
            }
            // Every event kept: the vector counts each id once, whatever opens.
            var entries = ((JsonArray)answer).Items.Cast<JsonArray>()
                .Select(pair => Entry.Of(new JsonObject().Set("id", pair[0]).Set("created_at", pair[1]), value => value))
                .ToList();
            var (until, isComplete) = RelayPool.AfterCompletePage(entries, seen, kept, page);
            if (until is { } next)
            {
                untils.Add(Json.Of(next));
            }
            else
            {
                answered = true;
                complete = isComplete;
            }
        }
        var expected = vector.O("expected");
        AssertJson(expected["untils"], untils);
        Assert.Equal(JsonRead.IsTrue(expected["answered"]), answered);
        Assert.Equal(JsonRead.IsTrue(expected["complete"]), complete);
        Assert.Equal(expected.L("kept"), kept.Count);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> ReadLists => Vectors.Cases("vectors/relay-reads.json", "lists");

    /// <summary>
    /// A local relay whose read ends as <paramref name="state"/> says: <c>complete</c> (a page of one
    /// event, not full), <c>incomplete</c> (a page of 101 events: it ignored the limit, and what it
    /// left out cannot be told), <c>failed</c> (its first page CLOSED).
    /// </summary>
    private static RelayBehaviour EndingAs(string state, int relay) => new()
    {
        Script = (_, _) => state switch
        {
            "complete" => [new JsonObject().Set("id", Id(relay, 0)).Set("created_at", 1_000_000)],
            "incomplete" => [.. Enumerable.Range(0, Protocol.CompleteReadLimit + 1).Select(i => (Json)new JsonObject().Set("id", Id(relay, i)).Set("created_at", 1_000_000 - i))],
            _ => null,
        },
    };

    private static string Id(int relay, int index) => relay.ToString("x2", System.Globalization.CultureInfo.InvariantCulture) + index.ToString("x62", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a complete read of a list is complete, from what each relay's read was: through the
    /// read the pool runs, then through the package's relay pool, against local relays whose reads
    /// end as the vector says, as the reads of leases count it (a majority read completely), on a
    /// majority and on every relay.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReadLists))]
    public async Task Whether_a_read_of_a_list_is_complete(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index, "lists");
        var states = vector.Strings("relays");
        // Through the read RelayPool's reads run, fed as the relays' reads feed it.
        var urls = states.Select((_, i) => $"wss://relay-{i}.test").ToList();
        var fed = new ListRead(urls, _ => false, RelayPool.Majority(urls.Count), everyRelay: false, completeRead: true, Timeout.Infinite);
        for (var i = 0; i < states.Count; i++)
        {
            if (states[i] == "failed")
            {
                fed.Failed(urls[i]);
            }
            else
            {
                fed.Ended(urls[i], [], states[i] == "complete");
            }
        }
        Assert.Equal(JsonRead.IsTrue(vector["expected"]), ((CompleteAnswers)await fed.Result).Complete >= RelayPool.Majority(urls.Count));
        // Then end to end: through the pool, against local relays whose reads end as the vector says.
        await using var net = new RelayNet();
        var relays = states.Select((state, i) =>
        {
            var url = $"wss://relay-{i}.test";
            net.Add(url, EndingAs(state, i));
            return url;
        }).ToList();
        foreach (var everyRelay in new[] { false, true })
        {
            var pool = new RelayPool(net, 20_000, RandomSource.Secure, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TestContext.Current.CancellationToken);
            CompleteAnswers read;
            try
            {
                read = await pool.QueryCompleteAsync(relays, new RelayFilter { Kinds = [Protocol.RecordKind] }, new byte[32], RelayPool.Majority(relays.Count), value => value, everyRelay);
            }
            finally
            {
                pool.Close();
            }
            Assert.Equal(JsonRead.IsTrue(vector["expected"]), read.Complete >= RelayPool.Majority(relays.Count));
        }
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> PagedReads => Vectors.Cases("vectors/relay-reads.json", "paged");

    /// <summary>
    /// What RelayPool reads of one relay in a paged read: each page through AfterPagedPage, at most
    /// 20; a page that fails ends the read with what it read, the first one the relay's failure.
    /// </summary>
    [Theory]
    [MemberData(nameof(PagedReads))]
    public void Paged_reads_page_after_page(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index, "paged");
        var pages = vector.A("pages");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<object>();
        var untils = new JsonArray().Add(Json.Null);
        var answered = true;
        for (var page = 0; page < Protocol.MaxPages; page++)
        {
            var answer = pages[page];
            if (answer is JsonString { Value: "fails" })
            {
                answered = page > 0;
                break;
            }
            // Every event kept: the vector counts each id once, whatever opens.
            var entries = ((JsonArray)answer!).Items.Cast<JsonArray>()
                .Select(pair => Entry.Of(new JsonObject().Set("id", pair[0]).Set("created_at", pair[1]), value => value))
                .ToList();
            if (RelayPool.AfterPagedPage(entries, seen, kept) is not { } next)
            {
                break;
            }
            if (page + 1 < Protocol.MaxPages)
            {
                untils.Add(Json.Of(next));
            }
        }
        var expected = vector.O("expected");
        AssertJson(expected["untils"], untils);
        Assert.Equal(JsonRead.IsTrue(expected["answered"]), answered);
        Assert.Equal(expected.L("kept"), kept.Count);
        Assert.NotNull(name);
    }

    /// <summary>
    /// A local relay that answers each page a read asks as the vector's <paramref name="pages"/> say:
    /// its pairs as events (<c>{"id": …, "created_at": …}</c>, as they are), then EOSE; "fails", or a
    /// page the vector does not have, CLOSED.
    /// </summary>
    private static RelayBehaviour PagesOf(JsonArray pages) => new()
    {
        Script = (_, asked) => asked < pages.Count && pages[asked] is JsonArray page
            ? [.. page.Items.Cast<JsonArray>().Select(pair => (Json)new JsonObject().Set("id", pair[0]).Set("created_at", pair[1]))]
            : null,
    };

    /// <summary>The <c>until</c> of each query <paramref name="relay"/> was asked (null: none), in order.</summary>
    private static JsonArray UntilsAsked(LocalRelay relay) =>
        new(relay.Queries.Select(query => query.Json["until"] ?? Json.Null));

    /// <summary>
    /// The complete reads of the vectors through the package's relay pool, against a local relay that
    /// answers each page as the vector says: the pages it asks (their <c>until</c>, with
    /// <c>"limit": 100</c>), whether the relay answered and read completely, what the read kept.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReadCases))]
    public async Task Complete_reads_through_the_relay_pool(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index);
        const string Url = "wss://relay.example";
        await using var net = new RelayNet();
        var relay = net.Add(Url, PagesOf(vector.A("pages")));
        // Time enough for 20 pages on a busy machine: what is read never depends on it here.
        var pool = new RelayPool(net, 20_000, RandomSource.Secure, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TestContext.Current.CancellationToken);
        CompleteAnswers read;
        try
        {
            read = await pool.QueryCompleteAsync([Url], new RelayFilter { Kinds = [Protocol.RecordKind] }, new byte[32], 1, value => value);
        }
        finally
        {
            pool.Close();
        }
        var expected = vector.O("expected");
        AssertJson(expected["untils"], UntilsAsked(relay));
        Assert.All(relay.Queries, query => Assert.Equal(Protocol.CompleteReadLimit, query.Limit));
        Assert.Equal(JsonRead.IsTrue(expected["answered"]), read.Answered == 1);
        Assert.Equal(JsonRead.IsTrue(expected["complete"]), read.Complete == 1);
        Assert.Equal(expected.L("kept"), read.Answers.TryGetValue(Url, out var kept) ? kept.Count : 0);
        Assert.Empty(read.Partial);
        Assert.NotNull(name);
    }

    /// <summary>
    /// The paged reads of the vectors (a sale's declarations) through the package's relay pool,
    /// against a local relay that answers each page as the vector says: the pages it asks (their
    /// <c>until</c>, 20 at most), whether the relay answered, what the read kept.
    /// </summary>
    [Theory]
    [MemberData(nameof(PagedReads))]
    public async Task Paged_reads_through_the_relay_pool(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index, "paged");
        const string Url = "wss://relay.example";
        await using var net = new RelayNet();
        var relay = net.Add(Url, PagesOf(vector.A("pages")));
        var pool = new RelayPool(net, 20_000, RandomSource.Secure, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TestContext.Current.CancellationToken);
        RelayAnswers read;
        try
        {
            read = await pool.QueryRelaysAsync([Url], new RelayFilter { Kinds = [Protocol.RecordKind] }, new byte[32], 1, paged: true, value => value);
        }
        finally
        {
            pool.Close();
        }
        var expected = vector.O("expected");
        AssertJson(expected["untils"], UntilsAsked(relay));
        Assert.All(relay.Queries, query => Assert.Null(query.Limit));
        Assert.Equal(JsonRead.IsTrue(expected["answered"]), read.Answered == 1);
        Assert.Equal(expected.L("kept"), read.Answers.TryGetValue(Url, out var kept) ? kept.Count : 0);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> ReadsOnEveryRelay => Vectors.Cases("vectors/relay-reads.json", "onEveryRelay");

    /// <summary>
    /// A read on every relay, from what each relay's read was when it went on: through the read
    /// RelayPool's reads run (<see cref="ListRead"/>), fed as the relays' reads feed it (each relay
    /// still reading sent a page), going on (by itself, or as its timeout after a majority makes it),
    /// then counted as every caller counts it: answered by the relays whose read ended alone, never
    /// by one still reading, whose pages are kept all the same as events of no answer. A complete
    /// read (a lease's confirmation), and a read that is not one (the witnesses read again, the
    /// choice among an order's invoices), whose relays' reads end one way only: its <c>complete</c>
    /// is not read.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReadsOnEveryRelay))]
    public async Task Reads_on_every_relay(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index, "onEveryRelay");
        var states = vector.Strings("relays");
        var relays = states.Select((_, i) => $"wss://relay-{i}.test").ToList();
        var needed = RelayPool.Majority(relays.Count);
        var expected = vector.O("expected");
        IReadOnlyList<object> PageOf(int i) => [new JsonObject().Set("id", new string((char)('a' + i), 64)).Set("created_at", 1_000_000)];
        foreach (var completeRead in new[] { true, false })
        {
            // Its timeout after a majority: never here, the read goes on below.
            var read = new ListRead(relays, _ => false, needed, everyRelay: true, completeRead, Timeout.Infinite);
            // What the relays still reading had sent by then.
            for (var i = 0; i < states.Count; i++)
            {
                if (states[i] == "reading")
                {
                    var pages = read.Pages(relays[i]);
                    lock (pages)
                    {
                        pages.AddRange(PageOf(i));
                    }
                }
            }
            for (var i = 0; i < states.Count; i++)
            {
                switch (states[i])
                {
                    // Of a read that is not a complete read, any read that ended is complete.
                    case "complete" or "incomplete":
                        read.Ended(relays[i], PageOf(i), !completeRead || states[i] == "complete");
                        break;
                    case "failed":
                        read.Failed(relays[i]);
                        break;
                }
            }
            read.Finish();
            var answers = await read.Result;
            Assert.Equal(JsonRead.IsTrue(expected["answered"]), answers.Answered >= needed);
            if (completeRead)
            {
                Assert.Equal(JsonRead.IsTrue(expected["complete"]), ((CompleteAnswers)answers).Complete >= needed);
            }
            // Each relay still reading: its page kept, apart, never an answer.
            var reading = relays.Where((_, i) => states[i] == "reading").ToList();
            Assert.Equal(reading, answers.Partial.Keys.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(answers.Answers.Keys, reading.Contains);
            Assert.Equal(states.Count(state => state != "failed"), answers.Events.Count());
        }
        Assert.NotNull(name);
    }

    // onchain-tolerances.json

    public static TheoryData<int, string> ToleranceValues => Vectors.Cases("vectors/onchain-tolerances.json", "values");

    [Theory]
    [MemberData(nameof(ToleranceValues))]
    public void Reads_a_tolerance(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-tolerances.json", index, "values");
        Assert.Equal(vector.L("expected"), Tolerance.Of(vector["value"]));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Accepted => Vectors.Cases("vectors/onchain-tolerances.json", "accepted");

    [Theory]
    [MemberData(nameof(Accepted))]
    public void The_least_accepted(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-tolerances.json", index, "accepted");
        Assert.Equal(vector.S("expected"), Numbers.Decimal(Tolerance.LeastAccepted(long.Parse(vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture), (int)vector.L("tolerance"))));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Due => Vectors.Cases("vectors/onchain-tolerances.json", "due");

    [Theory]
    [MemberData(nameof(Due))]
    public void What_is_due_on_chain(int index, string name)
    {
        var vector = Vectors.Case("vectors/onchain-tolerances.json", index, "due");
        Assert.Equal(vector.S("expected"), Numbers.Decimal(Tolerance.DueOnchain(
            long.Parse(vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture),
            (int)vector.L("tolerance"),
            long.Parse(vector.S("paidByRests"), System.Globalization.CultureInfo.InvariantCulture),
            vector.SOrNull("merchantAccepted") is { } accepted ? long.Parse(accepted, System.Globalization.CultureInfo.InvariantCulture) : null)));
        Assert.NotNull(name);
    }

    // earlier-invoices.json

    public static TheoryData<int, string> EarlierCases => Vectors.Cases("vectors/earlier-invoices.json");

    [Theory]
    [MemberData(nameof(EarlierCases))]
    public void An_orders_earlier_invoices(int index, string name)
    {
        var file = Vectors.Read("vectors/earlier-invoices.json");
        var c = Vectors.Case("vectors/earlier-invoices.json", index);
        var list = (int)(JsonRead.SafeInteger(c["relays"]) ?? file.L("relays"));
        const long Sats = 49_000;
        var price = new DeclaredPrice(49_000, 0, "SAT");
        // The records as the sale opens them. `d`: the address itself, one per address.
        static NostrEvent EventOf(JsonObject e) => new(e.S("id"), "", e.L("createdAt"), 30078, [], "", "");
        var declarations = c.A("declarations").Items.Cast<JsonObject>().Select(d => new OpenedDeclaration(
            EventOf(new JsonObject().Set("createdAt", d.L("declaredAt")).Set("id", d.S("paymentHash"))),
            d.S("invoice"),
            new Bolt11Invoice("bc", Sats * 1000, d.L("createdAt"), d.L("expiresAt") - d.L("createdAt"), d.S("paymentHash"), null),
            "https://example.com/verify",
            price,
            "order",
            d.L("declaredAt"),
            JsonRead.IsTrue(d["rest"]) ? new RestOf("", 0) : null)).ToList();
        var records = c.A("records").Items.Cast<JsonObject>().Select(r =>
        {
            var @event = EventOf(r.O("event"));
            var address = r.S("address");
            if (JsonRead.IsTrue(r["withdrawn"]))
            {
                return new SaleLeaseRecord(SaleLeaseKind.Withdrawn, @event, address);
            }
            if (JsonRead.IsTrue(r["newer"]))
            {
                return new SaleLeaseRecord(SaleLeaseKind.Newer, @event, address);
            }
            var invoice = r.SOrNull("invoice");
            var terms = new LeaseTerms(address, Sats, invoice, invoice is null ? null : "https://example.com/verify", r.L("createdAt"), r.L("expiresAt"),
                price, "order", 0, r.Has("confirmed") ? JsonRead.Boolean(r["confirmed"]) : null);
            return new SaleLeaseRecord(SaleLeaseKind.Lease, @event, address, new OpenedLease(@event, address, terms, new JsonObject()));
        }).ToList();
        var declared = Sales.InvoicesOf("order", declarations, Sales.NewestRecords(records));
        var invoices = declared.Select(entry => entry.Invoice).ToList();
        var expected = c.O("expected");
        AssertJson(expected["invoices"], new JsonArray(invoices.Select(invoice => (Json)new JsonObject()
            .Set("paymentHash", Json.OfNullable(invoice.PaymentHash))
            .Set("onchainAddress", Json.OfNullable(invoice.OnchainAddress))
            .Set("createdAt", invoice.CreatedAt)
            .Set("declaredAt", invoice.DeclaredAt))));
        var mayBePaid = Sales.MayStillBePaid(invoices, c.L("now"));
        AssertJson(expected["mayBePaid"], new JsonArray(mayBePaid.Select(i => (Json)Json.Of(i))));
        // Every one that may still be paid is checked, even alone.
        AssertJson(expected["checked"], new JsonArray(mayBePaid.Select(i => (Json)Json.Of(i))));
        if (mayBePaid.Count == 0)
        {
            Assert.False(c.Has("statuses"));
            Assert.True(JsonRead.IsNull(expected["outcome"]));
            return;
        }
        // What a read on every relay sent: each event's sentBy, all the relays when absent; nothing
        // when fewer than a majority answered it.
        var sentBy = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (JsonObject d in c.A("declarations").Items)
        {
            sentBy[d.S("paymentHash")] = JsonRead.SafeInteger(d["sentBy"]) ?? list;
        }
        foreach (JsonObject r in c.A("records").Items)
        {
            sentBy[r.O("event").S("id")] = JsonRead.SafeInteger(r["sentBy"]) ?? list;
        }
        IReadOnlyList<bool>? held = JsonRead.IsTrue(c["readFails"])
            ? null
            : [.. mayBePaid.Select(i => sentBy.GetValueOrDefault(declared[i].LastRecord.Id) >= RelayPool.Majority(list))];
        var statuses = c.A("statuses");
        var settled = mayBePaid.Select(i =>
        {
            var status = (JsonObject)statuses[i];
            if (status.SOrNull("error") is { } code)
            {
                return Settled<PaymentStatus>.Failed(ErrorOf(code));
            }
            var received = status.SOrNull("received") ?? "0";
            PaymentStatus value = status.S("state") switch
            {
                "paid" => PaymentStatus.Paid.Onchain(received, []),
                "unconfirmed" => new PaymentStatus.Unconfirmed(received, 1, []),
                _ => new PaymentStatus.Open(0, received, null),
            };
            return Settled<PaymentStatus>.Of(value);
        }).ToList();
        var outcome = Sales.PendingOutcomeOf(settled, held);
        Json actual = outcome.Kind switch
        {
            PendingKind.Paid => new JsonObject().Set("orderPaid", mayBePaid[outcome.Index]),
            PendingKind.Failed => new JsonObject().Set("error", ((SattlemeException)settled[outcome.Index].Error!).Code),
            PendingKind.Unread => new JsonObject().Set("error", "network"),
            _ => new JsonObject().Set("handOut", mayBePaid[outcome.Index]),
        };
        AssertJson(expected["outcome"], actual);
        Assert.NotNull(name);
    }
}
