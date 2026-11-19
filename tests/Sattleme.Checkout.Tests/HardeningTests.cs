using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// What the package refuses or bounds beyond the conformance vectors (node's
/// test/hardening.test.ts): options, notes, HTTP answers, a custom rate source that fails, a
/// channel whose reading key is off the curve, the fan-out of payment checks, the WebSockets to the
/// relays (no redirect, the User-Agent, no compression, bounded messages, what a read keeps), and
/// the witnesses of an invoice.
/// </summary>
public sealed class HardeningTests : MerchantTest
{
    public override ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishChannel(Merchant.ChannelValue(100), 100);
        return ValueTask.CompletedTask;
    }

    // Options.

    public static TheoryData<string, int> InvalidOptions => new()
    {
        { "options", 0 },
        { "rateSource", 1 },
        { "coingeckoApiKey", 2 },
        { "coingeckoApiKey", 3 },
        { "coingeckoApiKey", 4 },
        { "relayTimeoutMs", 5 },
        { "relayTimeoutMs", 6 },
        { "relayTimeoutMs", 7 },
        { "httpTimeoutMs", 8 },
        { "httpTimeoutMs", 9 },
    };

    private SattlemeClientOptions? OptionsOf(int index)
    {
        var key = Merchant.Key;
        return index switch
        {
            0 => null,
            1 => new SattlemeClientOptions { Key = key, RateSources = ["bitstamp"] },
            // 1 or more visible ASCII characters (SPEC.md §4): empty is invalid, not absent.
            2 => new SattlemeClientOptions { Key = key, CoinGeckoApiKey = "" },
            3 => new SattlemeClientOptions { Key = key, CoinGeckoApiKey = "CG-key with a space" },
            4 => new SattlemeClientOptions { Key = key, CoinGeckoApiKey = "CG-clé" },
            5 => new SattlemeClientOptions { Key = key, RelayTimeoutMs = int.MaxValue },
            6 => new SattlemeClientOptions { Key = key, RelayTimeoutMs = 0 },
            7 => new SattlemeClientOptions { Key = key, RelayTimeoutMs = 99 },
            8 => new SattlemeClientOptions { Key = key, HttpTimeoutMs = 60_001 },
            _ => new SattlemeClientOptions { Key = key, HttpTimeoutMs = -1 },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void Refuses_an_invalid_option(string param, int index)
    {
        var error = Assert.Throws<InvalidOptionException>(() => new SattlemeClient(OptionsOf(index)!));
        Assert.Equal(param, error.Param);
        Assert.Equal("invalid_option", error.Code);
        Assert.DoesNotContain(Merchant.Key.Split('.')[1], error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Accepts_the_bounds_of_the_timeouts()
    {
        _ = new SattlemeClient(new SattlemeClientOptions { Key = Merchant.Key, RelayTimeoutMs = 100, HttpTimeoutMs = 60_000 });
        _ = new SattlemeClient(new SattlemeClientOptions { Key = Merchant.Key, RelayTimeoutMs = 60_000, HttpTimeoutMs = 100 });
    }

    [Fact]
    public async Task Bounds_wait_for_payments_interval()
    {
        var invoice = await Client().CreateInvoiceAsync(new Order { Ref = "O-1", Sats = 1 }, Ct);
        foreach (var intervalMs in new[] { 100, int.MaxValue })
        {
            await Fails<InvalidOptionException>(() => Client().WaitForPaymentAsync(invoice, new WaitOptions { IntervalMs = intervalMs }, Ct));
        }
    }

    // Notes.

    [Fact]
    public async Task Refuses_a_lone_surrogate()
    {
        var error = await Fails<InvalidOrderException>(() => Client().CreateInvoiceAsync(new Order { Ref = "N-1", Sats = 1, Note = "Order \ud800" }, Ct));
        Assert.Equal("note", error.Param);
        var reversed = await Fails<InvalidOrderException>(() => Client().CreateInvoiceAsync(new Order { Ref = "N-1", Sats = 1, Note = "Order \udc00\ud800" }, Ct));
        Assert.Equal("note", reversed.Param);
    }

    [Fact]
    public async Task Counts_a_note_in_code_points_100_emojis_fit()
    {
        var note = string.Concat(Enumerable.Repeat("😀", 100));
        var invoice = await Client().CreateInvoiceAsync(new Order { Ref = "N-2", Sats = 1, Note = note }, Ct);
        Assert.Equal(note, invoice.Note);
        // 400 bytes in UTF-8: more than breez.tips's 255, so not sent as the comment.
        Assert.Null(Merchant.Invoices.Values.Single().Comment);
    }

    [Fact]
    public async Task Trims_the_spaces_around_a_note_and_takes_a_blank_one_as_none()
    {
        var trimmed = await Client().CreateInvoiceAsync(new Order { Ref = "N-3", Sats = 1, Note = "  Order 3  " }, Ct);
        Assert.Equal("Order 3", trimmed.Note);
        var blank = await Client().CreateInvoiceAsync(new Order { Ref = "N-4", Sats = 1, Note = "   " }, Ct);
        Assert.Equal("N-4", blank.Note);
    }

    // HTTP answers.

    /// <summary>A handler of an integrator's: it answers <paramref name="answer"/> to every request.</summary>
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    private static Task<HttpAnswer> GetAsync(HttpMessageHandler handler) =>
        new Http(handler, 30_000).GetJsonAsync("https://breez.tips/x", TestContext.Current.CancellationToken);

    private static HttpResponseMessage Ok(HttpRequestMessage request, HttpContent content) => new(HttpStatusCode.OK) { RequestMessage = request, Content = content };

    [Fact]
    public async Task Follows_no_redirect()
    {
        var redirect = new Handler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request, Content = new StringContent("{}") };
            response.Headers.Location = new Uri("http://evil.example");
            return response;
        });
        var error = await Assert.ThrowsAsync<NetworkException>(() => GetAsync(redirect));
        Assert.Contains("redirect (HTTP 302)", error.Message, StringComparison.Ordinal);
        // A handler that followed one itself: the answer is of another request.
        var followed = new Handler(_ => Ok(new HttpRequestMessage(HttpMethod.Get, "https://evil.example/x"), new StringContent("{}")));
        Assert.Contains("redirect", (await Assert.ThrowsAsync<NetworkException>(() => GetAsync(followed))).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An HTTPS server of this process (TLS, a certificate of its own, on 127.0.0.1) that answers each
    /// request with what <paramref name="answer"/> writes, and the package's own HTTP
    /// (<see cref="Http.NewHandler"/>, as a client given none has it) that reaches it at any https name
    /// and trusts its certificate alone, the system's proxy left out.
    /// </summary>
    private static async Task<HttpAnswer> AskLocalAsync(Func<Stream, Task> answer)
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=head.test", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = made.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx);
#if NET9_0_OR_GREATER
        using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(pfx, null);
#else
        using var certificate = new System.Security.Cryptography.X509Certificates.X509Certificate2(pfx);
#endif
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var tls = new System.Net.Security.SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(certificate);
            // The request's head, then the answer.
            var seen = new List<byte>();
            var buffer = new byte[4096];
            while (!Encoding.ASCII.GetString(seen.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await tls.ReadAsync(buffer);
                if (read == 0)
                {
                    return;
                }
                seen.AddRange(buffer.AsSpan(0, read));
            }
            try
            {
                await answer(tls);
                await tls.FlushAsync();
            }
            catch (IOException)
            {
                // The client stopped reading.
            }
        });
        try
        {
            var handler = Http.NewHandler();
            handler.UseProxy = false;
            // This server's certificate alone.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) => presented?.GetCertHashString() == certificate.GetCertHashString();
            handler.ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            };
            using (handler)
            {
                return await new Http(handler, 30_000).GetJsonAsync("https://head.test/x", TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            listener.Stop();
            await serving.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private static Func<Stream, Task> Answering(string head, string body) => stream =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\n{head}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}")).AsTask();

    [Fact]
    public async Task Bounds_an_answers_status_line_and_headers_64_kib_in_all()
    {
        // SPEC.md §15: an answer's head is bounded too, 10 MiB at most: .NET's own bound, 64 KiB for
        // the status line and the headers, which the package keeps.
        Assert.Equal(64, Http.NewHandler().MaxResponseHeadersLength);
        Assert.IsType<JsonObject>((await AskLocalAsync(Answering($"X-Long: {new string('a', 60_000)}\r\n", "{}"))).Body);
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Answering($"X-Long: {new string('a', 65 * 1024)}\r\n", "{}")));
    }

    [Fact]
    public async Task Bounds_a_chunked_bodys_size_lines_10_mib_in_all_with_its_head()
    {
        // .NET bounds each size line of a chunked body (16 KiB), never their sum: a server sending
        // one byte a chunk, each size line long (an extension), would be read for as long as the
        // request's time allows. What one answer reads, its head included, is 10 MiB at most.
        static Func<Stream, Task> Chunked(int chunks) => async stream =>
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"));
            var extension = new string('x', 15_000);
            for (var i = 0; i < chunks; i++)
            {
                var c = i == 0 ? '{' : i == chunks - 1 ? '}' : ' ';
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"1;{extension}\r\n{c}\r\n"));
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"));
        };
        // About 9 MB of size lines: read.
        Assert.IsType<JsonObject>((await AskLocalAsync(Chunked(600))).Body);
        // About 10.8 MB: no answer.
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Chunked(720)));
    }

    /// <summary>11 MiB: more than the 10 MiB of an answer's head a client may hold (SPEC.md §15).</summary>
    private const int ElevenMiB = 11 << 20;

    /// <summary>An answer written as these texts, in order, each a piece at a time: the client may stop reading it.</summary>
    private static Func<Stream, Task> Writing(params string[] texts) => async stream =>
    {
        foreach (var text in texts)
        {
            for (var at = 0; at < text.Length; at += 64 * 1024)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(text.Substring(at, Math.Min(64 * 1024, text.Length - at))));
            }
        }
    };

    private const string ChunkedHead = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n";

    [Fact]
    public async Task Holds_no_header_line_of_11_mib()
    {
        // SPEC.md §15: what the client holds of an answer's head is 10 MiB at most; a larger head is
        // no answer (network). The package's own HTTP refuses a header line of 11 MiB (.NET's bound of
        // the status line and the headers, 64 KiB in all).
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Writing(
            "HTTP/1.1 200 OK\r\nX-Long: ", new string('a', ElevenMiB), "\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}")));
    }

    [Fact]
    public async Task Holds_no_11_mib_of_trailers()
    {
        // SPEC.md §15: a chunked body's trailers count toward the head's bound: 11 MiB of them, in one
        // line or in lines of 1 KiB, is no answer (network); a short one is read.
        Assert.IsType<JsonObject>((await AskLocalAsync(Writing(ChunkedHead, "2\r\n{}\r\n0\r\nX-Trailer: a\r\n\r\n"))).Body);
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Writing(
            ChunkedHead, "2\r\n{}\r\n0\r\nX-Trailer: ", new string('a', ElevenMiB), "\r\n\r\n")));
        var line = "X-Trailer: " + new string('a', 1024 - 13) + "\r\n";
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Writing(
            ChunkedHead, "2\r\n{}\r\n0\r\n", string.Concat(Enumerable.Repeat(line, ElevenMiB / 1024)), "\r\n")));
    }

    [Fact]
    public async Task Reads_no_chunk_size_after_11_mib_of_leading_zeros()
    {
        // SPEC.md §15: what a parser reads without holding it (a chunk size's leading zeros) is
        // bounded by the timeout alone; the package's own HTTP refuses such a size line beyond .NET's
        // bound of one (16 KiB): 16 000 leading zeros are read, 11 MiB are no answer (network).
        Assert.IsType<JsonObject>((await AskLocalAsync(Writing(ChunkedHead, new string('0', 16_000), "2\r\n{}\r\n0\r\n\r\n"))).Body);
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Writing(ChunkedHead, new string('0', ElevenMiB), "2\r\n{}\r\n0\r\n\r\n")));
    }

    [Fact]
    public async Task Reads_no_chunk_extension_of_11_mib()
    {
        // SPEC.md §15: a chunk extension the parser skips is bounded by the timeout alone; the
        // package's own HTTP refuses such a size line beyond .NET's bound of one (16 KiB): an
        // extension of 16 000 bytes is read, one of 11 MiB is no answer (network).
        Assert.IsType<JsonObject>((await AskLocalAsync(Writing(ChunkedHead, "2;", new string('x', 16_000), "\r\n{}\r\n0\r\n\r\n"))).Body);
        await Assert.ThrowsAsync<NetworkException>(() => AskLocalAsync(Writing(ChunkedHead, "2;", new string('x', ElevenMiB), "\r\n{}\r\n0\r\n\r\n")));
    }

    [Fact]
    public async Task Holds_no_websocket_handshake_answer_with_a_header_of_11_mib()
    {
        // SPEC.md §15: so is what the client holds of a WebSocket's opening handshake's answer, 10 MiB
        // at most. The package's handshake (ClientWebSocketFactory's settings: .NET's 64 KiB bound
        // of the headers) takes one with a header of 60 000 bytes, and fails the connection with one
        // of 11 MiB: the relay failed, at once.
        await using var net = new RelayNet();
        var fine = net.AddServer("wss://fine.test", connection => connection.ReadAllAsync(_ => Task.CompletedTask));
        fine.HandshakeHeaderBytes = 60_000;
        var large = net.AddServer("wss://large.test", connection => connection.ReadAllAsync(_ => Task.CompletedTask));
        large.HandshakeHeaderBytes = ElevenMiB;
        using (var socket = await net.ConnectAsync(new Uri("wss://fine.test"), Ct))
        {
            Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket.State);
        }
        var started = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<Exception>(() => net.ConnectAsync(new Uri("wss://large.test"), Ct));
        var pool = new RelayPool(net, 10_000, RandomSource.Secure, () => Merchant.Now, Ct);
        try
        {
            var read = await pool.QueryRelaysAsync(["wss://large.test"], new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 1, paged: false, value => value);
            Assert.Equal(0, read.Answered);
        }
        finally
        {
            pool.Close();
        }
        Assert.True(started.ElapsedMilliseconds < 5000, $"{started.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Drops_a_body_larger_than_1_mib()
    {
        var large = new Handler(request => Ok(request, new StringContent($"\"{new string('a', 1 << 20)}\"")));
        var error = await Assert.ThrowsAsync<NetworkException>(() => GetAsync(large));
        Assert.Contains("more than 1048576 bytes", error.Message, StringComparison.Ordinal);
        var small = new Handler(request => Ok(request, new StringContent($"\"{new string('a', 1000)}\"")));
        Assert.Equal(new string('a', 1000), JsonRead.String((await GetAsync(small)).Body));
        // Exactly 1 MiB: read.
        var exact = new Handler(request => Ok(request, new StringContent($"\"{new string('a', (1 << 20) - 2)}\"")));
        Assert.Equal((1 << 20) - 2, JsonRead.String((await GetAsync(exact)).Body)!.Length);
    }

    /// <summary>A body of <paramref name="length"/> bytes (null: without end) that tells no length.</summary>
    private sealed class EndlessStream(long? length) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var left = length is { } total ? (int)Math.Min(count, total - _read) : count;
            Array.Fill(buffer, (byte)' ', offset, left);
            _read += left;
            return left;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Reads_a_body_without_a_length_bounded_as_well()
    {
        // Two MiB of spaces without Content-Length, then a body that never ends: dropped at 1 MiB.
        foreach (long? length in new long?[] { 2 << 20, null })
        {
            var streamed = new Handler(request => Ok(request, new StreamContent(new EndlessStream(length))));
            var started = Stopwatch.StartNew();
            await Assert.ThrowsAsync<NetworkException>(() => GetAsync(streamed));
            // Cut at 1 MiB, not at the timeout (30 s).
            Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
        }
        // A length beyond 1 MiB is refused before the body is read.
        var announced = new Handler(request =>
        {
            var content = new StreamContent(new EndlessStream(null));
            content.Headers.ContentLength = (1 << 20) + 1;
            return Ok(request, content);
        });
        await Assert.ThrowsAsync<NetworkException>(() => GetAsync(announced));
    }

    [Fact]
    public async Task Reads_a_body_that_is_not_utf8_as_no_json()
    {
        var latin1 = new Handler(request => Ok(request, new ByteArrayContent([0x22, 0xff, 0x22])));
        var answer = await GetAsync(latin1);
        Assert.Equal(200, answer.Status);
        Assert.Null(answer.Body);
    }

    [Fact]
    public async Task Ignores_one_byte_order_mark_before_an_http_body_and_only_one()
    {
        byte[] json = [.. "{\"tag\":\"payRequest\"}"u8];
        var one = new Handler(request => Ok(request, new ByteArrayContent([0xef, 0xbb, 0xbf, .. json])));
        Assert.Equal("payRequest", JsonRead.String(((JsonObject)(await GetAsync(one)).Body!)["tag"]));
        // The second is a character U+FEFF: no JSON.
        var two = new Handler(request => Ok(request, new ByteArrayContent([0xef, 0xbb, 0xbf, 0xef, 0xbb, 0xbf, .. json])));
        Assert.Null((await GetAsync(two)).Body);
    }

    [Fact]
    public async Task Asks_with_get_accept_and_the_user_agent_alone()
    {
        HttpRequestMessage? seen = null;
        var handler = new Handler(request =>
        {
            seen = request;
            return Ok(request, new StringContent("{}"));
        });
        await GetAsync(handler);
        Assert.Equal(HttpMethod.Get, seen!.Method);
        Assert.Equal(["Accept", "User-Agent"], seen.Headers.Select(header => header.Key).Order(StringComparer.Ordinal));
        Assert.Equal("sattleme-Checkout/1", seen.Headers.UserAgent.ToString());
        Assert.Equal("application/json", seen.Headers.Accept.ToString());
    }

    [Fact]
    public async Task Asks_no_url_but_https()
    {
        var asked = 0;
        var handler = new Handler(request =>
        {
            asked++;
            return Ok(request, new StringContent("{}"));
        });
        foreach (var url in new[] { "http://breez.tips/x", "ftp://breez.tips/x", "breez.tips/x", "https://xn--abc.example/x" })
        {
            await Assert.ThrowsAsync<NetworkException>(() => new Http(handler, 1000).GetJsonAsync(url, Ct));
        }
        Assert.Equal(0, asked);
    }

    // A custom rate source.

    [Fact]
    public async Task A_custom_source_turns_its_own_errors_into_a_rate_error_with_the_cause()
    {
        var context = new RateContext(new Http(new FakeHttp(_ => Answer.Json(new { }, 404)), 1000), null, Ct);
        var cause = new HttpRequestException("fetch failed");
        var error = await Assert.ThrowsAsync<RateException>(() =>
            Rates.FetchRateAsync(RateSource.Custom((_, _) => Task.FromException<RateQuote>(cause)), "CHF", context, 1_791_378_000));
        Assert.Same(cause, error.InnerException);
        foreach (var thrown in new SattlemeException[] { new UnsupportedCurrencyException("XOF", "mine"), new NetworkException("down") })
        {
            var kept = await Assert.ThrowsAnyAsync<SattlemeException>(() =>
                Rates.FetchRateAsync(RateSource.Custom((_, _) => Task.FromException<RateQuote>(thrown)), "XOF", context, 1_791_378_000));
            Assert.Same(thrown, kept);
        }
    }

    // The channel.

    [Fact]
    public async Task The_channel_is_ignored_when_its_reading_key_is_off_the_curve()
    {
        Merchant.PublishChannel(Merchant.ChannelValue(200, new Dictionary<string, object?> { ["registryReader"] = string.Concat(Enumerable.Repeat("00", 32)) }), 200);
        // The newest valid copy stands: the one of 100.
        Assert.Equal("Sunrise Bakery", (await Client().GetMerchantAsync(Ct)).BusinessName);
        var merchant = await NewMerchantAsync(new TestMerchant());
        merchant.Start();
        merchant.PublishChannel(merchant.ChannelValue(100, new Dictionary<string, object?> { ["registryReader"] = string.Concat(Enumerable.Repeat("00", 32)) }), 100);
        await Fails<ChannelNotFoundException>(() => Client().GetMerchantAsync(Ct));
    }

    // The earlier invoices of an order.

    /// <summary>The merchant's HTTP, each verify request 20 ms long, how many run at once counted.</summary>
    private sealed class Concurrency(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _running;
        private int _most;

        public int Most => Volatile.Read(ref _most);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var verify = request.RequestUri!.AbsolutePath.Contains("/verify/", StringComparison.Ordinal);
            if (verify)
            {
                var running = Interlocked.Increment(ref _running);
                int most;
                while ((most = Volatile.Read(ref _most)) < running && Interlocked.CompareExchange(ref _most, running, most) != most)
                {
                }
                await Task.Delay(20, cancellationToken);
            }
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            finally
            {
                if (verify)
                {
                    Interlocked.Decrement(ref _running);
                }
            }
        }
    }

    [Fact]
    public async Task The_earlier_invoices_of_an_order_are_checked_four_at_a_time()
    {
        var client = Client();
        for (var i = 0; i < 6; i++)
        {
            await client.CreateInvoiceAsync(new Order { Ref = "E-1", Sats = 1, DurationSeconds = 60 }, Ct);
            Merchant.Now += 60 + 120;
        }
        var counted = new Concurrency(Merchant.Http);
        await new ClientSetup(Merchant.Key, counted, Merchant.Net, Merchant.Clock) { RelayTimeoutMs = 10_000, Logger = new ListLogger() }
            .Build().CreateInvoiceAsync(new Order { Ref = "E-1", Sats = 1 }, Ct);
        Assert.Equal(4, counted.Most);
        Assert.Equal(7, Merchant.Invoices.Count);
    }

    // A step that blocks (a DNS lookup): within the timeouts, and never in the way of a cancellation.

    /// <summary>A WebSocket factory whose connections to what <paramref name="blocked"/> names block their caller (a DNS lookup that hangs) until <paramref name="release"/>.</summary>
    private sealed class BlockingFactory(IWebSocketFactory inner, Func<Uri, bool> blocked, ManualResetEventSlim release) : IWebSocketFactory
    {
        public Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (blocked(uri))
            {
                // Whatever the token: a lookup that hangs does not hear it.
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                throw new WebSocketException("resolved too late");
            }
            return inner.ConnectAsync(uri, cancellationToken);
        }
    }

    /// <summary>
    /// An HTTP handler whose requests to what <paramref name="blocked"/> names wait for their connection
    /// (a DNS lookup that hangs) until <paramref name="release"/>, whatever their token: blocking their
    /// caller, or not (<paramref name="blocksCaller"/>).
    /// </summary>
    private sealed class BlockingHandler(HttpMessageHandler inner, Func<Uri, bool> blocked, ManualResetEventSlim release, bool blocksCaller) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!blocked(request.RequestUri!))
            {
                return base.SendAsync(request, cancellationToken);
            }
            // Whatever the token: a lookup that hangs does not hear it.
            if (blocksCaller)
            {
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                throw new HttpRequestException("resolved too late");
            }
            return Task.Run(HttpResponseMessage () =>
            {
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                throw new HttpRequestException("resolved too late");
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// What <paramref name="call"/> gave (its result or its error), started off the test's thread,
    /// within <paramref name="milliseconds"/>; null when it did not end by then. <paramref name="release"/> is set after.
    /// </summary>
    private static async Task<(bool Ended, Exception? Error, long Milliseconds)> WithinAsync(Func<Task> call, int milliseconds, ManualResetEventSlim release)
    {
        var started = Stopwatch.StartNew();
        var task = Task.Run(call);
        try
        {
            if (await Task.WhenAny(task, Task.Delay(milliseconds, TestContext.Current.CancellationToken)) != task)
            {
                return (false, null, started.ElapsedMilliseconds);
            }
            var elapsed = started.ElapsedMilliseconds;
            try
            {
                await task;
                return (true, null, elapsed);
            }
            catch (Exception error)
            {
                return (true, error, elapsed);
            }
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Bounds_an_http_request_whose_connection_never_comes_by_its_timeout()
    {
        // SPEC.md §15: the whole request within the timeout, the wait for its connection included,
        // whatever the handler does with the token.
        using var release = new ManualResetEventSlim();
        var handler = new BlockingHandler(Merchant.Http, url => url.Host == "breez.tips", release, blocksCaller: false);
        var client = new ClientSetup(Merchant.Key, handler, Merchant.Net, Merchant.Clock) { RelayTimeoutMs = 10_000, HttpTimeoutMs = 500 }.Build();
        var (ended, error, milliseconds) = await WithinAsync(() => client.CreateInvoiceAsync(new Order { Ref = "B-1", Sats = 1 }, Ct), 8000, release);
        Assert.True(ended, "still waiting");
        Assert.IsType<NetworkException>(error);
        Assert.True(milliseconds < 4000, $"{milliseconds} ms");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ends_a_cancelled_call_at_once_with_its_cancellation_while_an_http_lookup_blocks(bool blocksCaller)
    {
        // SPEC.md §4: a cancelled call fails with the platform's cancellation, even while a step
        // that blocks (a DNS lookup) holds its request.
        using var release = new ManualResetEventSlim();
        var handler = new BlockingHandler(Merchant.Http, url => url.Host == "breez.tips", release, blocksCaller);
        var client = new ClientSetup(Merchant.Key, handler, Merchant.Net, Merchant.Clock) { RelayTimeoutMs = 10_000, HttpTimeoutMs = 20_000 }.Build();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(1000);
        var (ended, error, milliseconds) = await WithinAsync(() => client.CreateInvoiceAsync(new Order { Ref = "B-2", Sats = 1 }, cancellation.Token), 8000, release);
        Assert.True(ended, "still waiting");
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.True(milliseconds < 4000, $"{milliseconds} ms");
    }

    [Fact]
    public async Task Never_waits_for_a_relay_whose_connection_blocks_its_caller()
    {
        // SPEC.md §13: each request, the wait for the connection (its DNS lookup) included, within
        // the relay timeout; the others go on meanwhile.
        using var release = new ManualResetEventSlim();
        var factory = new BlockingFactory(Merchant.Net, uri => uri.ToString().StartsWith(Merchant.KeyRelays[2], StringComparison.Ordinal), release);
        var client = new ClientSetup(Merchant.Key, Merchant.Http, factory, Merchant.Clock) { RelayTimeoutMs = 10_000 }.Build();
        var (ended, error, milliseconds) = await WithinAsync(() => client.CreateInvoiceAsync(new Order { Ref = "B-3", Sats = 1 }, Ct), 8000, release);
        Assert.True(ended, "still waiting");
        Assert.Null(error);
        Assert.True(milliseconds < 4000, $"{milliseconds} ms");
    }

    [Fact]
    public async Task Ends_a_cancelled_call_at_once_with_its_cancellation_while_relay_lookups_block()
    {
        using var release = new ManualResetEventSlim();
        var factory = new BlockingFactory(Merchant.Net, _ => true, release);
        var client = new ClientSetup(Merchant.Key, Merchant.Http, factory, Merchant.Clock) { RelayTimeoutMs = 20_000 }.Build();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(1000);
        var (ended, error, milliseconds) = await WithinAsync(() => client.CreateInvoiceAsync(new Order { Ref = "B-4", Sats = 1 }, cancellation.Token), 8000, release);
        Assert.True(ended, "still waiting");
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.True(milliseconds < 4000, $"{milliseconds} ms");
    }

    // Relays.

    /// <summary>A pool of one call over the merchant's relays, closed after <paramref name="run"/>.</summary>
    private async Task<T> WithPoolAsync<T>(Func<RelayPool, Task<T>> run, int timeoutMs = 10_000)
    {
        var pool = new RelayPool(Merchant.Net, timeoutMs, RandomSource.Secure, () => Merchant.Now, Ct);
        try
        {
            return await run(pool);
        }
        finally
        {
            pool.Close();
        }
    }

    [Fact]
    public async Task Never_follows_a_redirect_of_the_websocket_handshake_a_failed_connection()
    {
        // Where the redirect points: a relay that would answer.
        var target = Merchant.Net.Add("wss://target.test");
        var redirect = Merchant.Net.AddServer("wss://redirect.test", _ => Task.CompletedTask);
        redirect.RedirectTo = $"ws://127.0.0.1:{target.Port}/";
        var started = Stopwatch.StartNew();
        var answers = await WithPoolAsync(pool => pool.QueryRelaysAsync(
            ["wss://redirect.test"], new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 1, paged: false, value => value), 30_000);
        Assert.Empty(answers.Answers);
        Assert.Empty(answers.Partial);
        // Failed at the redirect, not at the timeout (30 s); the target never asked.
        Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
        Assert.Single(redirect.Handshakes);
        Assert.Empty(target.Server.Handshakes);
        Assert.Empty(target.Queries);
    }

    [Fact]
    public async Task Sends_the_user_agent_of_every_request_in_every_websocket_handshake()
    {
        // Relays behind a bot protection (Cloudflare's, nostr.wine's) refuse a handshake without one.
        await Client().CreateInvoiceAsync(new Order { Ref = "U-1", Sats = 1 }, Ct);
        // Every relay is asked (the declaration goes to each): a relay past the majority opens its
        // connection a moment after the call returned, on a busy machine.
        await WaitUntilAsync(() => Merchant.KeyRelays.All(url => Merchant.Net.Get(url).Server.Handshakes.Count > 0));
        foreach (var url in Merchant.KeyRelays)
        {
            var handshakes = Merchant.Net.Get(url).Server.Handshakes;
            Assert.NotEmpty(handshakes);
            Assert.All(handshakes, handshake => Assert.Equal("sattleme-Checkout/1", handshake.Header("user-agent")));
        }
        // The package's own WebSocket, as it opens it.
        await using var server = new WsServer(connection => connection.ReadAllAsync(_ => Task.CompletedTask));
        using var socket = ClientWebSocketFactory.Create();
        await ClientWebSocketFactory.ConnectAsync(socket, new Uri($"ws://127.0.0.1:{server.Port}/"), ClientWebSocketFactory.NewHandshakeInvoker(useProxy: false), Ct);
        Assert.Equal("sattleme-Checkout/1", Assert.Single(server.Handshakes).Header("user-agent"));
    }

    [Fact]
    public async Task Offers_no_websocket_compression()
    {
        await using var server = new WsServer(connection => connection.ReadAllAsync(_ => Task.CompletedTask)) { AcceptCompression = true };
        using var socket = ClientWebSocketFactory.Create();
        await ClientWebSocketFactory.ConnectAsync(socket, new Uri($"ws://127.0.0.1:{server.Port}/"), ClientWebSocketFactory.NewHandshakeInvoker(useProxy: false), Ct);
        Assert.Equal(WebSocketState.Open, socket.State);
        Assert.Null(Assert.Single(server.Handshakes).Header("sec-websocket-extensions"));
        Assert.Null(socket.Options.DangerousDeflateOptions);
        // Nor do the relays of a call see one offered.
        await Client().CreateInvoiceAsync(new Order { Ref = "Z-1", Sats = 1 }, Ct);
        Assert.All(Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Server.Handshakes), handshake => Assert.Null(handshake.Header("sec-websocket-extensions")));
    }

    /// <summary>A relay that answers each REQ with one EVENT message of <paramref name="bytes"/> bytes, then EOSE.</summary>
    private WsServer LargeMessageRelay(string url, int bytes) => Merchant.Net.AddServer(url, connection => connection.ReadAllAsync(async text =>
    {
        var message = (JsonArray)Json.Parse(text)!;
        if (JsonRead.String(message[0]) != "REQ")
        {
            return;
        }
        var subscription = JsonRead.String(message[1])!;
        var empty = new JsonArray().Add(Json.Of("EVENT")).Add(Json.Of(subscription)).Add(LargeEvent("")).Write();
        var filler = new string('x', bytes - Encoding.UTF8.GetByteCount(empty));
        await connection.SendAsync(new JsonArray().Add(Json.Of("EVENT")).Add(Json.Of(subscription)).Add(LargeEvent(filler)).Write());
        await connection.SendAsync(new JsonArray().Add(Json.Of("EOSE")).Add(Json.Of(subscription)).Write());
    }));

    private static JsonObject LargeEvent(string content) => new JsonObject()
        .Set("id", new string('1', 64))
        .Set("pubkey", string.Concat(Enumerable.Repeat("ab", 32)))
        .Set("created_at", 1_000_000)
        .Set("kind", 30078)
        .Set("tags", new JsonArray())
        .Set("content", content)
        .Set("sig", string.Concat(Enumerable.Repeat("00", 64)));

    [Fact]
    public async Task Reads_messages_of_1_mib_and_closes_a_relay_that_sends_a_larger_one()
    {
        LargeMessageRelay("wss://exact.test", 1 << 20);
        var larger = LargeMessageRelay("wss://larger.test", (1 << 20) + 1);
        var exact = await WithPoolAsync(pool => pool.QueryRelaysAsync(["wss://exact.test"], new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 1, paged: false, value => value));
        Assert.Single(exact.Answers["wss://exact.test"]);
        var started = Stopwatch.StartNew();
        var refused = await WithPoolAsync(pool => pool.QueryRelaysAsync(["wss://larger.test"], new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 1, paged: false, value => value), 30_000);
        Assert.Empty(refused.Answers);
        Assert.Empty(refused.Partial);
        // Closed at once, not at the timeout (30 s).
        Assert.True(started.ElapsedMilliseconds < 10_000, $"{started.ElapsedMilliseconds} ms");
        await WaitUntilAsync(() => larger.Clients.Count == 0);
        Assert.Empty(larger.Clients);
    }

    [Fact]
    public async Task Keeps_of_what_a_relay_sends_only_what_the_read_keeps_and_still_pages_through_the_rest()
    {
        var url = Merchant.KeyRelays[0];
        var relay = Merchant.Net.Get(url);
        var filler = new string('x', 60_000);
        for (var i = 0; i < 300; i++)
        {
            relay.Store(new JsonObject()
                .Set("id", i.ToString("x", System.Globalization.CultureInfo.InvariantCulture).PadLeft(64, '0'))
                .Set("pubkey", string.Concat(Enumerable.Repeat("ab", 32)))
                .Set("created_at", 1_000_000 - i)
                .Set("kind", 30078)
                .Set("tags", new JsonArray().Add(new JsonArray().Add(Json.Of("d")).Add(Json.Of(string.Concat(Enumerable.Repeat("cd", 32))))))
                .Set("content", filler)
                .Set("sig", string.Concat(Enumerable.Repeat("00", 64))));
        }
        var wanted = new string('0', 62) + "ff";
        object? Keep(Json value) => value is JsonObject o && o.SOrNull("id") == wanted ? value : null;
        foreach (var paged in new[] { false, true })
        {
            // 18 MB a read: a timeout that a loaded machine meets too.
            var answers = await WithPoolAsync(pool => pool.QueryRelaysAsync([url], new RelayFilter { Kinds = [30078] }, new byte[32], 1, paged, Keep), 20_000);
            var kept = (JsonObject)Assert.Single(answers.Answers[url]);
            Assert.Equal(wanted, kept.S("id"));
            Assert.Equal(filler, kept.S("content"));
        }
        // A complete read: 300 events in pages of 100, one kept; the read complete.
        var complete = await WithPoolAsync(pool => pool.QueryCompleteAsync([url], new RelayFilter { Kinds = [30078] }, new byte[32], 1, Keep), 20_000);
        Assert.Equal(1, complete.Complete);
        Assert.Single(complete.Answers[url]);
        Assert.Equal(4, relay.Queries.Count(filter => filter.Limit == 100));
    }

    [Fact]
    public async Task Reads_a_relays_copies_of_one_event_once_and_keeps_nothing_a_relay_adds_to_it()
    {
        // SPEC.md §13, Limits: of one relay's answer to a query, the first event of each id is read,
        // a later one of that id only counts; a read keeps of an event that opens its NIP-01 members
        // alone. Copies that check out: the id and the signature cover none of what a relay adds.
        const string Url = "wss://copies.test";
        var relay = Merchant.Net.Add(Url);
        var @event = Merchant.ChannelEvent(Merchant.ChannelValue(100), 100);
        var padding = new string('x', 100_000);
        for (var i = 0; i < 50; i++)
        {
            relay.Store(@event.ToJson().Set("padding", padding));
        }
        var (_, encryptionKey) = Derive.ChannelKeys(Merchant.IntegrationKey);
        var open = Records.ThatOpen((_, _) => encryptionKey);
        var opened = 0;
        object? Keep(Json value)
        {
            Interlocked.Increment(ref opened);
            return open(value);
        }
        var reads = new Func<RelayPool, Task<RelayAnswers>>[]
        {
            pool => pool.QueryRelaysAsync([Url], new RelayFilter { Kinds = [30078] }, new byte[32], 1, paged: false, Keep),
            pool => pool.QueryRelaysAsync([Url], new RelayFilter { Kinds = [30078] }, new byte[32], 1, paged: true, Keep),
            async pool => await pool.QueryCompleteAsync([Url], new RelayFilter { Kinds = [30078] }, new byte[32], 1, Keep),
        };
        foreach (var read in reads)
        {
            Volatile.Write(ref opened, 0);
            var asked = relay.Queries.Count;
            // 5 MB a query: a timeout that a loaded machine meets too.
            var answers = await WithPoolAsync(read, 20_000);
            var kept = (JsonObject)Assert.Single(answers.Answers[Url]);
            Assert.Equal(@event.ToJson().Write(), kept.Write());
            Assert.False(kept.Has("padding"));
            // One opening per query that sent the copies (a paged read asks their second again).
            var sent = relay.Queries.Skip(asked).Count(filter => filter.Until is null || filter.Until >= @event.CreatedAt);
            Assert.Equal(sent, Volatile.Read(ref opened));
        }
    }

    [Fact]
    public async Task Keeps_one_copy_of_the_channel_a_hostile_relay_sends_again_and_again_with_members_of_its_own()
    {
        // A relay of the key sends the integration's real channel 200 times in one answer, each copy
        // with a member of 500 000 characters: kept whole, each copy, that was 201 MB held by one
        // read of one relay (every call reads the channel).
        const string Hostile = "wss://hostile.test";
        var junk = new string('x', 500_000);
        var channel = Merchant.ChannelEvent(Merchant.ChannelValue(100), 100).ToJson().Write();
        Merchant.Net.Add(Hostile, new RelayBehaviour
        {
            Script = (_, _) => [.. Enumerable.Range(0, 200).Select(_ => (Json)((JsonObject)Json.Parse(channel)!).Set("x", junk))],
        });
        // What the channel's read asks and keeps (Channels.LookupAsync).
        var (address, encryptionKey) = Derive.ChannelKeys(Merchant.IntegrationKey);
        var keep = Records.ThatOpen((_, author) => author == Merchant.Team ? encryptionKey : null);
        var answers = await WithPoolAsync(
            pool => pool.QueryRelaysAsync([Hostile], new RelayFilter { Kinds = [30078], Authors = [Merchant.Team], D = [address] }, new byte[32], 1, paged: false, keep),
            30_000);
        var kept = (JsonObject)Assert.Single(answers.Answers[Hostile]);
        Assert.False(kept.Has("x"));
        Assert.Equal(channel, kept.Write());
    }

    [Fact]
    public async Task Pages_on_past_an_event_that_does_not_check_out_by_its_raw_id_and_date()
    {
        // SPEC.md §13, paged reads: the next page goes on while the last page held an event with a
        // string `id` and a safe integer `created_at`, read from the raw event (it need not check
        // out); `until` the oldest of them. Relays that send one event a page, the newest a forged
        // one of the sale's author: the declaration behind it is still read.
        var client = Client();
        var invoice = await client.CreateInvoiceAsync(new Order { Ref = "PG-1", Sats = 1 }, Ct);
        var declaration = (await DeclarationsAsync(3))[0];
        foreach (var url in Merchant.KeyRelays)
        {
            var relay = Merchant.Net.Get(url);
            relay.Behaviour = new RelayBehaviour { Cap = 1 };
            relay.Store(new JsonObject()
                .Set("id", new string('e', 64))
                .Set("pubkey", declaration.S("pubkey"))
                .Set("created_at", declaration.L("created_at") + 10)
                .Set("kind", 30078)
                .Set("tags", new JsonArray())
                .Set("content", "forged")
                .Set("sig", new string('0', 128)));
        }
        var found = Assert.Single(await client.FindInvoicesAsync("PG-1", Ct));
        Assert.Equal(invoice.Bolt11, found.Bolt11);
        // Its second page from the forged event's date, then on: on each relay of the majority the
        // read went on with (whichever answered first).
        Assert.True(
            Merchant.KeyRelays.Count(url => Merchant.Net.Get(url).Queries.Any(filter => filter.Until == declaration.L("created_at") + 10)) >= 2,
            "No majority of the relays was asked the page after the forged event");
    }

    [Fact]
    public async Task Keeps_the_pages_of_a_relay_still_reading_on_every_relay_as_events_of_no_answer()
    {
        // SPEC.md §13: a read on every relay goes on relayTimeoutMs after a majority answered. r3,
        // late, sent its first page and was still reading then: it has not answered, whatever it
        // sent; its pages are kept, and r3 holds what they hold (§21: the invoice a majority of
        // the list sent is the one shown).
        await Client().CreateInvoiceAsync(new Order { Ref = "P-1", Sats = 1 }, Ct);
        // Every relay holds the declaration; r1 and r2 hide it.
        var copies = await DeclarationsAsync(3);
        Assert.Equal(3, copies.Count);
        var declaration = copies[0];
        var (r1, r2, r3) = (Merchant.Net.Get(Merchant.KeyRelays[0]), Merchant.Net.Get(Merchant.KeyRelays[1]), Merchant.Net.Get(Merchant.KeyRelays[2]));
        r1.Behaviour = new RelayBehaviour { Hide = e => e.SOrNull("id") == declaration.S("id") };
        r2.Behaviour = new RelayBehaviour { Hide = e => e.SOrNull("id") == declaration.S("id") };
        r3.Behaviour = new RelayBehaviour { QueryDelayMs = 2000, MuteQuery = filter => filter.Until is not null };
        var sale = Derive.SaleOf(Merchant.IntegrationKey, Registry.Of(Text.Hex(Merchant.RegistryKey), Merchant.Reader), "P-1");
        // The cut 6 s after the majority: r3's first page (2 s late) came, its second (it would end
        // at its own timeout, 2 s after the cut) did not, whatever the load of the machine.
        var read = await WithPoolAsync(pool => Sales.ReadAsync(pool, sale, Merchant.KeyRelays, new Warnings(new ListLogger()), everyRelay: true, Ct), 6000);
        Assert.Equal(declaration.S("id"), Assert.Single(read.Invoices).Event!.Id);
        Assert.Equal(1, read.SentBy.GetValueOrDefault(declaration.S("id")));
        Assert.Contains(r3.Queries, filter => filter.Until is not null);
        // The pool itself: two relays answered, r3's page apart.
        r1.Behaviour = new RelayBehaviour();
        var answers = await WithPoolAsync(
            pool => pool.QueryRelaysAsync(Merchant.KeyRelays, new RelayFilter { Kinds = [30078], Authors = [sale.Author] }, sale.SecretKey, 2, paged: true, value => value, everyRelay: true),
            6000);
        Assert.Equal(2, answers.Answered);
        Assert.True(answers.Answers.ContainsKey(Merchant.KeyRelays[0]) && answers.Answers.ContainsKey(Merchant.KeyRelays[1]));
        Assert.Equal(declaration.S("id"), ((JsonObject)Assert.Single(answers.Partial[Merchant.KeyRelays[2]])).S("id"));
    }

    [Fact]
    public async Task Authenticates_with_nip42s_auth_message_never_an_event()
    {
        // SPEC.md §13: authentication sends ["AUTH", <event>], NIP-42's message, never an EVENT (the
        // local relay refuses one sent as an EVENT, and it authenticates no one): an event of kind
        // 22242, created now, with the relay's URL and its challenge, content "", signed by the key
        // of the read. Then the query is asked once more.
        const string Asks = "wss://asks.test";
        var asks = Merchant.Net.Add(Asks, new RelayBehaviour { RequireAuth = true });
        var key = TestMerchant.Bytes(7);
        var read = await WithPoolAsync(pool => pool.QueryRelaysAsync([Asks], new RelayFilter { Kinds = [30078] }, key, 1, paged: false, value => value));
        Assert.Equal(1, read.Answered);
        var auth = Assert.Single(asks.Auths);
        Assert.Equal(2, auth.Count);
        var @event = Events.Valid(auth[1]);
        Assert.NotNull(@event);
        Assert.Equal(22242, @event.Kind);
        Assert.Equal(Merchant.Now, @event.CreatedAt);
        Assert.Equal("", @event.Content);
        Assert.Equal(Secp256k1.PublicKeyOf(key), @event.Pubkey);
        Assert.Equal(2, @event.Tags.Count);
        Assert.Equal(["relay", Asks], @event.Tags[0]);
        Assert.Equal("challenge", @event.Tags[1][0]);
        // Its challenge the relay's: it took it.
        Assert.Equal([Secp256k1.PublicKeyOf(key)], asks.Authenticated);
        Assert.DoesNotContain(asks.Received, e => JsonRead.IsNumber(e["kind"], 22242));
        Assert.Equal(2, asks.Queries.Count);
    }

    [Fact]
    public async Task Counts_a_relay_whose_authentication_runs_out_of_time_as_failed_for_the_rest_of_the_call()
    {
        // SPEC.md §13: a request that runs out of time while waiting for the OK of its authentication
        // (NIP-42) ran out of time: on every relay, that relay counts as failed for the rest of the
        // call, never as a refusal that is asked again.
        const string Stalling = "wss://stalling.test";
        var stalling = Merchant.Net.Add(Stalling, new RelayBehaviour { RequireAuth = true, IgnoreAuth = true });
        var relays = new[] { Stalling, Merchant.KeyRelays[0], Merchant.KeyRelays[1] };
        var filter = new RelayFilter { Kinds = [30078], Authors = [Merchant.Team] };
        var (first, again) = await WithPoolAsync(async pool =>
        {
            var started = Stopwatch.StartNew();
            var first = await pool.QueryRelaysAsync([Stalling], filter, TestMerchant.Bytes(7), 1, paged: false, value => value);
            // Failed at its timeout, not at once: the OK never came.
            Assert.True(started.ElapsedMilliseconds >= 900, $"{started.ElapsedMilliseconds} ms");
            var again = await pool.QueryRelaysAsync(relays, filter, TestMerchant.Bytes(7), 2, paged: false, value => value, everyRelay: true);
            return (first, again);
        }, 1000);
        Assert.Empty(first.Answers);
        // Asked once, its authentication sent once, and never asked again in the call.
        Assert.Single(stalling.Queries);
        Assert.Equal(2, again.Answered);
        Assert.False(again.Answers.ContainsKey(Stalling));
    }

    [Fact]
    public async Task Asks_nothing_more_of_the_relays_a_read_dropped_neither_a_page_nor_an_authentication()
    {
        // SPEC.md §13: once a read went on, the relays it dropped ask nothing more (no page, no
        // authentication), and no random bytes are drawn for them (a subscription id, a signature).
        // Of five relays, three answer once the two others were asked: the paged read goes on. Then
        // the fourth answers its first page, with an event that would page the read on, and the
        // fifth asks for authentication (CLOSED auth-required).
        await using var net = new RelayNet();
        using var wentOn = new ManualResetEventSlim();
        string[] relays = ["wss://relay-1.test", "wss://relay-2.test", "wss://relay-3.test", "wss://pages.test", "wss://asks.test"];
        var pages = net.Add("wss://pages.test", new RelayBehaviour { BeforeAnswer = _ => wentOn.Wait(TimeSpan.FromSeconds(10)) });
        pages.Store(new JsonObject().Set("id", new string('a', 64)).Set("kind", 30078).Set("created_at", 1_000_000));
        var asks = net.Add("wss://asks.test", new RelayBehaviour { RequireAuth = true, BeforeAnswer = _ => wentOn.Wait(TimeSpan.FromSeconds(10)) });
        foreach (var url in relays.Take(3))
        {
            net.Add(url, new RelayBehaviour { BeforeAnswer = _ => SpinWait.SpinUntil(() => pages.Queries.Count > 0 && asks.Queries.Count > 0, TimeSpan.FromSeconds(10)) });
        }
        var random = new CountingRandom();
        var pool = new RelayPool(net, 10_000, new RandomSource(random), () => Merchant.Now, Ct);
        try
        {
            var read = await pool.QueryRelaysAsync(relays, new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 3, paged: true, value => value);
            Assert.Equal(3, read.Answered);
            var drawn = random.Calls;
            wentOn.Set();
            // Their answers come late: a second page or an authentication would follow at once.
            await Task.Delay(1000, Ct);
            Assert.Single(pages.Queries);
            Assert.Single(asks.Queries);
            Assert.Empty(asks.Auths);
            Assert.Equal(drawn, random.Calls);
        }
        finally
        {
            wentOn.Set();
            pool.Close();
        }
    }

    [Fact]
    public async Task Signs_nor_sends_an_authentication_for_a_relay_the_read_dropped_while_it_was_about_to()
    {
        // SPEC.md §13: a relay asked for authentication, and the client is about to answer it (it
        // reads the time of its authentication event) when the read goes on, the two other relays
        // having answered. Then it signs nothing, sends nothing, draws no random bytes, and asks that
        // relay nothing more.
        await using var net = new RelayNet();
        using var authenticating = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        string[] relays = ["wss://relay-1.test", "wss://relay-2.test", "wss://asks.test"];
        foreach (var url in relays.Take(2))
        {
            net.Add(url, new RelayBehaviour { BeforeAnswer = _ => authenticating.Wait(TimeSpan.FromSeconds(10)) });
        }
        var asks = net.Add("wss://asks.test", new RelayBehaviour { RequireAuth = true });
        var random = new CountingRandom();
        var times = 0;
        long Now()
        {
            // The time of the authentication event, read while the read goes on.
            if (Interlocked.Increment(ref times) == 1)
            {
                authenticating.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
            return Merchant.Now;
        }
        var pool = new RelayPool(net, 10_000, new RandomSource(random), Now, Ct);
        try
        {
            var read = await pool.QueryRelaysAsync(relays, new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 2, paged: false, value => value);
            Assert.Equal(2, read.Answered);
            Assert.Equal(1, Volatile.Read(ref times));
            var drawn = random.Calls;
            release.Set();
            // An authentication, then the query again, would follow at once.
            await Task.Delay(1000, Ct);
            Assert.Empty(asks.Auths);
            Assert.Single(asks.Queries);
            Assert.Equal(drawn, random.Calls);
        }
        finally
        {
            release.Set();
            pool.Close();
        }
    }

    [Fact]
    public async Task Asks_nothing_more_of_a_relay_a_read_went_on_without_even_once_its_authentication_ends()
    {
        // SPEC.md §13: the relays a read drops when it goes on end their requests and ask nothing more
        // (no page, no authentication); here the third relay's authentication ends after the read went
        // on, which must neither draw a subscription id nor send the query again (checkout-node's
        // case: two relays answer 150 ms late, the third its authentication 600 ms late).
        string[] fast = ["wss://answers-1.test", "wss://answers-2.test"];
        foreach (var url in fast)
        {
            Merchant.Net.Add(url, new RelayBehaviour { QueryDelayMs = 150 });
        }
        var slow = Merchant.Net.Add("wss://authenticates-late.test", new RelayBehaviour { RequireAuth = true, AuthDelayMs = 600 });
        var random = new CountingRandom();
        var pool = new RelayPool(Merchant.Net, 2000, new RandomSource(random), () => Merchant.Now, Ct);
        try
        {
            var read = await pool.QueryRelaysAsync([.. fast, "wss://authenticates-late.test"], new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 2, paged: false, value => value);
            var drawn = random.Calls;
            Assert.Equal(2, read.Answered);
            Assert.True(slow.AuthsAnswered == 0, "the read went on before the relay answered its authentication");
            Assert.Single(slow.Queries);
            // Its authentication is answered meanwhile.
            await Task.Delay(900, Ct);
            Assert.Single(slow.Authenticated);
            Assert.Equal(1, slow.AuthsAnswered);
            Assert.Single(slow.Queries);
            Assert.Equal(drawn, random.Calls);
        }
        finally
        {
            pool.Close();
        }
    }

    [Fact]
    public async Task Asks_nothing_more_of_a_relay_that_takes_the_authentication_of_a_query_after_its_time_ran_out()
    {
        // SPEC.md §13: a query's wait for the OK of its authentication is part of its time. A relay
        // that takes the authentication after the time ran out is asked nothing more: the query
        // failed, and is not asked again then (nor is a subscription id drawn for it).
        const string Late = "wss://late.test";
        var late = Merchant.Net.Add(Late, new RelayBehaviour { RequireAuth = true, AuthDelayMs = 1500 });
        var random = new CountingRandom();
        var pool = new RelayPool(Merchant.Net, 1000, new RandomSource(random), () => Merchant.Now, Ct);
        try
        {
            var read = await pool.QueryRelaysAsync([Late], new RelayFilter { Kinds = [30078] }, TestMerchant.Bytes(7), 1, paged: false, value => value);
            Assert.Empty(read.Answers);
            var drawn = random.Calls;
            // The relay takes the authentication 500 ms later; the query again would follow at once.
            await WaitUntilAsync(() => late.AuthsAnswered > 0);
            await Task.Delay(500, Ct);
            Assert.Single(late.Authenticated);
            Assert.Single(late.Queries);
            Assert.Equal(drawn, random.Calls);
        }
        finally
        {
            pool.Close();
        }
    }

    [Fact]
    public async Task Ends_a_failed_publications_requests_none_authenticates_nor_writes_again()
    {
        // SPEC.md §13: only a publication's relays past its majority may finish their own request
        // after it; one that failed (two relays of three refused) ends the third's at once. The third
        // asks for authentication and answers it 600 ms later: a request still running would then
        // write the event again. Whether the third got the event at all depends on which came first,
        // its write or the refusals: once, or not at all (checkout-node's case).
        string[] refusing = ["wss://refuses-1.test", "wss://refuses-2.test"];
        foreach (var url in refusing)
        {
            Merchant.Net.Add(url, new RelayBehaviour { Refuse = "blocked: not here" });
        }
        var late = Merchant.Net.Add("wss://authenticates-late.test", new RelayBehaviour { RequireAuth = true, AuthDelayMs = 600 });
        var @event = Events.Sign(Merchant.Now, 30078, [["d", "a"]], "", TestMerchant.Bytes(8), RandomSource.Secure);
        var pool = new RelayPool(Merchant.Net, 2000, RandomSource.Secure, () => Merchant.Now, Ct);
        try
        {
            await Assert.ThrowsAsync<QuorumException>(() => pool.PublishToQuorumAsync([.. refusing, "wss://authenticates-late.test"], @event, TestMerchant.Bytes(7), 2));
            // Its authentication, if it was sent, is answered meanwhile.
            await Task.Delay(1500, Ct);
            Assert.True(late.Received.Count <= 1, $"the relay got the event {late.Received.Count} times");
        }
        finally
        {
            pool.Close();
        }
    }

    [Fact]
    public async Task Writes_nothing_more_to_a_relay_that_takes_the_authentication_of_a_write_after_its_time_ran_out()
    {
        // SPEC.md §13: a publication's request, its one authentication and its one write again
        // included, is bounded by the relay's timeout, even for the relays past the majority. A
        // relay that takes the authentication after the time ran out is sent nothing more.
        const string Late = "wss://late.test";
        var late = Merchant.Net.Add(Late, new RelayBehaviour { RequireAuth = true, AuthDelayMs = 1500 });
        var @event = Events.Sign(Merchant.Now, 30078, [["d", "late"]], "", TestMerchant.Bytes(8), RandomSource.Secure);
        var pool = new RelayPool(Merchant.Net, 1000, RandomSource.Secure, () => Merchant.Now, Ct);
        try
        {
            await Assert.ThrowsAsync<QuorumException>(() => pool.PublishToQuorumAsync([Late], @event, TestMerchant.Bytes(7), 1));
            // The relay takes the authentication 500 ms later; the write again would follow at once.
            await WaitUntilAsync(() => late.AuthsAnswered > 0);
            await Task.Delay(500, Ct);
            Assert.Single(late.Authenticated);
            // The write, refused for want of authentication, and never again.
            Assert.Single(late.Received);
            Assert.Empty(late.Events);
        }
        finally
        {
            pool.Close();
        }
    }

    /// <summary>A full page (100 events) of the relay <paramref name="prefix"/>, its <paramref name="page"/>th: ids never seen, older and older.</summary>
    private static IReadOnlyList<Json> FullPage(char prefix, int page) =>
        [.. Enumerable.Range(0, 100).Select(i => (Json)new JsonObject()
            .Set("id", prefix + ((page * 100) + i).ToString("x63", System.Globalization.CultureInfo.InvariantCulture))
            .Set("created_at", 1_000_000L - (page * 100) - i))];

    [Fact]
    public async Task Never_counts_a_relay_still_reading_as_one_that_answered_a_complete_read_on_every_relay()
    {
        // relay-reads.json, onEveryRelay, "one read ended, one failed, one still reading": a complete
        // read on every relay of three relays. A sends a full page late and its second page fails (its
        // read ends incomplete), B fails at once, C sends full pages one after the other. Once A and B
        // ended, a majority can no longer read completely: the read goes on, C still reading. C's
        // pages are kept, apart: it has not answered (SPEC.md §13), and fewer than a majority did.
        const string A = "wss://relay-a.test";
        const string B = "wss://relay-b.test";
        const string C = "wss://relay-c.test";
        await using var net = new RelayNet();
        net.Add(A, new RelayBehaviour
        {
            Script = (_, asked) =>
            {
                if (asked > 0)
                {
                    return null;
                }
                Thread.Sleep(600);
                return FullPage('a', 0);
            },
        });
        net.Add(B, new RelayBehaviour { Script = (_, _) => null });
        net.Add(C, new RelayBehaviour
        {
            Script = (_, asked) =>
            {
                if (asked > 0)
                {
                    Thread.Sleep(400);
                }
                return FullPage('c', asked);
            },
        });
        var pool = new RelayPool(net, 10_000, RandomSource.Secure, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Ct);
        CompleteAnswers read;
        try
        {
            read = await pool.QueryCompleteAsync([A, B, C], new RelayFilter { Kinds = [Protocol.RecordKind] }, new byte[32], RelayPool.Majority(3), value => value, everyRelay: true);
        }
        finally
        {
            pool.Close();
        }
        Assert.Equal([A], read.Answers.Keys);
        Assert.Equal(100, read.Answers[A].Count);
        Assert.True(read.Partial.ContainsKey(C), "the pages of the relay still reading were not kept");
        Assert.False(read.Answered >= RelayPool.Majority(3), $"{read.Answered} relays answered: a relay still reading was counted");
        Assert.Equal(0, read.Complete);
    }

    // The witnesses of an invoice.

    private static readonly SeenKeys Seen = Witnesses.SeenOf(TestMerchant.Bytes(2));
    private static readonly string ThisAddress = FakeChain.DepositAddress("this");
    private static readonly string Elsewhere = FakeChain.DepositAddress("elsewhere");
    private static readonly string Sale = string.Concat(Enumerable.Repeat("ab", 32));
    private const long ExpiresAt = 1_791_379_180;

    private static JsonObject WitnessOf(string of, string tx, string? sale) => Witnesses.Event(
        Seen,
        new Witness(of, FakeChain.Txid(tx), sale, 1000, [], false, sale is null ? null : ExpiresAt),
        1_791_378_400,
        RandomSource.Secure).ToJson();

    /// <summary>A record of a newer format (its content <c>#</c>) at the witness address of <paramref name="tx"/> at <paramref name="of"/>.</summary>
    private static JsonObject Newer(string of, string tx, IReadOnlyList<IReadOnlyList<string>> tags, bool sign = true)
    {
        var @event = Events.Sign(1_791_378_400, 30078, [["d", Witnesses.WitnessAddress(Seen.AddressKey, of, FakeChain.Txid(tx), Sale)], .. tags], "#", Seen.SecretKey,
            RandomSource.Secure).ToJson();
        return sign ? @event : @event.Set("sig", string.Concat(Enumerable.Repeat("00", 64)));
    }

    private static OrderWitnesses Read(params Json[] events) => Witnesses.OrderWitnessesOf(events, Seen, ThisAddress, Sale, ExpiresAt);

    [Fact]
    public void Reads_the_witnesses_of_this_read_of_the_sale_of_none_of_another_sale_at_the_address()
    {
        var witnesses = Read(WitnessOf(ThisAddress, "mine", Sale), WitnessOf(ThisAddress, "none", null), WitnessOf(ThisAddress, "another's", string.Concat(Enumerable.Repeat("cd", 32))));
        Assert.Equal([FakeChain.Txid("mine")], witnesses.Sale.Keys);
        Assert.Equal([FakeChain.Txid("none")], witnesses.None);
        Assert.Equal([FakeChain.Txid("another's")], witnesses.Others.Keys);
    }

    [Fact]
    public void Ignores_a_witness_at_another_address_a_transaction_paying_two_orders_pays_each_its_part()
    {
        var witnesses = Read(WitnessOf(Elsewhere, "batch", string.Concat(Enumerable.Repeat("cd", 32))));
        Assert.Equal((0, 0, 0), (witnesses.Sale.Count, witnesses.Others.Count, witnesses.None.Count));
    }

    [Theory]
    [InlineData("sale")]
    [InlineData("expiresAt")]
    public void Opens_no_witness_without_its_sale_or_its_end_none_being_null(string absent)
    {
        // SPEC.md §31: `sale` null for none, and `expiresAt` null for none: absent, no witness.
        var value = new JsonObject()
            .Set("version", 1)
            .Set("address", ThisAddress)
            .Set("txid", FakeChain.Txid("none"))
            .Set("sale", Json.Null)
            .Set("sats", 1000)
            .Set("inputs", new JsonArray())
            .Set("replacement", false)
            .Set("expiresAt", Json.Null);
        JsonObject Sealed(JsonObject witness) => Records.Seal(
            "integration-onchain-seen",
            witness,
            Seen.SecretKey,
            Seen.EncryptionKey,
            Witnesses.WitnessAddress(Seen.AddressKey, ThisAddress, FakeChain.Txid("none"), null),
            1_791_378_400,
            RandomSource.Secure,
            [["o", Witnesses.OrderTag(Seen.AddressKey, ThisAddress, null)], ["o", Witnesses.AddressTag(Seen.AddressKey, ThisAddress)]]).ToJson();
        var none = Witnesses.Open(Sealed(value), Seen);
        Assert.Equal((false, (string?)null), (none!.Newer, none.Witness!.Sale));
        Assert.Equal([FakeChain.Txid("none")], Read(Sealed(value)).None);
        var without = new JsonObject();
        foreach (var name in value.Names.Where(name => name != absent))
        {
            without.Set(name, value[name]!);
        }
        Assert.Null(Witnesses.Open(Sealed(without), Seen));
        Assert.Empty(Read(Sealed(without)).None);
    }

    [Fact]
    public void Keeps_a_witness_of_a_newer_format_only_with_the_reads_tags_and_the_authors_signature()
    {
        IReadOnlyList<IReadOnlyList<string>> tag = [["o", Witnesses.AddressTag(Seen.AddressKey, ThisAddress)]];
        IReadOnlyList<IReadOnlyList<string>> otherTag = [["o", Witnesses.AddressTag(Seen.AddressKey, Elsewhere)]];
        Assert.Single(Read(Newer(ThisAddress, "t", tag)).Newer);
        // Another address's, which a relay sends against the filter: of no invoice of this read.
        Assert.Empty(Read(Newer(ThisAddress, "t", otherTag)).Newer);
        // Without the seen secret's signature: nothing (SPEC.md §12), not an undecided payment.
        Assert.Empty(Read(Newer(ThisAddress, "t", tag, sign: false)).Newer);
    }
}
