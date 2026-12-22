using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;
using Club = Maple2.Model.Game.Club.Club;
using ClubRequest = Maple2.Server.Channel.Service.ClubRequest;
using ClubResponse = Maple2.Server.Channel.Service.ClubResponse;

namespace Maple2.Server.Tests.Database;

// The club join condition (club_join) counts once for each club a player is a member of. A club founded while the
// player was between two servers came with the login's club list and with no message, and was not counted; the message
// that comes after the list, a second login and a login after a lost save must leave it at one. The mark is on the
// member's row, so the tests run on the in-memory store and, with MS2_TEST_GAME_DB, on MySQL.
[TestFixture(false)]
[TestFixture(true)]
[NonParallelizable]
public class ClubJoinCountTests(bool mysql) {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int TrophyId = 23000991;

    private sealed class Players(PlayerInfo info) : IPlayerInfoProvider {
        public PlayerInfo? GetPlayerInfo(long id) => id == info.CharacterId ? info : null;
    }

    private TestGameSession test = null!;
    private Players players = null!;
    private PlayerInfo info = null!;
    private long clubId;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        clubId = 0;
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (mysql && connection == null) {
            Assert.Ignore("set MS2_TEST_GAME_DB for the MySQL part");
        }
        test = new TestGameSession(mysql ? new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options : null);
        // The storage deletes by query, which the in-memory store does through a second context.
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        test.SetTable(new ClubBuffTable(new Dictionary<int, ClubBuffTable.Entry>()));
        test.AddAchievement(TestGameSession.Trophy(TrophyId, ConditionType.club_join, [10]));
        Login();
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        info = new PlayerInfo(new CharacterInfo(session.AccountId, session.CharacterId, session.PlayerName, "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []);
        players = new Players(info);
        using GameStorage.Request db = test.Storage.Context();
        Club? club = db.CreateClub(players, "c" + Guid.NewGuid().ToString("N")[..8], session.CharacterId, [info]);
        Assert.That(club, Is.Not.Null);
        clubId = club!.Id;
        Found(club);
    }

    [TearDown]
    public void TearDown() {
        if (clubId != 0) {
            using GameStorage.Request db = test.Storage.Context();
            db.DeleteClub(clubId);
        }
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    // The World's write of the founded club.
    private void Found(Club club) {
        club.State = ClubState.Established;
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.SaveClub(club), Is.True);
    }

    // A new session of the same character, loaded from what is stored.
    private void Login() {
        test.Start();
        test.SavingConfig(session);
        session.Survival = new SurvivalManager(session);
        session.Clubs = new ConcurrentDictionary<long, ClubManager>();
    }

    private ClubInfo Info(ClubState state = ClubState.Established) => new() {
        Id = clubId,
        Name = "club",
        LeaderId = session.CharacterId,
        LeaderName = session.PlayerName,
        State = (int) state,
        Members = { new ClubInfo.Types.Member { CharacterId = session.CharacterId, CharacterName = session.PlayerName } },
    };

    // The club list of a login (GameSession.EnterServer).
    private void LoadClubList(ClubState state = ClubState.Established) {
        session.Clubs[clubId] = ClubManager.Create(Info(state), session)!;
        session.CountClubJoins(session.Clubs.Values.ToArray());
    }

    // The World's message that the club is founded.
    private void EstablishMessage() {
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session });
        var channel = new ChannelService(server, session.PlayerInfo, test.Storage, null!, null!, null!);
        ClubResponse response = channel.Club(new ClubRequest {
            ClubId = clubId,
            ReceiverIds = { session.CharacterId },
            Establish = new ClubRequest.Types.Establish { Info = Info() },
        }, null!).GetAwaiter().GetResult();
        Assert.That((ClubError) response.Error, Is.EqualTo(ClubError.none));
        // The count waits for the player's field thread.
        test.RunFieldQueue();
    }

    private void Save() {
        session.SessionSave();
        Assert.That(test.Errors, Is.Empty);
    }

    private long Count() => test.TrophyCounter(TrophyId) ?? 0;

    private IList<long> Stored() {
        using GameStorage.Request db = test.Storage.Context();
        return db.ListCountedClubJoins(session.CharacterId);
    }

    [Test]
    public void ClubFromTheLoginList_IsCounted() {
        LoadClubList();

        Assert.That(Count(), Is.EqualTo(1));
    }

    [Test]
    public void MessageAfterTheLoginList_CountsNoSecondTime() {
        LoadClubList();
        EstablishMessage();

        Assert.That(Count(), Is.EqualTo(1));
    }

    [Test]
    public void MessageAlone_CountsOnce() {
        EstablishMessage();
        EstablishMessage();

        Assert.That(Count(), Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SecondLogin_CountsNoSecondTime(bool fromTheList) {
        if (fromTheList) {
            LoadClubList();
        } else {
            EstablishMessage();
        }
        Save();
        Assert.That(Stored(), Is.EqualTo(new[] { clubId }));

        for (int i = 0; i < 2; i++) {
            Login();
            LoadClubList();
            Assert.That(Count(), Is.EqualTo(1));
            Save();
        }
    }

    // The session ended without its save: neither the count nor the mark is stored, and the next login counts it.
    [Test]
    public void LoginAfterALostSave_CountsIt() {
        LoadClubList();
        Assert.That(Stored(), Is.Empty);

        Login();
        Assert.That(Count(), Is.Zero);
        LoadClubList();

        Assert.That(Count(), Is.EqualTo(1));
    }

    // A refused save leaves the mark for the next one.
    [Test]
    public void RefusedSave_IsMarkedByTheNext() {
        LoadClubList();
        test.FailSave = _ => true;
        session.SessionSave();
        test.FailSave = null;
        Assert.That(session.Clubs[clubId].JoinToStore, Is.True);
        test.Errors.Clear();
        Save();

        Assert.That(Stored(), Is.EqualTo(new[] { clubId }));
        Assert.That(session.Clubs[clubId].JoinToStore, Is.False);
    }

    // The World writes the whole club (a new leader, a rename): it knows nothing of the mark and must keep it.
    [Test]
    public void ClubSavedByTheWorld_KeepsTheMark() {
        LoadClubList();
        Save();
        using (GameStorage.Request db = test.Storage.Context()) {
            Club club = db.GetClub(players, clubId)!;
            Assert.That(club.Members, Has.Count.EqualTo(1));
            Assert.That(db.SaveClub(club), Is.True);
        }

        Assert.That(Stored(), Is.EqualTo(new[] { clubId }));
    }

    [Test]
    public void ClubJoinedAgain_CountsAgain() {
        LoadClubList();
        Save();
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.DeleteClubMember(clubId, session.CharacterId), Is.True);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.CreateClubMember(clubId, info), Is.Not.Null);
        }
        LoadClubList();

        Assert.That(Count(), Is.EqualTo(2));
    }

    [Test]
    public void StagedClub_IsNotCounted() {
        LoadClubList(ClubState.Staged);
        Save();

        Assert.That(Count(), Is.Zero);
        Assert.That(Stored(), Is.Empty);
    }

    // Nothing counts in a room without rewards: the join stays open for the next login.
    [Test]
    public void RoomWithoutRewards_LeavesTheJoinOpen() {
        test.EnterMap(TestGameSession.Map(2000062));
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(session.Field,
            new InstanceFieldMetadata(2000062, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0));
        Assert.That(session.Field!.NoRewards, Is.True);
        LoadClubList();

        Assert.That(Count(), Is.Zero);
        Assert.That(session.Clubs[clubId].JoinToStore, Is.False);

        Login();
        LoadClubList();
        Assert.That(Count(), Is.EqualTo(1));
    }

    // The login's list and the message at the same moment, each on its own thread.
    [Test]
    public void ListAndMessageAtOnce_OneTakesTheJoin() {
        for (int round = 0; round < 200; round++) {
            ClubManager club = ClubManager.Create(Info(), session)!;
            using var start = new Barrier(2);
            int taken = 0;
            var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() => {
                start.SignalAndWait();
                if (club.TakeJoin()) {
                    Interlocked.Increment(ref taken);
                }
            })).ToArray();
            foreach (Thread thread in threads) thread.Start();
            foreach (Thread thread in threads) thread.Join();
            Assert.That(taken, Is.EqualTo(1));
        }
    }
}
