using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A guild check-in's exp and coin are stored together as soon as the World took the check-in (GuildHandler): left to the
// next session save, a crash lost the exp of a day that was already spent.
public class GuildCheckInTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private GuildMember self = null!;

    [SetUp]
    public void SetUp() => Login();

    private void Login(DbContextOptions? database = null) {
        test = new TestGameSession(database);
        test.Register(TestGameSession.Metadata(Constant.GuildCoinId));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> { [ExpType.guildUserExp] = new(1, 1) }));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> { [1] = new Dictionary<int, long> { [1] = 100 } },
            new Dictionary<int, long> { [1] = 100000 }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        var manager = (GuildManager) RuntimeHelpers.GetUninitializedObject(typeof(GuildManager));
        typeof(GuildManager).GetField("session", Any)!.SetValue(manager, session);
        // Check-in: twice the row's exp and 20 coins.
        typeof(GuildManager).GetProperty(nameof(GuildManager.Properties))!.SetValue(manager,
            new GuildTable.Property(1, 0, 30, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, CheckInPlayerExpRate: 2f, 0f, CheckInCoin: 20, 0, 0, 0));
        self = new GuildMember {
            GuildId = 7,
            Info = new PlayerInfo(new CharacterInfo(session.AccountId, session.CharacterId, "Self", "", "", Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []),
            Rank = 0,
            JoinTime = 1000,
        };
        var guild = new Guild(7, "Guild", self);
        guild.Members[self.CharacterId] = self;
        typeof(GuildManager).GetProperty(nameof(GuildManager.Guild))!.SetValue(manager, guild);
        session.Guild = manager;
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        test.FailSave = null;
        self.Dispose();
    }

    private void CheckIn() => new GuildHandler {
        World = test.World, TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = TestGameSession.BanWords(),
    }.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));

    private (long Exp, int Coins) Stored() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return (test.StoredCharacter().Exp, context.Item.AsNoTracking()
            .Where(item => item.ItemId == Constant.GuildCoinId && item.OwnerId == test.CharacterId).Sum(item => item.Amount));
    }

    private (long Exp, int Coins) InMemory() =>
        (session.Player.Value.Character.Exp, session.Item.Inventory.Find(Constant.GuildCoinId).Sum(item => item.Amount));

    // A crash as soon as the pay's store is done.
    [Test]
    public void TheExpAndTheCoinAreStoredTogether() {
        (long, int)? crash = null;
        test.World.OnRelease = () => crash ??= Stored();

        CheckIn();

        Assert.Multiple(() => {
            Assert.That(crash, Is.EqualTo((200L, 20)));
            Assert.That(InMemory(), Is.EqualTo((200L, 20)), "given once");
            Assert.That(test.World.GuildRequests, Has.Count.EqualTo(1));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.ExpUp));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The World has spent the day, so a store that is refused gives both in memory, once.
    [Test]
    public void ARefusedStore_StillGivesThemOnce() {
        test.World.OnAcquire = () => throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Internal, "test"));

        CheckIn();

        Assert.That(InMemory(), Is.EqualTo((200L, 20)));
    }

    // The pay's store stopped at its commit. before: neither is stored, both are given in memory as for a refused one;
    // after: both are stored, and given once.
    [TestCase(false)]
    [TestCase(true)]
    public void AStopAtTheCommit_GivesThemOnce(bool kept) {
        DbContextOptions database = ScratchDatabase.Options();
        self.Dispose();
        Login(database);
        (long, int)? crash = null;
        test.World.OnRelease = () => crash ??= Stored();

        ScratchDatabase.WithCommitStopped(kept, CheckIn);

        Assert.That((crash, InMemory()), Is.EqualTo((((long, int)?) (kept ? (200L, 20) : (0L, 0)), (200L, 20))));
    }

    // A check-in the World refuses pays nothing.
    [Test]
    public void ARefusedCheckIn_PaysNothing() {
        test.World.GuildWorld = _ => new GuildResponse { Error = (int) Maple2.Model.Error.GuildError.s_guild_err_unknown };

        CheckIn();

        Assert.That((Stored(), InMemory()), Is.EqualTo(((0L, 0), (0L, 0))));
    }
}
