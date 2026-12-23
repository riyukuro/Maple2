using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// An object's <reward exp expType relativeExpRate> and <drop objectLevel> (iodata.cpp:222-240): KR and NA have 15
// rows with a fixed exp (10000083 gives 50), and dungeon boss rows such as 11000011 (rate 0.329 at objectLevel 36,
// map 21002001), whose exp is the monster exp table's dungeon boss column at that level. The rows and tables here
// are made up after those.
public class InteractRewardTests {
    private const int BoxId = 40000099;
    private const int BoxItem = 30000101;
    private const int Key = 30000332;
    private static readonly Vector3 Place = new(300, 600, 900);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldInteract interact = null!;

    private static InteractObjectMetadata Row(InteractObjectMetadataReward? reward, int objectLevel = 0, int[]? globalBoxes = null,
                                              int itemId = 0) {
        return new InteractObjectMetadata(10000083, InteractType.Mesh, Collection: 0, ReactCount: 1, TargetPortalId: 0, GuildPosterId: 0,
            WeaponItemId: 0, new InteractObjectMetadataItem(itemId, itemId == 0 ? 0 : 1, 0, 0, 0), new InteractObjectMetadataTime(3000000, 2000, 0),
            new InteractObjectMetadataDrop(0, globalBoxes ?? [], [], 150, 200, ObjectLevel: objectLevel),
            new InteractObjectMetadataEffect([], [], 0, 0), [], Reward: reward);
    }

    private static InteractObjectMetadataReward Exp(long exp) => new(exp, ExpType.none, 0, ExpType.none, 0);
    private static InteractObjectMetadataReward Typed(ExpType type, float rate) => new(0, ExpType.none, 0, type, rate);

    // A level `characterLevel` character in a field of level `fieldLevel`, next to the object "ab".
    private void Start(InteractObjectMetadata row, int characterLevel = 50, int fieldLevel = 30) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(BoxItem), TestGameSession.Metadata(Key));
        // Base table 2 gives 10 per level; the common rows as KR (rareChest factor 3 on table 2, no dungeonBoss row).
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [2] = Enumerable.Range(1, 99).ToDictionary(level => level, level => level * 10L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1_000_000_000L)));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> {
            [ExpType.rareChest] = new(2, 3f),
        }));
        // The dungeon boss column of KR's monsterExpTable at 36 and 48; 30 is made up.
        test.SetServerTable(new MonsterExpTable(new Dictionary<int, MonsterExpMetadata> {
            [30] = new(0, 0, 0, 0, 40000),
            [36] = new(0, 0, 0, 0, 109152),
            [48] = new(0, 0, 0, 0, 325008),
        }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetServerTable(new BonusGameTable(new Dictionary<int, BonusGameTable.Game>(), new Dictionary<int, BonusGameTable.Drop>()));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        // A box whose one group is rolled from level 40 on.
        test.SetServerTable(new GlobalDropItemBoxTable(
            new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>> {
                [BoxId] = new() { [3] = [new GlobalDropItemBoxTable.Group(3, 40, 0, [new GlobalDropItemBoxTable.Group.DropCount(1, 100)], true, 0, 0)] },
            },
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>> {
                [3] = [new GlobalDropItemBoxTable.Item(BoxItem, 1, 99, new GlobalDropItemBoxTable.Range<int>(1, 1), 1, 1, [], false)],
            }));
        test.Start();
        test.EnterMap(TestGameSession.Map(21002001) with { Drop = new MapMetadataDrop(fieldLevel, 0, []) });
        session.Player.Value.Character.Level = (short) characterLevel;
        interact = test.AddInteract(row, new InteractMeshObject("ab", new Ms2InteractMesh(row.Id, Place, Vector3.Zero)));
        // As the field places a mesh object (AddInteract leaves it at 0).
        interact.Position = Place;
        session.Player.Position = Place;
        test.TakeSent();
    }

    private void End() {
        session.InteractStartTick = session.Field!.FieldTick - 2000; // the row's cast is over
        new InteractObjectHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteInt(1);
            writer.WriteString("ab");
        }));
        test.TakeSent();
    }

    private long Exp() => session.Player.Value.Character.Exp;

    private ICollection<FieldItem> Ground() =>
        ((ConcurrentDictionary<int, FieldItem>) typeof(FieldManager).GetField("fieldItems", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session.Field)!).Values;

    // <reward exp="50"> (10000083): 50 on the use; the used object gives no more.
    [Test]
    public void FixedExp_IsGivenOnTheUse() {
        Start(Row(Exp(50)));
        End();
        Assert.That(Exp(), Is.EqualTo(50));
        End();
        Assert.That(Exp(), Is.EqualTo(50));
    }

    // A dungeon boss row: the monster exp table's dungeon boss column at the object's level times the rate,
    // 109152 x 0.329 = 35911 at objectLevel 36 (11000011).
    [Test]
    public void DungeonBoss_IsTheMonsterColumnAtTheObjectLevel() {
        Start(Row(Typed(ExpType.dungeonBoss, 0.329f), objectLevel: 36));
        End();
        Assert.That(Exp(), Is.EqualTo(35911));
    }

    // objectLevel 48, which the data parser's enum lacks (13000010-13000014): 325008 x 1.287 = 418285.
    [Test]
    public void DungeonBoss_AtLevel48() {
        Start(Row(Typed(ExpType.dungeonBoss, 1.287f), objectLevel: 48));
        End();
        Assert.That(Exp(), Is.EqualTo(418285));
    }

    // Never above the character's level: a level 30 character takes the level 30 column.
    [Test]
    public void DungeonBoss_IsCappedAtTheCharacterLevel() {
        Start(Row(Typed(ExpType.dungeonBoss, 0.329f), objectLevel: 36), characterLevel: 30);
        End();
        Assert.That(Exp(), Is.EqualTo(13160));
    }

    // A rate of 0 (11000013-11000018 and others) is no exp type (ExpInfo::IsValid).
    [Test]
    public void RateZero_GivesNothing() {
        Start(Row(Typed(ExpType.dungeonBoss, 0), objectLevel: 36));
        End();
        Assert.That(Exp(), Is.EqualTo(0));
    }

    // A common exp type (a golden chest row placed as no map chest): its common row at the field's level,
    // 300 x 1 x 3 = 900.
    [Test]
    public void CommonType_IsItsCommonRow() {
        Start(Row(Typed(ExpType.rareChest, 1)));
        End();
        Assert.That(Exp(), Is.EqualTo(900));
    }

    // A refused use (no key) gives neither the exp nor the drops.
    [Test]
    public void Refused_GivesNothing() {
        Start(Row(Exp(50), objectLevel: 50, globalBoxes: [BoxId], itemId: Key));
        End();
        Assert.Multiple(() => {
            Assert.That(Exp(), Is.EqualTo(0));
            Assert.That(Ground(), Is.Empty);
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });
    }

    // The drops start at the object (the client adds the row's dropHeight).
    [Test]
    public void GlobalBox_DropsAtTheObject_AtTheObjectLevel() {
        Start(Row(null, objectLevel: 50, globalBoxes: [BoxId]));
        End();
        Assert.Multiple(() => {
            Assert.That(Ground().Select(item => item.Value.Id), Is.EqualTo(new[] { BoxItem }));
            Assert.That(Ground().Select(item => item.Position), Is.EqualTo(new[] { Place }));
        });
    }

    // mapLevel: the field's level 30 is below the group's 40, though the character is 50.
    [Test]
    public void GlobalBox_MapLevel_RollsAtTheFieldLevel() {
        Start(Row(null, objectLevel: -1, globalBoxes: [BoxId]));
        End();
        Assert.That(Ground(), Is.Empty);
    }

    // mapLevel in a field with no level (an empty maplevel): the character's level 50 rolls the level 40 group, where
    // level 0 rolled none.
    [Test]
    public void GlobalBox_MapLevel_InAFieldWithNoLevel_RollsAtTheCharacterLevel() {
        Start(Row(null, objectLevel: -1, globalBoxes: [BoxId]), characterLevel: 50, fieldLevel: 0);
        End();
        Assert.That(Ground().Select(item => item.Value.Id), Is.EqualTo(new[] { BoxItem }));
    }

    // The object's level, not the character's: a level 35 character rolls the golden chest box's level 40 group.
    [Test]
    public void GlobalBox_RollsAtTheObjectLevel_AboveTheCharacter() {
        Start(Row(null, objectLevel: 50, globalBoxes: [BoxId]), characterLevel: 35);
        End();
        Assert.That(Ground().Select(item => item.Value.Id), Is.EqualTo(new[] { BoxItem }));
    }

    [TestCase("", 0)]
    [TestCase("mapLevel", -1)]
    [TestCase("36", 36)]
    [TestCase("48", 48)]
    [TestCase("DungeonLevel", -1)]
    public void ObjectLevel_IsReadAsTheClientDoes(string text, int expected) {
        Assert.That(InteractRules.ObjectLevel(text), Is.EqualTo(expected));
    }

    [TestCase(-1, 30, 50, 30)]
    [TestCase(-1, 60, 50, 50)]
    [TestCase(36, 30, 50, 36)]
    [TestCase(50, 30, 35, 35)]
    [TestCase(0, 30, 42, 42)]
    [TestCase(-1, 0, 42, 42)]
    public void RewardLevel(int objectLevel, int fieldLevel, int characterLevel, int expected) {
        Assert.That(InteractRules.RewardLevel(objectLevel, fieldLevel, characterLevel), Is.EqualTo(expected));
    }

    [TestCase(-1, 30, 50, 30)]
    [TestCase(-1, 60, 50, 60)]
    [TestCase(50, 30, 35, 50)]
    [TestCase(0, 30, 42, 42)]
    [TestCase(-1, 0, 42, 42)]
    public void SourceLevel(int objectLevel, int fieldLevel, int characterLevel, int expected) {
        Assert.That(InteractRules.SourceLevel(objectLevel, fieldLevel, characterLevel), Is.EqualTo(expected));
    }
}
