using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The package's half of the cross-check with the merchant's web app for checkout links (node's
/// test/checkout-vector.test.ts): a link the package makes end to end
/// (<see cref="SattlemeClient.CreateInvoiceAsync"/> with <see cref="Order.Checkout"/>), for the
/// order, channel, pay request, price and invoice of vectors/app/checkout-link.json, holds exactly
/// the vector's <c>value</c>, in a valid event of its own author that the link key of its URL
/// opens (PORTING.md, "Definition of done", 3); and the vector's own link opens as the web app
/// opens it. The events differ (another implementation's random bytes): only what they hold is compared.
/// </summary>
public sealed class CheckoutVectorTests
{
    private const string Origin = "https://pay.example";

    private static readonly JsonObject Vector = Vectors.Read("vectors/app/checkout-link.json");

    /// <summary>The checkout record of <paramref name="event"/>, opened with the keys of <paramref name="linkKey"/>: its plaintext and value.</summary>
    private static (string Plaintext, JsonObject Record) Open(JsonObject @event, byte[] linkKey)
    {
        var plaintext = Nip44.Decrypt(@event.S("content"), Internal.Checkout.Keys(linkKey).EncryptionKey);
        return (plaintext, (JsonObject)Json.Parse(plaintext)!);
    }

    private static string[][] TagsOf(JsonObject @event) =>
        [.. @event.A("tags").Items.Cast<JsonArray>().Select(tag => tag.Items.Select(item => JsonRead.String(item)!).ToArray())];

    [Fact]
    public void The_vectors_link_opens_as_the_web_app_opens_it()
    {
        var url = Vector.S("url");
        Assert.StartsWith($"{Origin}/pay#c.", url, System.StringComparison.Ordinal);
        var fragment = Internal.Checkout.ParseFragment(url[url.IndexOf('#', System.StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        Assert.Equal(Vector.S("author"), fragment.Author);
        Assert.Equal(Vector.S("linkKey"), Text.Hex(fragment.LinkKey!));
        Assert.Equal(Vector.Strings("relays"), fragment.Relays);
        var (address, encryptionKey) = Internal.Checkout.Keys(fragment.LinkKey!);
        Assert.Equal(Vector.S("address"), address);
        Assert.Equal(Vector.S("encryptionKey"), Text.Hex(encryptionKey));
        var @event = Vector.O("event");
        var valid = Events.Valid(@event);
        Assert.NotNull(valid);
        Assert.Equal(Vector.S("author"), valid.Pubkey);
        Assert.Equal([["d", address], ["expiration", Numbers.Decimal(Vector.L("expiresAt") + 604_800)]], TagsOf(@event));
        var (plaintext, record) = Open(@event, fragment.LinkKey!);
        Assert.Equal(0, Text.Utf8Length(plaintext) % 256);
        Assert.Equal("checkout", record.S("t"));
        ConformanceTests.AssertJson(Vector["value"], record["v"]);
        var shown = Internal.Checkout.ParseValue(record["v"]);
        Assert.NotNull(shown);
        Assert.Equal(21, shown.Sats);
        Assert.Equal("shop.example", shown.RedirectShown);
        Assert.Equal(Vector.S("invoice"), shown.Invoice);
        Assert.Equal(Vector.S("paymentHash"), shown.PaymentHash);
        Assert.Equal(Vector.L("expiresAt"), shown.ExpiresAt);
        Assert.Equal("Sunrise Bakery", shown.BusinessName);
    }

    [Fact]
    public async Task A_link_the_package_makes_end_to_end_holds_exactly_the_vectors_value()
    {
        await using var merchant = new TestMerchant { KeyRelays = ["wss://relay.example"], Now = 1_791_382_000 };
        // What the merchant's Lightning address answers (SPEC.md §16): its bounds, its metadata.
        merchant.Pay["maxSendable"] = 1_000_000_000L;
        ConformanceTests.AssertJson(Vector["payRequest"], TestMerchant.JsonOf(merchant.Pay));
        merchant.Start();
        merchant.PublishChannel(
            merchant.ChannelValue(merchant.Now - 60, new Dictionary<string, object?> { ["checkout"] = new { origin = Origin } }),
            merchant.Now - 60);
        // The vector's invoice and verify URL.
        merchant.Tamper = made => made with { Pr = Vector.S("invoice"), PaymentHash = Vector.S("paymentHash"), Verify = Vector.S("verifyUrl") };
        var order = Vector.O("order");
        var fiat = order.O("fiat");
        // One relay, which must answer every request: time enough on a busy machine.
        var client = (merchant.Setup() with
        {
            RelayTimeoutMs = 5000,
            Random = new FixedRandom("dotnet checkout-vector"),
            RateSources = [RateSource.Custom((_, _) => Task.FromResult<RateQuote>(Vector.S("price")))],
        }).Build();
        var invoice = await client.CreateInvoiceAsync(
            new Order
            {
                Ref = order.S("ref"),
                Fiat = new Price(fiat.S("amount"), fiat.S("currency")),
                Note = order.S("note"),
                DurationSeconds = (int)order.L("durationSeconds"),
                Checkout = JsonRead.IsTrue(order["checkout"]),
                RedirectUrl = order.S("redirectUrl"),
            },
            TestContext.Current.CancellationToken);
        // 0.02 CHF at 98 000 CHF/BTC: ⌈2 × 10^8 / 9 800 000⌉ = ⌈20.4…⌉ = 21 sats.
        Assert.Equal("21", invoice.Sats);
        Assert.Equal(Vector.S("sats"), invoice.Sats);
        Assert.Equal(Vector.S("invoice"), invoice.Bolt11);
        Assert.Equal(Vector.S("verifyUrl"), invoice.VerifyUrl);
        Assert.Equal(Vector.L("expiresAt"), invoice.ExpiresAt);

        var url = invoice.CheckoutUrl!;
        Assert.StartsWith($"{Origin}/pay#c.", url, System.StringComparison.Ordinal);
        var fragment = Internal.Checkout.ParseFragment(url[url.IndexOf('#', System.StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        Assert.Equal(Vector.Strings("relays"), fragment.Relays);
        var (address, _) = Internal.Checkout.Keys(fragment.LinkKey!);
        var @event = merchant.Net.Get("wss://relay.example").Received.Single(received => received.S("pubkey") == fragment.Author);
        var valid = Events.Valid(@event);
        Assert.NotNull(valid);
        Assert.Equal(30078, valid.Kind);
        Assert.Equal(merchant.Now, valid.CreatedAt);
        Assert.Equal([["d", address], ["expiration", Numbers.Decimal(invoice.ExpiresAt + 604_800)]], TagsOf(@event));
        var (plaintext, record) = Open(@event, fragment.LinkKey!);
        Assert.Equal(0, Text.Utf8Length(plaintext) % 256);
        Assert.Equal("checkout", record.S("t"));
        ConformanceTests.AssertJson(Vector["value"], record["v"]);
        Assert.Equal(Vector["value"]!.Write(), record["v"]!.Write());
        var shown = Internal.Checkout.ParseValue(record["v"]);
        Assert.Equal(21, shown?.Sats);
        Assert.Equal("shop.example", shown?.RedirectShown);
    }
}
