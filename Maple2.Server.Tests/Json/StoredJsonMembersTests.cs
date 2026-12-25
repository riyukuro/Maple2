using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Tools.VectorMath;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Maple2.Server.Tests.Json;

// System.Text.Json writes only properties: a public field is dropped, and a ValueTuple holds only fields, so a stored
// tuple reads back as its default ((0, 0): a quest's unrequired achievement was lost this way).
[TestFixture]
public class StoredJsonMembersTests {
    private static readonly JsonSerializerOptions Options = PropertyBuilderExtensions.Options;

    // Every type a metadata column stores that has a member System.Text.Json would not write.
    private static List<string> Faults() {
        DbContextOptions options = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var faults = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Type>();
        foreach (DbContext context in new DbContext[] { new MetadataContext(options), new Ms2Context(options), new WebContext(options) }) {
            using (context) {
                foreach (IEntityType entity in context.Model.GetEntityTypes()) {
                    foreach (IProperty property in entity.GetProperties().Where(property => property.GetValueConverter() != null)) {
                        Walk(property.ClrType, $"{entity.ClrType.Name}.{property.Name}", seen, faults);
                    }
                }
            }
        }
        return faults.ToList();
    }

    private static T RoundTrip<T>(T value) {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
    }

    private static void Walk(Type type, string path, HashSet<Type> seen, SortedSet<string> faults) {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (!seen.Add(type)) {
            return;
        }
        JsonTypeInfo info = Options.GetTypeInfo(type);
        // A type with a converter of its own is written as the converter says (its Kind is None).
        if (info.Kind == JsonTypeInfoKind.Object && type.FullName!.StartsWith("System.ValueTuple", StringComparison.Ordinal)) {
            faults.Add($"{path}: {type.Name} (tuple)");
            return;
        }
        switch (info.Kind) {
            case JsonTypeInfoKind.Enumerable:
            case JsonTypeInfoKind.Dictionary:
                foreach (Type argument in type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments()) {
                    Walk(argument, path, seen, faults);
                }
                break;
            case JsonTypeInfoKind.Object:
                var written = info.Properties.Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) {
                    if (!written.Contains(field.Name) && field.GetCustomAttribute<JsonIgnoreAttribute>() == null) {
                        faults.Add($"{path}: {type.Name}.{field.Name} (field)");
                    }
                }
                foreach (JsonPropertyInfo property in info.Properties) {
                    Walk(property.PropertyType, $"{path}.{property.Name}", seen, faults);
                }
                foreach (JsonDerivedType derived in info.PolymorphismOptions?.DerivedTypes ?? []) {
                    Walk(derived.DerivedType, $"{path}", seen, faults);
                }
                break;
        }
    }

    [TestCase(22100001, 2)]
    [TestCase(0, 0)]
    public void PairRoundTrip(int first, int second) {
        Assert.That(RoundTrip<(int, int)>((first, second)), Is.EqualTo((first, second)));
    }

    // 70300010, 71000003, 71000004, 71000032 and 71000064 hold their unrequired achievement in the quest's require.
    [Test]
    public void QuestRequirePairRoundTrip() {
        var require = new QuestMetadataRequire(Level: 1, MaxLevel: 0, Job: [], Quest: [], SelectableQuest: [], Achievement: 0,
            UnrequiredAchievement: (22100001, 2), GearScore: 0);
        Assert.That(RoundTrip(require).UnrequiredAchievement, Is.EqualTo((22100001, 2)));
    }

    [Test]
    public void MatrixRoundTrip() {
        var matrix = Matrix4x4.CreateScale(2f, 3f, 4f) * Matrix4x4.CreateRotationZ(0.5f) * Matrix4x4.CreateTranslation(1f, -2f, 3.5f);
        Assert.That(RoundTrip(matrix), Is.EqualTo(matrix));
        Assert.That(RoundTrip(Matrix4x4.Identity), Is.EqualTo(Matrix4x4.Identity));
        Assert.That(RoundTrip(default(Matrix4x4)), Is.EqualTo(default(Matrix4x4)));
    }

    // Poses of a nif row stored in format 2 (before a re-ingest): the matrix's properties, not its values. They read
    // back as they did then (a zero matrix, only the translation set) and do not fail the row.
    [Test]
    public void MatrixStoredBeforeReadsAsBefore() {
        Assert.That(JsonSerializer.Deserialize<Matrix4x4>("{\"IsIdentity\": true}", Options), Is.EqualTo(default(Matrix4x4)));
        Assert.That(JsonSerializer.Deserialize<Matrix4x4>("{}", Options), Is.EqualTo(default(Matrix4x4)));
        Matrix4x4 read = JsonSerializer.Deserialize<Matrix4x4>("{\"Translation\": {\"X\": 0.20577998, \"Y\": 0.091845, \"Z\": 0.00000024145498}}", Options);
        Assert.That(read.Translation, Is.EqualTo(new Vector3(0.20577998f, 0.091845f, 0.00000024145498f)));
        Assert.That(read with { M41 = 0, M42 = 0, M43 = 0 }, Is.EqualTo(default(Matrix4x4)));
        var nif = JsonSerializer.Deserialize<NifMetadata.NifBlockMetadata[]>(
            "[{\"!\": \"NiPhysXActorDescMetadata\", \"Name\": \"\", \"Index\": 12, \"Poses\": [{\"IsIdentity\": true}], \"ActorName\": \"Bounding\", " +
            "\"ShapeDescriptions\": [13]}, {\"!\": \"NiPhysXShapeDescMetadata\", \"Mesh\": 14, \"Name\": \"\", \"Index\": 13, \"LocalPose\": {\"IsIdentity\": true}, \"ShapeType\": 6}]",
            Options)!;
        Assert.That(((NifMetadata.NiPhysXActorDescMetadata) nif[0]).Poses[0], Is.EqualTo(default(Matrix4x4)));
    }

    [Test]
    public void BoundsRoundTrip() {
        var bounds = new BoundingBox3(new Vector3(-1f, -2f, -3f), new Vector3(4f, 5f, 6f));
        BoundingBox3 read = RoundTrip(bounds);
        Assert.That(read.Min, Is.EqualTo(bounds.Min));
        Assert.That(read.Max, Is.EqualTo(bounds.Max));
    }

    [Test]
    public void NifBlockRoundTrip() {
        var pose = Matrix4x4.CreateTranslation(1f, 2f, 3f);
        var nif = new NifMetadata(7, new BoundingBox3(Vector3.Zero, Vector3.One), [
            new NifMetadata.NiPhysXActorDescMetadata(1, "", "Bounding", [pose], [2]),
            new NifMetadata.NiPhysXShapeDescMetadata(2, "", pose, NxShapeType.Box, new Vector3(1f, 2f, 3f), -1),
        ]);
        NifMetadata read = RoundTrip(nif);
        Assert.That(read.PhysXBounds.Max, Is.EqualTo(Vector3.One));
        Assert.That(((NifMetadata.NiPhysXActorDescMetadata) read.Blocks[0]).Poses[0], Is.EqualTo(pose));
        Assert.That(((NifMetadata.NiPhysXShapeDescMetadata) read.Blocks[1]).LocalPose, Is.EqualTo(pose));
    }

    // A smart push row's required item (a tag and an amount) was stored as {} and read back as no item.
    [Test]
    public void IngredientRoundTrip() {
        var push = new SmartPushMetadata(1, "", SmartPushType.autoInteraction, 0, 0, new IngredientInfo(ItemTag.Onix, 12));
        IngredientInfo read = RoundTrip(push).RequiredItem;
        Assert.That(read.Tag, Is.EqualTo(ItemTag.Onix));
        Assert.That(read.Amount, Is.EqualTo(12));
    }

    [Test]
    public void StoredTypesHoldNoMemberTheJsonWriterDrops() {
        List<string> faults = Faults();
        Assert.That(faults, Is.Empty);
    }

    // A map-entity row stored before a breakable had a drop box of its own reads back with none.
    [Test]
    public void ABreakableRowWithoutItsOwnBoxReads() {
        foreach (MapBlock block in new MapBlock[] {
                     new Breakable(true, 1, 2, 3, 4, 5, default, default, IndividualDropBoxId: 6),
                     new BreakableActor(true, 1, 2, 3, 4, default, default, IndividualDropBoxId: 6),
                 }) {
            string row = JsonSerializer.Serialize(block, Options);
            string old = System.Text.RegularExpressions.Regex.Replace(row, ",\"[Ii]ndividualDropBoxId\":6", "");
            Assert.That(old, Is.Not.EqualTo(row));

            MapBlock read = JsonSerializer.Deserialize<MapBlock>(old, Options)!;

            Assert.That(read, Is.EqualTo(block switch {
                Breakable breakable => breakable with { IndividualDropBoxId = 0 },
                BreakableActor actor => actor with { IndividualDropBoxId = 0 },
                _ => block,
            }));
        }
    }
}
