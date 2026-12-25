using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Game;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The Lapenshard packet (RecvOp.Lapenshard): the fusion dialog's requests. A request the client's own checks would
// not let through takes nothing; a refused upgrade (mode 5) is answered as a failed one, so the dialog leaves its
// waiting state, and the other modes send nothing back.
public class LapenshardHandlerTests {
    private const int Shard = 20000001;
    private const int Last = 41000010;     // a last tier: no next item
    private const int Worn = 41000020;     // tier 1 of its group, worn in slot 0; a bag stack of it is its fodder
    private const int Expiring = 41000030; // upgraded with no fodder
    private TestGameSession test = null!;
    private LapenshardHandler handler = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [Shard] = new(1, 1, Shard + 1, 2, [], 500),
            [Last] = new(10, 2, 0, 0, [], 500),
            [Worn] = new(1, 3, Worn + 1, 2, [], 500),
            [Expiring] = new(1, 4, Expiring + 1, 0, [], 500),
        }));
        test.Start();
        handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = test.ItemMetadata };
        test.Session.Currency.ChangeMeso(10_000);
        test.TakeSent();
    }

    private void Send(byte command, System.Action<Maple2.PacketLib.Tools.ByteWriter> body) {
        handler.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            body(writer);
        }));
    }

    // The answer to a refused upgrade of the worn lapenshard (uid 0) in slot 0.
    private static string Failed(int id) => System.Convert.ToHexString(LapenshardPacket.Upgrade(0, id, (LapenshardSlot) 0, success: false).ToArray());

    [Test]
    public void AddLapenshard_NotHeldSendsNoPreview() {
        Send(3, writer => {
            writer.WriteLong(999);
            writer.WriteInt(Shard);
            writer.WriteInt(0);
        });

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void AddFodder_NotHeldSendsNoPreview() {
        Send(4, writer => {
            writer.WriteLong(999);
            writer.WriteInt(Shard);
            writer.WriteInt(0);
            writer.WriteInt(1);
        });

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Upgrade_UnknownShardTakesNothing() {
        Send(5, writer => {
            writer.WriteLong(0);
            writer.WriteInt(1234);
            writer.WriteInt(0);
            writer.WriteInt(0);
        });

        Assert.That(test.TakeSent().Select(System.Convert.ToHexString), Is.EqualTo(new[] { Failed(1234) }));
        Assert.That(test.Session.Currency.Meso, Is.EqualTo(10_000));
    }

    [Test]
    public void Upgrade_WrongFodderCountTakesNothing() {
        Send(5, writer => {
            writer.WriteLong(0);
            writer.WriteInt(Shard);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(55);
            writer.WriteInt(1);
        });

        Assert.That(test.TakeSent().Select(System.Convert.ToHexString), Is.EqualTo(new[] { Failed(Shard) }));
        Assert.That(test.Session.Currency.Meso, Is.EqualTo(10_000));
    }

    [Test]
    public void Upgrade_ShardNotEquippedTakesNothing() {
        Send(5, writer => {
            writer.WriteLong(0);
            writer.WriteInt(Shard);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(55);
            writer.WriteInt(2);
        });

        Assert.That(test.TakeSent().Select(System.Convert.ToHexString), Is.EqualTo(new[] { Failed(Shard) }));
        Assert.That(test.Session.Currency.Meso, Is.EqualTo(10_000));
    }

    private void SendUpgrade(long uid, int id, params (long Uid, int Amount)[] fodders) => Send(5, writer => {
        writer.WriteLong(uid);
        writer.WriteInt(id);
        writer.WriteInt(0);
        writer.WriteInt(fodders.Length);
        foreach ((long fodderUid, int amount) in fodders) {
            writer.WriteLong(fodderUid);
            writer.WriteInt(amount);
        }
    });

    // A worn last tier has no next item; the upgrade wrote 0 into the slot, which nothing could free after that.
    [Test]
    public void Upgrade_WornLastTier_RefusedAndKeepsSlot() {
        test.SavingConfig(test.Session);
        test.Register(TestGameSession.Metadata(Last));
        test.Session.Config.SetLapenshard((LapenshardSlot) 0, Last);
        test.TakeSent();

        SendUpgrade(0, Last);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Failed(Last) }));
        Assert.That(test.Session.Config.TryGetLapenshard((LapenshardSlot) 0), Is.EqualTo(Last));
        Assert.That(test.Session.Currency.Meso, Is.EqualTo(10_000));
    }

    // The worn upgrade stores the next tier with its cost at once (the slot was left to the next session save).
    [Test]
    public void Upgrade_WornShard_StoresTierAndCostTogether() {
        test.SavingConfig(test.Session);
        test.Register(TestGameSession.Metadata(Worn + 1, type: 21));
        Item fodder = test.Store(TestGameSession.Metadata(Worn, type: 21), amount: 2);
        Assume.That(test.Session.Item.Inventory.Add(fodder), Is.True);
        test.Session.Config.SetLapenshard((LapenshardSlot) 0, Worn);
        test.TakeSent();

        SendUpgrade(0, Worn, (fodder.Uid, 2));

        Assert.That(test.Session.Config.TryGetLapenshard((LapenshardSlot) 0), Is.EqualTo(Worn + 1));
        Assert.That(test.Session.Item.Inventory.Get(fodder.Uid), Is.Null);
        using var context = new Ms2Context(test.Options);
        IDictionary<LapenshardSlot, int>? stored = context.CharacterConfig.AsNoTracking()
            .SingleOrDefault(config => config.CharacterId == test.CharacterId)?.Lapenshards;
        Assert.That(stored != null && stored.TryGetValue((LapenshardSlot) 0, out int storedId) ? storedId : 0, Is.EqualTo(Worn + 1));
        Assert.That(context.Item.AsNoTracking().Count(item => item.OwnerId == test.CharacterId && item.ItemId == Worn), Is.Zero);
    }

    // The client's check before every lapenshard send (FUN_140c62520): not on a map with limit content 0x200 and not in
    // the battle stance. Before, all of them were served.
    [TestCase(LapenshardHandler.LapenshardLimitContent, false, ExpectedResult = false)]
    [TestCase(0, true, ExpectedResult = false)]
    [TestCase(LapenshardHandler.LapenshardLimitContent >> 1, false, ExpectedResult = true)]
    public bool WhereTheClientSendsNone_NothingChanges(int limitContent, bool stance) {
        test.EnterMap(TestGameSession.Map(90000100, limitContent: limitContent));
        test.SavingConfig(test.Session);
        test.Register(TestGameSession.Metadata(Worn + 1, type: 21));
        Item fodder = test.Store(TestGameSession.Metadata(Worn, type: 21), amount: 2);
        Assume.That(test.Session.Item.Inventory.Add(fodder), Is.True);
        test.Session.Config.SetLapenshard((LapenshardSlot) 0, Worn);
        if (stance) {
            test.Session.Player.InBattle = true;
            test.Session.Player.BackdateBattleStart(BattleStanceRules.RaceGraceMs + 1000);
        }
        test.TakeSent();

        SendUpgrade(0, Worn, (fodder.Uid, 2));

        bool upgraded = test.Session.Config.TryGetLapenshard((LapenshardSlot) 0) == Worn + 1;
        if (!upgraded) {
            // The dialog waits for the answer, so a refusal is one; the other sends wait for none.
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Failed(Worn) }));
            Assert.That(test.Session.Item.Inventory.Get(fodder.Uid)?.Amount, Is.EqualTo(2));
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(10_000));
            Send(2, writer => writer.WriteInt(0));
            Send(1, writer => {
                writer.WriteInt(1);
                writer.WriteLong(fodder.Uid);
            });
            Send(3, writer => {
                writer.WriteLong(fodder.Uid);
                writer.WriteInt(Worn);
                writer.WriteInt(0);
            });
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.Session.Config.TryGetLapenshard((LapenshardSlot) 0), Is.EqualTo(Worn));
        }
        return upgraded;
    }

    // An expired bag shard is not upgraded (the upgrade kept its end time).
    [Test]
    public void Upgrade_ExpiredBagShard_TakesNothing() {
        test.Register(TestGameSession.Metadata(Expiring + 1, type: 21));
        Item shard = test.Store(TestGameSession.Metadata(Expiring, type: 21));
        Assume.That(test.Session.Item.Inventory.Add(shard), Is.True);
        shard.ExpiryTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
        test.TakeSent();

        SendUpgrade(shard.Uid, Expiring);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Failed(Expiring) }));
        Assert.That(test.Session.Currency.Meso, Is.EqualTo(10_000));
        Assert.That(test.Session.Item.Inventory.Get(shard.Uid), Is.Not.Null);
    }
}
