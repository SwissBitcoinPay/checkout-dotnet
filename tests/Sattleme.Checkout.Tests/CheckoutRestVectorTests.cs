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
/// The package's half of the cross-check with the merchant's web app for the rest of an on-chain
/// underpayment (node's test/checkout-rest-vector.test.ts): a checkout link to an invoice with an
/// address, then a payment check that sees 20 000 of its 49 000 sats on-chain and asks for an
/// invoice of the rest, end to end, as vectors/app/checkout-rest.json. What does not depend on
/// random bytes (the order's invoice, its address, the link's value, the rest keys, the rest
/// record's value and address, the status) is the vector's; the vector's events open as the web
/// app opens them. The events themselves differ (another implementation's random bytes).
/// </summary>
public sealed class CheckoutRestVectorTests
{
    private const string Origin = "https://pay.example";

    private static readonly JsonObject Vector = Vectors.Read("vectors/app/checkout-rest.json");
    private static readonly string Address = FakeChain.DepositAddress("checkout-rest");

    private static string[][] TagsOf(JsonObject @event) =>
        [.. @event.A("tags").Items.Cast<JsonArray>().Select(tag => tag.Items.Select(item => JsonRead.String(item)!).ToArray())];

    private static RestLinkTerms Terms => new(long.Parse(Vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture), Vector.L("createdAt"), Vector.L("expiresAt"));

    [Fact]
    public void The_vectors_link_and_rest_record_open_as_the_web_app_opens_them()
    {
        var link = Vector.O("link");
        var url = link.S("url");
        var fragment = Internal.Checkout.ParseFragment(url[url.IndexOf('#', System.StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        Assert.Equal(link.S("linkKey"), Text.Hex(fragment.LinkKey!));
        Assert.Equal(link.S("author"), fragment.Author);
        var (address, encryptionKey) = Internal.Checkout.Keys(fragment.LinkKey!);
        Assert.Equal(link.S("address"), address);
        Assert.Equal(link.S("encryptionKey"), Text.Hex(encryptionKey));
        var linkEvent = link.O("event");
        Assert.NotNull(Events.Valid(linkEvent));
        Assert.Equal([["d", address], ["expiration", Numbers.Decimal(Vector.L("expiresAt") + 604_800)]], TagsOf(linkEvent));
        var record = (JsonObject)Json.Parse(Nip44.Decrypt(linkEvent.S("content"), encryptionKey))!;
        Assert.Equal("checkout", record.S("t"));
        ConformanceTests.AssertJson(link["value"], record["v"]);
        var shown = Internal.Checkout.ParseValue(record["v"]);
        Assert.NotNull(shown?.Rest);
        var rest = Vector.O("rest");
        Assert.Equal(rest.S("restAuthor"), shown.Rest.Author);
        Assert.Equal(rest.S("restKey"), Text.Hex(shown.Rest.Key));
        Assert.Equal(Vector.S("onchainAddress"), shown.OnchainAddress);
        Assert.Equal(49_000, shown.Sats);

        // The rest record, as the page reads it with the rest key and author of the link's record.
        var keys = RestKeys.Reader(shown.Rest.Key, shown.Rest.Author);
        Assert.Equal(rest.S("encryptionKey"), Text.Hex(keys.EncryptionKey));
        Assert.Equal(rest.S("address"), Derive.RestRecordAddress(keys.Key, rest.S("paymentHash")));
        var restEvent = rest.O("event");
        Assert.NotNull(Events.Valid(restEvent));
        Assert.Equal([["d", rest.S("address")], ["expiration", Numbers.Decimal(Vector.L("expiresAt") + 604_800)]], TagsOf(restEvent));
        ConformanceTests.AssertJson(rest["value"], ((JsonObject)Json.Parse(Nip44.Decrypt(restEvent.S("content"), keys.EncryptionKey))!)["v"]);
        var opened = Rests.OpenRecord(restEvent, keys, Terms);
        Assert.NotNull(opened?.Invoice);
        Assert.Equal(rest.S("invoice"), opened.Invoice.Bolt11);
        Assert.Equal(rest.S("paymentHash"), opened.Invoice.PaymentHash);
        Assert.Equal(rest.S("verifyUrl"), opened.Invoice.VerifyUrl);
        Assert.Equal(29_000, opened.Invoice.Sats);
        Assert.Equal(new JsonObject()
            .Set("sats", "29000")
            .Set("bolt11", rest.S("invoice"))
            .Set("paymentUri", $"bitcoin:{Vector.S("onchainAddress")}?amount=0.00029&lightning={rest.S("invoice")}").Write(),
            Vector.O("status").O("rest").Write());
    }

    [Fact]
    public async Task A_link_and_a_rest_the_package_makes_end_to_end_hold_what_the_vectors_hold()
    {
        await using var merchant = new TestMerchant { KeyRelays = ["wss://relay.example"], Now = 1_791_382_000 };
        // What the merchant's Lightning address answers (SPEC.md §16): its bounds, its metadata.
        merchant.Pay["maxSendable"] = 1_000_000_000L;
        ConformanceTests.AssertJson(Vector["payRequest"], TestMerchant.JsonOf(merchant.Pay));
        Assert.Equal(Vector.S("integrationKey"), Text.Hex(merchant.IntegrationKey));
        merchant.Start();
        merchant.PublishChannel(
            merchant.ChannelValue(merchant.Now - 60, new Dictionary<string, object?> { ["checkout"] = new { origin = Origin } }),
            merchant.Now - 60);
        merchant.PublishLot([Address], merchant.Now - 30);
        var order = Vector.O("order");
        // One relay, which must answer every request: time enough on a busy machine.
        var client = (merchant.Setup() with { Random = new FixedRandom("dotnet checkout-rest-vector"), RelayTimeoutMs = 5000 }).Build();
        var invoice = await client.CreateInvoiceAsync(
            new Order
            {
                Ref = order.S("ref"),
                Sats = long.Parse(order.S("sats"), System.Globalization.CultureInfo.InvariantCulture),
                Note = order.S("note"),
                DurationSeconds = (int)order.L("durationSeconds"),
                Checkout = JsonRead.IsTrue(order["checkout"]),
                RedirectUrl = order.S("redirectUrl"),
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(Vector.S("onchainAddress"), invoice.OnchainAddress);
        Assert.Equal(Address, invoice.OnchainAddress);
        Assert.Equal(Vector.S("sats"), invoice.Sats);
        Assert.Equal(Vector.L("createdAt"), invoice.CreatedAt);
        Assert.Equal(Vector.L("expiresAt"), invoice.ExpiresAt);

        var relay = merchant.Net.Get("wss://relay.example");
        var url = invoice.CheckoutUrl!;
        Assert.StartsWith($"{Origin}/pay#c.", url, System.StringComparison.Ordinal);
        var fragment = Internal.Checkout.ParseFragment(url[url.IndexOf('#', System.StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        var (linkAddress, linkEncryptionKey) = Internal.Checkout.Keys(fragment.LinkKey!);
        var linkEvent = relay.Received.Single(e => e.S("pubkey") == fragment.Author);
        Assert.NotNull(Events.Valid(linkEvent));
        Assert.Equal([["d", linkAddress], ["expiration", Numbers.Decimal(invoice.ExpiresAt + 604_800)]], TagsOf(linkEvent));
        var linkPlaintext = Nip44.Decrypt(linkEvent.S("content"), linkEncryptionKey);
        Assert.Equal(0, Text.Utf8Length(linkPlaintext) % 256);
        var linkRecord = (JsonObject)Json.Parse(linkPlaintext)!;
        Assert.Equal("checkout", linkRecord.S("t"));
        // The link's value is the vector's: the order's invoice, its address, the rest key and author.
        ConformanceTests.AssertJson(Vector.O("link")["value"], linkRecord["v"]);

        // 20 000 sats in the mempool, a minute later: the check asks for an invoice of the 29 000 left.
        merchant.Now += 60;
        var tx = FakeChain.Payment(FakeChain.Txid("checkout-rest"), Address, 20_000);
        Assert.Equal(Vector.O("transaction").S("txid"), tx.Txid);
        merchant.Chain.Add(Address, tx);
        var status = await client.GetStatusAsync(invoice, TestContext.Current.CancellationToken);
        ConformanceTests.AssertJson(Vector["status"], Json.Parse(status.ToJson()));
        var open = Assert.IsType<PaymentStatus.Open>(status);

        var rest = Derive.RestKeys(merchant.IntegrationKey, order.S("ref"), Address, invoice.ExpiresAt);
        var vectorRest = Vector.O("rest");
        Assert.Equal(vectorRest.S("restKey"), Text.Hex(rest.Key));
        Assert.Equal(vectorRest.S("restAuthor"), rest.Author);
        Assert.Equal(vectorRest.S("encryptionKey"), Text.Hex(rest.EncryptionKey));
        var made = merchant.Invoices.Values.Single(m => m.Pr == open.Rest!.Bolt11);
        var restAddress = Derive.RestRecordAddress(rest.Key, made.PaymentHash);
        Assert.Equal(vectorRest.S("address"), restAddress);
        Assert.Equal(vectorRest.S("invoice"), made.Pr);
        Assert.Equal(vectorRest.S("paymentHash"), made.PaymentHash);
        Assert.Equal(vectorRest.S("verifyUrl"), made.Verify);
        var restEvent = relay.Received.Single(e => e.S("pubkey") == rest.Author && Records.DTagOf(e) == restAddress);
        Assert.NotNull(Events.Valid(restEvent));
        Assert.Equal(merchant.Now, restEvent.L("created_at"));
        Assert.Equal([["d", restAddress], ["expiration", Numbers.Decimal(invoice.ExpiresAt + 604_800)]], TagsOf(restEvent));
        var restPlaintext = Nip44.Decrypt(restEvent.S("content"), rest.EncryptionKey);
        Assert.Equal(0, Text.Utf8Length(restPlaintext) % 256);
        ConformanceTests.AssertJson(vectorRest["value"], ((JsonObject)Json.Parse(restPlaintext)!)["v"]);

        // As the page reads them: the rest key and author of the link's record, then the rest record.
        var shown = Internal.Checkout.ParseValue(linkRecord["v"]);
        Assert.Equal(rest.Author, shown?.Rest?.Author);
        Assert.Equal(Text.Hex(rest.Key), Text.Hex(shown!.Rest!.Key));
        var opened = Rests.OpenRecord(restEvent, RestKeys.Reader(shown.Rest.Key, shown.Rest.Author), Terms);
        Assert.Equal(vectorRest.S("invoice"), opened?.Invoice?.Bolt11);
        Assert.Equal(29_000, opened?.Invoice?.Sats);
    }
}
