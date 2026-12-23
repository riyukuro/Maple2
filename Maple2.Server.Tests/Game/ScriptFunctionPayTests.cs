using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// A script function's price (collectItem*, collectMeso) is taken before any of it runs: a talker who cannot pay gets
// no divorce step, present, exp or warp. The client has no script-function code, so the server is the only check. A collected 90000001-90000003 is mesos (KR npc 11000600 asks 10000 of 90000001).
// The npc, script and item ids are made up.
public class ScriptFunctionPayTests {
    private const int NpcId = 1000;
    private const int Material = 30000193;
    private const int Present = 30000145;

    private TestGameSession test = null!;

    private static ScriptFunctionMetadata Function(IList<ItemComponent> collect, long collectMeso = 0, long presentExp = 0, string divorce = "") =>
        new(NpcId, 21, ScriptType.Npc, 1, false, 0, "", "", "", 0, 0, "", "",
            [new ItemComponent(Present, 1, 1, ItemTag.None)], collect, 0, "", "", divorce, presentExp, collectMeso, 0, 0, false);

    // Runs the function of talk 21 after the talker got `material` of the material and `meso` mesos.
    private GameSession Run(ScriptFunctionMetadata function, int material, long meso, Action<TestGameSession>? setup = null,
            Action<GameSession>? beforeTalk = null) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Present));
        setup?.Invoke(test);
        if (material > 0) {
            test.Store(TestGameSession.Metadata(Material), material);
        }
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [NpcId] = new() { [21] = new() { [1] = function } },
        }));
        GameSession session = test.Start();
        session.Currency.Meso = meso;
        var content = new CinematicContent("", NpcTalkButton.Close, 1, [], []);
        var state = new ScriptState(21, ScriptStateType.Script, false, null, [content]);
        var script = new ScriptMetadata(NpcId, ScriptType.Npc, new Dictionary<int, ScriptState> { [21] = state });
        session.NpcScript = new NpcScriptManager(session, null, script, state, NpcTalkType.Talk);
        beforeTalk?.Invoke(session);
        test.TakeSent();
        session.NpcScript.ProcessScriptFunction();
        return session;
    }

    private static int Count(GameSession session, int itemId) => session.Item.Inventory.Find(itemId).Sum(item => item.Amount);

    [Test]
    public void MissingItems_GiveNothing() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)], presentExp: 10000), material: 9, meso: 0);
        Assert.Multiple(() => {
            Assert.That(Count(session, Material), Is.EqualTo(9));
            Assert.That(Count(session, Present), Is.EqualTo(0));
            Assert.That(session.Player.Value.Character.Exp, Is.EqualTo(0));
        });
    }

    [Test]
    public void TheItems_AreTakenForThePresent() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)]), material: 12, meso: 0);
        Assert.Multiple(() => {
            Assert.That(Count(session, Material), Is.EqualTo(2));
            Assert.That(Count(session, Present), Is.EqualTo(1));
        });
    }

    // The present's row is stored as it is given, so the price is stored taken at once too: with no session save (a
    // crash) the stored rows hold the take with the present, not the old material next to it.
    [Test]
    public void ThePrice_IsStoredTakenWithThePresent() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)]), material: 12, meso: 0);
        Assert.That(Count(session, Present), Is.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(Stored(Material), Is.EqualTo(2));
            Assert.That(Stored(Present), Is.EqualTo(1));
        });
    }

    // Mesos alone are stored taken with the present as well.
    [Test]
    public void AMesoPrice_IsStoredTakenWithThePresent() {
        GameSession session = Run(Function([], collectMeso: 1000), material: 0, meso: 1500);
        Assert.That(Count(session, Present), Is.EqualTo(1));
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.Character)
            .Single(row => row.Id == test.CharacterId).Currency.Meso, Is.EqualTo(500));
    }

    // A present that cannot be written keeps the price, items and mesos, in memory and stored.
    [Test]
    public void APresentNotStored_KeepsThePrice() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)], collectMeso: 1000), material: 12, meso: 1500,
            beforeTalk: _ => test.FailSave = TestGameSession.NewItem(Present));
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1500));
            Assert.That(Count(session, Material), Is.EqualTo(12));
            Assert.That(Stored(Material), Is.EqualTo(12));
            Assert.That(Count(session, Present), Is.EqualTo(0));
            Assert.That(Stored(Present), Is.EqualTo(0));
        });
    }

    // The client is told the present once (the reward window).
    [Test]
    public void ThePaidPresent_IsNamedToTheClient() {
        Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)]), material: 12, meso: 0);
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.NpcTalk), Is.EqualTo(1));
    }

    private int Stored(int itemId) {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount);
    }

    // 90000001 x10000 is 10000 mesos, not a bag item.
    [Test]
    public void ACollectedMesoItem_TakesMesos() {
        GameSession paid = Run(Function([new ItemComponent(90000001, -1, 10000, ItemTag.None)]), material: 0, meso: 15000);
        Assert.Multiple(() => {
            Assert.That(paid.Currency.Meso, Is.EqualTo(5000));
            Assert.That(Count(paid, Present), Is.EqualTo(1));
        });
        GameSession poor = Run(Function([new ItemComponent(90000001, -1, 10000, ItemTag.None)]), material: 0, meso: 9999);
        Assert.Multiple(() => {
            Assert.That(poor.Currency.Meso, Is.EqualTo(9999));
            Assert.That(Count(poor, Present), Is.EqualTo(0));
        });
    }

    // Mesos and items asked together: short items give the mesos back.
    [Test]
    public void ShortItems_KeepTheMesos() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)], collectMeso: 1000), material: 3, meso: 1500);
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1500));
            Assert.That(Count(session, Material), Is.EqualTo(3));
            Assert.That(Count(session, Present), Is.EqualTo(0));
        });
    }

    // presentExp goes through the exp manager (the client is sent the gain), not straight onto the character.
    [Test]
    public void PresentExp_IsAGain() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 1, ItemTag.None)], presentExp: 100), material: 1, meso: 0);
        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Character.Exp, Is.EqualTo(100));
            List<byte[]> sent = test.TakeSent();
            Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.ExpUp), Is.EqualTo(1));
            // The page's exp line: action 6 with an int64 (8 is the maid's mood).
            Assert.That(sent.Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk && packet[3] == 6)
                .Select(packet => BitConverter.ToInt64(packet, 4)), Is.EqualTo(new[] { 100L }));
            Assert.That(sent.Any(packet => TestGameSession.Op(packet) == SendOp.NpcTalk && packet[3] == 8), Is.False);
        });
    }

    // The price comes before a divorce step: a single talker's filing is refused, and the price comes back (the mesos
    // and the items), with no present.
    [Test]
    public void ARefusedDivorceStep_GivesThePriceBack() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)], collectMeso: 1000, divorce: DivorceRules.FunctionFile),
            material: 12, meso: 1500);
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1500));
            Assert.That(Count(session, Material), Is.EqualTo(12));
            Assert.That(Count(session, Present), Is.EqualTo(0));
        });
    }

    // A talker who cannot pay does not reach the divorce step (no refusal packet).
    [Test]
    public void AShortPrice_RunsNoDivorceStep() {
        GameSession session = Run(Function([new ItemComponent(Material, -1, 10, ItemTag.None)], divorce: DivorceRules.FunctionFile), material: 3, meso: 0);
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Wedding), Is.Empty);
        Assert.That(Count(session, Material), Is.EqualTo(3));
    }

    // presentGlobalDropBoxID at presentGlobalDropLevel: what the box rolls is given with the present (KR: Lileaf
    // 11001210 takes one 30000419 and rolls box 10000001 at level 50, always one 30000420). Paid only.
    private const int GlobalBox = 10000001, Dropped = 30000420;

    private static void WithGlobalBox(TestGameSession test) {
        test.Register(TestGameSession.Metadata(Dropped));
        var group = new GlobalDropItemBoxTable.Group(1, 50, 50, [new GlobalDropItemBoxTable.Group.DropCount(1, 100)], false, 0, 0);
        var item = new GlobalDropItemBoxTable.Item(Dropped, 0, 0, new GlobalDropItemBoxTable.Range<int>(1, 1), 1, 1, [], false);
        test.SetServerTable(new GlobalDropItemBoxTable(
            new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>> { [GlobalBox] = new() { [1] = [group] } },
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>> { [1] = [item] }));
    }

    [Test]
    public void TheGlobalBoxDrop_IsRolledForThePaidTalker() {
        ScriptFunctionMetadata function = Function([new ItemComponent(Material, -1, 1, ItemTag.None)]) with { GlobalDropBoxId = GlobalBox, GlobalDropLevel = 50 };
        GameSession paid = Run(function, material: 1, meso: 0, setup: WithGlobalBox);
        Assert.That(Count(paid, Dropped), Is.EqualTo(1));
        GameSession poor = Run(function, material: 0, meso: 0, setup: WithGlobalBox);
        Assert.That(Count(poor, Dropped), Is.EqualTo(0));
    }

    // The box's level is the row's, not the talker's: at level 49 the level-50 group gives nothing.
    [Test]
    public void TheGlobalBoxDrop_UsesTheRowsLevel() {
        ScriptFunctionMetadata function = Function([new ItemComponent(Material, -1, 1, ItemTag.None)]) with { GlobalDropBoxId = GlobalBox, GlobalDropLevel = 49 };
        GameSession session = Run(function, material: 1, meso: 0, setup: WithGlobalBox);
        Assert.That(Count(session, Dropped), Is.EqualTo(0));
    }

    // skillID / skillLevel: the additional effect is put on the talker who paid (KR: the Altar of Rage, 11000674
    // script 11, puts on 70000030 level 1). A talker who cannot pay gets no effect.
    [TestCase(1, true)]
    [TestCase(0, false)]
    public void TheFunctionsEffect_IsPutOnThePaidTalker(int material, bool expected) {
        const int effect = 70000030;
        ScriptFunctionMetadata function = Function([new ItemComponent(Material, -1, 1, ItemTag.None)]) with { EffectId = effect, EffectLevel = 1 };
        GameSession session = Run(function, material, meso: 0, beforeTalk: talker => TriggerTestBase.WithEffect(talker.Field!, talker.Player, effect));
        Assert.That(session.Player.Buffs.HasBuff(effect, 1), Is.EqualTo(expected));
    }
}
