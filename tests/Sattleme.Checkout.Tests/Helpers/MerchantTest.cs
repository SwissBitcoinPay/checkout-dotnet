using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Xunit;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>
/// The setup of node's integration tests (<c>beforeEach</c>/<c>afterEach</c>): a merchant whose key's
/// three relays run in this process, its channel published on them at 100 naming them, and a
/// client of it (its HTTP, its relays, its clock; a relay timeout of 5 s). Each test gets its own.
/// </summary>
public abstract class MerchantTest : IAsyncLifetime
{
    private protected TestMerchant Merchant { get; set; } = new();

    /// <summary>The test's cancellation: xUnit's, cancelled when the run is.</summary>
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The merchant's relays, its channel at 100 naming them.</summary>
    public virtual ValueTask InitializeAsync()
    {
        Merchant.Start();
        Merchant.PublishChannel(Merchant.ChannelValue(100, new Dictionary<string, object?> { ["relays"] = Merchant.KeyRelays }), 100);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await Merchant.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Replaces the merchant (node's <c>merchant.stop()</c>, then a new one).</summary>
    private protected async Task<TestMerchant> NewMerchantAsync(TestMerchant merchant)
    {
        await Merchant.DisposeAsync();
        Merchant = merchant;
        return merchant;
    }

    /// <summary>A client of the merchant, <paramref name="change"/> changing its options.</summary>
    private protected SattlemeClient Client(Func<ClientSetup, ClientSetup>? change = null) =>
        (change is null ? Merchant.Setup() : change(Merchant.Setup())).Build();

    /// <summary>Every event of kind 30078 the key's relays received (declarations, leases, links…).</summary>
    private protected List<JsonObject> Declarations() =>
        [.. Merchant.KeyRelays.SelectMany(url => Merchant.Net.Get(url).Received.Where(e => JsonRead.IsNumber(e["kind"], 30078)))];

    /// <summary>
    /// The events of kind 30078 the key's relays received, once there are <paramref name="count"/>
    /// (10 s at most): a write goes on to the relays past the majority after the call returned.
    /// </summary>
    private protected async Task<List<JsonObject>> DeclarationsAsync(int count)
    {
        await WaitUntilAsync(() => Declarations().Count >= count);
        return Declarations();
    }

    /// <summary>
    /// Waits for <paramref name="condition"/>, which comes (a write to the relays past the majority,
    /// a connection closed): up to <paramref name="milliseconds"/>, 10 s by default, time enough on a
    /// busy machine; at once when it holds.
    /// </summary>
    internal static async Task WaitUntilAsync(Func<bool> condition, int milliseconds = 10_000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < milliseconds)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A custom rate source that gives <paramref name="price"/>.</summary>
    private protected static RateSource Price(string price) => RateSource.Custom((_, _) => Task.FromResult<RateQuote>(price));

    /// <summary>What <paramref name="call"/> throws, as <typeparamref name="T"/>.</summary>
    private protected static async Task<T> Fails<T>(Func<Task> call)
        where T : Exception => await Assert.ThrowsAsync<T>(call);
}

/// <summary>
/// A reaction of the relays to an event, run once, by the first relay that takes the event, while
/// every other relay that takes it waits: so that no relay acknowledges the event before the
/// reaction is everywhere, as in node's tests, where a relay's handler runs before anything else.
/// </summary>
internal sealed class Once
{
    private readonly object _gate = new();
    private bool _done;

    public bool Done
    {
        get
        {
            lock (_gate)
            {
                return _done;
            }
        }
    }

    /// <summary>Runs <paramref name="action"/> unless it ran; returns once it has run.</summary>
    public void Run(Action action)
    {
        lock (_gate)
        {
            if (_done)
            {
                return;
            }
            _done = true;
            action();
        }
    }
}
