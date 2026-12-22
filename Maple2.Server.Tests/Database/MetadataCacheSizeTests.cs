using System;
using System.Reflection;
using Maple2.Database.Storage;

namespace Maple2.Server.Tests.Database;

// A cache smaller than its table drops rows that are still used once most of the table was read: a map then reads
// them again, on its own thread. The numbers are the rows of the larger of the KMS and the GMS2 data.
public class MetadataCacheSizeTests {
    [TestCase(typeof(NpcMetadataStorage), 10233)]
    [TestCase(typeof(RideMetadataStorage), 614)]
    [TestCase(typeof(MapMetadataStorage), 1574)]
    [TestCase(typeof(MapEntityStorage), 1557)]
    [TestCase(typeof(ItemMetadataStorage), 38321)]
    [TestCase(typeof(QuestMetadataStorage), 5951)]
    [TestCase(typeof(AchievementMetadataStorage), 1912)]
    [TestCase(typeof(ScriptMetadataStorage), 6834)]
    [TestCase(typeof(TriggerScriptMetadata), 4638)]
    [TestCase(typeof(AiMetadataStorage), 1683)]
    [TestCase(typeof(SkillMetadataStorage), 22726)]
    public void ACacheHoldsItsWholeTable(Type storage, int rows) {
        FieldInfo size = storage.GetField("CACHE_SIZE", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.That((int) size.GetRawConstantValue()!, Is.GreaterThanOrEqualTo(rows));
    }
}
