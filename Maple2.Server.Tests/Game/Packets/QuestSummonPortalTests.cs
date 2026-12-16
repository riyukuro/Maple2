using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game.Packets;

// Quest sub-type 18 (client cinematiccomponent.cpp:611: byte 0x12, int quest id). The answer is the quest
// portal packet the client reads in networkservice.cpp:677 and CQuestManager::OnQuest mode 0x12
// (questmanager_2.cpp:1125-1128): byte 0x12, int NPC object id, int portal id, int request tick.
public class QuestSummonPortalTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static (TestGameSession Test, FieldNpc Npc) SetupField(int mapId, ConstantsTable constants, Vector3 npcPos, Vector3 npcRot, long fieldTick,
            float cameraHAngle = PlayedClientMaps.DefaultCameraHAngle) {
        var test = new TestGameSession();
        test.Start();
        test.SetServerTable(constants);
        test.EnterMap(TestGameSession.Map(mapId, cameraHAngle: cameraHAngle));
        FieldManager field = test.Session.Field!;
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, fieldTick);
        var npc = (FieldNpc) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(npc, 100);
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", Any)!.SetValue(npc, new Npc(AiStateTests.Npc(11000033), null));
        typeof(Actor<Npc>).GetField("<Transform>k__BackingField", Any)!.SetValue(npc, new Maple2.Tools.VectorMath.Transform());
        npc.Position = npcPos;
        npc.Rotation = npcRot;
        return (test, npc);
    }

    [Test]
    public void Reply_IsMode18_NpcPortalTick() {
        ByteWriter writer = QuestPacket.SummonPortal(0x01020304, 9, 0x00001000);
        byte[] body = writer.Buffer.AsSpan(2, writer.Length - 2).ToArray();

        Assert.That(body, Is.EqualTo(new byte[] {
            0x12, // mode
            0x04, 0x03, 0x02, 0x01, // NPC object id
            0x09, 0x00, 0x00, 0x00, // portal id
            0x00, 0x10, 0x00, 0x00, // request tick
        }));
    }

    // CQuestManager::OnQuest mode 0 (questmanager_2.cpp:946): one int, the error. 7 is the alliance quest
    // completion ticket text, the answer to sub-type 33.
    [Test]
    public void Error_IsMode0_ThenTheErrorAsInt() {
        ByteWriter writer = QuestPacket.Error(Maple2.Model.Error.QuestError.s_alliance_quest_completion_ticket_error);
        byte[] body = writer.Buffer.AsSpan(2, writer.Length - 2).ToArray();

        Assert.That(body, Is.EqualTo(new byte[] {
            0x00, // mode
            0x07, 0x00, 0x00, 0x00, // error
        }));
    }

    // The answer to sub-type 34 (accept all alliance quests): error 3, s_quest_error_accept_fail.
    [Test]
    public void Error_AcceptFailIs3() {
        ByteWriter writer = QuestPacket.Error(Maple2.Model.Error.QuestError.s_quest_error_accept_fail);
        byte[] body = writer.Buffer.AsSpan(2, writer.Length - 2).ToArray();

        Assert.That(body, Is.EqualTo(new byte[] { 0x00, 0x03, 0x00, 0x00, 0x00 }));
    }

    [Test]
    public void OnlyAStartedQuestWithAPortal_InATalk_WithNoPortalUp() {
        Assert.That(QuestRules.CanResummonPortal(QuestState.Started, true, true, false), Is.True);
        Assert.That(QuestRules.CanResummonPortal(QuestState.Completed, true, true, false), Is.False);
        Assert.That(QuestRules.CanResummonPortal(QuestState.None, true, true, false), Is.False);
        Assert.That(QuestRules.CanResummonPortal(QuestState.Started, false, true, false), Is.False);
        Assert.That(QuestRules.CanResummonPortal(QuestState.Started, true, false, false), Is.False);
        Assert.That(QuestRules.CanResummonPortal(QuestState.Started, true, true, true), Is.False);
    }

    // Quest portal rotation follows the map's negated camera hangle (default 45 -> (0, 0, -45), 0 on maps such as
    // 52000033 -> (0, 0, -0); CFieldData::m_fCameraHAngle, commonfiles/fielddata.cpp:558, 733), not the NPC's rotation,
    // while keeping position offset 200 along npc.Rotation. The rotated enter box (Unk_PortalBox::FUN_14169b080,
    // client/ms2/portal.cpp:109-134) squares the 200x50 footprint with the camera.
    [TestCase(2000023, 45f, 142f, -45f)]
    [TestCase(52000033, 0f, 315f, -0f)]
    [TestCase(2000177, 90f, 0f, -90f)]
    public void SpawnPortal_RotatesByNegatedMapCameraHAngle_NotNpcRotation(int mapId, float cameraHAngle, float npcRotZ, float expectedRotZ) {
        var constants = new ConstantsTable(
            QuestPortalKeepTime: 300,
            QuestPortalKeepNif: "Eff_Com_Portal_E_Quest",
            QuestPortalDimensionY: 50,
            QuestPortalDimensionZ: 350,
            QuestPortalSummonTime: 600,
            QuestPortalDistanceFromNpc: 200);
        var npcPos = new Vector3(-939, -4705, 4799);
        var npcRot = new Vector3(0, 0, npcRotZ);
        (TestGameSession test, FieldNpc npc) = SetupField(mapId, constants, npcPos, npcRot, 1_000_000, cameraHAngle);

        FieldPortal portal = test.Session.Field!.SpawnPortal(new QuestSummonPortal(2000128, 1), npc, test.Session.Player);

        Assert.That(portal.Value.Rotation, Is.EqualTo(new Vector3(0, 0, expectedRotZ)));
        Assert.That(portal.Rotation.X, Is.EqualTo(0f).Within(1e-4f));
        Assert.That(portal.Rotation.Y, Is.EqualTo(0f).Within(1e-4f));
        Assert.That(portal.Rotation.Z, Is.EqualTo(expectedRotZ).Within(1e-4f));
        Assert.That(portal.Position, Is.EqualTo(npcPos.Offset(200, npcRot)));

        // Enter box aligns its 200-unit width along Rotation.Z and its 50-unit depth perpendicular to it.
        float rad = expectedRotZ * MathF.PI / 180f;
        var alongWidth = new Vector3(MathF.Cos(rad) * 80f, MathF.Sin(rad) * 80f, 0);
        var alongDepth = new Vector3(-MathF.Sin(rad) * 80f, MathF.Cos(rad) * 80f, 0);
        Assert.That(Maple2.Model.Validators.PortalRules.InBox(portal.Position + alongWidth, portal.Position, portal.Rotation, portal.Value.Dimension, Vector3.Zero, 0f), Is.True);
        Assert.That(Maple2.Model.Validators.PortalRules.InBox(portal.Position + alongDepth, portal.Position, portal.Rotation, portal.Value.Dimension, Vector3.Zero, 0f), Is.False);
    }

    // FieldPortal StartTick is requestTick + QuestPortalSummonTime (CPortal::UpdateTooltip m_nEventTime, portal.cpp:281-297),
    // EndTick is requestTick + QuestPortalKeepTime * 1000 (m_nEndTime, :245-272), and Quest mode 0x12 carries requestTick
    // (CQuestManager::IsPortalSummonRequestActive, questmanager_2.cpp:1644-1651).
    [TestCase(600, 300)]
    [TestCase(750, 120)]
    public void SpawnPortal_DelaysStartTickBySummonTime_AndKeepsEndTickAndQuestPacketFromRequestTick(int summonMs, int keepSec) {
        const long requestTick = 1_000_000;
        var constants = new ConstantsTable(
            QuestPortalKeepTime: keepSec,
            QuestPortalKeepNif: "Eff_Com_Portal_E_Quest",
            QuestPortalDimensionY: 50,
            QuestPortalDimensionZ: 350,
            QuestPortalSummonTime: summonMs,
            QuestPortalDistanceFromNpc: 200);
        (TestGameSession test, FieldNpc npc) = SetupField(2000023, constants, new Vector3(0, 0, 0), new Vector3(0, 0, 90), requestTick);
        test.SetServerTable(new ScriptConditionTable(new System.Collections.Generic.Dictionary<int, System.Collections.Generic.Dictionary<int, ScriptConditionMetadata>>()));
        test.Session.NpcScript = new NpcScriptManager(test.Session, npc, null, null, NpcTalkType.Dialog);
        QuestMetadata meta = TestGameSession.QuestData(50001634) with { SummonPortal = new QuestSummonPortal(2000128, 1) };
        var quest = new Quest(meta) { State = QuestState.Started };
        test.TakeSent();

        typeof(QuestManager).GetMethod("SummonPortal", Any)!.Invoke(test.Session.Quest, [quest]);

        System.Collections.Generic.List<byte[]> sent = test.TakeSent();
        byte[] portalPkt = sent.Single(p => BitConverter.ToUInt16(p, 0) == (ushort) SendOp.FieldPortal);
        byte[] questPkt = sent.Single(p => BitConverter.ToUInt16(p, 0) == (ushort) SendOp.Quest && p[2] == 0x12);

        var pr = new ByteReader(portalPkt, 2);
        Assert.That(pr.ReadByte(), Is.EqualTo(0)); // Add
        int portalId = pr.ReadInt();
        pr.ReadBool(); pr.ReadBool(); // visible, enabled
        pr.Read<Vector3>(); // position
        Vector3 wireRot = pr.Read<Vector3>();
        pr.Read<Vector3>(); // dimension
        pr.ReadUnicodeString(); // model
        pr.ReadInt(); pr.ReadInt(); pr.ReadInt(); // targetMap, objectId, actionKind
        pr.ReadBool(); pr.ReadLong(); pr.ReadByte(); // minimap, homeId, type
        int wireEndTick = pr.ReadInt();
        pr.ReadShort();
        int wireStartTick = pr.ReadInt();

        var qr = new ByteReader(questPkt, 2);
        Assert.That(qr.ReadByte(), Is.EqualTo(0x12));
        Assert.That(qr.ReadInt(), Is.EqualTo(npc.ObjectId));
        Assert.That(qr.ReadInt(), Is.EqualTo(portalId));
        int wireRequestTick = qr.ReadInt();

        Assert.That(wireRequestTick, Is.EqualTo((int) requestTick));
        Assert.That(wireStartTick, Is.EqualTo((int) (requestTick + summonMs)));
        Assert.That(wireEndTick, Is.EqualTo((int) (requestTick + keepSec * 1000L)));
        Assert.That(wireEndTick - wireStartTick, Is.EqualTo(keepSec * 1000 - summonMs));
        Assert.That(wireRot.Z, Is.EqualTo(-45f).Within(1e-4f));
    }
}
