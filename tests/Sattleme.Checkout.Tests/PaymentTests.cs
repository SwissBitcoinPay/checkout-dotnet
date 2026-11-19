using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>GetStatusAsync and WaitForPaymentAsync of a Lightning invoice (node's test/payment.test.ts).</summary>
public sealed class PaymentTests : MerchantTest
{
    private SattlemeClient _client = null!;
    private Invoice _invoice = null!;

    public override async ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishChannel(Merchant.ChannelValue(100), 100);
        _client = Client();
        _invoice = await _client.CreateInvoiceAsync(new Order { Ref = "P-1", Sats = 2100, DurationSeconds = 600 }, Ct);
    }

    /// <summary>breez.tips's verify answer for the invoice, replaced.</summary>
    private void VerifyAnswers(object json, int status = 200) =>
        Merchant.Override = url => url.AbsolutePath.Contains("/verify/", StringComparison.Ordinal) ? Answer.Json(json, status) : null;

    private static JsonObject JsonOf(PaymentStatus status) => (JsonObject)Json.Parse(status.ToJson())!;

    // GetStatusAsync

    [Fact]
    public async Task Is_open_then_paid_with_the_preimage_the_proof_of_payment()
    {
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "open").Set("expiresAt", _invoice.ExpiresAt).Set("received", "0").Set("rest", Json.Null),
            JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        Merchant.PayInvoice(_invoice.PaymentHash!);
        var paid = await _client.GetStatusAsync(_invoice, Ct);
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "lightning").Set("preimage", Merchant.Invoices[_invoice.PaymentHash!].Preimage),
            JsonOf(paid));
        Assert.Equal(PaymentState.Paid, paid.State);
        Assert.Equal(Merchant.Invoices[_invoice.PaymentHash!].Preimage, Assert.IsType<PaymentStatus.Paid>(paid).Preimage);
        // A look, without state: from the stored invoice, as JSON.
        Assert.Equal(PaymentState.Paid, (await _client.GetStatusAsync(Invoice.FromJson(_invoice.ToJson()), Ct)).State);
        Assert.Equal(PaymentState.Paid, (await _client.GetStatusAsync(System.Text.Json.JsonSerializer.Deserialize<Invoice>(_invoice.ToJson())!, Ct)).State);
        Assert.Equal(PaymentState.Paid, (await _client.GetStatusAsync(InvoiceToCheck.FromJson(_invoice.ToJson()), Ct)).State);
    }

    [Fact]
    public async Task Reads_the_invoice_whatever_its_case_and_an_upper_case_preimage()
    {
        var made = Merchant.Invoices[_invoice.PaymentHash!];
        VerifyAnswers(new { status = "OK", settled = true, preimage = made.Preimage.ToUpperInvariant(), pr = made.Pr.ToUpperInvariant() });
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "paid").Set("method", "lightning").Set("preimage", made.Preimage),
            JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
    }

    [Fact]
    public async Task Refuses_an_answer_about_another_invoice_and_a_wrong_preimage()
    {
        var made = Merchant.Invoices[_invoice.PaymentHash!];
        var other = await _client.CreateInvoiceAsync(new Order { Ref = "P-2", Sats = 2100, DurationSeconds = 600 }, Ct);
        VerifyAnswers(new { status = "OK", settled = true, preimage = made.Preimage, pr = other.Bolt11 });
        await Fails<InvalidInvoiceException>(() => _client.GetStatusAsync(_invoice, Ct));
        VerifyAnswers(new { status = "OK", settled = true, preimage = string.Concat(System.Linq.Enumerable.Repeat("11", 32)), pr = made.Pr });
        await Fails<InvalidInvoiceException>(() => _client.GetStatusAsync(_invoice, Ct));
        VerifyAnswers(new { status = "OK", settled = true, preimage = (string?)null, pr = made.Pr });
        await Fails<InvalidInvoiceException>(() => _client.GetStatusAsync(_invoice, Ct));
        VerifyAnswers(new { status = "OK", settled = true, preimage = made.Preimage });
        await Fails<InvalidInvoiceException>(() => _client.GetStatusAsync(_invoice, Ct));
    }

    [Fact]
    public async Task Is_expired_120_s_after_the_invoices_end_not_before()
    {
        Merchant.Now = _invoice.ExpiresAt + 119;
        Assert.Equal(PaymentState.Open, (await _client.GetStatusAsync(_invoice, Ct)).State);
        Merchant.Now = _invoice.ExpiresAt + 120;
        ConformanceTests.AssertJson(new JsonObject().Set("state", "expired").Set("received", "0"), JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
    }

    [Fact]
    public async Task Is_expired_on_not_found_after_the_grace_only()
    {
        VerifyAnswers(new { status = "ERROR", reason = "Not found" });
        Merchant.Now = _invoice.ExpiresAt + 119;
        Assert.Equal(PaymentState.Open, (await _client.GetStatusAsync(_invoice, Ct)).State);
        Merchant.Now = _invoice.ExpiresAt + 120;
        ConformanceTests.AssertJson(new JsonObject().Set("state", "expired").Set("received", "0"), JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
        VerifyAnswers(new { status = "ERROR", reason = "Not found" }, 404);
        ConformanceTests.AssertJson(new JsonObject().Set("state", "expired").Set("received", "0"), JsonOf(await _client.GetStatusAsync(_invoice, Ct)));
    }

    [Fact]
    public async Task Keeps_the_invoice_open_on_any_other_error_before_the_grace_retries_after()
    {
        VerifyAnswers(new { status = "ERROR", reason = "Internal server error" });
        Assert.Equal(PaymentState.Open, (await _client.GetStatusAsync(_invoice, Ct)).State);
        Merchant.Now = _invoice.ExpiresAt + 600;
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
    }

    [Fact]
    public async Task Throws_a_retryable_network_error_when_breez_tips_does_not_answer()
    {
        foreach (var status in new[] { 500, 502, 429 })
        {
            VerifyAnswers(new { status = "ERROR", reason = "Not found" }, status);
            var error = await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
            Assert.True(error.Retryable);
            Assert.Equal("network", error.Code);
        }
        Merchant.Override = url => url.AbsolutePath.Contains("/verify/", StringComparison.Ordinal) ? throw new HttpRequestException("fetch failed") : null;
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
        Merchant.Override = url => url.AbsolutePath.Contains("/verify/", StringComparison.Ordinal) ? new Answer(200, "<html>") : null;
        await Fails<NetworkException>(() => _client.GetStatusAsync(_invoice, Ct));
    }

    [Fact]
    public async Task Refuses_a_stored_invoice_that_is_not_what_create_invoice_gave()
    {
        var changes = new (string Name, Json Value)[]
        {
            ("paymentHash", Json.Of(string.Concat(System.Linq.Enumerable.Repeat("00", 32)))),
            ("expiresAt", Json.Of(_invoice.ExpiresAt + 3600)),
            ("verifyUrl", Json.Of("http://breez.tips/x")),
            ("bolt11", Json.Of("lnbc1")),
            ("sats", Json.Of("2101")),
            ("sats", Json.Of("0")),
            ("onchainAddress", Json.Of("bc1qnotadepositaddress")),
        };
        foreach (var (name, value) in changes)
        {
            var json = (JsonObject)Json.Parse(_invoice.ToJson())!;
            json.Set(name, value);
            var error = await Fails<InvalidOrderException>(() => _client.GetStatusAsync(Invoice.FromJson(json.Write()), Ct));
            Assert.Equal("invoice", error.Param);
        }
        await Fails<InvalidOrderException>(() => _client.GetStatusAsync(null!, Ct));
        Assert.Throws<InvalidOrderException>(() => Invoice.FromJson("{}"));
        Assert.Throws<InvalidOrderException>(() => Invoice.FromJson("not json"));
    }

    // WaitForPaymentAsync

    [Fact]
    public async Task Checks_until_the_invoice_is_paid_network_errors_retried()
    {
        var seen = new List<PaymentState>();
        var calls = 0;
        Merchant.Override = url =>
        {
            if (!url.AbsolutePath.Contains("/verify/", StringComparison.Ordinal))
            {
                return null;
            }
            var call = Interlocked.Increment(ref calls);
            if (call == 2)
            {
                throw new HttpRequestException("fetch failed");
            }
            if (call == 3)
            {
                Merchant.PayInvoice(_invoice.PaymentHash!);
            }
            return null;
        };
        var final = await _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250, OnStatus = status => seen.Add(status.State) }, Ct);
        Assert.Equal(PaymentState.Paid, final.State);
        Assert.Equal([PaymentState.Open, PaymentState.Paid], seen);
    }

    [Fact]
    public async Task Logs_a_failure_each_check_meets_again_once_and_again_only_after_it_stopped()
    {
        var logger = new ListLogger();
        var logged = Client(setup => setup with { Logger = logger });
        // Down for 3 checks, up for 1, down for 2 again, then paid.
        bool[] down = [true, true, true, false, true, true];
        var calls = 0;
        Merchant.Override = url =>
        {
            if (!url.AbsolutePath.Contains("/verify/", StringComparison.Ordinal))
            {
                return null;
            }
            var call = Interlocked.Increment(ref calls);
            if (call > down.Length)
            {
                Merchant.PayInvoice(_invoice.PaymentHash!);
            }
            return call <= down.Length && down[call - 1] ? new Answer(503, "down") : null;
        };
        Assert.Equal(PaymentState.Paid, (await logged.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, Ct)).State);
        Assert.Equal(down.Length + 1, calls);
        const string Warning = "Sattleme.Checkout: the payment check failed (breez.tips answered HTTP 503 without an LNURL answer); checked again";
        Assert.Equal([Warning, Warning], logger.Messages);
    }

    [Fact]
    public async Task Stops_at_expired()
    {
        Merchant.Now = _invoice.ExpiresAt + 120;
        ConformanceTests.AssertJson(
            new JsonObject().Set("state", "expired").Set("received", "0"),
            JsonOf(await _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, Ct)));
    }

    [Fact]
    public async Task Stops_when_its_cancellation_is_requested()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(300);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Stops_on_an_answer_that_is_not_about_this_invoice()
    {
        VerifyAnswers(new { status = "OK", settled = false, pr = "lnbc1other" });
        await Fails<InvalidInvoiceException>(() => _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = 250 }, Ct));
    }

    [Fact]
    public async Task Refuses_an_interval_out_of_bounds()
    {
        foreach (var interval in new[] { 249, 60_001, 0, -1 })
        {
            var error = await Fails<InvalidOptionException>(() => _client.WaitForPaymentAsync(_invoice, new WaitOptions { IntervalMs = interval }, Ct));
            Assert.Equal("intervalMs", error.Param);
        }
    }
}
