using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Club = Maple2.Model.Game.Club.Club;
using WorldClubManager = Maple2.Server.World.Containers.ClubManager;
using WorldGuildManager = Maple2.Server.World.Containers.GuildManager;

namespace Maple2.Server.Tests.World;

// A club or guild read from the database while it is disbanded: the read found the row, the disband deleted it, and
// the copy was kept in the World server's memory after that, for as long as the server ran. Its members still got a
// club or guild at their next login. A lookup now asks for the row again once its copy is kept, and a disband removes
// whatever copy there is after the delete.
public class LookupDisbandRaceTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Runs an action once: while a row of the type is read, or before a save.
    private sealed class ReadHook : IMaterializationInterceptor {
        public Type? Row;
        public Action? Action;

        public object InitializedInstance(MaterializationInterceptionData data, object entity) {
            if (entity.GetType() == Row && Action is { } action) {
                Action = null;
                action();
            }
            return entity;
        }
    }

    private sealed class SaveHook : SaveChangesInterceptor {
        public Action? Action;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
            if (Action is { } action) {
                Action = null;
                action();
            }
            return result;
        }
    }

    // Throws, once, in place of the answer to whether the row exists (a database that is away for a moment).
    private sealed class ExistsHook : IQueryExpressionInterceptor {
        public bool Fail;
        public int Thrown;

        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) {
            if (Fail && queryExpression.ToString().Contains(".Any(")) {
                Fail = false;
                Thrown++;
                throw new TimeoutException("no answer");
            }
            return queryExpression;
        }
    }

    private ReadHook read = null!;
    private ExistsHook exists = null!;
    private SaveHook save = null!;
    private TestGameSession test = null!;
    private ChannelClientLookup channels = null!;
    private PlayerInfoLookup players = null!;
    private long leader;
    private long second;

    private static PlayerInfo Info(long characterId, string name) {
        return new PlayerInfo(new CharacterInfo(characterId + 100, characterId, name, "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []);
    }

    private static T Field<T>(object owner, string name) => (T) owner.GetType().GetField(name, Any)!.GetValue(owner)!;

    [SetUp]
    public void SetUp() {
        read = new ReadHook();
        save = new SaveHook();
        exists = new ExistsHook();
        test = new TestGameSession(new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(read, save, exists)
            .Options);
        // The disband goes by batch deletes, which need a context they can open on the test database.
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        channels = new ChannelClientLookup();
        players = new PlayerInfoLookup(test.Storage, channels);
        leader = test.CharacterId;
        second = test.CharacterId + 500;
        var cache = Field<ConcurrentDictionary<long, PlayerInfo>>(players, "cache");
        cache[leader] = Info(leader, "Leader");
        cache[second] = Info(second, "Second");
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        players.Dispose();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    private (ClubLookup, long) StoredClub() {
        using GameStorage.Request db = test.Storage.Context();
        Club club = db.CreateClub(players, "Club", leader, [players.GetPlayerInfo(leader)!, players.GetPlayerInfo(second)!])!;
        return (new ClubLookup(channels, players, test.Storage, null!), club.Id);
    }

    private (GuildLookup, long) StoredGuild() {
        var property = (GuildTable.Property) RuntimeHelpers.GetUninitializedObject(typeof(GuildTable.Property));
        property = property with { Level = 1, Capacity = 10 };
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property> { [1] = property }));
        Dictionary<int, SeasonDataTable.Entry> none = [];
        test.SetTable(new SeasonDataTable(none, none, none, none, none, none, none, none, none));
        using GameStorage.Request db = test.Storage.Context();
        Guild guild = db.CreateGuild("Guild", leader)!;
        return (new GuildLookup(test.Storage, test.TableMetadata, test.ItemMetadata, test.ServerTableMetadata, channels, players), guild.Id);
    }

    [Test]
    public void Club_DisbandedWhileItIsRead_IsNotKept() {
        (ClubLookup lookup, long clubId) = StoredClub();
        ClubError? disbanded = null;
        read.Row = typeof(Maple2.Database.Model.ClubMember);
        read.Action = () => disbanded = lookup.Disband(clubId);

        bool found = lookup.TryGet(clubId, out _);

        Assert.That(disbanded, Is.EqualTo(ClubError.none));
        Assert.That(found, Is.False);
        Assert.That(Field<ConcurrentDictionary<long, WorldClubManager>>(lookup, "clubs"), Is.Empty);
    }

    // The copy a lookup kept while the disband held another one (a failed change drops the entry, the next lookup
    // reads the club again) goes with the row too.
    [Test]
    public void Club_ReadAgainBeforeTheDisband_IsNotKept() {
        (ClubLookup lookup, long clubId) = StoredClub();
        var clubs = Field<ConcurrentDictionary<long, WorldClubManager>>(lookup, "clubs");
        Assume.That(lookup.TryGet(clubId, out WorldClubManager? held), Is.True);
        clubs.Clear();
        Assume.That(lookup.TryGet(clubId, out WorldClubManager? again), Is.True);
        Assume.That(again, Is.Not.SameAs(held));

        MethodInfo disband = typeof(ClubLookup).GetMethod("Disband", Any, [typeof(WorldClubManager)])!;
        Assert.That(disband.Invoke(lookup, [held]), Is.EqualTo(ClubError.none));

        Assert.That(clubs, Is.Empty);
        Assert.That(lookup.TryGet(clubId, out _), Is.False);
    }

    [Test]
    public void Guild_DisbandedWhileItIsRead_IsNotKept() {
        (GuildLookup lookup, long guildId) = StoredGuild();
        GuildError? disbanded = null;
        read.Row = typeof(Maple2.Database.Model.GuildMember);
        read.Action = () => disbanded = lookup.Disband(leader, guildId);

        bool found = lookup.TryGet(guildId, out _);

        Assert.That(disbanded, Is.EqualTo(GuildError.none));
        Assert.That(found, Is.False);
        Assert.That(Field<ConcurrentDictionary<long, WorldGuildManager>>(lookup, "guilds"), Is.Empty);
    }

    // The disband saves the guild and then deletes it. A lookup in between read the row that was about to go.
    [Test]
    public void Guild_LookedUpDuringTheDisband_IsNotKept() {
        (GuildLookup lookup, long guildId) = StoredGuild();
        Assume.That(lookup.TryGet(guildId, out _), Is.True);
        bool asked = false;
        save.Action = () => asked = lookup.TryGet(guildId, out _);

        Assert.That(lookup.Disband(leader, guildId), Is.EqualTo(GuildError.none));

        Assert.That(asked, Is.True);
        Assert.That(Field<ConcurrentDictionary<long, WorldGuildManager>>(lookup, "guilds"), Is.Empty);
        Assert.That(lookup.TryGet(guildId, out _), Is.False);
    }

    // A second disband at the same time finds the closed guild and no row: an error, and the guild is gone.
    [Test]
    public void Guild_DisbandedTwiceAtOnce_TheSecondFails() {
        (GuildLookup lookup, long guildId) = StoredGuild();
        Assume.That(lookup.TryGet(guildId, out _), Is.True);
        GuildError? first = null;
        save.Action = () => first = lookup.Disband(leader, guildId);

        GuildError later = lookup.Disband(leader, guildId);

        Assert.That(first, Is.EqualTo(GuildError.none));
        Assert.That(later, Is.EqualTo(GuildError.s_guild_err_unknown));
        Assert.That(lookup.TryGet(guildId, out _), Is.False);
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetGuild(guildId), Is.Null);
    }

    // The delete's commit was kept but its answer was lost: the row is asked for, and the club is disbanded as after
    // any other delete. Before, it stayed in memory and its members kept a club without a row.
    [Test]
    public void Club_DisbandWhoseCommitAnswerIsLost_IsDisbanded() {
        (ClubLookup lookup, long clubId) = StoredClub();
        Assume.That(lookup.TryGet(clubId, out WorldClubManager? manager), Is.True);
        LoseTheNextCommitAnswer();

        ClubError? error = null;
        Assert.That(() => error = lookup.Disband(clubId), Throws.Nothing);

        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(ClubError.none));
            Assert.That(Field<bool>(manager!, "disbanded"), Is.True);
            Assert.That(Field<ConcurrentDictionary<long, WorldClubManager>>(lookup, "clubs"), Is.Empty);
        });
    }

    // A club still in memory whose row is gone already: the disband is refused and the copy is forgotten.
    [Test]
    public void Club_KeptWithoutARow_IsForgottenByTheNextDisband() {
        (ClubLookup lookup, long clubId) = StoredClub();
        Assume.That(lookup.TryGet(clubId, out _), Is.True);
        using (GameStorage.Request db = test.Storage.Context()) {
            Assume.That(db.DeleteClub(clubId), Is.True);
        }

        Assert.That(lookup.Disband(clubId), Is.EqualTo(ClubError.s_club_err_unknown));
        Assert.That(Field<ConcurrentDictionary<long, WorldClubManager>>(lookup, "clubs"), Is.Empty);
        Assert.That(lookup.Disband(clubId), Is.EqualTo(ClubError.s_club_err_null_club));
    }

    // The check that follows the read gives no answer: the copy is not kept unchecked, and the next lookup reads again.
    [Test]
    public void Club_WhoseRowCannotBeAskedFor_IsNotKept() {
        (ClubLookup lookup, long clubId) = StoredClub();
        exists.Fail = true;

        Assert.That(() => lookup.TryGet(clubId, out _), Throws.InstanceOf<TimeoutException>());

        Assert.That(exists.Thrown, Is.EqualTo(1));
        Assert.That(Field<ConcurrentDictionary<long, WorldClubManager>>(lookup, "clubs"), Is.Empty);
        Assert.That(lookup.TryGet(clubId, out _), Is.True);
    }

    [Test]
    public void Guild_WhoseRowCannotBeAskedFor_IsNotKept() {
        (GuildLookup lookup, long guildId) = StoredGuild();
        exists.Fail = true;

        Assert.That(() => lookup.TryGet(guildId, out _), Throws.InstanceOf<TimeoutException>());

        Assert.That(exists.Thrown, Is.EqualTo(1));
        Assert.That(Field<ConcurrentDictionary<long, WorldGuildManager>>(lookup, "guilds"), Is.Empty);
        Assert.That(lookup.TryGet(guildId, out _), Is.True);
    }

    private static void LoseTheNextCommitAnswer() {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new TimeoutException("commit answer lost");
            }
        };
    }
}
