using System;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The options kept from a remake scroll: they and the scroll used up for them are one store. Refused, the item keeps its
// old options, the player is told and the result goes on waiting for the choice.
public class KeptScrollOptionsMySqlTests : MySqlSessionTests {
    private const int EarringId = 11200962, ScrollId = 20300962;

    private Item item = null!, scroll = null!;

    [SetUp]
    public void SetUp() {
        Login();
        Item earring = test.Store(TestGameSession.Metadata(EarringId, slot: EquipSlot.EA, type: 1, slotMax: 1), rarity: 4);
        Item scrolls = test.Store(Stack(ScrollId), amount: 3);
        Start();
        item = session.Item.Inventory.Get(earring.Uid)!;
        scroll = session.Item.Inventory.Get(scrolls.Uid)!;
        item.Stats = Options(1);
        SaveAll();

        // The change: a scroll used up in memory and a result waiting for the choice.
        Assert.That(session.Item.Inventory.Consume(scroll.Uid, 1), Is.True);
        Item result = item.Clone();
        result.Stats = Options(7);
        session.ChangeAttributesScrollItem = result;
        test.TakeSent();
    }

    private static ItemStats Options(int strength) {
        var stats = new ItemStats();
        stats[ItemStats.Type.Random].Basic[BasicAttribute.Strength] = new BasicOption(strength);
        return stats;
    }

    private void Select() => new ChangeAttributesScrollHandler {
        TableMetadata = test.TableMetadata,
        ItemStatsCalc = new Maple2.Server.Game.Util.ItemStatsCalculator { TableMetadata = test.TableMetadata },
    }.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(3);
        writer.WriteLong(item.Uid);
    }));

    private static int Strength(Item of) => of.Stats![ItemStats.Type.Random].Basic[BasicAttribute.Strength].Value;

    private (int Options, int Scrolls) Stored() {
        using GameStorage.Request db = test.Storage.Context();
        return (Strength(db.GetItem(item.Uid)!), StoredCount(ScrollId));
    }

    private void Stop(string at) {
        switch (at) {
            case "item":
                test.FailSave = context => {
                    foreach (var entry in context.ChangeTracker.Entries<Maple2.Database.Model.Item>()) {
                        if (entry.Entity.Id == item.Uid && entry.State != EntityState.Unchanged) {
                            return true;
                        }
                    }
                    return false;
                };
                break;
            case "scroll":
                test.FailSave = context => {
                    foreach (var entry in context.ChangeTracker.Entries<Maple2.Database.Model.Item>()) {
                        if (entry.Entity.Id == scroll.Uid && entry.State != EntityState.Unchanged) {
                            return true;
                        }
                    }
                    return false;
                };
                break;
            case "commit":
                FailCommit(stored: false);
                break;
            case "answer":
                FailCommit(stored: true);
                break;
        }
    }

    [Test]
    public void TheOptionsKept_AreStoredWithTheScroll([Values("none", "item", "scroll", "commit", "answer")] string at) {
        Assert.That(Stored(), Is.EqualTo((1, 3)));
        Stop(at);

        Select();

        test.FailSave = null;
        bool kept = at is "none" or "answer";
        Assert.That(Stored(), Is.EqualTo(kept ? (7, 2) : (1, 3)));
        Assert.That((Strength(item), scroll.Amount), Is.EqualTo((kept ? 7 : 1, 2)));
        Assert.That(session.ChangeAttributesScrollItem, kept ? Is.Null : Is.Not.Null);
        string refused = Convert.ToHexString(ChangeAttributesScrollPacket.Error(
            ChangeAttributesScrollError.s_itemremake_scroll_error_server_fail_apply_before_option).ToArray());
        Assert.That(test.TakeSent().ConvertAll(Convert.ToHexString), kept ? Does.Not.Contain(refused) : Does.Contain(refused));

        if (!kept) {
            Select();
            Assert.That((Strength(item), session.ChangeAttributesScrollItem), Is.EqualTo((7, (Item?) null)));
            Assert.That(Stored(), Is.EqualTo((7, 2)));
        }
        test.Errors.Clear();
    }
}
