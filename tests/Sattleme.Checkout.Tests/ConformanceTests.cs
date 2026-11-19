using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Lightning;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The package against the conformance vectors every implementation shares (the pinned copy of the
/// specification, spec/vectors/): node's test/conformance.test.ts, case by case.
/// </summary>
public sealed class ConformanceTests
{
    /// <summary>The error of <paramref name="run"/> as the vectors write it: <c>{"error": code, "param"?: …}</c>; else its value.</summary>
    internal static Json Outcome(Func<Json> run)
    {
        try
        {
            return run();
        }
        catch (SattlemeException error)
        {
            return ErrorOf(error);
        }
    }

    internal static JsonObject ErrorOf(SattlemeException error)
    {
        var outcome = new JsonObject().Set("error", error.Code);
        var param = error switch
        {
            InvalidOrderException order => order.Param,
            InvalidOptionException option => option.Param,
            _ => null,
        };
        return param is null ? outcome : outcome.Set("param", param);
    }

    internal static void AssertJson(Json? expected, Json? actual) =>
        Assert.True(Vectors.JsonEquals(expected, actual), $"expected {Vectors.Canonical(expected)}\n  actual {Vectors.Canonical(actual)}");

    [Fact]
    public void Currencies_json_is_the_packages_table()
    {
        var currencies = Vectors.Read("currencies.json").O("currencies");
        Assert.Equal(currencies.Count, Currencies.Digits.Count);
        foreach (var name in currencies.Names)
        {
            Assert.Equal(currencies.L(name), Currencies.Digits[name]);
        }
    }

    public static TheoryData<int, string> IntegrationKeys => Vectors.Cases("vectors/integration-keys.json");

    [Theory]
    [MemberData(nameof(IntegrationKeys))]
    public void Integration_keys(int index, string name)
    {
        var vector = Vectors.Case("vectors/integration-keys.json", index);
        var actual = Outcome(() =>
        {
            var parsed = IntegrationKey.Parse(vector.S("key"));
            return new JsonObject()
                .Set("teamPublicKey", parsed.TeamPublicKey)
                .Set("integrationKey", Text.Hex(parsed.Key))
                .Set("relays", new JsonArray(parsed.Relays.Select(relay => (Json)Json.Of(relay))));
        });
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> RelayUrls => Vectors.Cases("vectors/relay-urls.json");

    [Theory]
    [MemberData(nameof(RelayUrls))]
    public void Relay_urls(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-urls.json", index);
        Assert.True(Internal.Relays.IsRelayUrl(vector.S("url")) == JsonRead.IsTrue(vector["valid"]), name);
    }

    public static TheoryData<int, string> NostrEvents => Vectors.Cases("vectors/nostr-events.json");

    /// <summary>
    /// An event's id (SPEC.md §11): the text it hashes, and the id the package's check of an event
    /// (Events.WithValidId) finds that event's, as a relay sent it (with that id, a signature that
    /// is not checked here), and nobody else's.
    /// </summary>
    [Theory]
    [MemberData(nameof(NostrEvents))]
    public void Nostr_events(int index, string name)
    {
        var vector = Vectors.Case("vectors/nostr-events.json", index);
        var @event = vector.O("event");
        var tags = ((JsonArray)@event["tags"]!).Items.Select(tag => (IReadOnlyList<string>)((JsonArray)tag).Items.Select(item => JsonRead.String(item)!).ToList()).ToList();
        var createdAt = JsonRead.SafeInteger(@event["created_at"])!.Value;
        var kind = JsonRead.Number(@event["kind"])!.Value;
        Assert.Equal(vector.S("serialized"), Events.Serialize(@event.S("pubkey"), createdAt, kind, tags, @event.S("content")));
        Assert.Equal(vector.S("id"), Events.Id(@event.S("pubkey"), createdAt, kind, tags, @event.S("content")));
        var sent = ((JsonObject)Json.Parse(@event.Write())!).Set("id", vector.S("id")).Set("sig", new string('0', 128));
        Assert.Equal(vector.S("id"), Events.WithValidId(sent)?.Id);
        Assert.Null(Events.WithValidId(((JsonObject)Json.Parse(sent.Write())!).Set("id", new string('0', 64))));
        Assert.NotNull(name);
    }

    [Fact]
    public void Refuses_a_relay_path_holding_a_lone_surrogate_and_takes_a_pair_of_them()
    {
        Assert.False(Internal.Relays.IsRelayUrl("wss://relay.example/\ud800"));
        Assert.False(Internal.Relays.IsRelayUrl("wss://relay.example/a\udc00b"));
        Assert.True(Internal.Relays.IsRelayUrl("wss://relay.example/😀"));
    }

    public static TheoryData<int, string> HttpsUrls => Vectors.Cases("vectors/https-urls.json", "urls");

    [Theory]
    [MemberData(nameof(HttpsUrls))]
    public void Https_urls(int index, string name)
    {
        var vector = Vectors.Case("vectors/https-urls.json", index, "urls");
        var parsed = Urls.ParseHttps(vector.S("url"));
        Json actual = parsed is { } url ? new JsonObject().Set("host", url.Host).Set("port", url.Port) : Json.Null;
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> SameHosts => Vectors.Cases("vectors/https-urls.json", "sameHost");

    [Theory]
    [MemberData(nameof(SameHosts))]
    public void Same_hosts(int index, string name)
    {
        var vector = Vectors.Case("vectors/https-urls.json", index, "sameHost");
        Assert.True(
            Urls.SameHost(Urls.ParseHttps(vector.S("a"))!.Value, Urls.ParseHttps(vector.S("b"))!.Value) == JsonRead.IsTrue(vector["expected"]),
            name);
    }

    public static TheoryData<int, string> LightningAddresses => Vectors.Cases("vectors/https-urls.json", "lightningAddresses");

    [Theory]
    [MemberData(nameof(LightningAddresses))]
    public void Lightning_addresses(int index, string name)
    {
        var vector = Vectors.Case("vectors/https-urls.json", index, "lightningAddresses");
        Assert.Equal(vector.SOrNull("payUrl"), Lnurl.LightningAddressUrl(vector.S("address")));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Bolt11Cases => Vectors.Cases("vectors/bolt11.json");

    [Theory]
    [MemberData(nameof(Bolt11Cases))]
    public void Bolt11_invoices(int index, string name)
    {
        var vector = Vectors.Case("vectors/bolt11.json", index);
        var decoded = Bolt11.Decode(vector.S("invoice"));
        Json actual = decoded is null
            ? Json.Null
            : new JsonObject()
                .Set("network", decoded.Network)
                .Set("amountMsat", decoded.AmountMsat is { } msat ? Json.Of(Numbers.Decimal(msat)) : Json.Null)
                .Set("timestamp", decoded.Timestamp)
                .Set("expirySeconds", decoded.ExpirySeconds)
                .Set("paymentHash", decoded.PaymentHash)
                .Set("descriptionHash", Json.OfNullable(decoded.DescriptionHash));
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    [Fact]
    public void Refuses_a_bolt11_with_a_kelvin_sign_ascii_case_only()
    {
        // U+212A KELVIN SIGN: Unicode lowers it to "k", which bech32 has; ASCII's rules never do (§6).
        var app = Vectors.Read("vectors/app/app.json").O("realInvoice").S("invoice").ToUpperInvariant();
        var withKelvin = app.Replace('K', 'K');
        Assert.NotEqual(app, withKelvin);
        Assert.NotNull(Bolt11.Decode(app));
        Assert.Null(Bolt11.Decode(withKelvin));
    }

    public static TheoryData<int, string> FiatCases => Vectors.Cases("vectors/fiat.json");

    [Theory]
    [MemberData(nameof(FiatCases))]
    public void Prices_of_orders(int index, string name)
    {
        var vector = Vectors.Case("vectors/fiat.json", index);
        var input = vector.O("input");
        AssertJson(vector["expected"], Outcome(() => Prices.ParseFiat(new Price(input.S("amount"), input.S("currency"))).ToJsonValue()));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> CurrencyDigits => Vectors.Cases("vectors/fiat.json", "digits");

    /// <summary>SPEC.md §4's currencyDigits, the public <see cref="Currencies.DigitsOf"/>: the decimals of a code of the table exactly, else null.</summary>
    [Theory]
    [MemberData(nameof(CurrencyDigits))]
    public void Currency_digits(int index, string name)
    {
        var vector = Vectors.Case("vectors/fiat.json", index, "digits");
        int? expected = vector["expected"] is JsonNull ? null : (int)vector.L("expected");
        Assert.Equal(expected, Currencies.DigitsOf(vector.S("code")));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> PriceTexts => Vectors.Cases("vectors/prices.json", "text");

    [Theory]
    [MemberData(nameof(PriceTexts))]
    public void Prices_of_one_bitcoin_as_text(int index, string name)
    {
        var vector = Vectors.Case("vectors/prices.json", index, "text");
        var price = Prices.ParseDecimal(vector.S("price"));
        Assert.Equal(vector.SOrNull("expected"), price is { } value ? Prices.FormatDecimal(value) : null);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> PriceNumbers => Vectors.Cases("vectors/prices.json", "numbers");

    [Theory]
    [MemberData(nameof(PriceNumbers))]
    public void Prices_of_one_bitcoin_as_JSON_numbers(int index, string name)
    {
        var vector = Vectors.Case("vectors/prices.json", index, "numbers");
        var number = (JsonNumber)Json.Parse(vector.S("json"))!;
        var price = Prices.ParseDecimal(Prices.NumberText(number.Value));
        Assert.Equal(vector.SOrNull("expected"), price is { } value ? Prices.FormatDecimal(value) : null);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Conversions => Vectors.Cases("vectors/conversions.json");

    [Theory]
    [MemberData(nameof(Conversions))]
    public void Conversions_to_sats(int index, string name)
    {
        var vector = Vectors.Case("vectors/conversions.json", index);
        var fiat = vector.O("fiat");
        Assert.Equal(vector.S("sats"), Prices.FiatToSats(new Price(fiat.S("amount"), fiat.S("currency")), vector.S("price")).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Refs => Vectors.Cases("vectors/order-text.json", "refs");

    [Theory]
    [MemberData(nameof(Refs))]
    public void References(int index, string name)
    {
        var vector = Vectors.Case("vectors/order-text.json", index, "refs");
        var reference = vector.S("ref");
        var actual = Outcome(() => Json.Of(OrderChecks.CheckRef(reference)));
        AssertJson(JsonRead.IsTrue(vector["valid"]) ? Json.Of(reference) : new JsonObject().Set("error", "invalid_order").Set("param", "ref"), actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Notes => Vectors.Cases("vectors/order-text.json", "notes");

    [Theory]
    [MemberData(nameof(Notes))]
    public void Notes_and_labels(int index, string name)
    {
        var vector = Vectors.Case("vectors/order-text.json", index, "notes");
        var order = new Order { Ref = vector.S("ref"), Sats = 1, Note = vector.SOrNull("note") };
        AssertJson(vector["expected"], Outcome(() => new JsonObject().Set("label", OrderChecks.Check(order, []).Label)));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Comments => Vectors.Cases("vectors/order-text.json", "comments");

    [Theory]
    [MemberData(nameof(Comments))]
    public async Task Comments_sent_to_the_Lightning_address(int index, string name)
    {
        var vector = Vectors.Case("vectors/order-text.json", index, "comments");
        var http = new FakeHttp(_ => Answer.Json(new { pr = "lnbc1", verify = "https://x.example/v" }));
        var pay = new PayRequest("https://x.example/cb", 1000, 1_000_000, "[]", vector.L("commentAllowed"));
        await Lnurl.RequestInvoiceAsync(pay, 1, 60, vector.S("label"), new Http(http, 1000), TestContext.Current.CancellationToken);
        Assert.Equal(JsonRead.IsTrue(vector["sent"]) ? vector.S("label") : null, http.Calls[0].Query("comment"));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> InvoiceChecks => Vectors.Cases("vectors/invoice-checks.json");

    [Theory]
    [MemberData(nameof(InvoiceChecks))]
    public void Invoice_checks(int index, string name)
    {
        var file = Vectors.Read("vectors/invoice-checks.json");
        var payRequest = file.O("payRequest");
        var pay = new PayRequest(payRequest.S("callback"), 1000, 100_000_000, payRequest.S("metadata"), 0);
        var vector = Vectors.Case("vectors/invoice-checks.json", index);
        var answer = vector.O("answer");
        Json actual;
        try
        {
            Lnurl.CheckInvoice(new InvoiceAnswer(answer.S("pr"), answer.S("verify")), pay, long.Parse(vector.S("sats"), System.Globalization.CultureInfo.InvariantCulture),
                vector.L("durationSeconds"), vector.L("now"));
            actual = new JsonObject().Set("valid", true);
        }
        catch (InvalidInvoiceException error)
        {
            actual = new JsonObject().Set("error", error.Code).Set("check", error.Check!);
        }
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> PayRequests => Vectors.Cases("vectors/pay-requests.json");

    /// <summary>
    /// A Lightning address's pay request (SPEC.md §16), read by the package from the answer of its
    /// pay URL (its fake HTTP serves the vector's): its callback, its sendable sats, its
    /// <c>commentAllowed</c> and its invoices' description hash, as the invoice check computes it;
    /// or the error.
    /// </summary>
    [Theory]
    [MemberData(nameof(PayRequests))]
    public async Task Pay_requests(int index, string name)
    {
        var vector = Vectors.Case("vectors/pay-requests.json", index);
        var answer = HttpOf(vector.O("http"));
        var http = new FakeHttp(url => url.AbsoluteUri == "https://breez.tips/.well-known/lnurlp/shop"
            ? answer
            : throw new InvalidOperationException($"Not the pay URL: {url}"));
        Json actual;
        try
        {
            var pay = await Lnurl.FetchPayRequestAsync("shop@breez.tips", new Http(http, 1000), TestContext.Current.CancellationToken);
            var (min, max) = Lnurl.SendableSats(pay);
            actual = new JsonObject()
                .Set("callback", pay.Callback)
                .Set("sendable", new JsonObject().Set("min", Numbers.Decimal(min)).Set("max", Numbers.Decimal(max)))
                .Set("commentAllowed", pay.CommentAllowed)
                .Set("descriptionHash", Lnurl.DescriptionHashOf(pay));
        }
        catch (SattlemeException error)
        {
            actual = new JsonObject().Set("error", error.Code);
        }
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> PaymentCases => Vectors.Cases("vectors/payments.json");

    [Theory]
    [MemberData(nameof(PaymentCases))]
    public async Task Payment_checks(int index, string name)
    {
        var file = Vectors.Read("vectors/payments.json");
        var invoiceJson = file.O("invoice");
        var invoice = new LightningInvoice(invoiceJson.S("bolt11"), invoiceJson.S("paymentHash"), invoiceJson.S("verifyUrl"), invoiceJson.L("expiresAt"));
        var vector = Vectors.Case("vectors/payments.json", index);
        var now = vector.L("now");
        var answer = HttpOf(vector.O("http"));
        var http = new FakeHttp(_ => answer);
        Json actual;
        try
        {
            var part = await Lnurl.VerifyPaymentAsync(invoice, new Http(http, 1000), now, TestContext.Current.CancellationToken);
            // An invoice without an address: its status is its Lightning part's.
            actual = Payments.Combine(new InvoiceTerms(1, invoice.ExpiresAt, null), now, Settled<LightningPart>.Of(part), null).ToJsonValue();
        }
        catch (SattlemeException error)
        {
            actual = new JsonObject().Set("error", error.Code);
        }
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> StoredInvoices => Vectors.Cases("vectors/payments.json", "stored");

    /// <summary>
    /// A stored invoice as a shop gives it back to GetStatusAsync (SPEC.md §22): its JSON read
    /// (InvoiceToCheck.FromJson), then checked before any request.
    /// </summary>
    [Theory]
    [MemberData(nameof(StoredInvoices))]
    public void Stored_invoices_checked(int index, string name)
    {
        var vector = Vectors.Case("vectors/payments.json", index, "stored");
        Json actual;
        try
        {
            OrderChecks.CheckStoredInvoice(InvoiceToCheck.FromJson(vector.O("invoice").Write()));
            actual = new JsonObject().Set("valid", true);
        }
        catch (InvalidOrderException error)
        {
            actual = new JsonObject().Set("error", error.Code).Set("param", error.Param);
        }
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int> RateStatuses
    {
        get
        {
            var data = new TheoryData<int>();
            foreach (JsonObject status in Vectors.Read("vectors/rate-sources.json").A("statuses").Items)
            {
                data.Add((int)status.L("status"));
            }
            return data;
        }
    }

    /// <summary>A rate source answering with an HTTP status other than 2xx (SPEC.md §26), as the package asks CoinGecko.</summary>
    [Theory]
    [MemberData(nameof(RateStatuses))]
    public async Task A_rate_sources_http_status(int status)
    {
        var vector = Vectors.Read("vectors/rate-sources.json").A("statuses").Items.Cast<JsonObject>().Single(c => c.L("status") == status);
        var http = new FakeHttp(_ => new Answer(status));
        Json actual;
        try
        {
            await Rates.FetchRateAsync(RateSource.CoinGecko, "CHF", new RateContext(new Http(http, 1000), null, TestContext.Current.CancellationToken), 1_791_378_000);
            actual = new JsonObject().Set("ok", true);
        }
        catch (SattlemeException error)
        {
            actual = new JsonObject().Set("error", error.Code);
        }
        AssertJson(vector["expected"], actual);
        Assert.Single(http.Calls);
    }

    /// <summary>A vector's HTTP answer: <c>body</c> as JSON, or <c>bodyText</c> as it is.</summary>
    internal static Answer HttpOf(JsonObject http)
    {
        var status = (int)http.L("status");
        return http.SOrNull("bodyText") is { } text ? new Answer(status, text) : Answer.Raw(http["body"]!.Write(), status);
    }

    [Fact]
    public void The_default_rate_sources()
    {
        var expected = Vectors.Read("vectors/rate-sources.json").Strings("default");
        Assert.Equal(expected, RateSource.Defaults.Select(source => source.Name!));
    }

    public static TheoryData<int, string> RateSourceValues => Vectors.Cases("vectors/rate-sources.json", "values");

    [Theory]
    [MemberData(nameof(RateSourceValues))]
    public void Rate_source_values(int index, string name)
    {
        var vector = Vectors.Case("vectors/rate-sources.json", index, "values");
        var absent = !vector.Has("rateSource");
        var expected = vector.O("expected");
        Json Sources(IReadOnlyList<RateSource> sources) => new JsonObject().Set("sources", new JsonArray(sources.Select(source => (Json)Json.Of(source.Name!))));
        // As the specification writes them (JSON): every case.
        var read = Outcome(() =>
        {
            var sources = absent ? RateSource.Defaults : RateSource.FromJson(vector["rateSource"]) ?? throw new InvalidOptionException("rateSource", "invalid");
            return Sources(sources);
        });
        AssertJson(expected, read);
        // As C# writes them, where it can (a name, a list of names): the client's option, and an order's.
        IReadOnlyList<RateSource>? typed = absent ? null : vector["rateSource"] switch
        {
            JsonString text => [text.Value],
            JsonArray list when list.Items.All(item => item is JsonString) => [.. list.Items.Select(item => (RateSource)((JsonString)item).Value)],
            JsonArray list => [.. list.Items.Select(item => item is JsonString text ? (RateSource)text.Value : null!)],
            JsonNull => [null!],
            _ => null,
        };
        if (absent || typed is not null)
        {
            AssertJson(expected, Outcome(() => Sources(OrderChecks.ClientRateSources(typed))));
            var order = new Order { Ref = "A-1", Fiat = new Price("1", "CHF"), RateSources = typed };
            var checkedOrder = Outcome(() => Sources(OrderChecks.Check(order, [RateSource.Kraken]).RateSources!));
            if (expected.Has("error"))
            {
                AssertJson(new JsonObject().Set("error", "invalid_order").Set("param", "rateSource"), checkedOrder);
            }
            else
            {
                AssertJson(absent ? Sources([RateSource.Kraken]) : expected, checkedOrder);
            }
        }
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> RateSourceLists => Vectors.NestedCases("vectors/rate-sources.json", "lists", "cases");

    [Theory]
    [MemberData(nameof(RateSourceLists))]
    public async Task Rate_source_lists(int index, string name)
    {
        var lists = Vectors.Read("vectors/rate-sources.json").O("lists");
        var vector = Vectors.NestedCase("vectors/rate-sources.json", index, "lists", "cases");
        var currency = lists.S("currency");
        var now = lists.L("now");
        var answers = vector.O("answers");
        var asked = new List<string>();
        Task<Rate> Ask(RateSource source, string askedCurrency, RateContext context, long at)
        {
            var sourceName = source.Name!;
            asked.Add(sourceName);
            var answer = answers[sourceName];
            switch (JsonRead.String(answer))
            {
                case "network":
                    throw new NetworkException($"{sourceName} is down");
                case "rate":
                    throw new RateException($"{sourceName} gave no price");
                case "unsupported_currency":
                    throw new UnsupportedCurrencyException(askedCurrency, sourceName);
            }
            // The price, checked as a source's: §25.
            var quote = (JsonObject)answer!;
            var time = JsonRead.Number(quote["time"]);
            return Task.FromResult(Rates.Checked(sourceName, askedCurrency, new SourceQuote(quote.S("price"), time), at));
        }
        var logger = new ListLogger();
        Json actual;
        try
        {
            var rate = await Rates.FetchFirstRateAsync(
                [.. vector.Strings("sources").Select(RateSource.Named)],
                currency,
                new RateContext(new Http(new FakeHttp((Uri _) => Task.FromException<Answer>(new InvalidOperationException("no request"))), 1000), null, TestContext.Current.CancellationToken),
                () => now,
                new Warnings(logger),
                Ask);
            actual = new JsonObject().Set("source", rate.Info.Source).Set("price", rate.Info.Price).Set("asked", StoredJson.ArrayOf(asked));
        }
        catch (SattlemeException error)
        {
            actual = new JsonObject().Set("error", error.Code).Set("asked", StoredJson.ArrayOf(asked));
        }
        AssertJson(vector["expected"], actual);
        // Each failure the next source replaces is logged, never the last one.
        Assert.Equal(asked.Count - 1, logger.Messages.Count);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> RedirectUrls => Vectors.Cases("vectors/redirect-urls.json");

    [Theory]
    [MemberData(nameof(RedirectUrls))]
    public void Redirect_urls(int index, string name)
    {
        var vector = Vectors.Case("vectors/redirect-urls.json", index);
        var url = vector.S("url");
        var expected = vector.O("expected");
        var order = new Order { Ref = "A-1", Sats = 1, Checkout = true, RedirectUrl = url };
        var result = Outcome(() => Json.OfNullable(OrderChecks.Check(order, []).RedirectUrl));
        if (expected.Has("error"))
        {
            AssertJson(expected, result);
            Assert.Null(Internal.Checkout.RedirectShown(url));
        }
        else
        {
            AssertJson(Json.Of(url), result);
            AssertJson(expected, new JsonObject().Set("shown", Json.OfNullable(Internal.Checkout.RedirectShown(url))));
        }
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Origins => Vectors.Cases("vectors/checkout-links.json", "origins");

    [Theory]
    [MemberData(nameof(Origins))]
    public void Checkout_origins(int index, string name)
    {
        var vector = Vectors.Case("vectors/checkout-links.json", index, "origins");
        var expected = vector.SOrNull("expected");
        var checkout = vector["checkout"];
        Assert.Equal(expected, Internal.Checkout.OriginOf(checkout));
        // Whatever it holds, the channel stays valid.
        var channel = new JsonObject()
            .Set("version", 1)
            .Set("status", "active")
            .Set("role", "integration")
            .Set("profile", new JsonObject().Set("businessName", "Sunrise Bakery").Set("lightningAddress", "a@breez.tips"))
            .Set("registryKey", string.Concat(Enumerable.Repeat("11", 32)))
            .Set("registryReader", "79be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798")
            .Set("updatedAt", 100);
        if (checkout is not null)
        {
            channel.Set("checkout", checkout);
        }
        Assert.Equal(expected, IntegrationChannel.Parse(channel, 100)!.CheckoutOrigin);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Derivations => Vectors.Cases("vectors/checkout-links.json", "derivations");

    [Theory]
    [MemberData(nameof(Derivations))]
    public void Checkout_link_keys(int index, string name)
    {
        var vector = Vectors.Case("vectors/checkout-links.json", index, "derivations");
        var (address, encryptionKey) = Internal.Checkout.Keys(Vectors.Hex(vector.S("linkKey")));
        Assert.Equal(vector.S("address"), address);
        Assert.Equal(vector.S("encryptionKey"), Text.Hex(encryptionKey));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> CheckoutUrls => Vectors.Cases("vectors/checkout-links.json", "urls");

    [Theory]
    [MemberData(nameof(CheckoutUrls))]
    public void Checkout_link_urls(int index, string name)
    {
        var vector = Vectors.Case("vectors/checkout-links.json", index, "urls");
        Assert.Equal(vector.S("url"), Internal.Checkout.Url(vector.S("origin"), vector.S("author"), Vectors.Hex(vector.S("linkKey")), vector.Strings("relays")));
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> Fragments => Vectors.Cases("vectors/checkout-links.json", "fragments");

    [Theory]
    [MemberData(nameof(Fragments))]
    public void Checkout_link_fragments(int index, string name)
    {
        var vector = Vectors.Case("vectors/checkout-links.json", index, "fragments");
        var read = Internal.Checkout.ParseFragment(vector.S("fragment"));
        Json actual = read.Status == FragmentStatus.Link
            ? new JsonObject().Set("author", read.Author!).Set("linkKey", Text.Hex(read.LinkKey!)).Set("relays", StoredJson.ArrayOf(read.Relays!))
            : Json.Of(read.Status.ToString().ToLowerInvariant());
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    public static TheoryData<int, string> CheckoutRecords => Vectors.Cases("vectors/checkout-links.json", "records");

    [Theory]
    [MemberData(nameof(CheckoutRecords))]
    public void Checkout_link_records(int index, string name)
    {
        var vector = Vectors.Case("vectors/checkout-links.json", index, "records");
        Json actual;
        try
        {
            var record = Internal.Checkout.ParseValue(vector["value"]);
            actual = record is null
                ? Json.Of("invalid")
                : new JsonObject()
                    .Set("sats", Numbers.Decimal(record.Sats))
                    .Set("paymentHash", Json.OfNullable(record.PaymentHash))
                    .Set("onchainAddress", Json.OfNullable(record.OnchainAddress))
                    .Set("expiresAt", record.ExpiresAt)
                    .Set("redirect", Json.OfNullable(record.RedirectShown))
                    .Set("rest", record.Rest is null ? Json.Null : new JsonObject().Set("author", record.Rest.Author).Set("key", Text.Hex(record.Rest.Key)));
        }
        catch (NewerRecordException)
        {
            actual = Json.Of("newer");
        }
        AssertJson(vector["expected"], actual);
        Assert.NotNull(name);
    }

    [Fact]
    public void Every_vector_file_has_a_test()
    {
        // The files of the pinned copy this suite and the others read (SPEC.md §29): none left out.
        var covered = new HashSet<string>(StringComparer.Ordinal)
        {
            "integration-keys.json", "relay-urls.json", "nostr-events.json", "https-urls.json", "pay-requests.json", "bolt11.json", "fiat.json", "prices.json",
            "conversions.json", "order-text.json", "invoice-checks.json", "payments.json", "rate-sources.json",
            "redirect-urls.json", "checkout-links.json",
            // OnchainVectorTests.
            "onchain-addresses.json", "payment-methods.json", "onchain-leases.json", "onchain-witnesses.json",
            "onchain-replacements.json", "onchain-payments.json", "relay-reads.json", "onchain-tolerances.json",
            "earlier-invoices.json",
            // RestVectorTests.
            "onchain-rests.json",
            // Nip44Tests; KeyTests and DeclarationTests (app.json); AppVectorTests (implementation-declaration.json);
            // CheckoutVectorTests (checkout-link.json); CheckoutRestVectorTests (checkout-rest.json); OnchainVectorTests (onchain-lot.json,
            // merchant-acceptance.json).
            "nip44/nip44.vectors.json", "app/app.json", "app/implementation-declaration.json", "app/checkout-link.json",
            "app/checkout-rest.json", "app/onchain-lot.json", "app/merchant-acceptance.json",
            // BitcoinNodeVectorTests.
            "bitcoin-nodes.json",
        };
        var files = Spec.SpecCopy.FilesUnder(System.IO.Path.Combine(Vectors.SpecDir, "vectors"));
        Assert.Equal([.. covered.Order(StringComparer.Ordinal)], files);
    }
}
