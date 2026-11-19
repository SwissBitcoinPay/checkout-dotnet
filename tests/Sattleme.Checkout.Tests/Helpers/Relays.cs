using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Nostr;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>What a local relay does besides keeping events (node's test/helpers/relay.ts).</summary>
internal sealed class RelayBehaviour
{
    /// <summary>Refuses every event with this reason.</summary>
    public string? Refuse { get; set; }

    /// <summary>Refuses the events it gives a reason for (a checkout link and not a declaration…).</summary>
    public Func<JsonObject, string?>? RefuseEvent { get; set; }

    /// <summary>Accepts connections and never sends anything.</summary>
    public bool Mute { get; set; }

    /// <summary>Asks every connection to authenticate (NIP-42) before reading or writing.</summary>
    public bool RequireAuth { get; set; }

    /// <summary>Never answers an authentication (no <c>OK</c> to an <c>AUTH</c>): a relay that stalls there.</summary>
    public bool IgnoreAuth { get; set; }

    /// <summary>Answers each authentication this many milliseconds late.</summary>
    public int AuthDelayMs { get; set; }

    /// <summary>Sends at most this many events per query, the newest first (strfry: 500).</summary>
    public int? Cap { get; set; }

    /// <summary>Never answers the queries it gives true for (no event, no EOSE): a relay that stalls there, its <see cref="Script"/> too.</summary>
    public Func<Filter, bool>? MuteQuery { get; set; }

    /// <summary>Answers each query this many milliseconds late (writes at once).</summary>
    public int QueryDelayMs { get; set; }

    /// <summary>Runs before the relay answers each query, an authentication it requires included: a relay that answers when a test says.</summary>
    public Action<Filter>? BeforeAnswer { get; set; }

    /// <summary>Answers a filter without <c>limit</c> oldest first, as nostr-rs-relay does.</summary>
    public bool OldestFirstWithoutLimit { get; set; }

    /// <summary>Leaves out of its answers the events it gives true for: a hostile relay.</summary>
    public Func<JsonObject, bool>? Hide { get; set; }

    /// <summary>Hears each event the relay took, once it keeps it (another server writing meanwhile…).</summary>
    public Action<JsonObject, LocalRelay>? OnEvent { get; set; }

    /// <summary>
    /// Answers each query with what it gives instead of what the relay keeps: its values as they are
    /// (anything, an invalid event too), then EOSE; null fails the query (CLOSED). Given the query's
    /// filter and how many queries the relay was asked before it: the pages of relay-reads.json.
    /// </summary>
    public Func<Filter, int, IReadOnlyList<Json>?>? Script { get; set; }
}

/// <summary>A NIP-01 filter a client asked, as the relay read it.</summary>
internal sealed class Filter(JsonObject json)
{
    public JsonObject Json { get; } = json;

    public IReadOnlyList<string>? Ids => Strings("ids");

    public IReadOnlyList<double>? Kinds => Json["kinds"] is JsonArray array ? [.. array.Items.Select(item => JsonRead.Number(item) ?? double.NaN)] : null;

    public IReadOnlyList<string>? Authors => Strings("authors");

    public IReadOnlyList<string>? D => Strings("#d");

    public IReadOnlyList<string>? O => Strings("#o");

    public long? Since => JsonRead.SafeInteger(Json["since"]);

    public long? Until => JsonRead.SafeInteger(Json["until"]);

    public long? Limit => JsonRead.SafeInteger(Json["limit"]);

    private IReadOnlyList<string>? Strings(string name) =>
        Json[name] is JsonArray array ? [.. array.Items.Select(item => JsonRead.String(item) ?? "")] : null;
}

/// <summary>
/// A local Nostr relay for tests (NIP-01, NIP-42), on a free port of 127.0.0.1: it keeps the newest
/// event of each address, as strfry does, and can refuse writes, ask for authentication, cap its
/// answers or never answer at all (node's test/helpers/relay.ts). The package reaches it under a
/// <c>wss://</c> name (the only relays a key or a channel may name) through <see cref="RelayNet"/>.
/// </summary>
internal sealed class LocalRelay
{
    private readonly object _gate = new();
    private readonly List<Json> _events = [];
    private readonly List<JsonObject> _received = [];
    private readonly List<Filter> _queries = [];
    private readonly List<string> _authenticated = [];
    private readonly List<JsonArray> _auths = [];
    private int _authsAnswered;
    private readonly List<string> _subscriptions = [];
    private readonly List<string> _closedSubscriptions = [];

    internal LocalRelay(RelayBehaviour behaviour)
    {
        Behaviour = behaviour;
        Server = new WsServer(ConnectAsync);
    }

    public WsServer Server { get; }

    public RelayBehaviour Behaviour { get; set; }

    public int Port => Server.Port;

    /// <summary>What it keeps, in order.</summary>
    public IReadOnlyList<Json> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    /// <summary>Every valid event a client sent, accepted or not.</summary>
    public IReadOnlyList<JsonObject> Received
    {
        get
        {
            lock (_gate)
            {
                return [.. _received];
            }
        }
    }

    /// <summary>Every filter a client asked.</summary>
    public IReadOnlyList<Filter> Queries
    {
        get
        {
            lock (_gate)
            {
                return [.. _queries];
            }
        }
    }

    /// <summary>The public keys that authenticated.</summary>
    public IReadOnlyList<string> Authenticated
    {
        get
        {
            lock (_gate)
            {
                return [.. _authenticated];
            }
        }
    }

    /// <summary>Every authentication a client sent (NIP-42 AUTH), valid or not, as it came.</summary>
    public IReadOnlyList<JsonArray> Auths
    {
        get
        {
            lock (_gate)
            {
                return [.. _auths];
            }
        }
    }

    /// <summary>How many authentications it answered (its <c>OK</c> sent, late ones included).</summary>
    public int AuthsAnswered => Volatile.Read(ref _authsAnswered);

    /// <summary>Subscriptions a client opened (NIP-01 REQ), in order.</summary>
    public IReadOnlyList<string> Subscriptions
    {
        get
        {
            lock (_gate)
            {
                return [.. _subscriptions];
            }
        }
    }

    /// <summary>Subscriptions a client closed (NIP-01 CLOSE).</summary>
    public IReadOnlyList<string> ClosedSubscriptions
    {
        get
        {
            lock (_gate)
            {
                return [.. _closedSubscriptions];
            }
        }
    }

    /// <summary>Stores <paramref name="value"/> as it is (an invalid event too: a relay is never trusted).</summary>
    public void Store(Json value)
    {
        lock (_gate)
        {
            _events.Add(value);
        }
    }

    /// <summary>Stores an event the package made.</summary>
    internal void Store(NostrEvent value) => Store(value.ToJson());

    /// <summary>Takes <paramref name="value"/> as a client's write: the newest of its address is kept.</summary>
    public void Take(JsonObject value)
    {
        lock (_gate)
        {
            Keep(value);
        }
    }

    /// <summary>Drops every event it keeps.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
        }
    }

    /// <summary>Drops the events <paramref name="match"/> gives true for.</summary>
    public void RemoveWhere(Func<Json, bool> match)
    {
        lock (_gate)
        {
            _events.RemoveAll(value => match(value));
        }
    }

    private async Task ConnectAsync(WsConnection socket)
    {
        var challenge = Guid.NewGuid().ToString();
        string? authed = null;
        Task Send(JsonArray message) => socket.SendAsync(message.Write());
        if (Behaviour.RequireAuth && !Behaviour.Mute)
        {
            await Send(new JsonArray().Add(Json.Of("AUTH")).Add(Json.Of(challenge)));
        }
        await socket.ReadAllAsync(async text =>
        {
            if (Behaviour.Mute || Json.Parse(text) is not JsonArray message || message.Count == 0)
            {
                return;
            }
            var type = JsonRead.String(message[0]);
            var rest = message.Items.Skip(1).ToList();
            if (type == "AUTH")
            {
                lock (_gate)
                {
                    _auths.Add(message);
                }
                if (Behaviour.IgnoreAuth)
                {
                    return;
                }
                var auth = rest.FirstOrDefault();
                var valid = Internal.Nostr.Events.Valid(auth);
                var ok = valid is not null && valid.Kind == 22242
                    && valid.Tags.Any(tag => tag.Count > 1 && tag[0] == "challenge" && tag[1] == challenge);
                if (ok)
                {
                    authed = valid!.Pubkey;
                    lock (_gate)
                    {
                        _authenticated.Add(valid.Pubkey);
                    }
                }
                var id = auth is JsonObject authObject ? authObject["id"] ?? Json.Null : Json.Null;
                async Task AcceptAsync()
                {
                    if (!socket.IsOpen)
                    {
                        return;
                    }
                    await Send(new JsonArray().Add(Json.Of("OK")).Add(id).Add(Json.Of(ok)).Add(Json.Of(ok ? "" : "invalid: bad auth")));
                    Interlocked.Increment(ref _authsAnswered);
                }
                if (Behaviour.AuthDelayMs > 0)
                {
                    var delay = Behaviour.AuthDelayMs;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(delay);
                        await AcceptAsync();
                    });
                }
                else
                {
                    await AcceptAsync();
                }
            }
            else if (type == "EVENT")
            {
                var value = rest.FirstOrDefault();
                var valid = Internal.Nostr.Events.Valid(value);
                var obj = value as JsonObject;
                var id = obj?["id"] ?? Json.Null;
                var pubkey = JsonRead.String(obj?["pubkey"]);
                if (valid is not null)
                {
                    lock (_gate)
                    {
                        _received.Add(obj!);
                    }
                }
                string? refusal;
                if (valid?.Kind == 22242)
                {
                    // An authentication goes in an AUTH (NIP-42), never in an EVENT: refused, kept by
                    // no one, and it authenticates no one (SPEC.md §13).
                    await Send(Ok(id, false, "invalid: an authentication is sent as AUTH, never as EVENT"));
                }
                else if (Behaviour.RequireAuth && authed != pubkey)
                {
                    await Send(Ok(id, false, "auth-required: sign in first"));
                }
                else if (Behaviour.Refuse is { } refuse)
                {
                    await Send(Ok(id, false, refuse));
                }
                else if (valid is not null && (refusal = Behaviour.RefuseEvent?.Invoke(obj!)) is not null)
                {
                    await Send(Ok(id, false, refusal));
                }
                else if (valid is null)
                {
                    await Send(Ok(id, false, "invalid: bad event"));
                }
                else
                {
                    lock (_gate)
                    {
                        Keep(obj!);
                    }
                    Behaviour.OnEvent?.Invoke(obj!, this);
                    await Send(Ok(id, true, ""));
                }
            }
            else if (type == "REQ")
            {
                var subscription = rest.Count > 0 ? rest[0] : Json.Null;
                var filters = rest.Skip(1).Select(filter => new Filter(filter as JsonObject ?? new JsonObject())).ToList();
                int askedBefore;
                lock (_gate)
                {
                    askedBefore = _queries.Count;
                    _queries.AddRange(filters);
                    _subscriptions.Add(JsonRead.String(subscription) ?? subscription.Write());
                }
                Behaviour.BeforeAnswer?.Invoke(filters.Count > 0 ? filters[0] : new Filter(new JsonObject()));
                if (Behaviour.RequireAuth && authed is null)
                {
                    await Send(new JsonArray().Add(Json.Of("CLOSED")).Add(subscription).Add(Json.Of("auth-required: sign in first")));
                    return;
                }
                if (filters.Any(filter => Behaviour.MuteQuery?.Invoke(filter) ?? false))
                {
                    return;
                }
                if (Behaviour.Script is { } script)
                {
                    if (script(filters.Count > 0 ? filters[0] : new Filter(new JsonObject()), askedBefore) is not { } scripted)
                    {
                        await Send(new JsonArray().Add(Json.Of("CLOSED")).Add(subscription).Add(Json.Of("error: this page fails")));
                        return;
                    }
                    foreach (var value in scripted)
                    {
                        await Send(new JsonArray().Add(Json.Of("EVENT")).Add(subscription).Add(value));
                    }
                    await Send(new JsonArray().Add(Json.Of("EOSE")).Add(subscription));
                    return;
                }
                async Task AnswerAsync()
                {
                    if (!socket.IsOpen)
                    {
                        return;
                    }
                    foreach (var found in Match(filters))
                    {
                        await Send(new JsonArray().Add(Json.Of("EVENT")).Add(subscription).Add(found));
                    }
                    await Send(new JsonArray().Add(Json.Of("EOSE")).Add(subscription));
                }
                if (Behaviour.QueryDelayMs > 0)
                {
                    var delay = Behaviour.QueryDelayMs;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(delay);
                        await AnswerAsync();
                    });
                }
                else
                {
                    await AnswerAsync();
                }
            }
            else if (type == "CLOSE")
            {
                lock (_gate)
                {
                    _closedSubscriptions.Add(rest.Count > 0 ? JsonRead.String(rest[0]) ?? rest[0].Write() : "");
                }
            }
        });
    }

    private static JsonArray Ok(Json id, bool accepted, string reason) =>
        new JsonArray().Add(Json.Of("OK")).Add(id).Add(Json.Of(accepted)).Add(Json.Of(reason));

    private static string DOf(JsonObject value) =>
        value["tags"] is JsonArray tags
            ? tags.Items.OfType<JsonArray>().FirstOrDefault(tag => tag.Count > 0 && JsonRead.String(tag[0]) == "d") is { Count: > 1 } tag
                ? JsonRead.String(tag[1]) ?? ""
                : ""
            : "";

    /// <summary>Keeps the newest event of an address (kind 30000–39999), as relays do (NIP-01).</summary>
    private void Keep(JsonObject value)
    {
        var kind = JsonRead.Number(value["kind"]) ?? -1;
        if (kind is >= 30000 and < 40000)
        {
            var d = DOf(value);
            var pubkey = JsonRead.String(value["pubkey"]);
            var index = _events.FindIndex(other => other is JsonObject o
                && JsonRead.Number(o["kind"]) == kind && JsonRead.String(o["pubkey"]) == pubkey && DOf(o) == d);
            if (index >= 0)
            {
                var old = (JsonObject)_events[index];
                var oldCreatedAt = JsonRead.Number(old["created_at"]) ?? 0;
                var createdAt = JsonRead.Number(value["created_at"]) ?? 0;
                // The newest kept; of one second, the lowest id (NIP-01).
                if (oldCreatedAt > createdAt
                    || (oldCreatedAt == createdAt && string.CompareOrdinal(JsonRead.String(old["id"]), JsonRead.String(value["id"])) <= 0))
                {
                    return;
                }
                _events.RemoveAt(index);
            }
        }
        _events.Add(value);
    }

    private List<Json> Match(IReadOnlyList<Filter> filters)
    {
        List<Json> events;
        lock (_gate)
        {
            events = [.. _events];
        }
        var found = events.Where(value =>
        {
            var obj = value as JsonObject;
            if (obj is not null && Behaviour.Hide?.Invoke(obj) == true)
            {
                return false;
            }
            return filters.Any(filter => Matches(filter, obj));
        }).ToList();
        found = [.. found
            .OrderByDescending(value => JsonRead.Number((value as JsonObject)?["created_at"]) ?? 0)
            .ThenBy(value => JsonRead.String((value as JsonObject)?["id"]) ?? (value as JsonObject)?["id"]?.Write() ?? "", StringComparer.Ordinal)];
        if (Behaviour.OldestFirstWithoutLimit && filters.All(filter => filter.Limit is null))
        {
            found.Reverse();
        }
        var limit = filters.Select(filter => filter.Limit ?? long.MaxValue).DefaultIfEmpty(long.MaxValue).Min();
        if (Behaviour.Cap is { } cap)
        {
            limit = Math.Min(limit, cap);
        }
        return [.. found.Take((int)Math.Min(limit, int.MaxValue))];
    }

    private static bool Matches(Filter filter, JsonObject? value)
    {
        var id = JsonRead.String(value?["id"]);
        var kind = JsonRead.Number(value?["kind"]);
        var pubkey = JsonRead.String(value?["pubkey"]);
        var createdAt = JsonRead.Number(value?["created_at"]) ?? 0;
        if (filter.Ids is { } ids && (id is null || !ids.Contains(id)))
        {
            return false;
        }
        if (filter.Kinds is { } kinds && (kind is null || !kinds.Contains(kind.Value)))
        {
            return false;
        }
        if (filter.Authors is { } authors && (pubkey is null || !authors.Contains(pubkey)))
        {
            return false;
        }
        foreach (var (name, values) in new[] { ("d", filter.D), ("o", filter.O) })
        {
            if (values is null)
            {
                continue;
            }
            var tags = value?["tags"] as JsonArray;
            var has = tags?.Items.OfType<JsonArray>().Any(tag =>
                tag.Count > 1 && JsonRead.String(tag[0]) == name && JsonRead.String(tag[1]) is { } content && values.Contains(content)) ?? false;
            if (!has)
            {
                return false;
            }
        }
        if (filter.Since is { } since && createdAt < since)
        {
            return false;
        }
        if (filter.Until is { } until && createdAt > until)
        {
            return false;
        }
        return true;
    }
}

/// <summary>
/// The relays of a test, by their <c>wss://</c> name, and the WebSocket factory the package gets:
/// <c>wss://name</c> goes to the local server of that name (node's RelayNet). The handshake is the
/// package's own (<see cref="ClientWebSocketFactory"/>: its User-Agent, no redirect followed, no
/// compression offered), over plain ws:// to 127.0.0.1, the system's proxy left out.
/// </summary>
internal sealed class RelayNet : IWebSocketFactory, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LocalRelay> _relays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WsServer> _servers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _connections = new(StringComparer.Ordinal);
    private readonly List<WsServer> _all = [];

    /// <summary>Names that refuse connections (nothing listens).</summary>
    public HashSet<string> Down { get; } = new(StringComparer.Ordinal);

    /// <summary>How many connections each name got.</summary>
    public int ConnectionsOf(string url)
    {
        lock (_gate)
        {
            return _connections.GetValueOrDefault(url);
        }
    }

    /// <summary>Every name a connection was asked for, with its count.</summary>
    public IReadOnlyDictionary<string, int> Connections
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, int>(_connections, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Starts a relay reached at <paramref name="url"/>.</summary>
    public LocalRelay Add(string url, RelayBehaviour? behaviour = null)
    {
        var relay = new LocalRelay(behaviour ?? new RelayBehaviour());
        lock (_gate)
        {
            _relays[url] = relay;
            _all.Add(relay.Server);
        }
        return relay;
    }

    /// <summary>A plain WebSocket server reached at <paramref name="url"/>: the test answers its clients itself.</summary>
    public WsServer AddServer(string url, Func<WsConnection, Task> onConnection)
    {
        var server = new WsServer(onConnection);
        lock (_gate)
        {
            _servers[url] = server;
            _all.Add(server);
        }
        return server;
    }

    /// <summary>A name whose server takes the TCP connection and never answers the WebSocket handshake.</summary>
    public WsServer AddBlackHole(string url) => AddServer(url, _ => Task.CompletedTask).WithBlackHole();

    /// <summary>Stops the relay of <paramref name="url"/>: its name refuses connections from now on.</summary>
    public async Task RemoveAsync(string url)
    {
        LocalRelay relay;
        lock (_gate)
        {
            relay = _relays[url];
            _relays.Remove(url);
        }
        await relay.Server.DisposeAsync();
    }

    public LocalRelay Get(string url)
    {
        lock (_gate)
        {
            return _relays.TryGetValue(url, out var relay) ? relay : throw new InvalidOperationException($"No relay {url}");
        }
    }

    public bool Has(string url)
    {
        lock (_gate)
        {
            return _relays.ContainsKey(url);
        }
    }

    /// <summary>The server reached at <paramref name="url"/>: a relay's or a plain one.</summary>
    public WsServer? ServerOf(string url)
    {
        lock (_gate)
        {
            return _relays.TryGetValue(url, out var relay) ? relay.Server : _servers.GetValueOrDefault(url);
        }
    }

    public async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var url = uri.OriginalString;
        int? port;
        lock (_gate)
        {
            _connections[url] = _connections.GetValueOrDefault(url) + 1;
            port = Down.Contains(url) ? null : _relays.TryGetValue(url, out var relay) ? relay.Port : _servers.GetValueOrDefault(url)?.Port;
        }
        var socket = ClientWebSocketFactory.Create();
        try
        {
            // A port nothing listens on (9 is "discard", closed here): connection refused.
            await ClientWebSocketFactory.ConnectAsync(socket, new Uri($"ws://127.0.0.1:{port ?? 9}/"), Handshakes, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The package's handshake settings (no redirect, no cookies), the system's proxy left out: these are local servers.</summary>
    private static readonly System.Net.Http.HttpMessageInvoker Handshakes = ClientWebSocketFactory.NewHandshakeInvoker(useProxy: false);

    public async ValueTask DisposeAsync()
    {
        WsServer[] all;
        lock (_gate)
        {
            all = [.. _all];
        }
        foreach (var server in all)
        {
            await server.DisposeAsync();
        }
    }
}

internal static class WsServerExtensions
{
    public static WsServer WithBlackHole(this WsServer server)
    {
        server.BlackHole = true;
        return server;
    }
}
