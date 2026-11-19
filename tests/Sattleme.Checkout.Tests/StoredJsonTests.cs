using System;
using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The data model's JSON (SPEC.md §3), across implementations (PORTING.md, "Definition of done",
/// 5): an invoice stored by another implementation is checked here, and the other way round. The
/// JSON texts below are what checkout-node's createInvoice, findInvoices and getStatus wrote, with
/// the fakes of its tests (whose invoices this package's fakes make byte for byte), for the same
/// orders: this package writes the same text, field for field, and checks theirs.
/// </summary>
public sealed class StoredJsonTests : MerchantTest
{
    private const string NodeInvoice =
        """{"ref":"X-1","bolt11":"lnbc355020n1p4vvsjspp5hxc8m488wxz9g3m0qnk7hy6sy2hy7nvsjd9t0n538leqezawkwvshp5j87kq3xk0gg223zt638v8kc72l00sueaktfyzmqlcp9fd0rvgzqqxqzjcqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq7dl3t5","paymentHash":"b9b07dd4e7718454476f04edeb935022ae4f4d90934ab7ce913ff20c8baeb399","verifyUrl":"https://breez.tips/lnurlp/verify/b9b07dd4e7718454476f04edeb935022ae4f4d90934ab7ce913ff20c8baeb399","onchainAddress":null,"paymentUri":"lightning:lnbc355020n1p4vvsjspp5hxc8m488wxz9g3m0qnk7hy6sy2hy7nvsjd9t0n538leqezawkwvshp5j87kq3xk0gg223zt638v8kc72l00sueaktfyzmqlcp9fd0rvgzqqxqzjcqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq7dl3t5","sats":"35502","fiat":{"amount":"24.50","currency":"CHF","minor":"2450","digits":2},"rate":{"source":"custom","currency":"CHF","price":"69012","fetchedAt":1791378000,"time":null},"note":"Order X","createdAt":1791378000,"expiresAt":1791378600,"checkoutUrl":null,"redirectUrl":null}""";

    private const string NodeDeclared =
        """{"ref":"X-1","bolt11":"lnbc355020n1p4vvsjspp5hxc8m488wxz9g3m0qnk7hy6sy2hy7nvsjd9t0n538leqezawkwvshp5j87kq3xk0gg223zt638v8kc72l00sueaktfyzmqlcp9fd0rvgzqqxqzjcqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq7dl3t5","paymentHash":"b9b07dd4e7718454476f04edeb935022ae4f4d90934ab7ce913ff20c8baeb399","verifyUrl":"https://breez.tips/lnurlp/verify/b9b07dd4e7718454476f04edeb935022ae4f4d90934ab7ce913ff20c8baeb399","onchainAddress":null,"paymentUri":"lightning:lnbc355020n1p4vvsjspp5hxc8m488wxz9g3m0qnk7hy6sy2hy7nvsjd9t0n538leqezawkwvshp5j87kq3xk0gg223zt638v8kc72l00sueaktfyzmqlcp9fd0rvgzqqxqzjcqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq7dl3t5","sats":"35502","fiat":{"amount":"24.50","currency":"CHF","minor":"2450","digits":2},"note":"Order X","createdAt":1791378000,"expiresAt":1791378600,"declaredAt":1791378000}""";

    private const string NodeOpen = """{"state":"open","expiresAt":1791378600,"received":"0","rest":null}""";

    private const string NodePaid = """{"state":"paid","method":"lightning","preimage":"0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a"}""";

    private const string NodeOnchainInvoice =
        """{"ref":"X-2","bolt11":"lnbc490u1p4vvsjspp5hxc8m488wxz9g3m0qnk7hy6sy2hy7nvsjd9t0n538leqezawkwvshp5j87kq3xk0gg223zt638v8kc72l00sueaktfyzmqlcp9fd0rvgzqqxqzjcqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq38yu6y","paymentHash":"b9b07dd4e7718454476f04edeb935022ae4f4d90934ab7ce913ff20c8baeb399","verifyUrl":"https://breez.tips/lnurlp/verify/b9b07dd4e7718454476f04edeb935022ae4f4d90934ab7ce913ff20c8baeb399","onchainAddress":"bc1pnn4ejut0ekme9dytuznm2lsxtgqah0a9n5s9hahhnjuncr9fp4rqemr846","paymentUri":"bitcoin:bc1pnn4ejut0ekme9dytuznm2lsxtgqah0a9n5s9hahhnjuncr9fp4rqemr846?amount=0.00049&lightning=lnbc490u1p4vvsjspp5hxc8m488wxz9g3m0qnk7hy6sy2hy7nvsjd9t0n538leqezawkwvshp5j87kq3xk0gg223zt638v8kc72l00sueaktfyzmqlcp9fd0rvgzqqxqzjcqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq38yu6y","sats":"49000","fiat":null,"rate":null,"note":"Order X2","createdAt":1791378000,"expiresAt":1791378600,"checkoutUrl":null,"redirectUrl":null}""";

    [Fact]
    public async Task Writes_and_checks_the_invoices_of_another_implementation()
    {
        var client = Client(setup => setup with { RateSources = [Price("69012")] });
        var invoice = await client.CreateInvoiceAsync(new Order { Ref = "X-1", Fiat = new Price("24.50", "CHF"), Note = "Order X", DurationSeconds = 600 }, Ct);
        // The same text, field for field: whatever stored one, the other reads it.
        Assert.Equal(NodeInvoice, invoice.ToJson());
        Assert.Equal(NodeInvoice, System.Text.Json.JsonSerializer.Serialize(invoice));
        Assert.Equal(NodeDeclared, Assert.Single(await client.FindInvoicesAsync("X-1", Ct)).ToJson());
        // Its invoice, stored by the other implementation, checked here.
        var stored = Invoice.FromJson(NodeInvoice);
        Assert.Equal(NodeOpen, (await client.GetStatusAsync(stored, Ct)).ToJson());
        Assert.Equal(NodeOpen, (await client.GetStatusAsync(System.Text.Json.JsonSerializer.Deserialize<Invoice>(NodeInvoice)!, Ct)).ToJson());
        Assert.Equal(NodeOpen, (await client.GetStatusAsync(DeclaredInvoice.FromJson(NodeDeclared), Ct)).ToJson());
        Merchant.PayInvoice(invoice.PaymentHash!);
        Assert.Equal(NodePaid, (await client.GetStatusAsync(stored, Ct)).ToJson());
        Assert.Equal(NodePaid, PaymentStatus.FromJson(NodePaid).ToJson());
        Assert.Equal(NodeOpen, PaymentStatus.FromJson(NodeOpen).ToJson());
    }

    [Fact]
    public async Task Writes_and_checks_an_invoice_with_an_address_of_another_implementation()
    {
        Merchant.PublishLot([FakeChain.DepositAddress(1)], 90);
        var client = Client();
        var invoice = await client.CreateInvoiceAsync(new Order { Ref = "X-2", Sats = 49_000, Note = "Order X2", DurationSeconds = 600 }, Ct);
        Assert.Equal(NodeOnchainInvoice, invoice.ToJson());
        var stored = Invoice.FromJson(NodeOnchainInvoice);
        Merchant.Chain.Add(stored.OnchainAddress!, FakeChain.Payment(FakeChain.Txid("cross"), stored.OnchainAddress!, 49_000));
        var status = Assert.IsType<PaymentStatus.Unconfirmed>(await client.GetStatusAsync(stored, Ct));
        Assert.Equal("49000", status.Received);
    }

    [Fact]
    public void Reads_an_invoice_whatever_its_members_order_spacing_and_escapes()
    {
        var value = (JsonObject)Json.Parse(NodeInvoice)!;
        // As Python's json.dumps(indent=2, sort_keys=True) and PHP's json_encode (escaped slashes) write it.
        var sorted = "{\n" + string.Join(",\n", value.Names.Order(StringComparer.Ordinal).Select(name => $"  \"{name}\": {value[name]!.Write()}")) + "\n}";
        var phpStyle = NodeInvoice.Replace("/", "\\/", StringComparison.Ordinal);
        Assert.Equal(NodeInvoice, Invoice.FromJson(sorted).ToJson());
        Assert.Equal(NodeInvoice, Invoice.FromJson(phpStyle).ToJson());
        // Members it does not know are another implementation's own: ignored.
        Assert.Equal(NodeInvoice, Invoice.FromJson(NodeInvoice[..^1] + ",\"extra\":{\"a\":[1]}}").ToJson());
    }

    /// <summary><paramref name="json"/> without its member <paramref name="name"/>.</summary>
    private static string Without(string json, string name)
    {
        var value = (JsonObject)Json.Parse(json)!;
        var copy = new JsonObject();
        foreach (var member in value.Names.Where(member => member != name))
        {
            copy.Set(member, value[member]!);
        }
        return copy.Write();
    }

    [Theory]
    [InlineData("bolt11")]
    [InlineData("paymentHash")]
    [InlineData("verifyUrl")]
    public void Refuses_a_stored_invoice_without_its_bolt11_payment_hash_or_verify_url(string name)
    {
        // SPEC.md §22: a stored invoice may lack onchainAddress alone: absent is not null.
        foreach (var json in new[] { NodeInvoice, NodeDeclared, NodeOnchainInvoice })
        {
            Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => InvoiceToCheck.FromJson(Without(json, name))).Param);
        }
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => Invoice.FromJson(Without(NodeInvoice, name))).Param);
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => DeclaredInvoice.FromJson(Without(NodeDeclared, name))).Param);
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => System.Text.Json.JsonSerializer.Deserialize<Invoice>(Without(NodeOnchainInvoice, name))).Param);
    }

    [Theory]
    [InlineData("fiat")]
    [InlineData("rate")]
    [InlineData("checkoutUrl")]
    [InlineData("redirectUrl")]
    [InlineData("ref")]
    public void Refuses_an_invoice_without_a_member_its_json_writes_as_null(string name)
    {
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => Invoice.FromJson(Without(NodeInvoice, name))).Param);
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => Invoice.FromJson(Without(NodeOnchainInvoice, name))).Param);
    }

    [Fact]
    public void Refuses_a_status_or_a_rate_without_a_member_its_json_writes_as_null()
    {
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => PaymentStatus.FromJson(Without(NodeOpen, "rest"))).Param);
        var rate = ((JsonObject)Json.Parse(NodeInvoice)!).O("rate").Write();
        Assert.Equal("invoice", Assert.Throws<InvalidOrderException>(() => RateInfo.FromJson(Without(rate, "time"))).Param);
    }

    [Fact]
    public async Task Reads_a_stored_invoice_without_its_onchain_address_as_one_without()
    {
        var client = Client(setup => setup with { RateSources = [Price("69012")] });
        var invoice = await client.CreateInvoiceAsync(new Order { Ref = "X-1", Fiat = new Price("24.50", "CHF"), Note = "Order X", DurationSeconds = 600 }, Ct);
        Assert.Equal(NodeInvoice, invoice.ToJson());
        Assert.Null(Invoice.FromJson(Without(NodeInvoice, "onchainAddress")).OnchainAddress);
        Assert.Null(DeclaredInvoice.FromJson(Without(NodeDeclared, "onchainAddress")).OnchainAddress);
        var stored = InvoiceToCheck.FromJson(Without(NodeInvoice, "onchainAddress"));
        Assert.Null(stored.OnchainAddress);
        Assert.Equal(NodeOpen, (await client.GetStatusAsync(stored, Ct)).ToJson());
    }

    [Fact]
    public async Task Checks_an_invoice_without_an_address_and_without_its_ref_and_refuses_an_address_without_one()
    {
        // SPEC.md §22: `ref` is read with an address only, where it must be a reference.
        var client = Client(setup => setup with { RateSources = [Price("69012")] });
        await client.CreateInvoiceAsync(new Order { Ref = "X-1", Fiat = new Price("24.50", "CHF"), Note = "Order X", DurationSeconds = 600 }, Ct);
        var withoutRef = InvoiceToCheck.FromJson(Without(NodeInvoice, "ref"));
        Assert.Null(withoutRef.Ref);
        Assert.Equal(NodeOpen, (await client.GetStatusAsync(withoutRef, Ct)).ToJson());
        // Not read without an address, whatever it holds: a number there changes nothing.
        var numberRef = InvoiceToCheck.FromJson(NodeInvoice.Replace("\"ref\":\"X-1\"", "\"ref\":1", StringComparison.Ordinal));
        Assert.Null(numberRef.Ref);
        Assert.Equal(NodeOpen, (await client.GetStatusAsync(numberRef, Ct)).ToJson());
        foreach (var json in new[]
        {
            Without(NodeOnchainInvoice, "ref"),
            NodeOnchainInvoice.Replace("\"ref\":\"X-2\"", "\"ref\":null", StringComparison.Ordinal),
            NodeOnchainInvoice.Replace("\"ref\":\"X-2\"", "\"ref\":2", StringComparison.Ordinal),
        })
        {
            var stored = InvoiceToCheck.FromJson(json);
            Assert.Null(stored.Ref);
            Assert.Equal("invoice", (await Assert.ThrowsAsync<InvalidOrderException>(() => client.GetStatusAsync(stored, Ct))).Param);
        }
        // With an address, a ref that is not a reference is refused too.
        var notARef = InvoiceToCheck.FromJson(NodeOnchainInvoice.Replace("\"ref\":\"X-2\"", "\"ref\":\"X 2\"", StringComparison.Ordinal));
        Assert.Equal("invoice", (await Assert.ThrowsAsync<InvalidOrderException>(() => client.GetStatusAsync(notARef, Ct))).Param);
    }

    [Theory]
    [InlineData("sats", "35502.0")]
    [InlineData("sats", "35502")]
    [InlineData("expiresAt", "\"1791378600\"")]
    [InlineData("createdAt", "1.5")]
    [InlineData("fiat", "\"24.50 CHF\"")]
    [InlineData("note", "null")]
    [InlineData("ref", "1")]
    public void Refuses_a_field_of_another_type(string name, string json)
    {
        var value = (JsonObject)Json.Parse(NodeInvoice)!;
        value.Set(name, Json.Parse(json)!);
        var error = Assert.Throws<InvalidOrderException>(() => Invoice.FromJson(value.Write()));
        Assert.Equal("invoice", error.Param);
    }

    // System.Text.Json: every type an integrator may hold, typed as itself or as object, is written
    // as SPEC.md §3's JSON, whatever the serializer's options, and read back.

    private const string NodeRest =
        """{"state":"open","expiresAt":1791378600,"received":"20000","rest":{"sats":"29000","bolt11":null,"paymentUri":"bitcoin:bc1pnn4ejut0ekme9dytuznm2lsxtgqah0a9n5s9hahhnjuncr9fp4rqemr846?amount=0.00029"}}""";

    /// <summary>Each type of the data model, from a JSON text of SPEC.md §3.</summary>
    public static TheoryData<string, string> Types => new()
    {
        { "Invoice", NodeInvoice },
        { "Invoice", NodeOnchainInvoice },
        { "DeclaredInvoice", NodeDeclared },
        { "InvoiceToCheck", """{"ref":"X-2","bolt11":null,"paymentHash":null,"verifyUrl":null,"onchainAddress":"bc1pnn4ejut0ekme9dytuznm2lsxtgqah0a9n5s9hahhnjuncr9fp4rqemr846","sats":"49000","expiresAt":1791378600}""" },
        { "Fiat", """{"amount":"24.50","currency":"CHF","minor":"2450","digits":2}""" },
        { "RateInfo", """{"source":"custom","currency":"CHF","price":"69012","fetchedAt":1791378000,"time":null}""" },
        { "Rest", """{"sats":"29000","bolt11":null,"paymentUri":"bitcoin:bc1pnn4ejut0ekme9dytuznm2lsxtgqah0a9n5s9hahhnjuncr9fp4rqemr846?amount=0.00029"}""" },
        { "Merchant", """{"businessName":"Satoshi's Shop","minSats":"1","maxSats":"100000000","onchainAddresses":3}""" },
        { "PaymentStatus", NodeOpen },
        { "PaymentStatus", NodeRest },
        { "PaymentStatus", """{"state":"unconfirmed","received":"49000","confirmations":1,"txids":["1111111111111111111111111111111111111111111111111111111111111111"]}""" },
        { "PaymentStatus", NodePaid },
        { "PaymentStatus", """{"state":"paid","method":"onchain","received":"46550","txids":["1111111111111111111111111111111111111111111111111111111111111111"]}""" },
        { "PaymentStatus", """{"state":"paid","method":"mixed","received":"49000","txids":[],"preimages":["0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a"]}""" },
        { "PaymentStatus", """{"state":"expired","received":"20000"}""" },
    };

    private static object Read(string type, string json) => type switch
    {
        "Invoice" => Invoice.FromJson(json),
        "DeclaredInvoice" => DeclaredInvoice.FromJson(json),
        "InvoiceToCheck" => InvoiceToCheck.FromJson(json),
        "Fiat" => Fiat.FromJson(json),
        "RateInfo" => RateInfo.FromJson(json),
        "Rest" => ((PaymentStatus.Open)PaymentStatus.FromJson(NodeRest)).Rest!,
        "Merchant" => Sattleme.Checkout.Merchant.FromJson(json),
        _ => PaymentStatus.FromJson(json),
    };

    /// <summary>The JSON of SPEC.md §3 the package writes of <paramref name="value"/> (its ToJson).</summary>
    private static string JsonText(object value) => ((ISattlemeJson)value).ToJsonValue().Write();

    [Theory]
    [MemberData(nameof(Types))]
    public void System_text_json_writes_each_type_as_its_spec_json_typed_as_itself_or_as_object(string type, string json)
    {
        var value = Read(type, json);
        Assert.Equal(json, JsonText(value));
        foreach (var options in new[]
        {
            System.Text.Json.JsonSerializerOptions.Default,
            // Whatever the options: a naming policy never renames its fields.
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseUpper, DictionaryKeyPolicy = System.Text.Json.JsonNamingPolicy.KebabCaseLower },
        })
        {
            // Typed as its own class (a status as PaymentStatus.Paid, as `case PaymentStatus.Paid paid:` holds it), and as object.
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(value, value.GetType(), options));
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize<object>(value, options));
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(new[] { value }, options)[1..^1]);
            // Read back as its own class.
            Assert.Equal(json, JsonText(System.Text.Json.JsonSerializer.Deserialize(json, value.GetType(), options)!));
        }
        if (value is PaymentStatus status)
        {
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize<PaymentStatus>(status));
            Assert.Equal(json, System.Text.Json.JsonSerializer.Deserialize<PaymentStatus>(json)!.ToJson());
        }
        if (value is IInvoiceToCheck invoice)
        {
            // Typed as the interface GetStatusAsync takes: its own JSON, read back as what a check needs.
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(invoice));
            var read = System.Text.Json.JsonSerializer.Deserialize<IInvoiceToCheck>(json)!;
            Assert.Equal(
                (invoice.Ref, invoice.Bolt11, invoice.PaymentHash, invoice.VerifyUrl, invoice.OnchainAddress, invoice.Sats, invoice.ExpiresAt),
                (read.Ref, read.Bolt11, read.PaymentHash, read.VerifyUrl, read.OnchainAddress, read.Sats, read.ExpiresAt));
        }
    }

    [Fact]
    public void System_text_json_reads_a_status_of_another_state_as_no_status_of_that_class()
    {
        var error = Assert.Throws<InvalidOrderException>(() => System.Text.Json.JsonSerializer.Deserialize<PaymentStatus.Paid>(NodeOpen));
        Assert.Equal("invoice", error.Param);
        Assert.IsType<PaymentStatus.Paid>(System.Text.Json.JsonSerializer.Deserialize<PaymentStatus.Paid>(NodePaid));
    }
}
