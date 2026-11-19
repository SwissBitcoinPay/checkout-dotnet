using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The package against vectors/onchain-rests.json (SPEC.md §31, "The rest of an underpayment"), as
/// node's test/rest-vectors.test.ts: the rest keys of an order's invoice, rest records and
/// acceptance records as the page of a checkout link reads them, declarations with <c>rest</c>
/// opened as the sale, and when a check asks for an invoice of the rest.
/// </summary>
public sealed class RestVectorTests
{
    private const string File = "vectors/onchain-rests.json";

    private static readonly JsonObject Vector = Vectors.Read(File);

    private static byte[] IntegrationKey => Vectors.Hex(Vector.S("integrationKey"));

    private static string FirstAddress => ((JsonObject)Vector.A("keys")[0]).S("address");

    private static long Sats(string text) => long.Parse(text, CultureInfo.InvariantCulture);

    [Fact]
    public void Is_the_apps_integration_key()
    {
        Assert.Equal(Vectors.Read("vectors/app/app.json").O("parsed").S("integrationKey"), Vector.S("integrationKey"));
    }

    public static TheoryData<int, string> Keys => Vectors.Cases(File, "keys");

    [Theory]
    [MemberData(nameof(Keys))]
    public void The_rest_keys_of_an_invoice(int index, string name)
    {
        var c = Vectors.Case(File, index, "keys");
        var keys = Derive.RestKeys(IntegrationKey, c.S("ref"), c.S("address"), c.L("expiresAt"));
        Assert.Equal(c.S("restKey"), Text.Hex(keys.Key));
        Assert.Equal(c.S("restSecret"), Text.Hex(keys.SecretKey!));
        Assert.Equal(c.S("restAuthor"), keys.Author);
        Assert.Equal(c.S("restEncryptionKey"), Text.Hex(keys.EncryptionKey));
        foreach (JsonObject record in c.A("records").Items)
        {
            Assert.Equal(record.S("address"), Derive.RestRecordAddress(keys.Key, record.S("paymentHash")));
        }
        Assert.Equal(c.S("acceptanceAddress"), Derive.AcceptanceRecordAddress(keys.Key));
        // What a checkout link's page holds: the rest key and author, from which it derives the rest.
        var reader = RestKeys.Reader(keys.Key, keys.Author);
        Assert.Null(reader.SecretKey);
        Assert.Equal(c.S("restEncryptionKey"), Text.Hex(reader.EncryptionKey));
        Assert.NotNull(name);
    }

    /// <summary>The keys of the order ORD-1042's invoice (the first of <c>keys</c>), as a link of it holds them.</summary>
    private static RestKeys LinkKeys(JsonObject part)
    {
        var keys = Derive.RestKeys(IntegrationKey, "ORD-1042", FirstAddress, Vector.O("records").O("link").L("expiresAt"));
        Assert.Equal(part.S("restKey"), Text.Hex(keys.Key));
        Assert.Equal(part.S("restAuthor"), keys.Author);
        return RestKeys.Reader(Vectors.Hex(part.S("restKey")), part.S("restAuthor"));
    }

    public static TheoryData<int, string> Records => Vectors.NestedCases(File, "records", "cases");

    [Theory]
    [MemberData(nameof(Records))]
    public void Rest_records_as_a_checkout_links_page_reads_them(int index, string name)
    {
        var records = Vector.O("records");
        var c = Vectors.NestedCase(File, index, "records", "cases");
        var link = records.O("link");
        var opened = Rests.OpenRecord(c["event"], LinkKeys(records), new RestLinkTerms(Sats(link.S("sats")), link.L("createdAt"), link.L("expiresAt")));
        Json actual = opened switch
        {
            null => Json.Null,
            { Newer: true } => Json.Of("newer"),
            { Invoice: { } invoice } => new JsonObject()
                .Set("invoice", invoice.Bolt11)
                .Set("paymentHash", invoice.PaymentHash)
                .Set("verifyUrl", invoice.VerifyUrl)
                .Set("sats", Numbers.Decimal(invoice.Sats)),
            _ => Json.Null,
        };
        ConformanceTests.AssertJson(c["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> AcceptanceCases => Vectors.NestedCases(File, "acceptances", "cases");

    [Theory]
    [MemberData(nameof(AcceptanceCases))]
    public void Acceptance_records_as_a_checkout_links_page_reads_them(int index, string name)
    {
        var acceptances = Vector.O("acceptances");
        var c = Vectors.NestedCase(File, index, "acceptances", "cases");
        var opened = Acceptances.OpenRecord(c["event"], LinkKeys(acceptances), Sats(acceptances.O("link").S("sats")));
        Json actual = opened switch
        {
            null => Json.Null,
            { Newer: true } => Json.Of("newer"),
            _ => new JsonObject().Set("received", Numbers.Decimal(opened.Received)),
        };
        ConformanceTests.AssertJson(c["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> DeclarationCases => Vectors.NestedCases(File, "declarations", "cases");

    [Theory]
    [MemberData(nameof(DeclarationCases))]
    public void Declarations_with_a_rest_opened_as_the_sale(int index, string name)
    {
        var declarations = Vector.O("declarations");
        var c = Vectors.NestedCase(File, index, "declarations", "cases");
        var sale = Derive.SaleOf(IntegrationKey, Registry.Of(declarations.S("registryKey"), declarations.S("registryReader")), declarations.S("ref"));
        var opened = Declarations.Open(c["event"], sale);
        Json actual = opened is null
            ? Json.Null
            : new JsonObject()
                .Set("invoice", opened.Invoice)
                .Set("note", opened.Note)
                .Set("rest", opened.Rest?.ToJson() ?? (Json)Json.Null);
        ConformanceTests.AssertJson(c["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Asking => Vectors.Cases(File, "asking");

    [Theory]
    [MemberData(nameof(Asking))]
    public void When_a_check_asks_for_an_invoice_of_the_rest(int index, string name)
    {
        var c = Vectors.Case(File, index, "asking");
        var rests = c.A("rests").Items.Cast<JsonObject>().ToList();
        // `id` stands for the invoice: the rest's invoice is found by it.
        var invoices = rests.Select(rest => new RestInvoice(rest.S("id"), rest.S("paymentHash"), "https://breez.tips/verify",
            Sats(rest.S("sats")), rest.L("createdAt"), rest.L("expiresAt"))).ToList();
        var paid = new HashSet<string>(
            invoices.Where((_, i) => JsonRead.IsTrue(rests[i]["paid"])).Select(invoice => invoice.PaymentHash),
            System.StringComparer.Ordinal);
        var sats = Sats(c.S("sats"));
        var rest = Rests.RestOf(sats, c.L("expiresAt"), FirstAddress, Sats(c.S("received")), c.L("now"), invoices, paid);
        (long, long)? lease = c["lease"] is JsonObject terms ? (Sats(terms.S("sats")), terms.L("expiresAt")) : null;
        var ask = Rests.ToAsk(rest, sats, c.L("expiresAt"), c.L("now"), lease);
        var sendable = c.O("sendable");
        if (ask is not null && !Rests.Sendable(ask.Sats, (Sats(sendable.S("min")), Sats(sendable.S("max")))))
        {
            ask = null;
        }
        var actual = new JsonObject()
            .Set("rest", rest is null ? Json.Null : new JsonObject().Set("sats", rest.Sats).Set("invoice", Json.OfNullable(rest.Bolt11)))
            .Set("ask", ask is null ? Json.Null : new JsonObject().Set("sats", Numbers.Decimal(ask.Sats)).Set("expirySeconds", ask.ExpirySeconds));
        ConformanceTests.AssertJson(c["expected"], actual);
        Assert.NotNull(name);
    }
}
