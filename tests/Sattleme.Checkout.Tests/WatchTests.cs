using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Onchain;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// The explorer's WebSocket while WaitForPaymentAsync waits (SPEC.md §31, "Waiting for an on-chain
/// payment"; node's test/watch.test.ts): a lost socket connects again after 1 s, doubled at each
/// failure up to 30 s, a connection lost before it received a message being a failure. Each
/// connection starts a full check: an explorer that takes and drops every connection must not get
/// one every second. The delays the watcher asks are recorded, never waited for.
/// </summary>
public sealed class WatchTests
{
    private static readonly string Address = FakeChain.DepositAddress("watched");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Watches <see cref="Address"/> on an explorer that answers its <c>n</c>th connection as
    /// <paramref name="answer"/> says (a message, or none) once it was told what to track, then drops
    /// it; until the watcher asked <paramref name="count"/> delays: those delays, and how many checks
    /// it started (one at each connection, one at each message about the address or a block).
    /// </summary>
    private static async Task<(List<int> Delays, int Checks, int Connections)> WatchAsync(int count, Func<int, string?> answer)
    {
        await using var net = new RelayNet();
        var connections = 0;
        net.AddServer(Protocol.MempoolWebSocketUrl, async connection =>
        {
            var n = Interlocked.Increment(ref connections);
            await connection.ReadAllAsync(async text =>
            {
                if (Json.Parse(text) is JsonObject message && message.Has("track-address"))
                {
                    if (answer(n) is { } said)
                    {
                        await connection.SendAsync(said);
                        // Received before the connection drops.
                        await Task.Delay(100);
                    }
                    connection.Terminate();
                }
            });
        });
        var delays = new List<int>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        Task Wait(int milliseconds, CancellationToken cancellationToken)
        {
            lock (delays)
            {
                delays.Add(milliseconds);
                if (delays.Count < count)
                {
                    return Task.CompletedTask;
                }
            }
            asked.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
        var explorer = new CallExplorer(null, new NodeFailures(), () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using (var watcher = AddressWatcher.Start(net, explorer, Address, () => Interlocked.Increment(ref checks), 10_000, Wait))
        {
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            watcher.Dispose();
            await watcher.Running.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        lock (delays)
        {
            return ([.. delays], Volatile.Read(ref checks), Volatile.Read(ref connections));
        }
    }

    [Fact]
    public async Task Waits_longer_at_each_connection_dropped_before_a_message_1_s_doubled_up_to_30_s()
    {
        var (delays, checks, connections) = await WatchAsync(7, _ => null);
        Assert.Equal([1000, 2000, 4000, 8000, 16_000, 30_000, 30_000], delays);
        // One check per connection: seven in some 91 s, never one a second.
        Assert.Equal(7, connections);
        Assert.Equal(7, checks);
    }

    [Fact]
    public async Task Waits_1_s_again_once_a_connection_received_a_message()
    {
        // The third connection gets a message (a new block) before it is dropped.
        var (delays, checks, connections) = await WatchAsync(4, n => n == 3 ? new JsonObject().Set("block", new JsonObject().Set("height", 970_001)).Write() : null);
        Assert.Equal([1000, 2000, 1000, 2000], delays);
        Assert.Equal(4, connections);
        // At each connection, and at the block.
        Assert.Equal(5, checks);
    }

    // The merchant's Bitcoin node (SPEC.md §31): each connection tries the explorer's sources in
    // order, the next one at once when one fails or is lost before any message.

    private const string Node = "http://192.168.1.10:3006";
    private const string NodeWebSocket = "ws://192.168.1.10:3006/api/v1/ws";

    /// <summary>A WebSocket of an explorer that answers each connection's <c>track-address</c> with a block, then keeps it open (or drops it, <paramref name="drop"/>).</summary>
    private static void Serve(RelayNet net, string url, bool drop = false) =>
        net.AddServer(url, async connection =>
            await connection.ReadAllAsync(async text =>
            {
                if (Json.Parse(text) is JsonObject message && message.Has("track-address"))
                {
                    if (drop)
                    {
                        connection.Terminate();
                        return;
                    }
                    await connection.SendAsync(new JsonObject().Set("block", new JsonObject().Set("height", 970_001)).Write());
                }
            }));

    /// <summary>
    /// Watches <see cref="Address"/> with <paramref name="explorer"/> until <paramref name="done"/>
    /// holds (10 s at most), the delays it asks recorded and never waited for (but the
    /// <paramref name="count"/>th, which waits until it stops): those delays and how many checks it started.
    /// </summary>
    private static async Task<(List<int> Delays, int Checks)> WatchUntilAsync(RelayNet net, CallExplorer explorer, Func<List<int>, int, bool> done, int count = 100)
    {
        var delays = new List<int>();
        var checks = 0;
        Task Wait(int milliseconds, CancellationToken cancellationToken)
        {
            lock (delays)
            {
                delays.Add(milliseconds);
                return delays.Count < count ? Task.CompletedTask : Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
        using (var watcher = AddressWatcher.Start(net, explorer, Address, () => Interlocked.Increment(ref checks), 10_000, Wait))
        {
            await MerchantTest.WaitUntilAsync(() =>
            {
                lock (delays)
                {
                    return done(delays, Volatile.Read(ref checks));
                }
            });
            watcher.Dispose();
            await watcher.Running.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        lock (delays)
        {
            return ([.. delays], Volatile.Read(ref checks));
        }
    }

    private static CallExplorer ExplorerOf(NodeFallback fallback, NodeFailures failures) =>
        new(new BitcoinNode(Node, fallback, false), failures, () => 1_791_378_000_000);

    [Fact]
    public async Task Watches_the_nodes_websocket_never_mempool_spaces_while_it_answers()
    {
        await using var net = new RelayNet();
        Serve(net, NodeWebSocket);
        Serve(net, Protocol.MempoolWebSocketUrl);
        var failures = new NodeFailures();
        var (delays, checks) = await WatchUntilAsync(net, ExplorerOf(NodeFallback.Mempool, failures), (_, checks) => checks >= 2);
        Assert.Empty(delays);
        Assert.Equal(2, checks);
        Assert.Equal(1, net.ConnectionsOf(NodeWebSocket));
        Assert.Equal(0, net.ConnectionsOf(Protocol.MempoolWebSocketUrl));
        Assert.Null(failures.FailedAt(Node));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Goes_to_mempool_spaces_websocket_at_once_when_the_nodes_fails_or_is_lost_before_a_message(bool lost)
    {
        await using var net = new RelayNet();
        if (lost)
        {
            Serve(net, NodeWebSocket, drop: true);
        }
        Serve(net, Protocol.MempoolWebSocketUrl);
        var failures = new NodeFailures();
        var (delays, _) = await WatchUntilAsync(net, ExplorerOf(NodeFallback.Mempool, failures), (_, _) => net.ConnectionsOf(Protocol.MempoolWebSocketUrl) == 1);
        // At once: no delay before mempool.space's; the node failed for the call's 60 s.
        Assert.Empty(delays);
        Assert.Equal(1, net.ConnectionsOf(NodeWebSocket));
        Assert.Equal(1_791_378_000_000, failures.FailedAt(Node));
    }

    [Fact]
    public async Task Tries_mempool_spaces_websocket_first_when_the_node_failed_less_than_60_s_ago()
    {
        await using var net = new RelayNet();
        Serve(net, NodeWebSocket);
        Serve(net, Protocol.MempoolWebSocketUrl);
        var failures = new NodeFailures();
        failures.Failed(Node, 1_791_378_000_000 - 59_999);
        await WatchUntilAsync(net, ExplorerOf(NodeFallback.Mempool, failures), (_, checks) => checks >= 2);
        Assert.Equal(0, net.ConnectionsOf(NodeWebSocket));
        Assert.Equal(1, net.ConnectionsOf(Protocol.MempoolWebSocketUrl));
    }

    [Fact]
    public async Task With_fallback_none_watches_the_nodes_websocket_alone_connected_again_1_s_doubled()
    {
        await using var net = new RelayNet();
        // The node's refuses every connection; mempool.space's would answer.
        Serve(net, Protocol.MempoolWebSocketUrl);
        var (delays, checks) = await WatchUntilAsync(net, ExplorerOf(NodeFallback.None, new NodeFailures()), (delays, _) => delays.Count == 4, count: 4);
        Assert.Equal([1000, 2000, 4000, 8000], delays);
        Assert.Equal(4, net.ConnectionsOf(NodeWebSocket));
        Assert.Equal(0, net.ConnectionsOf(Protocol.MempoolWebSocketUrl));
        Assert.Equal(0, checks);
    }

    [Fact]
    public async Task Waits_after_both_failed_the_delay_following_mempool_spaces_failure()
    {
        await using var net = new RelayNet();
        // Neither listens: each connection tries the node, then mempool.space at once, then waits.
        var (delays, _) = await WatchUntilAsync(net, ExplorerOf(NodeFallback.Mempool, new NodeFailures()), (delays, _) => delays.Count == 3, count: 3);
        Assert.Equal([1000, 2000, 4000], delays);
        // The node failed at the first connection: asked after mempool.space at the next ones (the clock stands).
        Assert.Equal(3, net.ConnectionsOf(Protocol.MempoolWebSocketUrl));
        Assert.Equal(3, net.ConnectionsOf(NodeWebSocket));
    }
}

