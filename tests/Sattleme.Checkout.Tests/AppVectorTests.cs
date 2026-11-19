using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The package's half of the cross-check with the merchant's app (node's test/app-vector.test.ts):
/// a declaration the package makes end to end (<see cref="SattlemeClient.CreateInvoiceAsync"/>),
/// with the app's integration key and registry (vectors/app/app.json), opens as the app opens the
/// specification's vectors/app/implementation-declaration.json, into the same declaration. The
/// events themselves differ (another implementation's random bytes): only what they hold is compared.
/// </summary>
public sealed class AppVectorTests
{
    private const string File = "vectors/app/implementation-declaration.json";

    private static readonly JsonObject App = Vectors.Read("vectors/app/app.json");
    private static readonly JsonObject Vector = Vectors.Read(File);
    private static readonly byte[] IntegrationKey = Vectors.Hex(App.O("parsed").S("integrationKey"));
    private static readonly JsonObject ChannelValue = App.O("channel").O("value").O("v");
    private static readonly Registry Registry = Registry.Of(ChannelValue.S("registryKey"), ChannelValue.S("registryReader"));

    /// <summary>A declaration of <paramref name="sale"/>, opened as the app opens it: its outside with the outer key, its inside with the inner key.</summary>
    private static (string Outside, Json? Inside) OpenAsTheApp(JsonObject @event, Sale sale)
    {
        var d = Records.DTagOf(@event)!;
        var outside = Nip44.Decrypt(@event.S("content"), Derive.OuterKey(Registry.Key, d, @event.S("pubkey")));
        var record = (JsonObject)Json.Parse(outside)!;
        Assert.Equal("registry-declaration", record.S("t"));
        return (outside, Json.Parse(Nip44.Decrypt(record.O("v").S("sealed"), sale.InnerKey)));
    }

    [Fact]
    public void The_vectors_declaration_opens_as_the_app_and_as_the_sale_open_it()
    {
        var sale = Derive.SaleOf(IntegrationKey, Registry, Vector.S("ref"));
        Assert.Equal(Vector.S("saleAuthor"), sale.Author);
        Assert.Equal(Vector.S("taker"), sale.Taker);
        var @event = Vector.O("event");
        Assert.NotNull(Events.Valid(@event));
        Assert.Equal(Vector.S("saleAuthor"), @event.S("pubkey"));
        Assert.Equal([["d", Derive.RegistryAddress(Registry.Key, Vector.S("paymentHash"))]],
            @event.A("tags").Items.Cast<JsonArray>().Select(tag => tag.Items.Select(item => JsonRead.String(item)!).ToArray()).ToArray());
        var (outside, inside) = OpenAsTheApp(@event, sale);
        Assert.Equal(0, Text.Utf8Length(outside) % 256);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("version", 1)
                .Set("invoice", Vector.S("invoice"))
                .Set("verifyUrl", Vector.S("verifyUrl"))
                .Set("sale", new JsonObject().Set("key", Text.Hex(sale.Key)).Set("fiat", Vector["fiat"]!).Set("note", Vector.S("note")))
                .Set("taker", Vector.S("taker")),
            inside);
        var opened = Declarations.Open(@event, sale);
        Assert.NotNull(opened);
        Assert.Equal(Vector.S("invoice"), opened.Invoice);
        Assert.Equal(Vector.S("paymentHash"), opened.Decoded.PaymentHash);
        Assert.Equal(21_000, opened.Decoded.AmountMsat);
        Assert.Equal(Vector.S("verifyUrl"), opened.VerifyUrl);
        Assert.Equal(DeclaredPrice.Parse(Vector["fiat"], 0), opened.Price);
        Assert.Equal(Vector.S("note"), opened.Note);
        // The payment of app.json's declaration: the app reads them as two sales claiming one payment.
        Assert.Equal(App.O("declaration").S("paymentHash"), opened.Decoded.PaymentHash);
        Assert.NotEqual(App.O("declaration").S("saleAuthor"), sale.Author);
    }

    [Fact]
    public async Task A_declaration_the_package_makes_end_to_end_holds_what_the_vectors_holds()
    {
        await using var merchant = new TestMerchant { KeyRelays = App.O("parsed").Strings("relays"), Now = 1_791_380_000 };
        merchant.Start();
        merchant.Net.Get("wss://relay.example").Store(App.O("channel")["event"]!);
        // breez.tips makes an invoice of the same payment as the app's declaration of ORD-1042: the
        // app reads them as two sales claiming one payment.
        var paymentHash = App.O("declaration").S("paymentHash");
        merchant.Tamper = made => made with
        {
            Pr = Lightning.MakeInvoice(paymentHash, merchant.Now, made.AmountMsat, descriptionHash: Lightning.MetadataHash(TestMerchant.Metadata), expirySeconds: made.Expiry),
            PaymentHash = paymentHash,
            Verify = $"https://breez.tips/lnurlp/verify/{paymentHash}",
        };
        // One relay, which must answer every request: time enough on a busy machine.
        var client = (merchant.Setup() with
        {
            Key = App.S("secretKey"),
            RelayTimeoutMs = 5000,
            Random = new FixedRandom("dotnet app-vector"),
            RateSources = [RateSource.Custom((_, _) => Task.FromResult<RateQuote>("99000"))],
        }).Build();
        var invoice = await client.CreateInvoiceAsync(
            new Order { Ref = "ORD-2001", Fiat = new Price("0.02", "CHF"), Note = "Order 2001", DurationSeconds = 600 },
            TestContext.Current.CancellationToken);
        // 0.02 CHF at 99 000 CHF/BTC: ⌈2 × 10^8 / 9 900 000⌉ = ⌈20.2…⌉ = 21 sats.
        Assert.Equal("21", invoice.Sats);
        Assert.Equal(Vector.S("sats"), invoice.Sats);
        Assert.Equal(Vector.S("invoice"), invoice.Bolt11);
        Assert.Equal(Vector.S("paymentHash"), invoice.PaymentHash);
        Assert.Equal(Vector.S("verifyUrl"), invoice.VerifyUrl);
        Assert.Equal(Vector.S("note"), invoice.Note);
        Assert.Equal("2", invoice.Fiat?.Minor);
        Assert.Equal(2, invoice.Fiat?.Digits);
        Assert.Equal("CHF", invoice.Fiat?.Currency);

        var made = merchant.Net.Get("wss://relay.example").Received.Single();
        var sale = Derive.SaleOf(IntegrationKey, Registry, "ORD-2001");
        var @event = Events.Valid(made);
        Assert.NotNull(@event);
        Assert.Equal(30078, @event.Kind);
        Assert.Equal(Vector.S("saleAuthor"), @event.Pubkey);
        Assert.Equal(Vector.O("event").L("created_at"), @event.CreatedAt);
        Assert.Equal([["d", Derive.RegistryAddress(Registry.Key, Vector.S("paymentHash"))]], @event.Tags.Select(tag => tag.ToArray()).ToArray());
        var (outside, inside) = OpenAsTheApp(made, sale);
        Assert.Equal(0, Text.Utf8Length(outside) % 256);
        var (_, expected) = OpenAsTheApp(Vector.O("event"), sale);
        ConformanceTests.AssertJson(expected, inside);
        Assert.Equal(expected!.Write(), inside!.Write());
    }
}
