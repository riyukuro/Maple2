using System;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A portal with its own quest mask (the xblock's MaskQuestID and MaskQuestState): the client shows it and lets the
// player use it exactly while the mask passes (CPortal::FUN_14169d0e0, portal.cpp:477; CQuestMaskTable::CheckPortal,
// questmasktable.cpp:294), whatever its enable flag; FieldManager.UsePortal refuses it otherwise, with no answer. The
// masks are KR field 02000146's portal 23034 ("50100620,50100620" / "1,2": from the quest's start until it is
// rewarded) and 02000487's portals 2 ("10003463,10003464" / "1": the lists' counts differ, so no mask) and 10
// ("10003463,10003464" / "0,1": mode 0 is never reached). The target portal is made up.
public class QuestMaskPortalTests : TriggerTestBase {
    private const int MaskQuest = 50100620;

    private static Portal Masked(int id, int targetPortalId, Vector3 position, bool enabled, string ids, string states) {
        return new Portal(id, 0, targetPortalId, PortalType.Field, PortalActionType.Interact, position, Vector3.Zero,
            new Vector3(100, 100, 100), 0, 0, true, true, enabled, MaskQuestId: ids, MaskQuestState: states);
    }

    private void StartWithPortals(bool enabled, string ids = "50100620,50100620", string states = "1,2") {
        Start();
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(Field, System.Activator.CreateInstance(portals.FieldType));
        // The arrival's invincible window reads the player's field tick.
        typeof(Actor<Player>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, Field);
        Field.SpawnPortal(Masked(1, 2, Vector3.Zero, enabled, ids, states) with { TargetMapId = Field.MapId }, Vector3.Zero);
        Field.SpawnPortal(new Portal(2, Field.MapId, 1, PortalType.Field, PortalActionType.Interact, new Vector3(900, 0, 0), Vector3.Zero,
            new Vector3(100, 100, 100), 0, 0, true, true, true), new Vector3(900, 0, 0));
        test.TakeSent();
    }

    private static Func<int, (QuestState?, bool)> Quests(QuestState? state, bool met) => id => id == MaskQuest ? (state, met) : (null, false);

    [Test]
    public void ParsePortalMask_ReadsEachPairAsARange() {
        QuestMaskNpcTable.Mask mask = QuestMaskRules.ParsePortalMask("50100620,50100620", "1,2");
        Assert.Multiple(() => {
            Assert.That(mask.Enable, Is.True);
            Assert.That(mask.Ranges, Is.EqualTo(new[] { new QuestMaskNpcTable.Range(MaskQuest, 1, MaskQuest, 2) }));
            Assert.That(QuestMaskRules.ParsePortalMask("1,2|3,4", "1,2|1,3").Ranges, Has.Count.EqualTo(2));
        });
    }

    [TestCase("10003463,10003464", "1")]
    [TestCase("1,2|3,4", "1,2")]
    [TestCase("", "")]
    public void ParsePortalMask_CountsThatDiffer_GiveNoMask(string ids, string states) {
        Assert.That(QuestMaskRules.Valid(QuestMaskRules.ParsePortalMask(ids, states)), Is.False);
    }

    // No quest, started, conditions met, rewarded: open from the start until the reward, whatever the enable flag.
    [TestCase(null, false, false)]
    [TestCase(QuestState.Started, false, true)]
    [TestCase(QuestState.Started, true, true)]
    [TestCase(QuestState.Completed, true, false)]
    public void PortalOpen_FollowsTheMask(QuestState? state, bool met, bool open) {
        Assert.Multiple(() => {
            foreach (bool enabled in new[] { true, false }) {
                Assert.That(QuestMaskRules.PortalOpen(Masked(23034, 0, Vector3.Zero, enabled, "50100620,50100620", "1,2"), enabled, Quests(state, met)),
                    Is.EqualTo(open), $"enabled {enabled}");
            }
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PortalOpen_WithoutAMask_FollowsTheEnableFlag(bool enabled) {
        Assert.Multiple(() => {
            Assert.That(QuestMaskRules.PortalOpen(Masked(2, 0, Vector3.Zero, enabled, "10003463,10003464", "1"), enabled, Quests(null, false)), Is.EqualTo(enabled));
            Assert.That(QuestMaskRules.PortalOpen(Masked(3, 0, Vector3.Zero, enabled, "", ""), enabled, Quests(null, false)), Is.EqualTo(enabled));
        });
    }

    [TestCase(null, false)]
    [TestCase(QuestState.Started, true)]
    [TestCase(QuestState.Completed, true)]
    public void PortalOpen_ModeZero_IsNeverOpen(QuestState? state, bool met) {
        Portal portal = Masked(10, 0, Vector3.Zero, true, "10003463,10003464", "0,1");
        Assert.That(QuestMaskRules.PortalOpen(portal, true, id => (state, met)), Is.False);
    }

    [Test]
    public void UsePortal_OfAMaskedPortal_WithoutTheQuest_IsRefusedWithNoAnswer() {
        StartWithPortals(enabled: true);
        Assert.Multiple(() => {
            Assert.That(Field.UsePortal(test.Session, 1, ""), Is.False);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void UsePortal_OfAMaskedPortal_WithTheQuestStarted_MovesEvenWhenDisabled() {
        StartWithPortals(enabled: false);
        test.StartQuest(TestGameSession.QuestData(MaskQuest));
        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);
    }

    [Test]
    public void UsePortal_OfAMaskedPortal_AfterTheReward_IsRefused() {
        StartWithPortals(enabled: true);
        test.SetQuest(MaskQuest, QuestState.Completed);
        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.False);
    }

    [Test]
    public void UsePortal_OfAPortalWhoseMaskCountsDiffer_FollowsTheEnableFlag() {
        StartWithPortals(enabled: true, ids: "10003463,10003464", states: "1");
        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);
    }
}
