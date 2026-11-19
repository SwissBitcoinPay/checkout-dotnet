using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>Prices, their exact conversion and the rate sources (SPEC.md §25, §26), as node's test/rates.test.ts.</summary>
public sealed class RatesTests
{
    private const long Now = 1_791_385_300;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(RateInfo Info, IReadOnlyList<Call> Calls)> PriceOfAsync(RateSource source, string currency, Func<Uri, Answer> route, string? coingeckoApiKey = null)
    {
        var http = new FakeHttp(route);
        var rate = await Rates.FetchRateAsync(source, currency, new RateContext(new Http(http, 1000), coingeckoApiKey, Ct), Now);
        return (rate.Info, http.Calls);
    }

    private static Answer None(Uri _) => Answer.Json(new { }, 404);

    private static RateSource Custom(Func<string, Task<RateQuote>> source) => RateSource.Custom((currency, _) => source(currency));

    // Exact conversion.

    [Fact]
    public void Rounds_up_to_the_next_whole_sat()
    {
        // ⌈2450 × 10^8 / 6 901 200⌉: the exact quotient is 35 501.07…
        Assert.Equal(35_501, 2450L * 100_000_000 / 6_901_200);
        Assert.NotEqual(0, 2450L * 100_000_000 % 6_901_200);
        Assert.Equal(new BigInteger(35_502), Prices.FiatToSats(new Price("24.50", "CHF"), "69012"));
        Assert.Equal(new BigInteger(35_502), Prices.FiatToSats(new Price("24.5", "CHF"), "69012.000"));
    }

    [Fact]
    public void Gives_exactly_the_quotient_when_it_is_whole() =>
        // 1 CHF at 100 000 CHF/BTC: 1000 sats exactly.
        Assert.Equal(new BigInteger(1000), Prices.FiatToSats(new Price("1.00", "CHF"), "100000"));

    [Fact]
    public void Reads_a_price_as_its_exact_decimal_a_coinbase_string_with_16_decimals_included()
    {
        const string price = "69025.1084416666694295";
        Assert.Equal(price, Prices.FormatDecimal(Prices.ParseDecimal(price)!.Value));
        // ⌈2450 × 10^8 × 10^16 / (690251084416666694295 × 10^2)⌉, on integers.
        var dividend = 2450 * BigInteger.Pow(10, 8) * BigInteger.Pow(10, 16);
        var divisor = BigInteger.Parse("690251084416666694295", System.Globalization.CultureInfo.InvariantCulture) * 100;
        Assert.Equal((dividend + divisor - 1) / divisor, Prices.FiatToSats(new Price("24.50", "CHF"), price));
    }

    [Fact]
    public void Reads_exponent_notation()
    {
        Assert.Equal(new PriceDecimal(8, 8), Prices.ParseDecimal("8e-8"));
        Assert.Equal("0.00000008", Prices.FormatDecimal(Prices.ParseDecimal("8e-8")!.Value));
        Assert.Equal(new PriceDecimal(BigInteger.Parse("1500000000000000000000", System.Globalization.CultureInfo.InvariantCulture), 0), Prices.ParseDecimal("1.5e+21"));
        Assert.Equal(new PriceDecimal(69012, 0), Prices.ParseDecimal("6.9012e4"));
        Assert.Equal(new PriceDecimal(690125, 1), Prices.ParseDecimal("69012.50"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.000")]
    [InlineData("-69012")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1,5")]
    [InlineData(" ")]
    [InlineData(" 69012")]
    [InlineData("69012\n")]
    [InlineData("0x10")]
    [InlineData("1e65")]
    [InlineData("11111111111111111111111111111111111111111111111111111111111111111")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("٦٩٠١٢")]
    public void Refuses_the_price(string price)
    {
        Assert.Null(Prices.ParseDecimal(price));
        Assert.Throws<RateException>(() => Prices.FiatToSats(new Price("1", "CHF"), price));
    }

    [Fact]
    public void Takes_the_currencys_decimals_from_its_table_whatever_the_platforms_locale_data()
    {
        Assert.Equal(2, Currencies.DigitsOf("CHF"));
        Assert.Equal(0, Currencies.DigitsOf("JPY"));
        Assert.Equal(3, Currencies.DigitsOf("BHD"));
        // The app's decimals (Intl), not ISO 4217's 2: the app leaves out sales of other decimals.
        Assert.Equal(0, Currencies.DigitsOf("RSD"));
        // Not currencies an order is priced in: any three letters, a fund, gold, bitcoin, lower case.
        foreach (var code in new[] { "ABC", "CHE", "XAU", "XXX", "BTC", "SAT", "chf", "hasOwnProperty", "" })
        {
            Assert.Null(Currencies.DigitsOf(code));
        }
        Assert.Null(Currencies.DigitsOf(null));
        var jpy = Prices.ParseFiat(new Price("1500", "JPY"));
        Assert.Equal(("1500", "JPY", "1500", 0), (jpy.Amount, jpy.Currency, jpy.Minor, jpy.Digits));
        var chf = Prices.ParseFiat(new Price("24.500", "CHF"));
        Assert.Equal(("24.50", "CHF", "2450"), (chf.Amount, chf.Currency, chf.Minor));
    }

    [Theory]
    [InlineData("24.505", "CHF")]
    [InlineData("1.5", "JPY")]
    [InlineData("0", "CHF")]
    [InlineData("0.00", "CHF")]
    [InlineData("-1", "CHF")]
    [InlineData("1e3", "CHF")]
    [InlineData("24.50", "SAT")]
    [InlineData("24.50", "CHFX")]
    [InlineData("99999999999999999", "CHF")]
    [InlineData("24.50", "chf")]
    [InlineData(" 24.50", "CHF")]
    public void Refuses_the_fiat(string amount, string currency)
    {
        var error = Assert.Throws<InvalidOrderException>(() => Prices.ParseFiat(new Price(amount, currency)));
        Assert.Equal("fiat", error.Param);
    }

    // Rate sources.

    [Fact]
    public void Knows_its_sources_by_name()
    {
        Assert.Equal(["coingecko", "mempool", "opennode", "coinbase", "kraken"], RateSource.Names);
        Assert.Equal(["coingecko", "mempool", "coinbase", "kraken", "opennode"], RateSource.Defaults.Select(source => source.ToString()));
        Assert.Equal("kraken", ((RateSource)"kraken").Name);
        Assert.Equal("custom", RateSource.Custom((_, _) => Task.FromResult<RateQuote>("1")).ToString());
    }

    [Fact]
    public async Task CoinGecko_dated_with_or_without_a_demo_key()
    {
        static Answer Route(Uri url) => url.AbsolutePath.EndsWith("/simple/price", StringComparison.Ordinal)
            ? Answer.Json(new { bitcoin = new { chf = 69012, last_updated_at = Now - 30 } })
            : Answer.Json(new { }, 404);
        var free = await PriceOfAsync(RateSource.CoinGecko, "CHF", Route);
        ConformanceTests.AssertJson(
            new JsonObject().Set("source", "coingecko").Set("currency", "CHF").Set("price", "69012").Set("fetchedAt", Now).Set("time", Now - 30),
            Json.Parse(free.Info.ToJson()));
        Assert.Equal("https://api.coingecko.com/api/v3/simple/price?ids=bitcoin&vs_currencies=chf&include_last_updated_at=true", free.Calls[0].Url.AbsoluteUri);
        Assert.False(free.Calls[0].Headers.ContainsKey("x-cg-demo-api-key"));
        // CoinGecko answers HTTP 403 to a request without a User-Agent (SPEC.md §15).
        Assert.Equal("sattleme-Checkout/1", free.Calls[0].Headers["User-Agent"]);
        var demo = await PriceOfAsync(RateSource.CoinGecko, "CHF", Route, "demo");
        Assert.Equal("demo", demo.Calls[0].Headers["x-cg-demo-api-key"]);
        Assert.Equal("sattleme-Checkout/1", demo.Calls[0].Headers["User-Agent"]);
        await Assert.ThrowsAsync<UnsupportedCurrencyException>(() => PriceOfAsync(RateSource.CoinGecko, "XYZ", _ => Answer.Json(new { bitcoin = new { } })));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.CoinGecko, "CHF", _ => Answer.Json(new { nope = 1 })));
    }

    [Fact]
    public async Task Mempool_space_dated_its_7_currencies()
    {
        var body = new Dictionary<string, object?>
        {
            ["time"] = Now - 60,
            ["USD"] = 82977,
            ["EUR"] = 74000,
            ["GBP"] = 63000,
            ["CAD"] = 118000,
            ["CHF"] = 69080,
            ["AUD"] = 119000,
            ["JPY"] = 13187638,
        };
        var (info, calls) = await PriceOfAsync(RateSource.Mempool, "CHF", _ => Answer.Json(body));
        Assert.Equal(("mempool", "69080", Now - 60), (info.Source, info.Price, info.Time));
        Assert.Equal("https://mempool.space/api/v1/prices", calls[0].Url.AbsoluteUri);
        await Assert.ThrowsAsync<UnsupportedCurrencyException>(() => PriceOfAsync(RateSource.Mempool, "SEK", _ => Answer.Json(body)));
        var undated = new Dictionary<string, object?>(body);
        undated.Remove("time");
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.Mempool, "CHF", _ => Answer.Json(undated)));
    }

    [Fact]
    public async Task OpenNode()
    {
        var body = new
        {
            data = new
            {
                BTCCHF = new { CHF = 68991.16, BTC = 0.00001449, currency = "CHF" },
                BTCJPY = new { JPY = 13185808.44, BTC = 8e-8, currency = "JPY" },
            },
        };
        var (info, calls) = await PriceOfAsync(RateSource.OpenNode, "CHF", _ => Answer.Json(body));
        Assert.Equal("68991.16", info.Price);
        Assert.Null(info.Time);
        Assert.Equal("https://api.opennode.com/v1/rates", calls[0].Url.AbsoluteUri);
        await Assert.ThrowsAsync<UnsupportedCurrencyException>(() => PriceOfAsync(RateSource.OpenNode, "SEK", _ => Answer.Json(body)));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.OpenNode, "CHF", _ => Answer.Json(new { data = Array.Empty<int>() })));
    }

    [Fact]
    public async Task Coinbase_its_decimal_strings_kept_as_written()
    {
        static object Body(string currency) => new { data = new { currency, rates = new { CHF = "69025.1084416666694295", USD = "83000.1" } } };
        var (info, calls) = await PriceOfAsync(RateSource.Coinbase, "CHF", _ => Answer.Json(Body("BTC")));
        Assert.Equal("69025.1084416666694295", info.Price);
        Assert.Equal("https://api.coinbase.com/v2/exchange-rates?currency=BTC", calls[0].Url.AbsoluteUri);
        await Assert.ThrowsAsync<UnsupportedCurrencyException>(() => PriceOfAsync(RateSource.Coinbase, "SEK", _ => Answer.Json(Body("BTC"))));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.Coinbase, "CHF", _ => Answer.Json(Body("ETH"))));
    }

    [Fact]
    public async Task Kraken_whatever_the_results_key_its_errors_read()
    {
        static Answer Ticker(string key) => Answer.Raw(new JsonObject()
            .Set("error", new JsonArray())
            .Set("result", new JsonObject().Set(key, new JsonObject()
                .Set("c", new JsonArray().Add(Json.Of("69050.00000")).Add(Json.Of("0.1")))
                .Set("a", new JsonArray().Add(Json.Of("1")))))
            .Write());
        var chf = await PriceOfAsync(RateSource.Kraken, "CHF", _ => Ticker("XBTCHF"));
        Assert.Equal("69050", chf.Info.Price);
        Assert.Equal("https://api.kraken.com/0/public/Ticker?pair=XBTCHF", chf.Calls[0].Url.AbsoluteUri);
        var usd = await PriceOfAsync(RateSource.Kraken, "USD", _ => Ticker("XXBTZUSD"));
        Assert.Equal("69050", usd.Info.Price);
        await Assert.ThrowsAsync<UnsupportedCurrencyException>(() => PriceOfAsync(RateSource.Kraken, "ZZZ", _ => Answer.Json(new { error = new[] { "EQuery:Unknown asset pair" } })));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.Kraken, "CHF", _ => Answer.Json(new { error = new[] { "EService:Unavailable" } })));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.Kraken, "CHF", _ => Answer.Raw("""{"error":[],"result":{"A":{"c":["1"]},"B":{"c":["2"]}}}""")));
    }

    [Fact]
    public async Task Refuses_a_name_it_does_not_know() =>
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.Named("bitstamp"), "CHF", _ => Answer.Json(new { })));

    [Fact]
    public async Task A_custom_source_a_string_or_a_dated_price()
    {
        ConformanceTests.AssertJson(
            new JsonObject().Set("source", "custom").Set("currency", "CHF").Set("price", "70000.5").Set("fetchedAt", Now).Set("time", Json.Null),
            Json.Parse((await PriceOfAsync(Custom(_ => Task.FromResult<RateQuote>("70000.5")), "CHF", None)).Info.ToJson()));
        var dated = await PriceOfAsync(Custom(_ => Task.FromResult(new RateQuote("70000", Now - 5))), "CHF", None);
        Assert.Equal(Now - 5, dated.Info.Time);
        // A price that is no exact positive decimal, or none: refused.
        foreach (var bad in new[] { "0", "-5", "abc", "Infinity", "70000 " })
        {
            await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Custom(_ => Task.FromResult<RateQuote>(bad)), "CHF", None));
        }
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Custom(_ => Task.FromResult<RateQuote>(null!)), "CHF", None));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Custom(_ => Task.FromResult(new RateQuote(null!))), "CHF", None));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Custom(_ => Task.FromResult(new RateQuote("1", long.MaxValue))), "CHF", None));
        // Its own error of this package goes through; any other is a rate error, its cause kept.
        await Assert.ThrowsAsync<UnsupportedCurrencyException>(() =>
            PriceOfAsync(Custom(currency => Task.FromException<RateQuote>(new UnsupportedCurrencyException(currency, "mine"))), "CHF", None));
        var broken = await Assert.ThrowsAsync<RateException>(() =>
            PriceOfAsync(Custom(_ => Task.FromException<RateQuote>(new InvalidOperationException("broken"))), "CHF", None));
        Assert.IsType<InvalidOperationException>(broken.InnerException);
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Custom(_ => throw new InvalidOperationException("thrown at once")), "CHF", None));
    }

    [Fact]
    public async Task Refuses_a_price_older_than_an_hour_or_dated_in_the_future()
    {
        static RateSource Dated(long time) => RateSource.Custom((_, _) => Task.FromResult(new RateQuote("69000", time)));
        Assert.Equal(Now - 3600, (await PriceOfAsync(Dated(Now - 3600), "CHF", None)).Info.Time);
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Dated(Now - 3601), "CHF", None));
        Assert.Equal(Now + 300, (await PriceOfAsync(Dated(Now + 300), "CHF", None)).Info.Time);
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Dated(Now + 301), "CHF", None));
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(Dated(Now + 3600), "CHF", None));
    }

    [Fact]
    public async Task An_http_failure_is_a_retryable_network_error()
    {
        var error = await Assert.ThrowsAsync<NetworkException>(() => PriceOfAsync(RateSource.Coinbase, "CHF", _ => Answer.Json(new { }, 503)));
        Assert.True(error.Retryable);
        await Assert.ThrowsAsync<NetworkException>(() => PriceOfAsync(RateSource.Coinbase, "CHF", _ => throw new HttpRequestException("fetch failed")));
        await Assert.ThrowsAsync<NetworkException>(() => PriceOfAsync(RateSource.Coinbase, "CHF", _ => Answer.Json(new { }, 429)));
        // Another refusal is the source's: a rate error.
        await Assert.ThrowsAsync<RateException>(() => PriceOfAsync(RateSource.Coinbase, "CHF", _ => Answer.Json(new { }, 403)));
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(599, true)]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(301, true)]
    [InlineData(308, true)]
    [InlineData(600, false)]
    [InlineData(999, false)]
    [InlineData(400, false)]
    [InlineData(404, false)]
    [InlineData(499, false)]
    public async Task Takes_5xx_408_429_and_a_redirect_for_no_answer_and_any_other_status_for_the_sources_refusal(int status, bool network)
    {
        // SPEC.md §26: `network` for 500 to 599, 408 and 429, else `rate`; a redirect is no answer (§15).
        var error = await Assert.ThrowsAnyAsync<SattlemeException>(() => PriceOfAsync(RateSource.Coinbase, "CHF", _ => Answer.Json(new { }, status)));
        Assert.IsType(network ? typeof(NetworkException) : typeof(RateException), error);
    }

    // Lists of rate sources.

    private static RateContext Context(CancellationToken? cancellation = null) =>
        new(new Http(new FakeHttp((Uri url) => Task.FromException<Answer>(new InvalidOperationException($"Not asked: {url}"))), 1000), null, cancellation ?? Ct);

    [Fact]
    public void Keeps_a_list_of_custom_sources_and_names_in_its_order()
    {
        var mine = RateSource.Custom((_, _) => Task.FromResult<RateQuote>("1"));
        Assert.Equal([mine], RateSource.CheckList([mine])!);
        Assert.Equal([mine, RateSource.Kraken, mine], RateSource.CheckList([mine, RateSource.Kraken, mine])!);
        Assert.Null(RateSource.CheckList(["kraken", mine, "kraken"]));
        Assert.Null(RateSource.CheckList([]));
    }

    [Fact]
    public async Task Asks_custom_sources_one_at_a_time_and_logs_each_failure_replaced()
    {
        var asked = new List<string>();
        RateSource Source(string name, Func<Task<RateQuote>> run) => RateSource.Custom((_, _) =>
        {
            asked.Add(name);
            return run();
        });
        var logger = new ListLogger();
        var rate = await Rates.FetchFirstRateAsync(
            [
                Source("a", () => Task.FromException<RateQuote>(new NetworkException("down"))),
                Source("b", () => Task.FromException<RateQuote>(new InvalidOperationException("broken"))),
                Source("c", () => Task.FromResult<RateQuote>("69012.50")),
                Source("d", () => Task.FromResult<RateQuote>("1")),
            ],
            "CHF",
            Context(),
            () => Now,
            new Warnings(logger));
        Assert.Equal(("custom", "69012.5"), (rate.Info.Source, rate.Info.Price));
        Assert.Equal(["a", "b", "c"], asked);
        Assert.Equal(
            [
                "Sattleme.Checkout: Rate source custom failed (network): down; trying custom",
                "Sattleme.Checkout: Rate source custom failed (rate): The custom rate source failed; trying custom",
            ],
            logger.Messages);
    }

    [Fact]
    public async Task Stops_at_a_cancellation_and_at_an_error_of_another_kind()
    {
        using var cancellation = new CancellationTokenSource();
        var second = false;
        var then = RateSource.Custom((_, _) =>
        {
            second = true;
            return Task.FromResult<RateQuote>("1");
        });
        IReadOnlyList<RateSource> list =
        [
            RateSource.Custom(async (_, _) =>
            {
                await cancellation.CancelAsync();
                throw new NetworkException("down");
            }),
            then,
        ];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Rates.FetchFirstRateAsync(list, "CHF", Context(cancellation.Token), () => Now, new Warnings(new ListLogger())));
        Assert.False(second);
        var invalid = new InvalidOrderException("fiat", "not for this shop");
        var thrown = await Assert.ThrowsAsync<InvalidOrderException>(() => Rates.FetchFirstRateAsync(
            [RateSource.Custom((_, _) => Task.FromException<RateQuote>(invalid)), then], "CHF", Context(), () => Now, new Warnings(new ListLogger())));
        Assert.Same(invalid, thrown);
        Assert.False(second);
    }

    [Fact]
    public async Task Keeps_a_single_sources_own_error()
    {
        var own = new UnsupportedCurrencyException("XAF", "mine");
        var thrown = await Assert.ThrowsAsync<UnsupportedCurrencyException>(() => Rates.FetchFirstRateAsync(
            [RateSource.Custom((_, _) => Task.FromException<RateQuote>(own))], "XAF", Context(), () => Now, new Warnings(new ListLogger())));
        Assert.Same(own, thrown);
    }

    [Fact]
    public async Task A_custom_source_gets_the_calls_cancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var source = RateSource.Custom(async (_, token) =>
        {
            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return "1";
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Rates.FetchFirstRateAsync([source, RateSource.Kraken], "CHF", Context(cancellation.Token), () => Now, new Warnings(new ListLogger())));
    }
}
