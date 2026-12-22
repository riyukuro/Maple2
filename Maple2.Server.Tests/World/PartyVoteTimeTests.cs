using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.World.Containers;

namespace Maple2.Server.Tests.World;

// The time a party vote runs for (PartyLookup.AfterVoteTime).
public class PartyVoteTimeTests {
    private PartySearchLookup partySearch = null!;
    private PartyLookup lookup = null!;

    [SetUp]
    public void SetUp() {
        partySearch = new PartySearchLookup(new ChannelClientLookup());
        lookup = new PartyLookup(new ChannelClientLookup(), null!, partySearch, null!);
    }

    [TearDown]
    public void TearDown() {
        lookup.Dispose();
        partySearch.Dispose();
    }

    private PartyManager Voting(int seconds) {
        var tables = (ServerTableMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(ServerTableMetadataStorage));
        typeof(ServerTableMetadataStorage).GetField("constantsTable", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(tables, new Lazy<ConstantsTable>(new ConstantsTable { PartyVoteReadyDurationSeconds = seconds }));
        return new PartyManager(null!) {
            ChannelClients = null!,
            PartyLookup = lookup,
            ServerTableMetadata = tables,
        };
    }

    [Test]
    public void TheStepRunsOnceTheTimeIsUp() {
        using var expired = new ManualResetEventSlim();
        long started = Environment.TickCount64;
        long ended = 0;
        lookup.AfterVoteTime(Voting(1), () => {
            ended = Environment.TickCount64;
            expired.Set();
        });
        Assert.That(expired.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(ended - started, Is.GreaterThanOrEqualTo(950));
    }

    // Running votes leave the thread pool free: work given to it meanwhile runs at once.
    [Test]
    public void RunningVotes_HoldNoPoolThread() {
        PartyManager manager = Voting(30);
        for (int i = ThreadPool.ThreadCount + 64; i > 0; i--) {
            lookup.AfterVoteTime(manager, () => { });
        }
        Assert.That(Task.Run(() => { }).Wait(TimeSpan.FromSeconds(5)), Is.True);
    }
}
