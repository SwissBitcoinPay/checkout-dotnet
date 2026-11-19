using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>What a fake answers: a status, and JSON (an object written as System.Text.Json writes it, or JSON text) or plain text, or raw bytes.</summary>
internal sealed record Answer(int Status = 200, string? Text = null, byte[]? Bytes = null, IReadOnlyDictionary<string, string>? Headers = null)
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary><paramref name="value"/> as JSON (anonymous objects and dictionaries keep their names).</summary>
    public static Answer Json(object? value, int status = 200) => new(status, JsonSerializer.Serialize(value, Options));

    /// <summary>JSON text as it is.</summary>
    public static Answer Raw(string json, int status = 200) => new(status, json);
}

/// <summary>A request the fake received: its URL and its headers.</summary>
internal sealed record Call(Uri Url, IReadOnlyDictionary<string, string> Headers)
{
    public string? Query(string name)
    {
        var query = Url.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var key = Uri.UnescapeDataString((equals < 0 ? pair : pair[..equals]).Replace('+', ' '));
            if (key == name)
            {
                return Uri.UnescapeDataString((equals < 0 ? "" : pair[(equals + 1)..]).Replace('+', ' '));
            }
        }
        return null;
    }

    /// <summary>Every query parameter, by name, as a WHATWG URLSearchParams reads them.</summary>
    public IReadOnlyDictionary<string, string> QueryParameters()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var key = Uri.UnescapeDataString((equals < 0 ? pair : pair[..equals]).Replace('+', ' '));
            parameters[key] = Uri.UnescapeDataString((equals < 0 ? "" : pair[(equals + 1)..]).Replace('+', ' '));
        }
        return parameters;
    }
}

/// <summary>
/// An HTTP handler for tests (node's fakeFetch): each URL goes to the route, which answers, or
/// throws (no answer: the request fails as a connection that failed). Records every request.
/// </summary>
internal sealed class FakeHttp(Func<Uri, Task<Answer>> route) : HttpMessageHandler
{
    private readonly List<Call> _calls = [];

    public FakeHttp(Func<Uri, Answer> route)
        : this(url => Task.FromResult(route(url)))
    {
    }

    public IReadOnlyList<Call> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = request.RequestUri!;
        var headers = request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
        lock (_calls)
        {
            _calls.Add(new Call(url, headers));
        }
        cancellationToken.ThrowIfCancellationRequested();
        Answer answer;
        try
        {
            answer = await route(url).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new HttpRequestException($"fetch failed: {url}", error);
        }
        var response = new HttpResponseMessage((HttpStatusCode)answer.Status)
        {
            RequestMessage = request,
            Content = answer.Bytes is { } bytes ? new ByteArrayContent(bytes) : new StringContent(answer.Text ?? "", Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in answer.Headers ?? new Dictionary<string, string>())
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }
        return response;
    }
}
