using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// An NPC both the played client and the data pack have takes the played row's fields (PlayedNpcFields).
public class PlayedNpcFieldsTests {
    private static NpcMetadata Pack() {
        NpcMetadata npc = AiStateTests.Npc(23500117);
        return npc with {
            AiPath = "AI_Pack.xml",
            Model = npc.Model with { Name = "pack_model" },
            Basic = npc.Basic with { Level = 40, Kind = 0, PropertyTags = ["NoRegenHP"], SummonNpcIds = [1, 2] },
            Skill = new NpcMetadataSkill([new NpcMetadataSkill.Entry(100, 1, 50)], 3000),
            Property = npc.Property with { Buffs = [new NpcMetadataBuff(50004400, 1), new NpcMetadataBuff(50004543, 1)] },
            DropInfo = new NpcMetadataDropInfo(50, 100, [1], [2], [3], [4], [23500117]),
            Dead = npc.Dead with { ExtendRoomTime = 0 },
        };
    }

    private static NpcMetadata Client() {
        NpcMetadata npc = AiStateTests.Npc(23500117);
        return npc with {
            AiPath = PlayedNpcData.DefaultAi,
            Model = npc.Model with { Name = "client_model" },
            Basic = npc.Basic with { Level = 50, Kind = 82, PropertyTags = ["keep_battle"] },
            Skill = new NpcMetadataSkill([new NpcMetadataSkill.Entry(100, 2, 50), new NpcMetadataSkill.Entry(101, 1, 20)], 0),
            Property = npc.Property with { Buffs = [new NpcMetadataBuff(50004400, 1)], Capsule = new NpcMetadataCapsule(85, 280) },
            DropInfo = new NpcMetadataDropInfo(200, 10, [], [], [721000112], [], [330001926]),
            Dead = npc.Dead with { ExtendRoomTime = 60000 },
            Action = npc.Action with { Actions = [new NpcAction("Idle_A", 10000)], MoveArea = 50 },
        };
    }

    // The played <environment> row; Client() is what PlayedNpcData.Read builds from a full one.
    private static XmlElement Row(string inner = "") {
        var document = new XmlDocument();
        document.LoadXml($"<environment friendly=\"0\">{inner}</environment>");
        return document.DocumentElement!;
    }

    private const string FullRow = """<skill ids="100,101" levels="2,1" probs="50,20" /><normal action="Idle_A" prob="10000" movearea="50" />""";

    [Test]
    public void Take_TakesTheClientsFields() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata npc = PlayedNpcFields.Take(Pack(), Client(), Row(FullRow), null, counts);
        Assert.Multiple(() => {
            Assert.That(npc.Basic.Level, Is.EqualTo(50));
            Assert.That(npc.Basic.Kind, Is.EqualTo(82));
            Assert.That(npc.Basic.PropertyTags, Is.EqualTo(new[] { "keep_battle" }));
            Assert.That(npc.Skill.Entries.Select(entry => (entry.Id, entry.Level, entry.Prob)), Is.EqualTo(new[] { (100, (short) 2, 50), (101, (short) 1, 20) }));
            Assert.That(npc.Property.Buffs, Is.EqualTo(new[] { new NpcMetadataBuff(50004400, 1) }));
            Assert.That(npc.DropInfo.GlobalDropBoxIds, Is.Empty);
            Assert.That(npc.DropInfo.DeadGlobalDropBoxIds, Is.Empty);
            Assert.That(npc.DropInfo.IndividualDropBoxIds, Is.EqualTo(new[] { 721000112 }));
            Assert.That(npc.DropInfo.GlobalHitDropBoxIds, Is.Empty);
            Assert.That(npc.DropInfo.IndividualHitDropBoxIds, Is.EqualTo(new[] { 330001926 }));
            Assert.That((npc.DropInfo.DropDistanceBase, npc.DropInfo.DropDistanceRandom), Is.EqualTo((200f, 10)));
            Assert.That(npc.Model.Name, Is.EqualTo("client_model"));
            Assert.That(npc.Property.Capsule, Is.EqualTo(new NpcMetadataCapsule(85, 280)));
            Assert.That(npc.Dead.ExtendRoomTime, Is.EqualTo(60000));
            Assert.That(npc.Action.Actions, Is.EqualTo(new[] { new NpcAction("Idle_A", 10000) }));
            Assert.That(npc.Action.MoveArea, Is.EqualTo(50));
            // The server's own skill cooldown stays (the client reads no coolDown).
            Assert.That(npc.Skill.Cooldown, Is.EqualTo(3000));
            Assert.That((counts.Npcs, counts.Level, counts.Kind, counts.PropertyTags, counts.Skills, counts.Buffs, counts.DropBoxes),
                Is.EqualTo((1, 1, 1, 1, 1, 1, 1)));
            Assert.That((counts.Model, counts.Capsule, counts.ExtendRoomTime, counts.Actions, counts.DropDistance), Is.EqualTo((1, 1, 1, 1, 1)));
        });
    }

    [Test]
    public void Take_TheSameFields_CountsNoChange() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata pack = Pack();
        NpcMetadata npc = PlayedNpcFields.Take(pack, pack,
            Row($"<aiInfo path=\"{pack.AiPath}\" summonNpcIDs=\"{string.Join(",", pack.Basic.SummonNpcIds!)}\" />"), _ => true, counts);
        Assert.That(npc, Is.EqualTo(pack));
        Assert.That((counts.Level, counts.Skills, counts.Buffs, counts.DropBoxes, counts.PropertyTags, counts.AiTaken, counts.SummonIds),
            Is.EqualTo((0, 0, 0, 0, 0, 0, 0)));
    }

    [Test]
    public void Take_AiPathTheServerHas_IsTakenWithItsSummonList() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata npc = PlayedNpcFields.Take(Pack(), Client(),
            Row(FullRow + """<aiInfo path="EventDoungeon/AI_King.xml" summonNpcIDs="23000104,21410101" />"""),
            path => path == "EventDoungeon/AI_King.xml", counts);
        Assert.That(npc.AiPath, Is.EqualTo("EventDoungeon/AI_King.xml"));
        Assert.That(npc.Basic.SummonNpcIds, Is.EqualTo(new[] { 23000104, 21410101 }));
        Assert.That((counts.AiTaken, counts.SummonIds, counts.AiMissing, counts.AiNone), Is.EqualTo((1, 1, 0, 0)));
    }

    [Test]
    public void Take_AiPathTheServerLacks_KeepsThePacks() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata npc = PlayedNpcFields.Take(Pack(), Client(), Row("""<aiInfo path="AI_Missing.xml" summonNpcIDs="9" />"""), _ => false, counts);
        Assert.That(npc.AiPath, Is.EqualTo("AI_Pack.xml"));
        Assert.That(npc.Basic.SummonNpcIds, Is.EqualTo(new[] { 1, 2 }));
        Assert.That((counts.AiTaken, counts.AiMissing, counts.AiNone), Is.EqualTo((0, 1, 0)));
        Assert.That(counts.AiMissingPaths, Is.EqualTo(new[] { "AI_Missing.xml" }));
    }

    // Without the server pack no AI file can be checked, so the pack's path stays.
    [Test]
    public void Take_WithoutTheServerPack_KeepsThePacksAiPath() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata npc = PlayedNpcFields.Take(Pack(), Client(), Row("""<aiInfo path="AI_Other.xml" />"""), null, counts);
        Assert.That(npc.AiPath, Is.EqualTo("AI_Pack.xml"));
        Assert.That(counts.AiMissing, Is.EqualTo(1));
    }

    // A row that names no AI keeps the pack's, not the default PlayedNpcData fills in for a played-only NPC.
    [Test]
    public void Take_RowNamingNoAi_KeepsThePacks() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata npc = PlayedNpcFields.Take(Pack(), Client(), Row(), _ => true, counts);
        Assert.That(npc.AiPath, Is.EqualTo("AI_Pack.xml"));
        Assert.That(npc.Basic.SummonNpcIds, Is.EqualTo(new[] { 1, 2 }));
        Assert.That(counts.AiNone, Is.EqualTo(1));
    }

    // Many played rows leave the skill levels, probs or movearea out, unevenly (PlayedNpcFields): there the pack's
    // stay, not the client's defaults (level 1, prob 0, movearea 200). Without the rule, KR 11000002 (movearea 0 in
    // the pack) was ingested with 200, 21000136 with its level 2 skills at level 1 and 21450001 without the third
    // skill's prob.
    [Test]
    public void Take_RowNamingNoProbsOrMovearea_KeepsThePacks() {
        var counts = new PlayedNpcFields.Counts();
        NpcMetadata client = Client();
        client = client with {
            Skill = client.Skill with { Entries = client.Skill.Entries.Select(entry => entry with { Prob = 0 }).ToArray() },
            Action = client.Action with { MoveArea = 200 },
        };
        NpcMetadata npc = PlayedNpcFields.Take(Pack(), client, Row("""<skill ids="100,101" levels="2,1" /><normal action="Idle_A" prob="10000" />"""), null, counts);
        Assert.Multiple(() => {
            // Skill 100 keeps the pack's 50; 101, which the pack lacks, has no prob to keep.
            Assert.That(npc.Skill.Entries.Select(entry => (entry.Id, entry.Level, entry.Prob)), Is.EqualTo(new[] { (100, (short) 2, 50), (101, (short) 1, 0) }));
            Assert.That(npc.Action.MoveArea, Is.EqualTo(Pack().Action.MoveArea));
            Assert.That(npc.Action.Actions, Is.EqualTo(new[] { new NpcAction("Idle_A", 10000) }));
            Assert.That((counts.ProbsKept, counts.LevelsKept, counts.MoveAreaKept), Is.EqualTo((1, 0, 1)));
        });
        // A row listing probs but no levels, and fewer probs than skills: skill 100 keeps the pack's level 1 and
        // skill 101 (not in the pack) the client's level and prob.
        NpcMetadata noLevels = PlayedNpcFields.Take(Pack() with { Skill = new NpcMetadataSkill([new NpcMetadataSkill.Entry(100, 3, 50)], 3000) },
            client with { Skill = client.Skill with { Entries = [new NpcMetadataSkill.Entry(100, 1, 40), new NpcMetadataSkill.Entry(101, 1, 0)] } },
            Row("""<skill ids="100,101" probs="40" />"""), null, counts);
        Assert.That(noLevels.Skill.Entries.Select(entry => (entry.Id, entry.Level, entry.Prob)), Is.EqualTo(new[] { (100, (short) 3, 40), (101, (short) 1, 0) }));
        Assert.That((counts.ProbsKept, counts.LevelsKept), Is.EqualTo((2, 1)));
        // No <normal> at all: the pack's movearea too.
        NpcMetadata bare = PlayedNpcFields.Take(Pack(), client, Row(), null, counts);
        Assert.That(bare.Action.MoveArea, Is.EqualTo(Pack().Action.MoveArea));
    }

    [Test]
    public void RawAiPath_ReadsTheRowsOwnPath() {
        var document = new XmlDocument();
        document.LoadXml("""<npc><environment friendly="0"><aiInfo path=" AI_King.xml " /></environment><environment friendly="0" /></npc>""");
        XmlElement[] environments = document.DocumentElement!.ChildNodes.OfType<XmlElement>().ToArray();
        Assert.That(PlayedNpcFields.RawAiPath(environments[0]), Is.EqualTo("AI_King.xml"));
        Assert.That(PlayedNpcFields.RawAiPath(environments[1]), Is.Empty);
        // PlayedNpcData fills the default for the read NpcData, but the raw path stays empty.
        Assert.That(PlayedNpcData.Read(environments[1]).aiInfo.path, Is.EqualTo(PlayedNpcData.DefaultAi));
    }

    // Unk_NpcDrop() (npcdata.cpp:482): a row without dropDistanceBase or dropDistanceRandom scatters 50 + up to 100.
    [Test]
    public void PlayedNpcData_DropDistanceDefaults() {
        var document = new XmlDocument();
        document.LoadXml("""<npc><environment friendly="0"><dropiteminfo individualDropBoxId="1" /></environment><environment friendly="0" /></npc>""");
        XmlElement[] environments = document.DocumentElement!.ChildNodes.OfType<XmlElement>().ToArray();
        foreach (XmlElement environment in environments) {
            var data = PlayedNpcData.Read(environment);
            Assert.That((data.dropiteminfo.dropDistanceBase, data.dropiteminfo.dropDistanceRandom), Is.EqualTo((50f, 100)));
        }
    }
}
