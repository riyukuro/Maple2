using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Numerics;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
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
//
// The table masks (table/questmaskportal.xml, the second mask CheckPortal tries) are the KMS2 file's rows of field
// 02000487: portal 10 opens from 10003441 taken (start mode 1) and has an end quest 10003443 in mode 3, which never reads
// "passed" (FUN_140764480 case 3 gives 0 or 2), so nothing closes it; portal 2 has enableInMask 0 and 50100650 in mode
// 3 both ways, so it is open until that quest is rewarded.
[NonParallelizable]
public class QuestMaskPortalTests : TriggerTestBase {
    private Dictionary<string, int> oldFeatures = null!;

    [SetUp]
    public void EnableTheTableFeature() {
        oldFeatures = FeatureLocaleFilter.Features;
        FeatureLocaleFilter.Features = new Dictionary<string, int> { ["EpicApocalypse01"] = 1 };
    }

    [TearDown]
    public void RestoreTheFeatures() {
        FeatureLocaleFilter.Features = oldFeatures;
    }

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

    private const string Kms2Rows = """
        <ms2>
          <field fieldID="02000487">
            <key id="2" enableInMask="0">
              <mask startQuestID="50100650" startQuestState="3" endQuestID="50100650" endQuestState="3" />
            </key>
            <key id="10" enableInMask="1">
              <mask startQuestID="10003441" startQuestState="1" endQuestID="10003443" endQuestState="3" feature="EpicApocalypse01" />
            </key>
          </field>
        </ms2>
        """;

    private static QuestMaskPortalTable KmsTable() {
        var document = new XmlDocument();
        document.LoadXml(Kms2Rows);
        return TableMapper.QuestMaskPortals(document);
    }

    private static Func<int, (QuestState?, bool)> Quest(int id, QuestState? state, bool met) => quest => quest == id ? (state, met) : (null, false);

    // Portal 10's own mask ("10003463,10003464" / "0,1") never passes, so its table row decides.
    private static bool Portal10(Func<int, (QuestState?, bool)> quests, QuestMaskPortalTable? table = null, bool enabled = true) {
        Portal portal = Masked(10, 0, Vector3.Zero, enabled, "10003463,10003464", "0,1");
        return QuestMaskRules.PortalOpen(portal, enabled, quests, (table ?? KmsTable()).Find(2000487, 10));
    }

    [Test]
    public void TableRow_PortalTenOfTheEpicField_IsClosedWithNoQuests() {
        Assert.That(Portal10(Quest(0, null, false)), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TableRow_PortalTenOfTheEpicField_OpensWithTheStartQuestStarted(bool conditionsMet) {
        Assert.That(Portal10(Quest(10003441, QuestState.Started, conditionsMet)), Is.True);
    }

    [Test]
    public void TableRow_PortalTenOfTheEpicField_OpensWithTheStartQuestRewarded() {
        Assert.That(Portal10(Quest(10003441, QuestState.Completed, true)), Is.True);
    }

    // The end quest 10003443 in mode 3: not started or started, the range is not skipped, and rewarded it still is not
    // "passed" (mode 3 reads met or not reached, never passed), so the portal stays open. The start quest is taken.
    [TestCase(QuestState.Started, false)]
    [TestCase(QuestState.Started, true)]
    [TestCase(QuestState.Completed, true)]
    public void TableRow_PortalTenOfTheEpicField_EndModeThree_NeverClosesIt(QuestState end, bool met) {
        Func<int, (QuestState?, bool)> quests = id => id switch {
            10003441 => (QuestState.Started, false),
            10003443 => (end, met),
            _ => (null, false),
        };
        Assert.That(Portal10(quests), Is.True);
    }

    [Test]
    public void TableRow_PortalTenOfTheEpicField_FollowsNoEnableFlag() {
        Assert.Multiple(() => {
            Assert.That(Portal10(Quest(10003441, QuestState.Started, false), enabled: false), Is.True);
            Assert.That(Portal10(Quest(0, null, false), enabled: true), Is.False);
        });
    }

    // enableInMask 0: open outside the range (until 50100650 is rewarded: start mode 3 reads met from then on), and
    // the own mask (counts differ, so none) does not count.
    [TestCase(null, false, true)]
    [TestCase(QuestState.Started, false, true)]
    [TestCase(QuestState.Started, true, true)]
    [TestCase(QuestState.Completed, true, false)]
    public void TableRow_PortalTwoOfTheEpicField_IsOpenUntilTheQuestIsRewarded(QuestState? state, bool met, bool open) {
        Portal portal = Masked(2, 0, Vector3.Zero, false, "10003463,10003464", "1");
        Assert.That(QuestMaskRules.PortalOpen(portal, false, Quest(50100650, state, met), KmsTable().Find(2000487, 2)), Is.EqualTo(open));
    }

    // The own mask is tried first and either one is enough.
    [Test]
    public void TableRow_AndAnOwnMask_AreAlternatives() {
        QuestMaskNpcTable.Mask table = KmsTable().Find(2000487, 10)!;
        Portal own = Masked(10, 0, Vector3.Zero, true, "50100620,50100620", "1,2");
        Func<int, (QuestState?, bool)> both = id => id switch {
            50100620 => (QuestState.Started, false),
            10003441 => (QuestState.Started, false),
            _ => (null, false),
        };
        Assert.Multiple(() => {
            Assert.That(QuestMaskRules.PortalOpen(own, false, Quest(50100620, QuestState.Started, false), table), Is.True, "own passes");
            Assert.That(QuestMaskRules.PortalOpen(own, false, Quest(10003441, QuestState.Started, false), table), Is.True, "table passes");
            Assert.That(QuestMaskRules.PortalOpen(own, true, both, table), Is.True, "both pass");
            Assert.That(QuestMaskRules.PortalOpen(own, true, Quest(0, null, false), table), Is.False, "neither passes");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void NoOwnMaskAndNoTableRow_FollowsTheEnableFlag(bool enabled) {
        Portal portal = Masked(10, 0, Vector3.Zero, enabled, "", "");
        Assert.Multiple(() => {
            Assert.That(QuestMaskRules.PortalOpen(portal, enabled, Quest(0, null, false)), Is.EqualTo(enabled));
            Assert.That(QuestMaskRules.PortalOpen(portal, enabled, Quest(0, null, false), QuestMaskPortalTable.Empty.Find(2000487, 10)), Is.EqualTo(enabled));
            Assert.That(KmsTable().Find(2000487, 99), Is.Null);
            Assert.That(KmsTable().Find(1, 10), Is.Null);
        });
    }

    // A data set without the file (no rows): every portal gives today's result, the own mask and the enable flag.
    [Test]
    public void WithoutTheTable_TheOwnMaskDecidesAsBefore() {
        QuestMaskNpcTable.Mask? none = QuestMaskPortalTable.Empty.Find(2000487, 10);
        Portal portal = Masked(10, 0, Vector3.Zero, true, "10003463,10003464", "0,1");
        Portal started = Masked(23034, 0, Vector3.Zero, false, "50100620,50100620", "1,2");
        Assert.Multiple(() => {
            Assert.That(QuestMaskRules.PortalOpen(portal, true, Quest(10003441, QuestState.Started, true), none), Is.False);
            Assert.That(QuestMaskRules.PortalOpen(started, false, Quest(MaskQuest, QuestState.Started, false), none), Is.True);
            Assert.That(QuestMaskRules.PortalOpen(started, false, Quest(MaskQuest, QuestState.Completed, true), none), Is.False);
        });
    }

    // The test field's portal 1 with the given table mask (null: no table row).
    private void StartEpicPortals(QuestMaskNpcTable.Mask? tableMask) {
        StartWithPortals(enabled: true, ids: "10003463,10003464", states: "0,1");
        var fields = new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>();
        if (tableMask != null) {
            fields[Field.MapId] = new Dictionary<int, QuestMaskNpcTable.Mask> { [1] = tableMask };
        }
        test.SetTable(new QuestMaskPortalTable(fields));
    }

    [Test]
    public void UsePortal_WithATableRow_AndTheStartQuestStarted_Moves() {
        StartEpicPortals(KmsTable().Find(2000487, 10));
        test.StartQuest(TestGameSession.QuestData(10003441));
        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);
    }

    [Test]
    public void UsePortal_WithATableRow_AndNoQuest_IsRefusedWithNoAnswer() {
        StartEpicPortals(KmsTable().Find(2000487, 10));
        Assert.Multiple(() => {
            Assert.That(Field.UsePortal(test.Session, 1, ""), Is.False);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void UsePortal_WithoutTheTable_RefusesAsBefore() {
        StartEpicPortals(null);
        test.StartQuest(TestGameSession.QuestData(10003441));
        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.False);
    }
}
