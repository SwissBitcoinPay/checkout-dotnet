using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;
using Links = Sattleme.Checkout.Internal.Checkout;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// Checkout links (SPEC.md §30), as node's test/checkout.test.ts: asked with the order, published
/// on a majority of the merchant's relays before the invoice is declared, read by the merchant's
/// web app with what its URL holds alone.
/// </summary>
public sealed class CheckoutTests : MerchantTest
{
    private const string Origin = "https://pay.example";

    public override ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishChannel(
            Merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays, ["checkout"] = new { origin = Origin } }),
            100);
        return ValueTask.CompletedTask;
    }

    private SattlemeClient CheckoutClient() => Client(setup => setup with { RateSources = [Price("99000")] });

    /// <summary>Every event the first relay received, in the order it received them.</summary>
    private IReadOnlyList<JsonObject> Received() => Merchant.Net.Get(Merchant.KeyRelays[0]).Received;

    private static bool IsCheckout(JsonObject e) => e.A("tags").Items.Cast<JsonArray>().Any(tag => JsonRead.String(tag[0]) == "expiration");

    private static string[][] TagsOf(JsonObject @event) =>
        [.. @event.A("tags").Items.Cast<JsonArray>().Select(tag => tag.Items.Select(item => JsonRead.String(item)!).ToArray())];

    private sealed record OpenedLink(CheckoutFragment Fragment, JsonObject Event, IReadOnlyList<JsonObject?> Copies, JsonObject Value, CheckoutRecord? Record);

    /// <summary>The link of a checkout URL, read as the page reads it, with its record from the relays.</summary>
    private async Task<OpenedLink> OpenLinkAsync(string url)
    {
        Assert.StartsWith($"{Origin}/pay#c.", url, StringComparison.Ordinal);
        var fragment = Links.ParseFragment(url[url.IndexOf('#', StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, fragment.Status);
        var (address, encryptionKey) = Links.Keys(fragment.LinkKey!);
        List<JsonObject?> Copies() => [.. fragment.Relays!.Select(relay => Merchant.Net.Get(relay).Events.OfType<JsonObject>()
            .FirstOrDefault(value => value.SOrNull("pubkey") == fragment.Author && Records.DTagOf(value) == address))];
        // On a majority when the call returned; the relays past it a moment later (a loaded
        // machine: a few seconds).
        await WaitUntilAsync(() => Copies().All(copy => copy is not null));
        var copies = Copies();
        Assert.True(copies.Count(copy => copy is not null) >= 2, "Not on a majority of the relays");
        var @event = copies.First(copy => copy is not null)!;
        Assert.NotNull(Events.Valid(@event));
        var record = (JsonObject)Json.Parse(Nip44.Decrypt(@event.S("content"), encryptionKey))!;
        Assert.Equal("checkout", record.S("t"));
        var value = record.O("v");
        return new OpenedLink(fragment, @event, copies, value, Links.ParseValue(value));
    }

    [Fact]
    public async Task Publishes_the_link_before_the_declaration_and_gives_its_url()
    {
        var invoice = await CheckoutClient().CreateInvoiceAsync(new Order
        {
            Ref = "ORD-1042",
            Fiat = new Price("24.50", "CHF"),
            Note = "Order 1042",
            Checkout = true,
            RedirectUrl = "https://shop.example/orders/1042/thanks",
        }, Ct);
        var made = Merchant.Invoices.Values.Single();
        Assert.Equal("https://shop.example/orders/1042/thanks", invoice.RedirectUrl);
        // Its JSON, with exactly the fields of SPEC.md §3: no secret of the link.
        Assert.Equal(
            new[] { "ref", "bolt11", "paymentHash", "verifyUrl", "onchainAddress", "paymentUri", "sats", "fiat", "rate", "note", "createdAt", "expiresAt", "checkoutUrl", "redirectUrl" }
                .Order(StringComparer.Ordinal),
            ((JsonObject)Json.Parse(invoice.ToJson())!).Names.Order(StringComparer.Ordinal));

        await WaitUntilAsync(() => Merchant.KeyRelays.All(url => Merchant.Net.Get(url).Received.Count == 2));
        var link = await OpenLinkAsync(invoice.CheckoutUrl!);
        // On every relay of the merchant, which the URL names.
        Assert.Equal(Merchant.KeyRelays, link.Fragment.Relays);
        Assert.All(link.Copies, copy => Assert.Equal(link.Event.S("id"), copy?.SOrNull("id")));
        // The link first, then the declaration: a link never names an invoice its URL was not given for.
        Assert.Equal(["link", "declaration"], Received().Select(e => IsCheckout(e) ? "link" : "declaration"));
        // Its own author, not the sale's; dropped by the relays a week after the invoice's end.
        Assert.NotEqual(Derive.SaleKeys(Merchant.IntegrationKey, "ORD-1042").Author, link.Event.S("pubkey"));
        Assert.Equal(
            [["d", Links.Keys(link.Fragment.LinkKey!).Address], ["expiration", Numbers.Decimal(invoice.ExpiresAt + 604_800)]],
            TagsOf(link.Event));
        Assert.Equal(Merchant.Now, link.Event.L("created_at"));
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("version", 1)
                .Set("businessName", "Sunrise Bakery")
                .Set("invoice", made.Pr)
                .Set("verifyUrl", made.Verify)
                .Set("fiat", new JsonObject().Set("minor", 2450).Set("digits", 2).Set("currency", "CHF"))
                .Set("note", "Order 1042")
                .Set("redirectUrl", "https://shop.example/orders/1042/thanks"),
            link.Value);
        Assert.Equal(long.Parse(invoice.Sats, System.Globalization.CultureInfo.InvariantCulture), link.Record?.Sats);
        Assert.Equal("shop.example", link.Record?.RedirectShown);
    }

    [Fact]
    public async Task Writes_an_order_in_sats_without_a_price_and_without_a_redirect_url()
    {
        var invoice = await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 49_000, Checkout = true }, Ct);
        Assert.Null(invoice.RedirectUrl);
        var link = await OpenLinkAsync(invoice.CheckoutUrl!);
        Assert.True(JsonRead.IsNull(link.Value["fiat"]));
        Assert.Equal("A-1", link.Value.S("note"));
        Assert.True(JsonRead.IsNull(link.Value["redirectUrl"]));
    }

    [Fact]
    public async Task Authenticates_the_links_publication_as_its_author()
    {
        foreach (var relay in Merchant.KeyRelays)
        {
            Merchant.Net.Get(relay).Behaviour = new RelayBehaviour { RequireAuth = true };
        }
        var invoice = await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true }, Ct);
        var link = await OpenLinkAsync(invoice.CheckoutUrl!);
        // Each relay that holds it took it from its author, authenticated.
        Assert.All(
            Merchant.KeyRelays.Where((_, index) => link.Copies[index] is not null),
            relay => Assert.Contains(link.Fragment.Author, Merchant.Net.Get(relay).Authenticated));
    }

    [Fact]
    public async Task Gives_a_new_link_with_new_keys_to_each_invoice()
    {
        var first = await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true }, Ct);
        var second = await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-2", Sats = 100, Checkout = true }, Ct);
        var a = (await OpenLinkAsync(first.CheckoutUrl!)).Fragment;
        var b = (await OpenLinkAsync(second.CheckoutUrl!)).Fragment;
        Assert.NotEqual(a.Author, b.Author);
        Assert.NotEqual(Text.Hex(a.LinkKey!), Text.Hex(b.LinkKey!));
    }

    [Fact]
    public async Task Publishes_nothing_more_without_checkout()
    {
        var invoice = await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100 }, Ct);
        Assert.Null(invoice.CheckoutUrl);
        Assert.Null(invoice.RedirectUrl);
        Assert.DoesNotContain(Received(), IsCheckout);
    }

    [Fact]
    public async Task Refuses_checkout_when_the_merchants_app_gives_no_web_app_before_any_invoice()
    {
        // Absent, null, a string, an origin in http.
        var invalid = new (bool Present, object? Value)[] { (false, null), (true, null), (true, "https://pay.example"), (true, new { origin = "http://pay.example" }) };
        for (var index = 0; index < invalid.Length; index++)
        {
            var extra = new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays };
            if (invalid[index].Present)
            {
                extra["checkout"] = invalid[index].Value;
            }
            Merchant.PublishChannel(Merchant.ChannelValue(200 + index, extra), 200 + index);
            await Fails<CheckoutUnavailableException>(() => CheckoutClient().CreateInvoiceAsync(new Order { Ref = $"A-{index}", Sats = 100, Checkout = true }, Ct));
            // The channel stays valid: an invoice without checkout is made.
            Assert.Null((await CheckoutClient().CreateInvoiceAsync(new Order { Ref = $"B-{index}", Sats = 100 }, Ct)).CheckoutUrl);
        }
        var error = await Fails<CheckoutUnavailableException>(() => CheckoutClient().CreateInvoiceAsync(new Order { Ref = "C-1", Sats = 100, Checkout = true }, Ct));
        Assert.Equal("checkout_unavailable", error.Code);
        Assert.False(error.Retryable);
        // Only the invoices made without checkout.
        Assert.Equal(invalid.Length, Merchant.Invoices.Count);
    }

    public static TheoryData<string, string?, bool> InvalidOrders => new()
    {
        { "redirectUrl", "https://shop.example/thanks", false },
        { "redirectUrl", "http://shop.example/thanks", true },
        { "redirectUrl", "javascript://alert(1)", true },
        { "redirectUrl", "https://user:pass@shop.example/", true },
        { "redirectUrl", "", true },
        { "redirectUrl", "https://shop.example/a b", true },
        { "redirectUrl", "https://SHOP.example/", true },
        { "redirectUrl", "https://shop.example/" + new string('a', 2048), true },
    };

    [Theory]
    [MemberData(nameof(InvalidOrders))]
    public async Task Refuses_an_invalid_redirect_url_before_any_request(string param, string? redirectUrl, bool checkout)
    {
        var error = await Fails<InvalidOrderException>(() =>
            CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = checkout, RedirectUrl = redirectUrl }, Ct));
        Assert.Equal(param, error.Param);
        Assert.Empty(Merchant.Http.Calls);
    }

    [Fact]
    public async Task Takes_a_null_redirect_url_as_none()
    {
        var invoice = await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true, RedirectUrl = null }, Ct);
        Assert.Null(invoice.RedirectUrl);
    }

    [Fact]
    public async Task Declares_nothing_when_fewer_than_a_majority_take_the_link()
    {
        RelayBehaviour RefuseLinks() => new() { RefuseEvent = e => IsCheckout(e) ? "blocked: no" : null };
        Merchant.Net.Get("wss://relay-a.test").Behaviour = RefuseLinks();
        Merchant.Net.Get("wss://relay-b.test").Behaviour = RefuseLinks();
        await Fails<NetworkException>(() => CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true }, Ct));
        Assert.DoesNotContain(Received(), e => !IsCheckout(e));
        // The order gets a new invoice at once: nothing was declared.
        Merchant.Net.Get("wss://relay-a.test").Behaviour = new RelayBehaviour();
        Merchant.Net.Get("wss://relay-b.test").Behaviour = new RelayBehaviour();
        Assert.Equal("A-1", (await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true }, Ct)).Ref);
        Assert.Equal(2, Merchant.Invoices.Count);
    }

    [Fact]
    public async Task Gives_no_url_when_the_declaration_fails_after_the_link()
    {
        RelayBehaviour RefuseDeclarations() => new() { RefuseEvent = e => IsCheckout(e) ? null : "blocked: no" };
        Merchant.Net.Get("wss://relay-a.test").Behaviour = RefuseDeclarations();
        Merchant.Net.Get("wss://relay-b.test").Behaviour = RefuseDeclarations();
        await Fails<NetworkException>(() => CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true }, Ct));
    }

    [Fact]
    public async Task Gives_a_new_link_to_the_pending_invoice_of_an_order_with_this_calls_redirect_url()
    {
        var first = await CheckoutClient().CreateInvoiceAsync(new Order
        {
            Ref = "ORD-7",
            Fiat = new Price("0.02", "CHF"),
            Note = "Order 7",
            Checkout = true,
            RedirectUrl = "https://shop.example/7",
        }, Ct);
        var pending = await Fails<InvoicePendingException>(() => CheckoutClient().CreateInvoiceAsync(new Order
        {
            Ref = "ORD-7",
            Fiat = new Price("0.02", "CHF"),
            Checkout = true,
            RedirectUrl = "myshop://orders/7",
        }, Ct));
        Assert.Equal(first.Bolt11, pending.Invoice.Bolt11);
        Assert.NotNull(pending.CheckoutUrl);
        Assert.NotEqual(first.CheckoutUrl, pending.CheckoutUrl);
        var link = await OpenLinkAsync(pending.CheckoutUrl!);
        ConformanceTests.AssertJson(
            new JsonObject()
                .Set("version", 1)
                .Set("businessName", "Sunrise Bakery")
                .Set("invoice", first.Bolt11!)
                .Set("verifyUrl", first.VerifyUrl!)
                .Set("fiat", new JsonObject().Set("minor", 2).Set("digits", 2).Set("currency", "CHF"))
                .Set("note", "Order 7")
                .Set("redirectUrl", "myshop://orders/7"),
            link.Value);
        Assert.Equal("myshop://", link.Record?.RedirectShown);
        // Without checkout, no link.
        var plain = await Fails<InvoicePendingException>(() => CheckoutClient().CreateInvoiceAsync(new Order { Ref = "ORD-7", Fiat = new Price("0.02", "CHF") }, Ct));
        Assert.Equal("invoice_pending", plain.Code);
        Assert.Null(plain.CheckoutUrl);
    }

    [Fact]
    public async Task Keeps_the_declaration_as_it_was_no_redirect_url_in_the_registry()
    {
        await CheckoutClient().CreateInvoiceAsync(new Order { Ref = "A-1", Sats = 100, Checkout = true, RedirectUrl = "https://shop.example/thanks" }, Ct);
        await WaitUntilAsync(() => Received().Any(e => !IsCheckout(e)));
        var declaration = Received().First(e => !IsCheckout(e));
        Assert.Equal(
            ["invoice", "sale", "taker", "verifyUrl", "version"],
            Owner.OpenAsOwner(declaration, Merchant.RegistryKey, Merchant.ReaderSecret).Names.Order(StringComparer.Ordinal));
    }

    // A link's parts.

    [Fact]
    public void Reads_a_links_fragment_back_and_only_the_fragments_of_checkout_links()
    {
        var author = Secp256k1.PublicKeyOf(TestMerchant.Bytes(7));
        var linkKey = TestMerchant.Bytes(8);
        var url = Links.Url(Origin, author, linkKey, ["wss://relay.example", "wss://nos.lol"]);
        var read = Links.ParseFragment(url[url.IndexOf('#', StringComparison.Ordinal)..]);
        Assert.Equal(FragmentStatus.Link, read.Status);
        Assert.Equal(author, read.Author);
        Assert.Equal(linkKey, read.LinkKey);
        Assert.Equal(["wss://relay.example", "wss://nos.lol"], read.Relays);
        Assert.Equal(FragmentStatus.Newer, Links.ParseFragment("#d.a.b.c").Status);
        Assert.Equal(FragmentStatus.Newer, Links.ParseFragment("c2.a.b.c").Status);
        Assert.Equal(FragmentStatus.Invalid, Links.ParseFragment("c.a.b").Status);
        // A payment link of the point of sale: its author first, 43 characters.
        Assert.Equal(FragmentStatus.Other, Links.ParseFragment($"{new string('A', 43)}.{new string('B', 43)}").Status);
    }

    [Fact]
    public void Shows_the_host_of_an_https_url_and_the_scheme_of_an_apps_link()
    {
        Assert.Equal("shop.example:8443", Links.RedirectShown("https://shop.example:8443/a?b#c"));
        Assert.Equal("myshop://", Links.RedirectShown("myshop://orders/42"));
        Assert.Null(Links.RedirectShown("https://shop.example\\@evil.example"));
    }
}
