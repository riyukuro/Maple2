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
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using ChannelGuildRequest = Maple2.Server.Channel.Service.GuildRequest;
using ChannelGuildResponse = Maple2.Server.Channel.Service.GuildResponse;

namespace Maple2.Server.Tests.Database;

// The guild join condition (guild_join) counts once for each guild a player joins. An application accepted while the
// player was between two servers came with the login's guild and with no message, and was not counted; the message that
// comes after the login, a second login and a login after a lost save must leave it at one. The mark is on the member's
// row, so the tests run on the in-memory store and, with MS2_TEST_GAME_DB, on MySQL.
[TestFixture(false)]
[TestFixture(true)]
[NonParallelizable]
public class GuildJoinCountTests(bool mysql) {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int TrophyId = 23000992;
    private const int CreatePrice = 2000;

    private sealed class Players(params PlayerInfo[] infos) : IPlayerInfoProvider {
        public PlayerInfo? GetPlayerInfo(long id) => infos.FirstOrDefault(info => info.CharacterId == id);
    }

    private TestGameSession test = null!;
    private PlayerInfo info = null!;
    private PlayerInfo leader = null!;
    private long guildId;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        guildId = 0;
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (mysql && connection == null) {
            Assert.Ignore("set MS2_TEST_GAME_DB for the MySQL part");
        }
        test = new TestGameSession(mysql ? new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options : null);
        // The storage deletes by query, which the in-memory store does through a second context.
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property> { [1] = new(1, 1000, 30, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0f, 0f, 0, 0, 0, 0) }));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            GuildCreatePrice = CreatePrice,
            GuildCreateMinLevel = 1,
            GuildNameLengthMin = 2,
            GuildNameLengthMax = 12,
        });
        test.AddAchievement(TestGameSession.Trophy(TrophyId, ConditionType.guild_join, [10]));
        Login();
        info = Info(session.AccountId, session.CharacterId, session.PlayerName);
        using (GameStorage.Request db = test.Storage.Context()) {
            var character = new Character { AccountId = session.AccountId, Name = "L" + Guid.NewGuid().ToString("N")[..8], Mastery = new Mastery() };
            character.ReturnMaps.Push(2000062);
            Character created = db.CreateCharacter(character)!;
            leader = Info(session.AccountId, created.Id, created.Name);
            Guild? guild = db.CreateGuild("g" + Guid.NewGuid().ToString("N")[..8], leader.CharacterId);
            Assert.That(guild, Is.Not.Null);
            guildId = guild!.Id;
        }
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        test.World.AddPlayer(leader.AccountId, leader.CharacterId, leader.Name);
        test.World.GuildInfoWorld = _ => new GuildInfoResponse { Guild = GuildRow() };
    }

    [TearDown]
    public void TearDown() {
        if (guildId != 0) {
            using GameStorage.Request db = test.Storage.Context();
            db.DeleteGuild(guildId);
        }
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    private static PlayerInfo Info(long accountId, long characterId, string name) {
        return new PlayerInfo(new CharacterInfo(accountId, characterId, name, "", "", Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []);
    }

    private GuildInfo GuildRow() => new() {
        Id = guildId,
        Name = "guild",
        Emblem = "",
        Notice = "",
        Members = {
            new GuildInfo.Types.Member { CharacterId = leader.CharacterId, Message = "", Rank = 0, JoinTime = 1000 },
            new GuildInfo.Types.Member { CharacterId = session.CharacterId, Message = "", Rank = 5, JoinTime = 1000 },
        },
    };

    // The World's write of the accepted application.
    private void Accept() {
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.CreateGuildMember(guildId, info), Is.Not.Null);
    }

    private void Leave() {
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.DeleteGuildMember(guildId, session.CharacterId), Is.True);
        }
        session.Guild.RemoveGuild();
    }

    // A new session of the same character, loaded from what is stored.
    private void Login() {
        test.Start();
        test.SavingConfig(session);
        session.Survival = new SurvivalManager(session);
        session.Clubs = new ConcurrentDictionary<long, ClubManager>();
        session.GroupChats = new ConcurrentDictionary<int, GroupChatManager>();
        session.Guild = new GuildManager(session);
    }

    // The guild steps of a login: the lookup with the session's load, the count once the trophies are loaded
    // (GameSession.EnterServer).
    private void LoginWithGuild() {
        Login();
        LoadGuild();
        session.CountGuildJoin();
    }

    private void LoadGuild() {
        session.Player.Value.Character.GuildId = guildId;
        session.Guild = new GuildManager(session);
        Assert.That(session.Guild.Id, Is.EqualTo(guildId));
    }

    // The World's message to the applicant.
    private void AcceptedMessage() {
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session });
        var channel = new ChannelService(server, session.PlayerInfo, test.Storage, null!, null!, null!);
        ChannelGuildResponse response = channel.Guild(new ChannelGuildRequest {
            GuildId = guildId,
            ReceiverIds = { session.CharacterId },
            ApplicationResult = new ChannelGuildRequest.Types.ApplicationResult { ApplicationId = 31, GuildName = "guild", Joined = true },
        }, null!).GetAwaiter().GetResult();
        Assert.That((GuildError) response.Error, Is.EqualTo(GuildError.none));
        // The count waits for the player's field thread.
        test.RunFieldQueue();
        Assert.That(session.Guild.Id, Is.EqualTo(guildId));
    }

    private void Save() {
        session.SessionSave();
        Assert.That(test.Errors, Is.Empty);
    }

    private long Count() => test.TrophyCounter(TrophyId) ?? 0;

    private bool Stored() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GuildJoinCounted(guildId, session.CharacterId);
    }

    private GuildHandler Handler() => new() {
        World = test.World, TableMetadata = test.TableMetadata, BanWordStorage = null!, ServerTableMetadata = test.ServerTableMetadata,
    };

    [Test]
    public void AcceptedWhileBetweenServers_IsCountedAtTheLogin() {
        Accept();
        LoginWithGuild();

        Assert.That(Count(), Is.EqualTo(1));
    }

    [Test]
    public void MessageAfterTheLogin_CountsNoSecondTime() {
        Accept();
        LoginWithGuild();
        AcceptedMessage();

        Assert.That(Count(), Is.EqualTo(1));
    }

    // A login on the way to its field: the guild is looked up with the managers, before the World's record names this
    // channel (GameSession.EnterServer), and read again once it does.
    [TestCase(true)]
    [TestCase(false)]
    public void AcceptedAfterTheGuildLookup_IsReadAndCounted(bool messageToo) {
        Assert.That(session.Guild.Id, Is.Zero);
        Accept();
        session.RereadWorldState();
        Assert.That(session.Guild.Id, Is.EqualTo(guildId));
        Assert.That(session.Player.Value.Character.GuildId, Is.EqualTo(guildId));
        if (messageToo) {
            AcceptedMessage();
        }
        session.CountGuildJoin();
        Assert.That(Count(), Is.EqualTo(1));
        Save();

        Assert.That(Stored(), Is.True);
    }

    // The message counted the join before the guild is read again: the open mark goes over to the new manager.
    [Test]
    public void ReadAgainAfterTheCount_KeepsTheMark() {
        Accept();
        AcceptedMessage();
        session.RereadWorldState();
        session.CountGuildJoin();
        test.RunFieldQueue();
        Assert.That(Count(), Is.EqualTo(1));
        Save();

        Assert.That(Stored(), Is.True);
    }

    [Test]
    public void ExpelledAfterTheGuildLookup_HasNoGuild() {
        Accept();
        LoginWithGuild();
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.DeleteGuildMember(guildId, session.CharacterId), Is.True);
        }
        session.RereadWorldState();

        Assert.That(session.Guild.Id, Is.Zero);
        Assert.That(session.Player.Value.Character.GuildId, Is.Zero);
    }

    // The World told this session of a change while the state was read: the read may be the older one.
    [TestCase(true)]
    [TestCase(false)]
    public void ChangeDuringTheRead_IsReadOnceMore(bool told) {
        int reads = 0;
        // The group chats are read last, after the guild.
        test.World.GroupChatInfoWorld = _ => {
            if (++reads == 1) {
                Accept();
                if (told) {
                    session.NoteWorldChange();
                }
            }
            return new GroupChatInfoResponse();
        };
        session.RereadWorldState();

        Assert.That(reads, Is.EqualTo(told ? 2 : 1));
        Assert.That(session.Guild.Id, Is.EqualTo(told ? guildId : 0));
    }

    // The message arrives between the login's guild lookup and its count.
    [Test]
    public void MessageDuringTheLogin_CountsOnce() {
        Accept();
        AcceptedMessage();
        session.CountGuildJoin();

        Assert.That(Count(), Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void LaterLogins_CountNoSecondTime(bool byTheMessage) {
        Accept();
        if (byTheMessage) {
            AcceptedMessage();
        } else {
            LoginWithGuild();
        }
        Assert.That(Count(), Is.EqualTo(1));
        Save();
        Assert.That(Stored(), Is.True);

        for (int i = 0; i < 2; i++) {
            LoginWithGuild();
            Assert.That(Count(), Is.EqualTo(1));
            Save();
        }
    }

    // The session ended without its save: neither the count nor the mark is stored, and the next login counts it.
    [Test]
    public void LoginAfterALostSave_CountsIt() {
        Accept();
        AcceptedMessage();
        Assert.That(Stored(), Is.False);

        Login();
        Assert.That(Count(), Is.Zero);
        LoginWithGuild();

        Assert.That(Count(), Is.EqualTo(1));
    }

    // A refused save leaves the mark for the next one.
    [Test]
    public void RefusedSave_IsMarkedByTheNext() {
        Accept();
        AcceptedMessage();
        test.FailSave = _ => true;
        session.SessionSave();
        test.FailSave = null;
        Assert.That(session.Guild.Join!.ToStore, Is.True);
        Assert.That(Stored(), Is.False);
        test.Errors.Clear();
        Save();

        Assert.That(Stored(), Is.True);
        Assert.That(session.Guild.Join!.ToStore, Is.False);
    }

    // The World writes the guild and its members (a check-in, a donation): it knows nothing of the mark and must keep it.
    [TestCase(true)]
    [TestCase(false)]
    public void MemberSavedByTheWorld_KeepsTheMark(bool wholeGuild) {
        Accept();
        AcceptedMessage();
        Save();
        using (GameStorage.Request db = test.Storage.Context()) {
            Guild guild = db.GetGuild(guildId)!;
            foreach (GuildMember member in db.GetGuildMembers(new Players(info, leader), guildId)) {
                member.TotalContribution = 77;
                guild.Members[member.CharacterId] = member;
            }
            Assert.That(guild.Members, Has.Count.EqualTo(2));
            Assert.That(wholeGuild ? db.SaveGuild(guild) : db.SaveGuildMember(guild.Members[session.CharacterId]), Is.True);
        }

        Assert.That(Stored(), Is.True);
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.GetGuildMembers(new Players(info), guildId).Single().TotalContribution, Is.EqualTo(77));
            Assert.That(db.GuildJoinCounted(guildId, leader.CharacterId), Is.False, "the mark is the member's own");
        }
    }

    // In one session, with and without a save before the leave.
    [TestCase(true)]
    [TestCase(false)]
    public void GuildJoinedAgain_CountsAgain(bool saved) {
        Accept();
        AcceptedMessage();
        if (saved) {
            Save();
        }
        Leave();
        Accept();
        AcceptedMessage();
        Assert.That(Count(), Is.EqualTo(2));
        Save();

        Assert.That(Stored(), Is.True);
        LoginWithGuild();
        Assert.That(Count(), Is.EqualTo(2));
    }

    [Test]
    public void LeftBeforeTheSave_KeepsTheCount() {
        Accept();
        AcceptedMessage();
        Leave();
        Save();

        Login();
        session.CountGuildJoin();
        Assert.That(Count(), Is.EqualTo(1));
    }

    // Nothing counts in a room without rewards: the join stays open for the next login.
    [Test]
    public void RoomWithoutRewards_LeavesTheJoinOpen() {
        Accept();
        test.EnterMap(TestGameSession.Map(2000062));
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(session.Field,
            new InstanceFieldMetadata(2000062, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0));
        Assert.That(session.Field!.NoRewards, Is.True);
        AcceptedMessage();

        Assert.That(Count(), Is.Zero);
        Assert.That(session.Guild.Join!.ToStore, Is.False);

        LoginWithGuild();
        Assert.That(Count(), Is.EqualTo(1));
    }

    [Test]
    public void AcceptedInvite_CountsOnce() {
        Accept();
        test.World.GuildWorld = _ => new GuildResponse { Guild = GuildRow() };
        var invite = new GuildInvite { GuildId = guildId, GuildName = "guild", SenderName = leader.Name, ReceiverName = session.PlayerName };

        Handler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteClass(invite);
            writer.WriteBool(true);
        }));
        Assert.That(Count(), Is.EqualTo(1));
        Save();

        LoginWithGuild();
        Assert.That(Count(), Is.EqualTo(1));
    }

    // The login and the message at the same moment, each on its own thread.
    [Test]
    public void LoginAndMessageAtOnce_OneTakesTheJoin() {
        for (int round = 0; round < 200; round++) {
            var join = new GuildManager.GuildJoin(guildId);
            using var start = new Barrier(2);
            int taken = 0;
            var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() => {
                start.SignalAndWait();
                if (join.Take()) {
                    Interlocked.Increment(ref taken);
                }
            })).ToArray();
            foreach (Thread thread in threads) thread.Start();
            foreach (Thread thread in threads) thread.Join();
            Assert.That(taken, Is.EqualTo(1));
        }
    }
}
