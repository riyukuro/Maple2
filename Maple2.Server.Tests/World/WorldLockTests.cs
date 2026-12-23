using System;
using System.Linq;
using System.Threading;
using Maple2.Server.World;
using MySqlConnector;
using Serilog;

namespace Maple2.Server.Tests.World;

// One World a game database: the named MySQL lock. The ones with a database need MS2_TEST_GAME_DB.
public class WorldLockTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    [TestCase(null, 0, WorldLock.State.Waiting)]
    [TestCase(5L, 0, WorldLock.State.Waiting)] // its own lost connection, which MySQL has not ended yet
    [TestCase(5L, 59_000, WorldLock.State.Waiting)]
    [TestCase(5L, 60_000, WorldLock.State.Lost)]
    [TestCase(6L, 0, WorldLock.State.Lost)]
    public void After_ALostConnection(long? holder, long lostMs, WorldLock.State expected) {
        Assert.That(WorldLock.After(holder, own: 5, lostMs), Is.EqualTo(expected));
    }

    private static WorldLock Make(string? connection = null) {
        if (Connection == null) {
            Assert.Ignore("the lock is MySQL's: set MS2_TEST_GAME_DB");
        }
        return new WorldLock(connection ?? Connection, Log.Logger);
    }

    private static long? Ask(string sql) {
        using var connection = new MySqlConnection(Connection);
        connection.Open();
        using MySqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private static long? Holder() => Ask("SELECT IS_USED_LOCK(CONCAT('maple2-world-', MD5(LOWER(DATABASE()))))");

    // The connection's end, as the server sees it when the process is killed or the network cuts it.
    private static void Cut(long holder) {
        Ask($"KILL {holder}");
        Assert.That(SpinWait.SpinUntil(() => Holder() != holder, 5000), Is.True, "the connection did not end");
    }

    [Test]
    public void SecondWorld_IsRefused_UntilTheFirstEnds() {
        using WorldLock first = Make();
        using WorldLock second = Make();
        Assert.That(first.Take(0), Is.Null);
        Assert.That(second.Take(1), Does.Contain("Another World runs"));
        Assert.That(first.Check(), Is.EqualTo(WorldLock.State.Held));
        first.Dispose();
        Assert.That(second.Take(5), Is.Null, "free with the first one's end");
    }

    // A restart: the start waits for the World before it.
    [Test]
    public void AStart_WaitsForTheWorldThatEnds() {
        using WorldLock first = Make();
        using WorldLock second = Make();
        Assert.That(first.Take(0), Is.Null);
        var end = new Thread(() => {
            Thread.Sleep(1000);
            first.Dispose();
        });
        end.Start();
        Assert.That(second.Take(20), Is.Null);
        end.Join();
    }

    [Test]
    public void ACutConnection_FreesTheLock_AndTheWorldTakesItAgain() {
        using WorldLock world = Make();
        Assert.That(world.Take(0), Is.Null);
        long cut = Holder()!.Value;
        Cut(cut);
        Assert.That(Holder(), Is.Null, "free at once");
        Assert.That(world.Check(), Is.EqualTo(WorldLock.State.Held));
        Assert.That(Holder(), Is.Not.Null.And.Not.EqualTo(cut));
        Assert.That(world.Check(), Is.EqualTo(WorldLock.State.Held));
    }

    [Test]
    public void ACutConnection_WithAnotherWorldSince_IsLost() {
        using WorldLock world = Make();
        using WorldLock other = Make();
        Assert.That(world.Take(0), Is.Null);
        Cut(Holder()!.Value);
        Assert.That(other.Take(0), Is.Null);
        Assert.That(world.Check(), Is.EqualTo(WorldLock.State.Lost));
        Assert.That(other.Check(), Is.EqualTo(WorldLock.State.Held));
    }

    [Test]
    public void Watch_TellsTheWorldOnce() {
        using WorldLock world = Make();
        using WorldLock other = Make();
        Assert.That(world.Take(0), Is.Null);
        using var lost = new CountdownEvent(1);
        world.Watch(() => lost.Signal());
        Cut(Holder()!.Value);
        Assert.That(other.Take(0), Is.Null);
        Assert.That(lost.Wait(WorldLock.CheckMs * 3), Is.True);
    }

    // Another database of the same MySQL server has its own World.
    [Test]
    public void AnotherDatabase_HasItsOwnLock() {
        using WorldLock world = Make();
        using WorldLock other = Make(new MySqlConnectionStringBuilder(Connection!) { Database = "mysql" }.ConnectionString);
        Assert.That(world.Take(0), Is.Null);
        Assert.That(other.Take(0), Is.Null);
    }
}
