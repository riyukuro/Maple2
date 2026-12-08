using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game.Manager;

// Login quest load order: ExplorationProgress (21) -> DailyReputationMissions (31, drop=false) ->
// WeeklyReputationMissions (32, drop=false) -> LoadQuestStates (22, 0+ batches) -> LoadQuests (23).
// Client: CQuestManager::OnQuest (client/ms2/questmanager_2.cpp:948-996, 1145-1158).
public class QuestLoginLoadOrderTests {
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.Start();
        test.TakeSent();
    }

    [Test]
    public void Load_WithQuests_SendsModes21_31_32_22_23InOrder() {
        QuestMetadata quest = TestGameSession.QuestData(10000001, QuestType.EpicQuest);
        test.Register(quest);
        test.StartQuest(quest);
        test.TakeSent();

        test.Session.Quest.Load();

        List<byte[]> questPackets = test.TakeSent()
            .Where(packet => TestGameSession.Op(packet) == SendOp.Quest)
            .ToList();
        byte[] modes = questPackets.Select(packet => packet[2]).ToArray();
        Assert.That(modes, Is.EqualTo(new byte[] { 21, 31, 32, 22, 23 }));

        // Mode 31 and 32 at login carry drop = false so the client does not strip held alliance missions.
        Assert.That(questPackets[1][3], Is.EqualTo(0));
        Assert.That(questPackets[2][3], Is.EqualTo(0));

        // Mode 23 carries the pinned quest id count (0 here) and runs UpdateQuestProgress(1).
        var mode23 = new ByteReader(questPackets[4]);
        mode23.Skip(3);
        Assert.That(mode23.ReadInt(), Is.EqualTo(0));
    }

    [Test]
    public void Load_WithNoQuests_StillSendsMode23AfterAllianceMissions() {
        test.Session.Quest.Load();

        byte[] modes = test.TakeSent()
            .Where(packet => TestGameSession.Op(packet) == SendOp.Quest)
            .Select(packet => packet[2])
            .ToArray();
        Assert.That(modes, Is.EqualTo(new byte[] { 21, 31, 32, 23 }));
    }
}
