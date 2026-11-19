using System.Linq;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Lightning;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The merchant's app's vectors (vectors/app/app.json), as node's test/declaration.test.ts: the
/// channel and the keys the integration key derives, a real invoice, the app's declaration opened
/// as its sale, and a declaration the package makes for the same order opening, with the vector's
/// keys, into exactly the JSON of the app's (PORTING.md, "Definition of done", 2).
/// </summary>
public sealed class DeclarationTests
{
    private static readonly JsonObject App = Vectors.Read("vectors/app/app.json");
    private static readonly JsonObject Declaration = App.O("declaration");
    private static readonly byte[] IntegrationKey = Vectors.Hex(App.O("parsed").S("integrationKey"));
    private static readonly JsonObject ChannelValue = App.O("channel").O("value").O("v");
    private static readonly Registry Registry = Registry.Of(ChannelValue.S("registryKey"), ChannelValue.S("registryReader"));

    private static Sale SaleOf(string reference, Registry? registry = null) => Derive.SaleOf(IntegrationKey, registry ?? Registry, reference);

    [Fact]
    public void Give_the_channels_keys_and_the_integrations_mark_key()
    {
        var (address, encryptionKey) = Derive.ChannelKeys(IntegrationKey);
        var derived = App.O("derived");
        Assert.Equal(derived.S("channelAddress"), address);
        Assert.Equal(derived.S("channelEncryptionKey"), Text.Hex(encryptionKey));
        Assert.Equal(derived.S("takerKey"), Text.Hex(Derive.TakerKey(IntegrationKey)));
        Assert.Equal(3, derived.Count);
    }

    [Fact]
    public void Hold_a_channel_the_key_alone_opens_as_the_package_reads_it()
    {
        var (address, encryptionKey) = Derive.ChannelKeys(IntegrationKey);
        var channel = App.O("channel");
        var eventJson = channel.O("event");
        var @event = Events.Valid(eventJson);
        Assert.NotNull(@event);
        Assert.Equal(App.O("parsed").S("team"), @event.Pubkey);
        Assert.Equal([["d", address]], @event.Tags.Select(tag => tag.ToArray()).ToArray());
        ConformanceTests.AssertJson(channel["value"], Json.Parse(Nip44.Decrypt(@event.Content, encryptionKey)));
        var parsed = IntegrationChannel.Parse(channel.O("value")["v"], @event.CreatedAt);
        Assert.NotNull(parsed);
        Assert.False(parsed.Removed);
        Assert.Equal("Sunrise Bakery", parsed.BusinessName);
        Assert.Equal("sattleme02c6047f94@breez.tips", parsed.LightningAddress);
        Assert.Equal(ChannelValue.S("registryKey"), parsed.RegistryKey);
        Assert.Equal(ChannelValue.S("registryReader"), parsed.RegistryReader);
        Assert.Equal(["wss://relay.example"], parsed.Relays);
        // The app's channel of this vector names no web app: no checkout link.
        Assert.Null(parsed.CheckoutOrigin);
        // Nor a tolerance of on-chain underpayments: none.
        Assert.Equal(0, parsed.Tolerance);
        Assert.Equal(@event.CreatedAt, parsed.UpdatedAt);
        // As the package reads it from a relay: opened with the key alone.
        var opened = Records.Open(eventJson, "team-channel", encryptionKey, address, App.O("parsed").S("team"),
            (value, e) => IntegrationChannel.Parse(value, e.CreatedAt));
        Assert.NotNull(opened?.Value);
        Assert.Equal("Sunrise Bakery", opened.Value.BusinessName);
    }

    [Fact]
    public void Give_every_key_of_the_orders_sale_and_of_its_declaration()
    {
        var (key, secret, author) = Derive.SaleKeys(IntegrationKey, Declaration.S("ref"));
        Assert.Equal(Declaration.S("saleKey"), Text.Hex(key));
        Assert.Equal(Declaration.S("saleSecret"), Text.Hex(secret));
        Assert.Equal(Declaration.S("saleAuthor"), author);
        Assert.Equal(Declaration.S("taker"), Derive.TakerTag(Derive.TakerKey(IntegrationKey), author));
        Assert.Equal(Declaration.S("address"), Derive.RegistryAddress(Registry.Key, Declaration.S("paymentHash")));
        Assert.Equal(Declaration.S("outerKey"), Text.Hex(Derive.OuterKey(Registry.Key, Declaration.S("address"), author)));
        Assert.Equal(Declaration.S("innerConversationKey"), Text.Hex(Nip44.ConversationKey(secret, Registry.Reader)));
        var sale = SaleOf(Declaration.S("ref"));
        Assert.Equal(Declaration.S("innerConversationKey"), Text.Hex(sale.InnerKey));
        Assert.Equal(Declaration.S("taker"), sale.Taker);
    }

    [Fact]
    public void Hold_a_real_breez_tips_invoice_the_package_decodes()
    {
        var real = App.O("realInvoice");
        var decoded = Bolt11.Decode(real.S("invoice"));
        Assert.Equal(
            new Bolt11Invoice("bc", long.Parse(real.S("amountMsat"), System.Globalization.CultureInfo.InvariantCulture), real.L("timestamp"),
                real.L("expirySeconds"), real.S("paymentHash"), real.S("descriptionHash")),
            decoded);
    }

    [Fact]
    public void Hold_a_declaration_the_package_opens_as_its_sale()
    {
        var eventJson = Declaration.O("event");
        var @event = Events.Valid(eventJson);
        Assert.NotNull(@event);
        Assert.Equal(Declaration.L("outsideBytes"), Text.Utf8Length(Nip44.Decrypt(@event.Content, Vectors.Hex(Declaration.S("outerKey")))));
        var opened = Declarations.Open(eventJson, SaleOf(Declaration.S("ref")));
        Assert.NotNull(opened);
        Assert.Equal(@event.ToJson().Write(), opened.Event.ToJson().Write());
        Assert.Equal(Declaration.S("invoice"), opened.Invoice);
        Assert.Equal(Bolt11.Decode(Declaration.S("invoice")), opened.Decoded);
        Assert.Equal(Declaration.S("verifyUrl"), opened.VerifyUrl);
        Assert.Equal(DeclaredPrice.Parse(Declaration["fiat"], 0), opened.Price);
        Assert.Equal(new DeclaredPrice(2450, 2, "CHF"), opened.Price);
        Assert.Equal(Declaration.S("note"), opened.Note);
        Assert.Equal(@event.CreatedAt, opened.DeclaredAt);
        Assert.Null(opened.Rest);
        // Another order's sale does not open it.
        Assert.Null(Declarations.Open(eventJson, SaleOf("ORD-1043")));
    }

    /// <summary>The inside of a declaration: its outside opened with the outer key, then its <c>sealed</c> with the inner key.</summary>
    private static (string Outside, Json? Inside) Open(string content)
    {
        var outside = Nip44.Decrypt(content, Vectors.Hex(Declaration.S("outerKey")));
        var record = (JsonObject)Json.Parse(outside)!;
        var inside = Json.Parse(Nip44.Decrypt(record.O("v").S("sealed"), Vectors.Hex(Declaration.S("innerConversationKey"))));
        return (outside, inside);
    }

    private static NostrEvent Made(Sale? sale = null) => Declarations.Event(
        sale ?? SaleOf(Declaration.S("ref")),
        Declaration.S("invoice"),
        Declaration.S("verifyUrl"),
        Declaration.S("paymentHash"),
        DeclaredPrice.Parse(Declaration["fiat"], 0)!,
        Declaration.S("note"),
        Declaration.O("event").L("created_at"),
        null,
        RandomSource.Secure);

    [Fact]
    public void A_declaration_the_package_makes_opens_with_the_vectors_keys_holding_what_the_apps_holds()
    {
        var @event = Made();
        Assert.NotNull(Events.Valid(@event.ToJson()));
        Assert.Equal(30078, @event.Kind);
        Assert.Equal(Declaration.S("saleAuthor"), @event.Pubkey);
        Assert.Equal(Declaration.O("event").L("created_at"), @event.CreatedAt);
        Assert.Equal([["d", Declaration.S("address")]], @event.Tags.Select(tag => tag.ToArray()).ToArray());
        var (outside, inside) = Open(@event.Content);
        Assert.Equal(0, Text.Utf8Length(outside) % 256);
        Assert.Equal("registry-declaration", ((JsonObject)Json.Parse(outside)!).S("t"));
        var (_, app) = Open(Declaration.O("event").S("content"));
        // The same declaration, field for field, as the vector's (which the app made).
        ConformanceTests.AssertJson(app, inside);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("version", 1)
                .Set("invoice", Declaration.S("invoice"))
                .Set("verifyUrl", Declaration.S("verifyUrl"))
                .Set("sale", new JsonObject().Set("key", Declaration.S("saleKey")).Set("fiat", Declaration["fiat"]!).Set("note", Declaration.S("note")))
                .Set("taker", Declaration.S("taker")),
            inside);
        // Written as the app writes it, member for member.
        Assert.Equal(app!.Write(), inside!.Write());
        // And the package opens it as the app's.
        var opened = Declarations.Open(@event.ToJson(), SaleOf(Declaration.S("ref")));
        Assert.Equal(Declaration.S("invoice"), opened?.Invoice);
    }

    [Fact]
    public void A_declaration_the_package_makes_is_refused_with_another_registry_key_or_reader()
    {
        var @event = Made().ToJson();
        var otherKey = new Registry(TestMerchant.Bytes(9), Registry.Reader);
        Assert.Null(Declarations.Open(@event, SaleOf(Declaration.S("ref"), otherKey)));
        var otherReader = new Registry(Registry.Key, App.O("parsed").S("team"));
        Assert.Null(Declarations.Open(@event, SaleOf(Declaration.S("ref"), otherReader)));
    }

    [Fact]
    public void A_rest_invoices_declaration_carries_its_rest_which_the_app_ignores()
    {
        var rest = new RestOf("bc1px22v5j99gdwhxqyelg2p6tdcfajjd3njhzn22c2gura2dvxg2xlqw2wte4", 1_791_379_180);
        var @event = Declarations.Event(SaleOf(Declaration.S("ref")), Declaration.S("invoice"), Declaration.S("verifyUrl"),
            Declaration.S("paymentHash"), DeclaredPrice.Parse(Declaration["fiat"], 0)!, Declaration.S("note"),
            Declaration.O("event").L("created_at"), rest, RandomSource.Secure);
        var (_, inside) = Open(@event.Content);
        var (_, app) = Open(Declaration.O("event").S("content"));
        // The app's fields, then `rest` alone.
        var withoutRest = new JsonObject();
        foreach (var name in ((JsonObject)inside!).Names.Where(name => name != "rest"))
        {
            withoutRest.Set(name, ((JsonObject)inside)[name]!);
        }
        Assert.Equal(app!.Write(), withoutRest.Write());
        Assert.Equal(rest, Declarations.Open(@event.ToJson(), SaleOf(Declaration.S("ref")))?.Rest);
    }
}
