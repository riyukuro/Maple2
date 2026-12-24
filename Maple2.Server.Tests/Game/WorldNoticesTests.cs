using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game;

// The World calls whose answer nobody reads are not waited for (WorldNotices.Tell). The test World refuses a waited one
// (LockWorld.Refuse), so each place that sends one is checked by the test that looks for its request; here are the
// places no other test reaches.
public class WorldNoticesTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
    }

    [Test]
    public void AGuildsExpAndFund_AreNotWaitedFor() {
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property>()));
        session.Guild = new Maple2.Server.Game.Manager.GuildManager(session);
        typeof(Maple2.Server.Game.Manager.GuildManager).GetProperty("Guild")!
            .SetValue(session.Guild, new Guild(77, "guild", session.AccountId, session.CharacterId, session.PlayerName));

        session.Guild.AddExpFund(30, 5);

        GuildRequest request = test.World.GuildRequests.Single();
        Assert.Multiple(() => {
            Assert.That(test.World.GuildWaits, Is.Zero);
            Assert.That((request.AddExpFund.GuildId, request.AddExpFund.Exp, request.AddExpFund.Fund), Is.EqualTo((77L, 30, 5)));
        });
    }

    [Test]
    public void AnEnchantAnnouncement_IsNotWaitedFor() {
        var item = new Item(TestGameSession.Metadata(15000001)) { Uid = 5 };
        item.Enchant = new ItemEnchant(enchants: 15);

        ChatUtil.SendEnchantAnnouncement(session, item);

        Assert.That(test.World.Chats.Single().ItemUids, Is.EqualTo(new[] { item.Uid }));
    }

    // The game master who asked is on another channel.
    [Test]
    public void TheAnswerToARecall_IsNotWaitedFor() {
        UserRecallUtil.TellCaller(session, session.PlayerName, 9, false, RecallUserPacket.FAIL_REJECT);

        PlayerWarpRequest request = test.World.PlayerWarps.Single();
        Assert.That((request.RecallResult.CallerId, request.RecallResult.Fail), Is.EqualTo((9L, (int) RecallUserPacket.FAIL_REJECT)));
    }

    [Test]
    public void ALapsedEngagement_IsToldThePartnerWithoutAWait() {
        long partnerId;
        using (GameStorage.Request db = test.Storage.Context()) {
            Account account = db.CreateAccount(new Account { Username = "partner" }, "pw");
            var partner = new Character { AccountId = account.Id, Name = "partner", Mastery = new Mastery() };
            partner.ReturnMaps.Push(2000062);
            partnerId = db.CreateCharacter(partner)!.Id;
            Assert.That(db.CreateMarriage(partnerId, test.CharacterId), Is.Not.Null);
            session.Marriage.Marriage = db.GetMarriage(test.CharacterId)!;
        }
        session.Marriage.WeddingHall = WeddingHall.Default;
        session.Marriage.Marriage.CreationTime = DateTimeOffset.UtcNow.AddDays(-8).ToUnixTimeSeconds();

        typeof(Maple2.Server.Game.Manager.MarriageManager).GetMethod("CheckEngagementExpiration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session.Marriage, null);

        Assert.That(test.World.MarriageRequests.Where(request => request.RemoveMarriage != null).Select(request => request.ReceiverId),
            Is.EqualTo(new[] { partnerId }));
    }

    // A World that is down or refuses: the caller goes on.
    [Test]
    public void AFailedCall_DoesNotReachTheCaller() {
        test.World.GuildWorld = _ => throw new RpcException(new Status(StatusCode.Unavailable, "down"));

        Assert.DoesNotThrow(() => test.World.Tell(new GuildRequest { RequestorId = 1 }));
        Assert.That(test.World.GuildRequests, Has.Count.EqualTo(1));
    }
}
