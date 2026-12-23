using System.Linq;
using System.Text.Json;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// The buffs an npc's death gives, as the ingest reads them from the npc data's additionalEffect rewardCodes and
// rewardLevels. The test on the rows needs the data pack (NpcDataRulesTests.Rows) and is ignored without it.
[NonParallelizable]
public class NpcRewardBuffIngestTests {
    [Test]
    public void Ingest_PairsTheCodesWithTheirLevels() {
        Assert.Multiple(() => {
            Assert.That(NpcMapper.RewardBuffs([71000014, 71000024], [1, 2]), Is.EqualTo(new[] { new NpcMetadataBuff(71000014, 1), new NpcMetadataBuff(71000024, 2) }));
            Assert.That(NpcMapper.RewardBuffs([71000014, 71000024], [3]), Is.EqualTo(new[] { new NpcMetadataBuff(71000014, 3), new NpcMetadataBuff(71000024, 1) }));
            Assert.That(NpcMapper.RewardBuffs([], []), Is.Null);
            Assert.That(NpcMapper.RewardBuffs([0], [1]), Is.Null);
            Assert.That(NpcMapper.RewardBuffs(null, null), Is.Null);
        });
    }

    // A row stored before the field existed loads, with no death buffs; a new one keeps its list.
    [Test]
    public void ARowStoredWithoutTheField_StillLoads() {
        NpcMetadataProperty property = new([], new NpcMetadataCapsule(10, 100), null, [new NpcMetadataBuff(71000014, 1)]);
        string stored = JsonSerializer.Serialize(property);
        Assert.That(JsonSerializer.Deserialize<NpcMetadataProperty>(stored)!.RewardBuffs, Is.EqualTo(property.RewardBuffs));

        string old = JsonSerializer.Serialize(new { property.Buffs, property.Capsule, property.Collision });
        Assert.That(old, Does.Not.Contain("RewardBuffs"));
        NpcMetadataProperty? loaded = JsonSerializer.Deserialize<NpcMetadataProperty>(old);
        Assert.That(loaded!.RewardBuffs, Is.Null);
        Assert.That(loaded.Capsule, Is.EqualTo(property.Capsule));
    }

    // The rows of the data with a list: the five kinds' npcs, each its stack and the effect that takes the others' away.
    [Test]
    public void EveryRowWithAList_IsOfTheRaidsFirstRoom() {
        NpcMetadata[] rows = NpcDataRulesTests.Rows().Where(row => row.Property.RewardBuffs != null).ToArray();
        TestContext.Out.WriteLine(string.Join("\n", rows.Select(row => $"{row.Id}: {string.Join(", ", row.Property.RewardBuffs!.Select(buff => $"{buff.Id} level {buff.Level}"))}")));

        Assert.That(rows, Has.Length.EqualTo(26));
        foreach (NpcMetadata row in rows) {
            int stack = row.Property.RewardBuffs![0].Id;
            Assert.That(stack, Is.InRange(71000012, 71000016), $"{row.Id}");
            Assert.That(row.Property.RewardBuffs, Is.EqualTo(new[] { new NpcMetadataBuff(stack, 1), new NpcMetadataBuff(stack + 10, 1) }), $"{row.Id}");
        }
        Assert.That(rows.Select(row => row.Property.RewardBuffs![0].Id).Distinct().Count(), Is.EqualTo(5));
    }
}
