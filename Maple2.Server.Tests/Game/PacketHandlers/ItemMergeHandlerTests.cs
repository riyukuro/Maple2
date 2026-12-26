using Maple2.Tools;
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
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The item merge (empower) dialog, in the order KMS2 sends: the smith speaks after the staged item's
// material list and after each result, with no request from the client.
public class ItemMergeHandlerTests {
    private const int SmithState = 10;
    private static readonly ScriptContent Staged = new("staged", "", "");
    private static readonly ScriptContent Done = new("done", "", "");

    private TestGameSession test = null!;
    private readonly ItemMergeHandler handler = new();
    private Item gear = null!;
    private Item crystal = null!;
    private Item revertScroll = null!;

    private static ScriptState State() => new(SmithState, ScriptStateType.Script, false, null, [
        new CinematicContent("", NpcTalkButton.None, 0, [], [new CinematicEventScript(8001, [Staged]), new CinematicEventScript(8002, [Done])]),
    ]);

    private GameSession Login(bool script = true, int crystals = 2, int materials = 10, ItemTag crystalTag = ItemTag.None, ItemComponent[]? rows = null) {
        test = new TestGameSession();
        ItemMetadata gearMetadata = TestGameSession.Metadata(11400001, EquipSlot.CL, type: 1);
        gearMetadata = gearMetadata with { Limit = gearMetadata.Limit with { Level = 50 } };
        ItemMetadata crystalMetadata = TestGameSession.Metadata(37000002, type: 19);
        crystalMetadata = crystalMetadata with { Limit = crystalMetadata.Limit with { Level = 60 }, Property = crystalMetadata.Property with { Tag = crystalTag } };
        gear = test.Store(gearMetadata);
        crystal = test.Store(crystalMetadata, amount: crystals);
        ItemMetadata materialMetadata = TestGameSession.Metadata(40100001, type: 2);
        test.Store(materialMetadata with { Property = materialMetadata.Property with { Tag = ItemTag.Onix } }, amount: materials);
        revertScroll = test.Store(TestGameSession.Metadata(31000001, function: new ItemMetadataFunction(ItemFunction.ItemMergeRevert, "ItemMergeRevert",
            ItemMergeManager.RevertSlot(gearMetadata).ToString(), false)));
        var option = new ItemMergeTable.Option([new ItemMergeTable.Range<int>(5, 5)], [new ItemMergeTable.Range<int>(0, 0)], [1]);
        test.SetServerTable(new ItemMergeTable(new Dictionary<int, Dictionary<int, ItemMergeTable.Entry>> {
            [37000002] = new() {
                [0] = new ItemMergeTable.Entry(0, 100, rows ?? [new ItemComponent(0, 0, 3, ItemTag.Onix)], new Dictionary<BasicAttribute, ItemMergeTable.Option> { [BasicAttribute.Strength] = option },
                    new Dictionary<SpecialAttribute, ItemMergeTable.Option>()),
            },
        }));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { MergeSmithScriptID = SmithState });
        if (script) {
            test.Register(new ScriptMetadata(Constant.EmpowermentNpc, ScriptType.Npc, new Dictionary<int, ScriptState> { [SmithState] = State() }));
        }
        GameSession session = test.Start();
        session.Currency.Meso = 1000;
        test.TakeSent();
        return session;
    }

    private void Send(GameSession session, byte command, params long[] uids) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(ItemWindowCommands.Merge(command));
            foreach (long uid in uids) {
                writer.WriteLong(uid);
            }
        }));
    }

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    [Test]
    public void Stage_SendsTheMaterialsThenTheSmithsFirstLine() {
        GameSession session = Login();

        Send(session, 1, gear.Uid);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(ItemMergePacket.Stage([crystal.Uid])),
            Hex(NpcTalkPacket.Update(Staged)),
        }));
    }

    // With ItemMerge off the client has no merge window (uiinventorydialog.cpp:998): a stage gets no answer.
    [Test]
    public void Stage_WithItemMergeOff_IsDropped() {
        GameSession session = Login(script: false);
        test.SetFeaturesOff(ItemMergeHandler.Feature);

        Send(session, 1, gear.Uid);

        Assert.That(test.TakeSentOps(), Is.Empty);
    }

    [Test]
    public void Stage_WithoutTheScriptSendsTheMaterialsOnly() {
        GameSession session = Login(script: false);

        Send(session, 1, gear.Uid);

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ItemMerge }));
    }

    // The crystal's preview is not followed by a line.
    [Test]
    public void SelectCrystal_SendsThePreviewOnly() {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        test.TakeSent();

        Send(session, 2, gear.Uid, crystal.Uid);

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ItemMerge }));
    }

    // The crystal, the meso, the result, then the smith's second line; again on the next merge of another item.
    [Test]
    public void Empower_SendsTheResultThenTheSmithsSecondLine() {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ItemInventory, SendOp.ItemInventory, SendOp.Meso, SendOp.ItemMerge, SendOp.NpcTalk }));
        Assert.That(sent[3][2], Is.EqualTo(ClientVersion.IsGms2 ? 3 : 5));
        Assert.That(Convert.ToHexString(sent[4]), Is.EqualTo(Hex(NpcTalkPacket.Update(Done))));
        Assert.That(session.Currency.Meso, Is.EqualTo(900));
        Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats!.HasMergeOption, Is.True);
        Assert.That(test.Errors, Is.Empty);
    }

    // Spends every meso left when the first item packet of a step is sent (a material, the crystal or the revert
    // item leaving the inventory): a take on another thread in the middle of the step. Returns what it took.
    private Func<long> SpendAtTheFirstItemPacket(GameSession session) {
        long spent = -1;
        test.OnSend = packet => {
            if (spent >= 0 || TestGameSession.Op(packet) != SendOp.ItemInventory) {
                return;
            }
            long left = session.Currency.Meso;
            spent = session.Currency.TryTakeMeso(left, notify: false) ? left : 0;
        };
        return () => spent;
    }

    // A spend while the materials are taken: the price was taken first, so only what was left could go, and the
    // merge is done. Before, the price was taken after the materials; that take threw on the short balance, and the
    // materials and the crystal were gone with no merge.
    [Test]
    public void Empower_PaysBeforeTheMaterialsAreTaken() {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        test.TakeSent();
        Func<long> spent = SpendAtTheFirstItemPacket(session);

        Assert.DoesNotThrow(() => Send(session, 3, gear.Uid, crystal.Uid));

        Assert.Multiple(() => {
            Assert.That(spent(), Is.EqualTo(900));
            Assert.That(session.Currency.Meso, Is.EqualTo(0));
            Assert.That(Materials(session), Is.EqualTo(7));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats?.HasMergeOption ?? false, Is.True);
        });
    }

    // The same for the revert: its price is taken before the revert item.
    [Test]
    public void Revert_PaysBeforeTheRevertItemIsTaken() {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        // Rarity 4: a price above 0 (the stored items are of rarity 1, whose revert is free).
        session.Item.Inventory.Get(gear.Uid)!.Rarity = 4;
        session.Item.Inventory.Get(revertScroll.Uid)!.Rarity = 4;
        long price = ItemMergeManager.RevertPrice(session.Item.Inventory.Get(gear.Uid)!);
        Assert.That(price, Is.GreaterThan(0));
        session.Currency.Meso = price + 50;
        test.TakeSent();
        Func<long> spent = SpendAtTheFirstItemPacket(session);

        Assert.DoesNotThrow(() => Send(session, 6, revertScroll.Uid, gear.Uid));

        Assert.Multiple(() => {
            Assert.That(spent(), Is.EqualTo(50));
            Assert.That(session.Currency.Meso, Is.EqualTo(0));
            Assert.That(session.Item.Inventory.Get(revertScroll.Uid), Is.Null);
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats!.HasMergeOption, Is.False);
        });
    }

    // An item that already has an option: the choice (mode 4) has no line; the pick's result (mode 5) has.
    [KmsClientOnly]
    [Test]
    public void Choice_TheLineFollowsTheResult() {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);
        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ItemInventory, SendOp.ItemInventory, SendOp.Meso, SendOp.ItemMerge }));
        Assert.That(sent[3][2], Is.EqualTo(4));

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteBool(true);
        }));
        sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ItemMerge, SendOp.NpcTalk }));
        Assert.That(Convert.ToHexString(sent[1]), Is.EqualTo(Hex(NpcTalkPacket.Update(Done))));
    }

    [Test]
    public void SmithLine() {
        ScriptState state = State();
        var random = new Random(1);
        Assert.That(ItemMergeManager.SmithLine(state, ItemMergeManager.StagedTalk, random), Is.EqualTo(Staged));
        Assert.That(ItemMergeManager.SmithLine(state, ItemMergeManager.ResultTalk, random), Is.EqualTo(Done));
        Assert.That(ItemMergeManager.SmithLine(state, 2, random), Is.Null);
        Assert.That(ItemMergeManager.SmithLine(state with { Contents = [] }, 0, random), Is.Null);
    }

    private static int Materials(GameSession session) => session.Item.Inventory.Find(ItemTag.Onix).Sum(item => item.Amount);

    // A refusal while nothing waits for a choice: the error, then the answer that ends the dialog's wait. The global
    // client's dialog has no such wait, it gets the error alone.
    private static string[] Refused(ItemMergeError error) => ClientVersion.IsGms2
        ? [Hex(ItemMergePacket.Error(error))]
        : [Hex(ItemMergePacket.Error(error)), Hex(ItemMergePacket.NoPendingChoice())];

    // Each refusal of the merge: its error, and nothing paid or used up.
    [TestCase(99, 10, ItemMergeError.s_item_merge_option_error_lack_meso)]
    [TestCase(1000, 2, ItemMergeError.s_item_merge_option_error_lack_material)]
    public void Empower_RefusedTakesNothing(long meso, int materials, ItemMergeError error) {
        GameSession session = Login(materials: materials);
        session.Currency.Meso = meso;
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(Refused(error)));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Materials(session), Is.EqualTo(materials));
            Assert.That(session.Item.Inventory.Get(crystal.Uid)!.Amount, Is.EqualTo(2));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats?.HasMergeOption ?? false, Is.False);
        });
    }

    // Two material rows naming one tag: 4 held covers each row of 3 but not both; refused before the meso, the
    // crystal or a material is taken.
    [Test]
    public void Empower_RowsSharingATagAddUp() {
        GameSession session = Login(materials: 4, rows: [new ItemComponent(0, 0, 3, ItemTag.Onix), new ItemComponent(0, 0, 3, ItemTag.Onix)]);
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Is.EqualTo(Refused(ItemMergeError.s_item_merge_option_error_lack_material)));
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(Materials(session), Is.EqualTo(4));
            Assert.That(session.Item.Inventory.Get(crystal.Uid)!.Amount, Is.EqualTo(2));
        });
    }

    // A crystal that was not picked, and an item that was not staged.
    [Test]
    public void Empower_WithoutThePickOrTheStageTakesNothing() {
        GameSession session = Login();
        Send(session, 3, gear.Uid, crystal.Uid);
        Send(session, 1, gear.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.That(session.Currency.Meso, Is.EqualTo(1000));
        Assert.That(Materials(session), Is.EqualTo(10));
        Assert.That(session.Item.Inventory.Get(crystal.Uid)!.Amount, Is.EqualTo(2));
    }

    // Two requests with one crystal: the first uses it, the second is refused before its materials are taken.
    [Test]
    public void Empower_TwiceWithOneCrystalPaysOnce() {
        GameSession session = Login(crystals: 1);
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(Refused(ClientVersion.IsGms2
                ? ItemMergeError.s_item_merge_option_error_invalid_mergeitem // its window picks the item again first
                : ItemMergeError.s_item_merge_option_error_invalid_material)));
            Assert.That(session.Currency.Meso, Is.EqualTo(900));
            Assert.That(Materials(session), Is.EqualTo(7));
            Assert.That(session.Item.Inventory.Get(crystal.Uid), Is.Null);
        });
    }

    // Two requests on an item that has an option: the first waits for the choice, the second is refused and
    // pays nothing.
    [KmsClientOnly]
    [Test]
    public void Empower_WhileAChoiceIsOpenTakesNothing() {
        GameSession session = Login(crystals: 3);
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Hex(ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_unknown)),
                Hex(ItemMergePacket.PendingChoice(gear.Id, gear.Uid, Pending(session)!.Roll)),
            }));
            Assert.That(session.Currency.Meso, Is.EqualTo(800));
            Assert.That(Materials(session), Is.EqualTo(4));
            Assert.That(session.Item.Inventory.Get(crystal.Uid)!.Amount, Is.EqualTo(1));
        });
    }

    // A crystal locked (or still unlocking) after it was picked is not taken, and nothing else is.
    [TestCase(false)]
    [TestCase(true)]
    public void Empower_ALockedCrystalTakesNothing(bool unlocking) {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Item held = session.Item.Inventory.Get(crystal.Uid)!;
        if (unlocking) {
            held.UnlockTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        } else {
            held.IsLocked = true;
        }
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(Refused(ItemMergeError.s_item_merge_option_error_invalid_material)));
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(Materials(session), Is.EqualTo(10));
            Assert.That(session.Item.Inventory.Get(crystal.Uid)!.Amount, Is.EqualTo(2));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats?.HasMergeOption ?? false, Is.False);
        });
    }

    // A crystal with the materials' tag does not pay for a material too: one crystal and two materials are short
    // of the three materials, and the refusal takes nothing (the materials were taken, then the crystal refused).
    [Test]
    public void Empower_TheCrystalDoesNotCountAsAMaterial() {
        GameSession session = Login(crystals: 1, materials: 2, crystalTag: ItemTag.Onix);
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        test.TakeSent();

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(Refused(ItemMergeError.s_item_merge_option_error_lack_material)));
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(Materials(session), Is.EqualTo(3));
            Assert.That(session.Item.Inventory.Get(crystal.Uid), Is.Not.Null);
        });
    }

    // A locked revert item is refused as no revert item, and nothing is taken.
    [Test]
    public void Revert_ALockedRevertItemTakesNothing() {
        GameSession session = Login();
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        session.Item.Inventory.Get(revertScroll.Uid)!.IsLocked = true;
        long meso = session.Currency.Meso;
        test.TakeSent();

        Send(session, 6, revertScroll.Uid, gear.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Hex(ItemMergePacket.Error(ItemMergeError.s_item_merge_option_error_invalid_merge_scroll)),
            }));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(session.Item.Inventory.Get(revertScroll.Uid), Is.Not.Null);
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats!.HasMergeOption, Is.True);
        });
    }

    // Two empowers of the item: the second rolls a result the player has to pick (a pending choice).
    private void EmpowerTwice(GameSession session) {
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        test.TakeSent();
    }

    private static PendingItemResult? Pending(GameSession session) => session.PendingItem.Get(PendingItemKind.Merge);

    private void Choose(GameSession session, bool keepNew) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(4);
        writer.WriteBool(keepNew);
    }));

    // The dialog's load request (mode 0): no pending choice; a pending one with its roll; a pending one whose item
    // left the bag is answered missing, and waits for the item to come back.
    [KmsClientOnly]
    [Test]
    public void Info_AnswersThePendingChoice() {
        GameSession session = Login();
        Send(session, 0);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemMergePacket.NoPendingChoice()) }));

        EmpowerTwice(session);
        MergeRoll roll = Pending(session)!.Roll;
        Send(session, 0);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemMergePacket.PendingChoice(gear.Id, gear.Uid, roll)) }));

        Assert.That(session.Item.Inventory.Remove(gear.Uid, out Item? left), Is.True);
        test.TakeSent();
        Send(session, 0);
        Assert.That(session.Item.Inventory.Add(left!, commit: true), Is.True);
        Assert.That(Convert.ToHexString(test.TakeSent().First()), Is.EqualTo(Hex(ItemMergePacket.PendingItemMissing(gear.Id))));
        Send(session, 0);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(ItemMergePacket.PendingChoice(gear.Id, gear.Uid, roll)),
        }));
    }

    // A pick with nothing pending is an unknown error; keeping the old option sends the item as it is and the
    // smith's line, and the choice is gone; a pending item that left the bag is an invalid merge item.
    [KmsClientOnly]
    [Test]
    public void Choice_KeepOldAndRefusals() {
        GameSession session = Login(crystals: 3);
        Choose(session, true);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(Refused(ItemMergeError.s_item_merge_option_error_unknown)));

        EmpowerTwice(session);
        string before = Hex(ItemMergePacket.Empower(session.Item.Inventory.Get(gear.Uid)!));
        Choose(session, false);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { before, Hex(NpcTalkPacket.Update(Done)) }));
        Assert.That(Pending(session), Is.Null);

        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);
        Send(session, 3, gear.Uid, crystal.Uid);
        Assert.That(Pending(session), Is.Not.Null);
        Assert.That(session.Item.Inventory.Remove(gear.Uid, out _), Is.True);
        test.TakeSent();
        Choose(session, true);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(Refused(ItemMergeError.s_item_merge_option_error_invalid_mergeitem)));
    }

    // A revert while a choice is pending is an unknown error; one without its price in mesos is lack-meso. Neither
    // takes the revert item, the mesos or the item's option.
    [TestCase(true)]
    [TestCase(false)]
    public void Revert_RefusedTakesNothing(bool pendingChoice) {
        if (pendingChoice && ClientVersion.IsGms2) Assert.Ignore("the global client has no choice between two options");
        GameSession session = Login();
        if (pendingChoice) {
            EmpowerTwice(session);
        } else {
            Send(session, 1, gear.Uid);
            Send(session, 2, gear.Uid, crystal.Uid);
            Send(session, 3, gear.Uid, crystal.Uid);
            session.Item.Inventory.Get(gear.Uid)!.Rarity = 4;
            session.Item.Inventory.Get(revertScroll.Uid)!.Rarity = 4;
            session.Currency.Meso = ItemMergeManager.RevertPrice(session.Item.Inventory.Get(gear.Uid)!) - 1;
        }
        long meso = session.Currency.Meso;
        test.TakeSent();

        Send(session, 6, revertScroll.Uid, gear.Uid);

        ItemMergeError error = pendingChoice ? ItemMergeError.s_item_merge_option_error_unknown : ItemMergeError.s_item_merge_option_error_lack_meso;
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemMergePacket.Error(error)) }));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(session.Item.Inventory.Get(revertScroll.Uid), Is.Not.Null);
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Stats!.HasMergeOption, Is.True);
        });
    }

    // A merge is stored at once and whole: the price, the crystal and the materials taken, and the merged item. A
    // session save after it writes the same.
    private void Saving(GameSession session) {
        test.SavingConfig(session);
        session.Survival = new SurvivalManager(session);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler))!.SetValue(session, new Maple2.Tools.Scheduler.EventQueue(Serilog.Log.Logger));
    }

    private (long Meso, int Crystals, int Materials, bool Merged) Stored(GameSession session) {
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        long meso = context.Character.AsNoTracking().Single(row => row.Id == session.CharacterId).Currency.Meso;
        List<Maple2.Database.Model.Item> rows = context.Item.AsNoTracking().Where(row => row.OwnerId == session.CharacterId).ToList();
        int crystals = rows.Where(row => row.ItemId == 37000002).Sum(row => row.Amount);
        int materials = rows.Where(row => row.ItemId == 40100001).Sum(row => row.Amount);
        bool merged = db.GetItem(gear.Uid)?.Stats?.HasMergeOption ?? false;
        return (meso, crystals, materials, merged);
    }

    [Test]
    public void Empower_IsStoredWholeAtOnce() {
        GameSession session = Login();
        Saving(session);
        Assume.That(session.SessionSave(), Is.True, "the save before the merge");
        Assume.That(Stored(session), Is.EqualTo((1000L, 2, 10, false)));
        Send(session, 1, gear.Uid);
        Send(session, 2, gear.Uid, crystal.Uid);

        Send(session, 3, gear.Uid, crystal.Uid);

        Assert.That(Stored(session), Is.EqualTo((900L, 1, 7, true)));
        Assert.That(session.SessionSave(), Is.True);
        Assert.That(Stored(session), Is.EqualTo((900L, 1, 7, true)));
    }
}
