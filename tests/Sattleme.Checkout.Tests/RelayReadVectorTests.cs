using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Sattleme.Checkout.Tests.Helpers;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// relay-reads.json's reads on every relay (<c>onEveryRelay</c>) end to end (PORTING.md, step 5):
/// a complete read on every relay, and one that is not complete, through the package's relay pool,
/// against local relays that do what each case says, so that the pool itself tells apart a relay
/// still reading, one whose read failed and one whose read ended. (OnchainVectorTests runs the cases
/// through the read the pool runs.)
/// </summary>
public sealed class RelayReadVectorTests
{
    /// <summary>The relay timeout of these reads: the wait after a majority read completely.</summary>
    private const int TimeoutMs = 3000;

    /// <summary>When a relay whose read ends answers: a moment late, the read meanwhile undecided.</summary>
    private const int EndsAfterMs = 400;

    private static IReadOnlyList<Json> Page(int relay, int count) =>
        [.. Enumerable.Range(0, count).Select(i => (Json)new JsonObject()
            .Set("id", relay.ToString("x2", System.Globalization.CultureInfo.InvariantCulture) + i.ToString("x62", System.Globalization.CultureInfo.InvariantCulture))
            .Set("created_at", 1_000_000L - i))];

    /// <summary>
    /// A local relay doing what <paramref name="state"/> says: its read ends complete (a page of one
    /// event), incomplete (a page of 101: it ignored the limit) or failed (CLOSED), each a moment
    /// late; or it is still reading: its page never comes. A read cannot go on while a relay still
    /// reading leaves a majority undecided: it then waits until that relay's page runs out of time,
    /// and the relay failed, which answers no more than reading does (a page that fails after the
    /// first would end its read incomplete: answered).
    /// </summary>
    private static RelayBehaviour Doing(string state, int relay) => state == "reading"
        ? new RelayBehaviour { MuteQuery = _ => true }
        : new RelayBehaviour
        {
            Script = (_, _) =>
            {
                Thread.Sleep(EndsAfterMs);
                return state switch
                {
                    "complete" => Page(relay, 1),
                    "incomplete" => Page(relay, Protocol.CompleteReadLimit + 1),
                    _ => null,
                };
            },
        };

    public static TheoryData<int, string> ReadsOnEveryRelay => Vectors.Cases("vectors/relay-reads.json", "onEveryRelay");

    [Theory]
    [MemberData(nameof(ReadsOnEveryRelay))]
    public async Task Reads_on_every_relay_end_to_end(int index, string name)
    {
        var vector = Vectors.Case("vectors/relay-reads.json", index, "onEveryRelay");
        var states = vector.Strings("relays");
        await using var net = new RelayNet();
        var relays = states.Select((state, i) =>
        {
            var url = $"wss://relay-{i}.test";
            net.Add(url, Doing(state, i));
            return url;
        }).ToList();
        var needed = RelayPool.Majority(relays.Count);
        var expected = vector.O("expected");
        // A complete read, and at once a read that is not one (the witnesses read again), whose
        // relays' reads end one way only: of it, only whether a majority answered counts.
        var reads = await Task.WhenAll(
            ReadAsync(net, async pool => await pool.QueryCompleteAsync(relays, new RelayFilter { Kinds = [Protocol.RecordKind] }, new byte[32], needed, value => value, everyRelay: true)),
            ReadAsync(net, pool => pool.QueryRelaysAsync(relays, new RelayFilter { Kinds = [Protocol.RecordKind] }, new byte[32], needed, paged: false, value => value, everyRelay: true)));
        Assert.Equal(JsonRead.IsTrue(expected["complete"]), ((CompleteAnswers)reads[0]).Complete >= needed);
        foreach (var read in reads)
        {
            Assert.Equal(JsonRead.IsTrue(expected["answered"]), read.Answered >= needed);
            // A relay still reading, or failed, never answered: only those whose read ended did.
            Assert.All(read.Answers.Keys, relay => Assert.NotEqual("reading", states[relays.IndexOf(relay)]));
        }
        Assert.NotNull(name);
    }

    /// <summary>What <paramref name="read"/> gives through a relay pool of its own over <paramref name="net"/>, closed after.</summary>
    private static async Task<RelayAnswers> ReadAsync(RelayNet net, Func<RelayPool, Task<RelayAnswers>> read)
    {
        var pool = new RelayPool(net, TimeoutMs, RandomSource.Secure, () => DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TestContext.Current.CancellationToken);
        try
        {
            return await read(pool);
        }
        finally
        {
            pool.Close();
        }
    }
}
