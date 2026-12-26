using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The enchant dialog's item choice (UIItemEnchantDialog::OnSelectItem, uiitemenchantdialog.cpp:721). For an item that
// can be enchanted the client asks for the stage and sends the npc talk's event 1; for one that cannot it empties its
// slot and sends the event alone, which nothing answered: the window and the npc stayed as they were. The rows are
// scriptEventCondition's: 1198 is the select line of a +15 item, 1 the fail line of error 1.
public class ItemEnchantPickTests {
    private const int Npc = 11000508, Master = 31, Gear = 11400001, Other = 11400002;

    // The talk with a field npc (NpcTalk 4), and the one without (NpcTalk 6, the npc and script id first).
    [Test]
    public void AnItemAtTheLastGrade_GetsTheLineOfThatGrade([Values(4, 6)] int mode) {
        (TestGameSession test, GameSession session, Item gear) = Start(enchants: 15);
        Pick(test, session, mode, gear.Uid);
        Assert.That(Sent(test), Is.EqualTo(new[] { Line("l1198") }));
    }

    [Test]
    public void AnItemThatCannotBeEnchanted_GetsTheInvalidItemLine([Values(4, 6)] int mode, [Values("limit broken", "time limit")] string why) {
        (TestGameSession test, GameSession session, Item gear) = Start(enchants: 3);
        switch (why) {
            case "limit broken":
                gear.LimitBreak = new ItemLimitBreak { Level = 1 };
                break;
            default:
                gear.ExpiryTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
                break;
        }
        Pick(test, session, mode, gear.Uid);
        Assert.That(Sent(test), Is.EqualTo(new[] { Line("l1") }));
    }

    // The stage request of such an item answers with the staged item and the line: no second line.
    [Test]
    public void AnItemThatCanBeEnchanted_AndOneThePlayerDoesNotHave_GetNothingMore([Values(4, 6)] int mode) {
        (TestGameSession test, GameSession session, Item gear) = Start(enchants: 14);
        Pick(test, session, mode, gear.Uid);
        Pick(test, session, mode, gear.Uid + 1000);
        Assert.That(Sent(test), Is.Empty);
    }

    // The player's lock keeps an item from being sold, traded, dropped or dismantled, not from being enchanted (the lock
    // window says so): the pick gets no refusal and the item stays staged.
    [Test]
    public void ALockedItem_IsEnchantedLikeAnyOther([Values(4, 6)] int mode) {
        (TestGameSession test, GameSession session, Item gear) = Start(enchants: 3);
        gear.IsLocked = true;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();
        Pick(test, session, mode, gear.Uid);
        Assert.Multiple(() => {
            Assert.That(Sent(test), Is.Empty);
            Assert.That(session.ItemEnchant.Type, Is.EqualTo(EnchantType.Ophelia));
        });
    }

    // An npc whose script has no such line: the client's own notice (ItemEnchant 12, error 1).
    [Test]
    public void AnNpcWithoutALine_LeavesTheClientsNotice() {
        (TestGameSession test, GameSession session, Item gear) = Start(enchants: 15, lines: []);
        Pick(test, session, 4, gear.Uid);
        Assert.That(Sent(test), Is.EqualTo(new[] { Convert.ToHexString(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_invalid_item).ToArray()) }));
    }

    // The client's slot is empty after such a pick: the item staged before is not enchanted by a later request.
    [Test]
    public void APickThatCannotBeEnchanted_DropsTheStagedItem() {
        (TestGameSession test, GameSession session, Item gear) = Start(enchants: 15);
        Item other = session.Item.Inventory.Find(Other).Single();
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, other.Uid), Is.True);
        Pick(test, session, 4, gear.Uid);
        Assert.Multiple(() => {
            Assert.That(session.ItemEnchant.Type, Is.EqualTo(EnchantType.None));
            Assert.That(session.ItemEnchant.Enchant(other.Uid), Is.False);
        });
    }

    private static void Pick(TestGameSession test, GameSession session, int mode, long uid) {
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte((byte) mode);
            if (mode == 6) {
                writer.WriteInt(Npc);
                writer.WriteInt(Master);
            }
            writer.WriteShort(1);
            writer.WriteLong(uid);
        }));
    }

    private static string Line(string text) => Convert.ToHexString(NpcTalkPacket.Update(new ScriptContent(text, "", "")).ToArray());

    private static IEnumerable<string> Sent(TestGameSession test) => test.TakeSent().Select(Convert.ToHexString);

    private static (TestGameSession, GameSession, Item) Start(int enchants, int[]? lines = null) {
        var test = new TestGameSession();
        long uid = test.Store(TestGameSession.Metadata(Gear, EquipSlot.CL, type: 1)).Uid;
        test.Store(TestGameSession.Metadata(Other, EquipSlot.CL, type: 1));
        CinematicEventScript[] events = (lines ?? [1, 2, 1198, 1999])
            .Select(id => new CinematicEventScript(id, [new ScriptContent($"l{id}", "", "")])).ToArray();
        test.Register(new ScriptMetadata(Npc, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [Master] = new(Master, ScriptStateType.Script, false, null, [new CinematicContent("", NpcTalkButton.None, 0, [], events)]),
        }));
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        test.SetServerTable(new ScriptEventConditionTable(new Dictionary<ScriptEventType, Dictionary<int, ScriptEventConditionMetadata>> {
            [ScriptEventType.EnchantSelect] = new() {
                [1198] = Row(1198, ScriptEventType.EnchantSelect, ItemEnchantError.s_itemenchant_unknown_err, [15]),
                [1999] = Row(1999, ScriptEventType.EnchantSelect, ItemEnchantError.s_itemenchant_unknown_err, []),
            },
            [ScriptEventType.EnchantFail] = new() {
                [1] = Row(1, ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_invalid_item, []),
                [2] = Row(2, ScriptEventType.EnchantFail, ItemEnchantError.s_itemenchant_lack_ingredient, []),
            },
        }));
        test.SetServerTable(new ConstantsTable(
            bagSlotTabGameCount: [48, 48], bagSlotTabSkinCount: [48, 48], bagSlotTabSummonCount: [48, 48],
            bagSlotTabMaterialCount: [48, 48], bagSlotTabMasteryCount: [48, 48], bagSlotTabLifeCount: [48, 48],
            bagSlotTabQuestCount: [48, 48], bagSlotTabGemCount: [48, 48], bagSlotTabPetCount: [48, 48],
            bagSlotTabActiveSkillCount: [48, 48], bagSlotTabCoinCount: [48, 48], bagSlotTabBadgeCount: [48, 48],
            bagSlotTabMiscCount: [48, 48], bagSlotTabLapenShardCount: [48, 48], bagSlotTabPieceCount: [48, 48],
            EnchantMasterScriptID: Master));
        GameSession session = test.Start();
        session.NpcScript = new NpcScriptManager(session, events);
        // The bag's own item: Store hands back the row it saved, the session works on its loaded copy.
        Item gear = session.Item.GetGear(uid)!;
        gear.Enchant = new ItemEnchant(enchants);
        test.TakeSent();
        return (test, session, gear);
    }

    private static ScriptEventConditionMetadata Row(int id, ScriptEventType type, ItemEnchantError error, int[] levels) =>
        new(id, type, error, 0, levels, 0, EnchantDamageType.None, EnchantResult.None);
}
