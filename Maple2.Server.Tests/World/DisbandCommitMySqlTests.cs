using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Microsoft.EntityFrameworkCore;
using WorldClubManager = Maple2.Server.World.Containers.ClubManager;

namespace Maple2.Server.Tests.World;

// A disband whose commit throws, against MySQL: the commit was kept and its answer lost (the club or guild is gone),
// or it was refused (it stays). The in-memory store cannot refuse a commit, so these need MS2_TEST_GAME_DB (a
// migrated game db).
public class DisbandCommitMySqlTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private TestGameSession test = null!;
    private TestGameSession other = null!;
    private ChannelClientLookup channels = null!;
    private PlayerInfoLookup players = null!;

    [SetUp]
    public void SetUp() {
        if (Connection == null) {
            Assert.Ignore("a refused commit needs MySQL: set MS2_TEST_GAME_DB");
        }
        DbContextOptions options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
        test = new TestGameSession(options);
        other = new TestGameSession(options);
        channels = new ChannelClientLookup();
        players = new PlayerInfoLookup(test.Storage, channels);
        var cache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(players)!;
        foreach (TestGameSession owner in new[] { test, other }) {
            cache[owner.CharacterId] = new PlayerInfo(new CharacterInfo(owner.AccountId, owner.CharacterId, $"P{owner.CharacterId}", "", "",
                Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []);
        }
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        players?.Dispose();
    }

    // The commit counted by its number throws: before it is made (refused), or right after it (its answer lost).
    private static void ThrowAt(int number, bool kept) {
        int commits = 0;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after == kept && ++commits == number) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new TimeoutException("the commit threw");
            }
        };
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Club_GoesOnlyWithItsRow(bool kept) {
        var lookup = new ClubLookup(channels, players, test.Storage, null!);
        long clubId;
        using (GameStorage.Request db = test.Storage.Context()) {
            clubId = db.CreateClub(players, "C" + Guid.NewGuid().ToString("N")[..10], test.CharacterId,
                [players.GetPlayerInfo(test.CharacterId)!, players.GetPlayerInfo(other.CharacterId)!])!.Id;
        }
        Assume.That(lookup.TryGet(clubId, out WorldClubManager? manager), Is.True);
        ThrowAt(1, kept);

        ClubError? error = null;
        Assert.That(() => error = lookup.Disband(clubId), Throws.Nothing);

        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(kept ? ClubError.none : ClubError.s_club_err_unknown));
            Assert.That(typeof(WorldClubManager).GetField("disbanded", Any)!.GetValue(manager), Is.EqualTo(kept));
            using GameStorage.Request db = test.Storage.Context();
            Assert.That(db.ClubExists(clubId), Is.EqualTo(!kept));
            Assert.That(db.ListClubs(other.CharacterId), Has.Count.EqualTo(kept ? 0 : 1));
            Assert.That(lookup.TryGet(clubId, out _), Is.EqualTo(!kept));
        });
        if (!kept) {
            Assert.That(lookup.Disband(clubId), Is.EqualTo(ClubError.none), "the next disband");
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Guild_GoesOnlyWithItsRow(bool kept) {
        var property = (GuildTable.Property) RuntimeHelpers.GetUninitializedObject(typeof(GuildTable.Property));
        property = property with { Level = 1, Capacity = 10 };
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property> { [1] = property }));
        Dictionary<int, SeasonDataTable.Entry> none = [];
        test.SetTable(new SeasonDataTable(none, none, none, none, none, none, none, none, none));
        var lookup = new GuildLookup(test.Storage, test.TableMetadata, test.ItemMetadata, test.ServerTableMetadata, channels, players);
        long guildId;
        using (GameStorage.Request db = test.Storage.Context()) {
            guildId = db.CreateGuild("G" + Guid.NewGuid().ToString("N")[..10], test.CharacterId)!.Id;
        }
        Assume.That(lookup.TryGet(guildId, out _), Is.True);
        // The guild is saved first, then deleted.
        ThrowAt(2, kept);

        GuildError? error = null;
        Assert.That(() => error = lookup.Disband(test.CharacterId, guildId), Throws.Nothing);

        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(kept ? GuildError.none : GuildError.s_guild_err_unknown));
            using GameStorage.Request db = test.Storage.Context();
            Assert.That(db.GuildExists(guildId), Is.EqualTo(!kept));
            Assert.That(lookup.TryGet(guildId, out _), Is.EqualTo(!kept));
        });
        if (!kept) {
            Assert.That(lookup.Disband(test.CharacterId, guildId), Is.EqualTo(GuildError.none), "the next disband");
        }
    }
}
