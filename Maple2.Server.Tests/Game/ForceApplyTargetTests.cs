using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game;

// forceApplyTarget: the target kinds a buff's holder's skills take on top of their own, OR'd over the enabled buffs
// (AdditionalCliList::FUN_140972a00) into the client's target query (FilterTarget). The charms (40500014 and the
// others, 5 s) give 2: the holder's hostile skills also take the other players. 1 would add the mobs to its friendly
// skills. Npc and pet casters are not affected.
public class ForceApplyTargetTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Charm = 40500014;

    private sealed class Scene {
        public required FieldManager Field;
        public required FieldPlayer A;
        public required FieldPlayer B;
        public required FieldNpc Mob;
    }

    // A at the origin, the other player B and a mob near it; no PvP on the field.
    private static Scene Start() {
        var a = new TestGameSession();
        a.Start();
        var tb = new TestGameSession(a.Options);
        tb.Start();
        FieldManager field = a.Session.Field!;
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Npcs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(tb.Session.Player, 2);
        field.Players[2] = tb.Session.Player;
        tb.Session.Field = field;
        tb.Session.Player.Position = new Vector3(100, 0, 0);
        a.Session.Player.Position = Vector3.Zero;
        foreach (TestGameSession test in new[] { a, tb }) {
            typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, field);
        }
        return new Scene { Field = field, A = a.Session.Player, B = tb.Session.Player, Mob = Mob(field, 10, 200) };
    }

    // A living mob of the field at (x, 0, 0), with only what the target pool reads, and buffs it can hold.
    private static FieldNpc Mob(FieldManager field, int objectId, float x) {
        var metadata = (NpcMetadata) RuntimeHelpers.GetUninitializedObject(typeof(NpcMetadata));
        typeof(NpcMetadata).GetField("<Property>k__BackingField", Any)!.SetValue(metadata,
            new NpcMetadataProperty([], new NpcMetadataCapsule(50, 100), null));
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", Any)!.SetValue(npc, new Npc(metadata, null));
        typeof(Actor<Npc>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(npc, objectId);
        typeof(Actor<Npc>).GetField("<Transform>k__BackingField", Any)!.SetValue(npc, new Transform());
        typeof(Actor<Npc>).GetField("<Buffs>k__BackingField", Any)!.SetValue(npc, new BuffManager(npc));
        npc.Position = new Vector3(x, 0, 0);
        field.Mobs[objectId] = npc;
        return npc;
    }

    private static AdditionalEffectMetadata Effect(int id, int force) {
        return DisabledBuffTests.Effect(id, property: DisabledBuffTests.Property with { ForceApplyTarget = force });
    }

    private static ConcurrentDictionary<int, List<Buff>> Held(IActor actor) {
        return (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(actor.Buffs)!;
    }

    // The buff on the holder, as the field keeps it.
    private static void Give(IActor holder, int id, int force, bool enabled = true) {
        Buff buff = DisabledBuffTests.Held(Effect(id, force), enabled);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(buff, holder);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(buff, holder);
        Held(holder)[id] = [buff];
    }

    private static int[] Pool(Scene scene, IActor caster, ApplyTargetType type) {
        var prisms = new[] { new Prism(new Circle(Vector2.Zero, 500), -100, 300) };
        MethodInfo pool = typeof(FieldManager).GetMethod("GetTargetPool", Any)!;
        var targets = (IEnumerable<IActor>) pool.Invoke(scene.Field, [caster, prisms, type, 10, new List<IActor> { caster }])!;
        return targets.Select(target => target.ObjectId).ToArray();
    }

    // The bits of the enabled buffs, OR'd; a disabled buff gives none.
    [Test]
    public void Bits_OrOverEnabledBuffs() {
        Assert.Multiple(() => {
            Assert.That(BuffManager.ForceApplyTarget([DisabledBuffTests.Held(Effect(Charm, 2), true),
                DisabledBuffTests.Held(Effect(1, 1), true), DisabledBuffTests.Held(Effect(2, 0), true)]), Is.EqualTo(3));
            Assert.That(BuffManager.ForceApplyTarget([DisabledBuffTests.Held(Effect(Charm, 2), false)]), Is.EqualTo(0));
            Assert.That(BuffManager.ForceApplyTarget([]), Is.EqualTo(0));
        });
    }

    // A charmed player's hostile skills take the other player as well as the mob; its friendly skills are unchanged.
    // Without the charm, off PvP, they take the mob only.
    [Test]
    public void Charm_HostileTakesOtherPlayers() {
        Scene scene = Start();
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));

        Give(scene.A, Charm, 2);
        Assert.Multiple(() => {
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EquivalentTo(new[] { scene.Mob.ObjectId, scene.B.ObjectId }));
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Friendly), Is.EqualTo(new[] { scene.B.ObjectId }));
            // The other player's own skills stay as they were.
            Assert.That(Pool(scene, scene.B, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
        });
    }

    // Bit 1: the holder's friendly skills also take the mobs; its hostile ones are unchanged.
    [Test]
    public void Bit1_FriendlyTakesMobs() {
        Scene scene = Start();
        Give(scene.A, 1, 1);
        Assert.Multiple(() => {
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Friendly), Is.EquivalentTo(new[] { scene.B.ObjectId, scene.Mob.ObjectId }));
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
        });
    }

    // Recorded (KMS2 and GMS2, a priest's holy regions): the original names an escorted npc of friendly 1 in a player's
    // friendly region. One of friendly 2 is never a target, and a range of both kinds takes neither.
    [Test]
    public void APlayersFriendlySkillsTakeTheNpcsOfItsSide() {
        Scene scene = Start();
        FieldNpc ally = Npc(scene.Field, 11, 1);
        Npc(scene.Field, 12, 2);
        Assert.Multiple(() => {
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Friendly), Is.EqualTo(new[] { scene.B.ObjectId, ally.ObjectId }), "the players first");
            Assert.That(Pool(scene, scene.A, ApplyTargetType.RegionBuff2), Is.EqualTo(new[] { scene.B.ObjectId, ally.ObjectId }));
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Player1), Is.EquivalentTo(new[] { scene.Mob.ObjectId, scene.B.ObjectId }));
            Assert.That(scene.Field.CountAround(scene.A, 0, 500, hostile: false), Is.EqualTo(1), "a count of friends stays the players");
        });
    }

    // An attack's direction orders the targets by where they stand. An npc nearer than the player does not take the
    // player's place in the target count.
    [TestCase(ApplyTargetType.Friendly)]
    [TestCase(ApplyTargetType.RegionBuff2)]
    public void AnNpcNearerThanThePlayer_DoesNotTakeTheirPlace(ApplyTargetType type) {
        Scene scene = Start();
        FieldNpc ally = Npc(scene.Field, 11, 1);
        ally.Position = new Vector3(20, 0, 0);
        var range = new SkillMetadataRange(SkillRegion.Cylinder, 0, 0, 0, 0, 0, default, default, IncludeCasterType.Exclude, type, default);
        Prism[] prisms = [new Prism(new Circle(Vector2.Zero, 500), -100, 500)];
        var nearestFirst = new TargetSort(3, Vector3.Zero, 0);
        int[] Hit(int limit) => scene.Field.GetTargets(scene.A, prisms, range, limit, null, nearestFirst).Select(actor => actor.ObjectId).ToArray();
        Assert.Multiple(() => {
            Assert.That(Hit(1), Is.EqualTo(new[] { scene.B.ObjectId }));
            Assert.That(Hit(2), Is.EqualTo(new[] { scene.B.ObjectId, ally.ObjectId }));
        });
    }

    private static FieldNpc Npc(FieldManager field, int objectId, int friendly) {
        FieldNpc npc = Mob(field, objectId, 100);
        field.Mobs.TryRemove(objectId, out _);
        field.Npcs[objectId] = npc;
        NpcMetadata full = AiStateTests.Npc(objectId);
        typeof(NpcMetadata).GetField("<Basic>k__BackingField", Any)!.SetValue(npc.Value.Metadata, full.Basic with { Friendly = friendly });
        typeof(NpcMetadata).GetField("<Model>k__BackingField", Any)!.SetValue(npc.Value.Metadata, full.Model);
        return npc;
    }

    // The window ends with the buff: once it is gone (or disabled), the pool is the plain one again.
    [Test]
    public void Charm_EndsWithTheBuff() {
        Scene scene = Start();
        Give(scene.A, Charm, 2);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Has.Length.EqualTo(2));

        Held(scene.A).TryRemove(Charm, out _);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));

        Give(scene.A, Charm, 2, enabled: false);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
    }

    // An npc caster holding the bits takes what it took before: hostile the players, friendly the mobs.
    [Test]
    public void NpcCaster_Unchanged() {
        Scene scene = Start();
        FieldNpc other = Mob(scene.Field, 11, 300);
        Give(scene.Mob, Charm, 3);
        Assert.Multiple(() => {
            Assert.That(Pool(scene, scene.Mob, ApplyTargetType.Hostile), Is.EquivalentTo(new[] { scene.A.ObjectId, scene.B.ObjectId }));
            Assert.That(Pool(scene, scene.Mob, ApplyTargetType.Friendly), Is.EqualTo(new[] { other.ObjectId }));
        });
    }

    // Motion hide (the assassin's Dark Sight 10800051): the client's FilterTarget leaves out the holder of an enabled
    // hide buff unless the range's applyTarget, with the caster's forceApplyTarget, has bit 4.
    private const int DarkSight = 10800051;

    private static void GiveHide(IActor holder, bool enabled = true) {
        Buff buff = DisabledBuffTests.Held(DisabledBuffTests.Effect(DarkSight, property: DisabledBuffTests.Property with { Hide = true }), enabled);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(buff, holder);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(buff, holder);
        Held(holder)[DarkSight] = [buff];
    }

    [Test]
    public void Hidden_OnlyWhileAnEnabledHideBuffIsHeld() {
        AdditionalEffectMetadata hide = DisabledBuffTests.Effect(DarkSight, property: DisabledBuffTests.Property with { Hide = true });
        Assert.Multiple(() => {
            Assert.That(BuffManager.Hidden([DisabledBuffTests.Held(Effect(1, 0), true), DisabledBuffTests.Held(hide, true)]), Is.True);
            Assert.That(BuffManager.Hidden([DisabledBuffTests.Held(hide, false)]), Is.False);
            Assert.That(BuffManager.Hidden([DisabledBuffTests.Held(Effect(1, 0), true)]), Is.False);
        });
    }

    // A hidden player is no target of the other player's friendly skill nor of a mob's hostile one; a hidden mob is
    // no target of a player's hostile skill. A range with bit 4 takes the hidden ones: 5 is hostile plus bit 4 (a player's hits the mobs, hidden or not), 6 friendly plus bit 4.
    [Test]
    public void Hidden_LeftOutWithoutBit4() {
        Scene scene = Start();
        GiveHide(scene.B);
        GiveHide(scene.Mob);
        Assert.Multiple(() => {
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Friendly), Is.Empty);
            Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.Empty);
            Assert.That(Pool(scene, scene.Mob, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.A.ObjectId }));
            Assert.That(Pool(scene, scene.A, ApplyTargetType.RegionBuff), Is.EqualTo(new[] { scene.Mob.ObjectId }));
            Assert.That(Pool(scene, scene.Mob, ApplyTargetType.RegionBuff), Is.EquivalentTo(new[] { scene.A.ObjectId, scene.B.ObjectId }));
            Assert.That(Pool(scene, scene.A, ApplyTargetType.RegionBuff2), Is.EqualTo(new[] { scene.B.ObjectId }));
        });
    }

    // The hide ends with the buff: disabled or gone, the holder is a target again; a caster's forceApplyTarget with
    // bit 4 takes hidden holders as the range's own bit does.
    [Test]
    public void Hidden_EndsWithTheBuffAndForceBit4TakesIt() {
        Scene scene = Start();
        GiveHide(scene.Mob, enabled: false);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
        GiveHide(scene.Mob);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.Empty);
        Give(scene.A, 4, 4);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
        Held(scene.A).TryRemove(4, out _);
        Held(scene.Mob).TryRemove(DarkSight, out _);
        Assert.That(Pool(scene, scene.A, ApplyTargetType.Hostile), Is.EqualTo(new[] { scene.Mob.ObjectId }));
    }

    // includeCaster: a hidden caster is not put first by a friendly range without bit 4 (FilterTarget on the caster).
    [Test]
    public void Hidden_CasterNotIncludedWithoutBit4() {
        Scene scene = Start();
        MethodInfo takes = typeof(FieldManager).GetMethod("TakesCaster", BindingFlags.Static | BindingFlags.NonPublic)!;
        SkillMetadataRange Range(ApplyTargetType type) => new(default, 0, 0, 0, 0, 0, default, default, IncludeCasterType.Priority, type, default);
        Assert.That(takes.Invoke(null, [scene.A, Range(ApplyTargetType.Friendly)]), Is.True);
        GiveHide(scene.A);
        Assert.Multiple(() => {
            Assert.That(takes.Invoke(null, [scene.A, Range(ApplyTargetType.Friendly)]), Is.False);
            Assert.That(takes.Invoke(null, [scene.A, Range(ApplyTargetType.RegionBuff2)]), Is.True);
        });
    }

    // KR 99901033 (the lifted cube's object weapon): applyTarget 5, a player's attack on mobs. Its target packet names
    // a mob, which the range must take, and not the other player.
    [Test]
    public void ObjectWeaponRange_ApplyTarget5_TakesTheMobsForAPlayerCaster() {
        Scene scene = Start();
        SkillMetadataRange range = new(default, 1300, 100, 450, 0, 0, default, default, IncludeCasterType.Exclude,
            (ApplyTargetType) 5, default);

        IEnumerable<IActor> pool = scene.Field.GetTargets(scene.A, [new Prism(new Circle(Vector2.Zero, 1000), 0, 500)], range, 5);

        Assert.That(pool.Select(actor => actor.ObjectId), Is.EqualTo(new[] { scene.Mob.ObjectId }));
    }

    // KR applyTarget flags (1 hostile, 2 friendly, 4 hidden too): 3 and 7 take both kinds, 5 hostile, 6 friendly. Rows
    // with 3 (35), 6 (13) and 7 (53) are mostly object, event and boss skills. For a player in a plain field: the mobs
    // are hostile and every player friendly.
    [TestCase(ApplyTargetType.Hostile, true, false)]
    [TestCase(ApplyTargetType.Friendly, false, true)]
    [TestCase(ApplyTargetType.Player1, true, true)]
    [TestCase(ApplyTargetType.RegionBuff, true, false)]
    [TestCase(ApplyTargetType.RegionBuff2, false, true)]
    [TestCase(ApplyTargetType.Player4, true, true)]
    public void PlayerCaster_ReadsTheApplyTargetFlags(ApplyTargetType type, bool mobs, bool players) {
        Scene scene = Start();

        int[] pool = Pool(scene, scene.A, type);

        Assert.Multiple(() => {
            Assert.That(pool.Contains(scene.Mob.ObjectId), Is.EqualTo(mobs));
            Assert.That(pool.Contains(scene.B.ObjectId), Is.EqualTo(players));
            Assert.That(pool, Is.Unique);
        });
    }

    // A hidden mob and a hidden player are still taken where bit 4 is set (5, 6, 7), not for 3.
    [TestCase(ApplyTargetType.Player1, false)]
    [TestCase(ApplyTargetType.Player4, true)]
    public void BothKinds_TakeTheHiddenOnlyWithBit4(ApplyTargetType type, bool taken) {
        Scene scene = Start();
        GiveHide(scene.B);
        GiveHide(scene.Mob);

        int[] pool = Pool(scene, scene.A, type);

        Assert.Multiple(() => {
            Assert.That(pool.Contains(scene.Mob.ObjectId), Is.EqualTo(taken));
            Assert.That(pool.Contains(scene.B.ObjectId), Is.EqualTo(taken));
        });
    }

    // A monster's 3 and 7 take its hostile pool like 1: the players, never a fellow mob (the rows are damage and debuff
    // ones: a bubble or a boss attack must not hit the adds).
    [TestCase(ApplyTargetType.Hostile)]
    [TestCase(ApplyTargetType.Player1)]
    [TestCase(ApplyTargetType.Player4)]
    public void MonsterCaster_BothKinds_TakesThePlayersOnly(ApplyTargetType type) {
        Scene scene = Start();
        Mob(scene.Field, 11, 250);

        int[] pool = Pool(scene, scene.Mob, type);

        Assert.That(pool, Is.EquivalentTo(new[] { scene.A.ObjectId, scene.B.ObjectId }));
    }
}
