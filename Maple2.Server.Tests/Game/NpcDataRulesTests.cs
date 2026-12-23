using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest.Utils;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Ingest;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// Npc data fields the server applies to a field npc: the keep-target window, the combat block, push and property tags.
// The data tests walk every npc row of the data pack as the ingest maps it (NpcMapper, with the played client's pack when
// MS2_PLAYED_CLIENT_XML is set). They need MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d), LOCALE and
// MS2_FEATURE_ENV as the ingest takes them, and call Assert.Ignore without the data pack.
[NonParallelizable]
public class NpcDataRulesTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MobId = 21000425;

    private FieldNpc npc = null!;

    private FieldNpc Spawn(NpcMetadata metadata, string[]? sequences = null, Navigation? navigation = null) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, navigation ?? TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int,
            IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            sequences != null ? AiStateTests.NpcTable(sequences, metadata) : TriggerNpcSpawnTests.NpcTable(metadata));
        SetTick(1_000_000);
        npc = Field.SpawnNpc(metadata, new Vector3(1000, 0, 0), Vector3.Zero)!;
        Assert.That(npc, Is.Not.Null);
        test.Session.Player.Position = new Vector3(20000, 0, 0);
        test.TakeSent();
        return npc;
    }

    private static List<NpcMetadata>? rows;

    // Every npc row of the data pack, mapped once for the class.
    internal static List<NpcMetadata> Rows() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (rows != null) {
            return rows;
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        string? played = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? playedReader = string.IsNullOrEmpty(played) || !System.IO.File.Exists(played) ? null : new M2dReader(played);
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        rows = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedReader == null ? null : played,
            language => new NpcMapper(reader, language, playedReader)).ToList();
        Assert.That(rows, Is.Not.Empty);
        return rows;
    }

    // The spawned npc takes another row's data.
    private void UseRow(NpcMetadata metadata) =>
        typeof(Npc).GetField(nameof(Npc.Metadata))!.SetValue(npc.Value, metadata);

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    private void Tick(long ms = 100) {
        SetTick(Field.FieldTick + ms);
        npc.BattleState.Update(Field.FieldTick);
    }

    // npc 21000425: sight 300 up, 0 down; the target it has is kept up to 525 above and 225 below (customLastSight* 0,
    // so the constants). Client CNpcData reads distance@customLastSightHeightUp/Down beside sightHeightUP/Down
    // (npcdata.cpp:1556-1562).
    private static NpcMetadata KeepWindowNpc() => TriggerNpcSpawnTests.Npc(MobId, 0) with {
        Distance = new NpcMetadataDistance(Avoid: 0, Sight: 1500, SightHeightUp: 300, SightHeightDown: 0,
            LastSightRadius: 1800, LastSightHeightUp: 525, LastSightHeightDown: 225),
    };

    // A target taken is kept while it is inside the last-sight window (radius, height up and down), not the sight
    // window it was found in: a player who climbs 400 above or drops 200 below the npc stays its target; past 525 up or
    // 225 down the npc lets go.
    [Test]
    public void KeepTarget_UsesTheLastSightHeights() {
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        player.Position = npc.Position + new Vector3(200, 0, 0);
        npc.BattleState.ForceTarget(player);
        Tick();
        Assert.That(npc.BattleState.Target, Is.SameAs(player), "same floor");

        player.Position = npc.Position + new Vector3(200, 0, 400);
        Tick();
        Assert.That(npc.BattleState.Target, Is.SameAs(player), "400 above");

        player.Position = npc.Position + new Vector3(200, 0, -200);
        Tick();
        Assert.That(npc.BattleState.Target, Is.SameAs(player), "200 below");

        player.Position = npc.Position + new Vector3(200, 0, 700);
        Tick();
        Assert.That(npc.BattleState.Target, Is.Null, "700 above");

        player.Position = npc.Position + new Vector3(200, 0, -400);
        npc.BattleState.ForceTarget(player);
        Tick();
        Assert.That(npc.BattleState.Target, Is.Null, "400 below");
    }

    // Every npc row whose keep window differs from its sight window: a target at the edge of the keep window, inside
    // the last-sight radius but outside the sight heights, is kept; one past it is let go of.
    [Test]
    public void KeepTarget_EveryRow_KeepsInsideItsLastSightWindow() {
        List<NpcMetadata> all = Rows();
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        Vector3 origin = npc.Position;
        float eye = origin.Z + NpcGround.Depth;
        int checkedUp = 0, checkedDown = 0;
        var failures = new List<string>();

        bool Keeps(NpcMetadata row, float offset) {
            player.Position = new Vector3(origin.X, origin.Y, eye + offset);
            npc.BattleState.ForceTarget(player);
            Tick();
            return npc.BattleState.Target == player;
        }

        foreach (NpcMetadata row in all) {
            NpcMetadataDistance d = row.Distance;
            // The window is the npc's for any target; a row that ignores players is checked with a player all the same.
            UseRow(Untagged(row, BattleState.IgnorePcTag));
            // The highest point of the keep window the radius allows (a sphere around the npc).
            float up = Math.Min(d.LastSightHeightUp, d.LastSightRadius - 5);
            if (up > d.SightHeightUp + 5) {
                checkedUp++;
                if (!Keeps(row, up - 1)) failures.Add($"{row.Id} up {up - 1}");
                if (d.LastSightHeightUp + 20 < d.LastSightRadius && Keeps(row, d.LastSightHeightUp + 20)) {
                    failures.Add($"{row.Id} past up {d.LastSightHeightUp + 20}");
                }
            }
            float down = Math.Min(d.LastSightHeightDown, d.LastSightRadius - 5);
            if (down > d.SightHeightDown + 15) {
                checkedDown++;
                if (!Keeps(row, -down + 1)) failures.Add($"{row.Id} down {-down + 1}");
                if (d.LastSightHeightDown + 30 < d.LastSightRadius && Keeps(row, -d.LastSightHeightDown - 30)) {
                    failures.Add($"{row.Id} past down {-d.LastSightHeightDown - 30}");
                }
            }
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {checkedUp} with a higher keep window, {checkedDown} with a lower one");
        Assert.That(checkedUp, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    // The assassin's Dark Sight keep effect (10800051): Motion hide, so FieldManager.IsHidden holds for its holder.
    private const int DarkSight = 10800051;

    private static void SetHidden(IActor holder, bool hidden) {
        var held = (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(holder.Buffs)!;
        if (!hidden) {
            held.TryRemove(DarkSight, out _);
            return;
        }
        Buff buff = DisabledBuffTests.Held(DisabledBuffTests.Effect(DarkSight, property: DisabledBuffTests.Property with { Hide = true }), true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(buff, holder);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(buff, holder);
        held[DarkSight] = [buff];
    }

    private static NpcMetadata SeesHidden(NpcMetadata metadata, bool sees) =>
        metadata with { Combat = new NpcMetadataCombat(0, 0, false, sees) };

    // Whether the npc, without a target, takes the player standing in front of it within its sight.
    private bool Takes(FieldPlayer player, float ahead) {
        npc.BattleState.ForceTarget(null!);
        player.Position = npc.Position + new Vector3(ahead, 0, 0);
        Tick(600);
        return npc.BattleState.Target == player;
    }

    // Whether the npc keeps the player it has as a target, standing in front of it.
    private bool Keeps(FieldPlayer player, float ahead) {
        player.Position = npc.Position + new Vector3(ahead, 0, 0);
        npc.BattleState.ForceTarget(player);
        Tick();
        return npc.BattleState.Target == player;
    }

    // A player hidden by a buff (Dark Sight) is neither taken nor kept by an npc, unless its <combat> canShowHideTarget
    // is set (the server data's bosses that see through stealth); a GM made invisible to npcs stays unseen by all.
    [Test]
    public void HiddenPlayer_OnlyAnNpcThatSeesHiddenTargetsIt() {
        Spawn(SeesHidden(KeepWindowNpc(), false));
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(Takes(player, 200), Is.True, "seen");

        SetHidden(player, true);
        Assert.That(Takes(player, 200), Is.False, "hidden, taken");
        Assert.That(Keeps(player, 200), Is.False, "hidden, kept");

        UseRow(SeesHidden(KeepWindowNpc(), true));
        Assert.That(Takes(player, 200), Is.True, "hidden, taken by an npc that sees hidden");
        Assert.That(Keeps(player, 200), Is.True, "hidden, kept by an npc that sees hidden");

        SetHidden(player, false);
        player.InvisibleFromNpc = true;
        Assert.That(Takes(player, 200), Is.False, "invisible to npcs");
    }

    // Every npc row that takes a player in front of it: once the player is hidden, the row takes and keeps it exactly
    // when its <combat> canShowHideTarget is set.
    [Test]
    public void HiddenPlayer_EveryRow_FollowsCanShowHideTarget() {
        List<NpcMetadata> all = Rows();
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        int fighters = 0, seeing = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            UseRow(row);
            float ahead = Math.Min(200, row.Distance.Sight / 2);
            SetHidden(player, false);
            if (ahead < 10 || !Takes(player, ahead)) {
                continue;
            }
            fighters++;
            bool sees = row.Combat?.CanShowHideTarget == true;
            if (sees) seeing++;
            SetHidden(player, true);
            if (Takes(player, ahead) != sees) failures.Add($"{row.Id} takes {!sees}");
            if (Keeps(player, ahead) != sees) failures.Add($"{row.Id} keeps {!sees}");
        }
        SetHidden(player, false);
        TestContext.Out.WriteLine($"{all.Count} rows: {fighters} take a player, {seeing} of them see hidden ones, " +
            $"{all.Count(row => row.Combat?.CanShowHideTarget == true)} rows with canShowHideTarget");
        Assert.That(seeing, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    private static NpcMetadata Tagged(NpcMetadata metadata, params string[] tags) =>
        metadata with { Basic = metadata.Basic with { PropertyTags = tags } };

    private static NpcMetadata Untagged(NpcMetadata metadata, string tag) =>
        metadata with { Basic = metadata.Basic with { PropertyTags = metadata.Basic.PropertyTags?
            .Where(held => !held.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray() } };

    // An npc with the ignore_pc property tag neither takes nor keeps a player in its sight.
    [Test]
    public void IgnorePc_NeverTargetsAPlayer() {
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(Takes(player, 200), Is.True, "taken without the tag");
        Assert.That(Keeps(player, 200), Is.True, "kept without the tag");

        UseRow(Tagged(KeepWindowNpc(), "keep_battle", BattleState.IgnorePcTag));
        Assert.That(Takes(player, 200), Is.False, "taken with ignore_pc");
        Assert.That(Keeps(player, 200), Is.False, "kept with ignore_pc");
    }

    // Every npc row with the ignore_pc tag: the same row without the tag takes or keeps a player in front of it, the
    // row as the data has it does neither.
    [Test]
    public void IgnorePc_EveryRow_NeverTargetsAPlayer() {
        List<NpcMetadata> tagged = Rows().Where(row => row.Basic.HasPropertyTag(BattleState.IgnorePcTag)).ToList();
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        int targeting = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in tagged) {
            float ahead = Math.Clamp(row.Distance.Sight / 2, 10, 200);
            UseRow(Untagged(row, BattleState.IgnorePcTag));
            if (!Takes(player, ahead) && !Keeps(player, ahead)) {
                continue;
            }
            targeting++;
            UseRow(row);
            if (Takes(player, ahead)) failures.Add($"{row.Id} takes");
            if (Keeps(player, ahead)) failures.Add($"{row.Id} keeps");
        }
        TestContext.Out.WriteLine($"{tagged.Count} rows with ignore_pc, {targeting} of them target a player without it");
        Assert.That(targeting, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    // An npc with the battle_on_spawn tag is in battle from its spawn, before it has a target, and its control says so;
    // the battle ends when it lets go of a target it took. An npc without the tag is not in battle until it has one.
    [Test]
    public void BattleOnSpawn_InBattleFromTheSpawn() {
        Spawn(KeepWindowNpc());
        npc.MovementState.Update(Field.FieldTick);
        Tick(600);
        Assert.That(npc.BattleState.InBattle, Is.False, "without the tag");

        Spawn(Tagged(KeepWindowNpc(), BattleState.BattleOnSpawnTag));
        Assert.That(npc.BattleState.InBattle, Is.True, "at the spawn");
        Assert.That(npc.ControlFlags, Is.EqualTo(NpcControlRules.Flags(true, false)), "control at the spawn");
        npc.MovementState.Update(Field.FieldTick);
        Tick(600);
        Assert.That(npc.BattleState.TargetId, Is.Zero);
        Assert.That(npc.BattleState.InBattle, Is.True, "with no target");

        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(Keeps(player, 200), Is.True, "target taken");
        player.Position = npc.Position + new Vector3(npc.Value.Metadata.Distance.LastSightRadius + 500, 0, 0);
        Tick(600);
        Assert.That(npc.BattleState.TargetId, Is.Zero, "target let go");
        Assert.That(npc.BattleState.InBattle, Is.False, "after the target is let go");
    }

    // The npc takes a target that stands (with the other player) far past its sight and last sight; whether it is still in battle after it lets go of
    // it (null when it keeps it).
    private bool? InBattleAfterTheDrop(FieldNpc spawned, FieldPlayer player) {
        spawned.BattleState.ForceTarget(player);
        NpcMetadataDistance distance = spawned.Value.Metadata.Distance;
        player.Position = spawned.Position + new Vector3(Math.Max(distance.Sight, distance.LastSightRadius) + 500, 0, 0);
        test.Session.Player.Position = player.Position;
        SetTick(Field.FieldTick + 600);
        spawned.BattleState.Update(Field.FieldTick);
        return spawned.BattleState.TargetId != 0 ? null : spawned.BattleState.InBattle;
    }

    // An npc with the keep_battle tag stays in battle after it lets go of its target, from its first target or (with
    // battle_on_spawn) from its spawn, until its death, and with no target it searches its last-sight window; without
    // the tag the battle ends at the drop and the npc searches its sight.
    [Test]
    public void KeepBattle_StaysInBattleUntilTheDeath() {
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(InBattleAfterTheDrop(npc, player), Is.False, "without the tag");
        player.Position = npc.Position + new Vector3(1650, 0, 0);
        test.Session.Player.Position = player.Position;
        Tick(600);
        Assert.That(npc.BattleState.TargetId, Is.Zero, "without the tag, not taken past the sight");

        Spawn(Tagged(KeepWindowNpc(), BattleState.KeepBattleTag));
        player = SecondPlayer().Session.Player;
        Assert.That(npc.BattleState.InBattle, Is.False, "keep_battle alone: not at the spawn");
        Assert.That(InBattleAfterTheDrop(npc, player), Is.True, "keep_battle after its first target");

        Spawn(Tagged(KeepWindowNpc(), BattleState.BattleOnSpawnTag, BattleState.KeepBattleTag));
        player = SecondPlayer().Session.Player;
        Tick(600);
        Assert.That(npc.BattleState.InBattle, Is.True, "at the spawn");
        Assert.That(InBattleAfterTheDrop(npc, player), Is.True, "with battle_on_spawn, after a target");

        // With no target the kept battle searches the last sight (1800), not only the sight (1500).
        player.Position = npc.Position + new Vector3(1650, 0, 0);
        test.Session.Player.Position = player.Position;
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(player), "taken back between the sight and the last sight");

        typeof(Actor<Npc>).GetField("<IsDead>k__BackingField", Any)!.SetValue(npc, true);
        Tick();
        Assert.That(npc.BattleState.InBattle, Is.False, "at the death");
    }

    // Every npc row of the data pack, spawned, takes a target and lets go of it: it is still in battle exactly when it
    // has the keep_battle tag.
    [Test]
    public void KeepBattle_EveryRow_StaysInBattleAfterTheDrop() {
        List<NpcMetadata> all = Rows();
        NpcMetadata dummy = Spawn(KeepWindowNpc()).Value.Metadata;
        FieldPlayer player = SecondPlayer().Session.Player;
        int tagged = 0, onSpawn = 0, skipped = 0;
        var kept = new List<string>();
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            bool has = row.Basic.HasPropertyTag(BattleState.KeepBattleTag);
            // Alone in the field: the search after the drop finds no other npc to take.
            Field.Mobs.Clear();
            Field.Npcs.Clear();
            // The test field has no model data: the row spawns with the test npc's model (the rule reads only the tags).
            FieldNpc? spawned = Field.SpawnNpc(row with { Model = dummy.Model, Skill = dummy.Skill }, new Vector3(3000, 0, 0), Vector3.Zero, disableAi: true);
            if (spawned is null) {
                skipped++;
                continue;
            }
            if (has) {
                tagged++;
                if (row.Basic.HasPropertyTag(BattleState.BattleOnSpawnTag)) onSpawn++;
            }
            bool? inBattle = InBattleAfterTheDrop(spawned, player);
            if (inBattle is null) {
                kept.Add(row.Id.ToString());
            } else if (inBattle != has) {
                failures.Add($"{row.Id} in battle {!has}");
            }
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {tagged} with keep_battle ({onSpawn} also battle_on_spawn), {skipped} not spawned "
                                  + $"(not in the played client's data), {kept.Count} keep the target ({string.Join(", ", kept.Take(20))}); keep_battle rows: "
                                  + string.Join(", ", all.Where(row => row.Basic.HasPropertyTag(BattleState.KeepBattleTag)).Select(row => row.Id)));
        Assert.That(tagged, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    // Every npc row of the data pack, spawned: it is in battle at its spawn exactly when it has the battle_on_spawn tag.
    [Test]
    public void BattleOnSpawn_EveryRow_InBattleAtTheSpawn() {
        List<NpcMetadata> all = Rows();
        // The rows spawn with the dummy's model and skill list: the test field holds neither the animations nor the
        // skills, and only the battle state is under test.
        NpcMetadata dummy = Spawn(KeepWindowNpc()).Value.Metadata;
        int tagged = 0, skipped = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            bool has = row.Basic.HasPropertyTag(BattleState.BattleOnSpawnTag);
            if (has) tagged++;
            // The test field has no model data: the row spawns with the test npc's model (the rule reads only the tags).
            FieldNpc? spawned = Field.SpawnNpc(row with { Model = dummy.Model, Skill = dummy.Skill }, new Vector3(3000, 0, 0), Vector3.Zero, disableAi: true);
            if (spawned is null) {
                // Not in the played client's npc data (PlayedClientNpcs).
                skipped++;
                continue;
            }
            if (spawned.BattleState.InBattle != has) failures.Add($"{row.Id} in battle {!has}");
            Field.RemoveNpc(spawned.ObjectId);
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {tagged} with battle_on_spawn, {skipped} not spawned (not in the played client's data)");
        Assert.That(tagged, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    private const long FullHealth = 100000;

    // A const hit of 5000 and a const dot tick of 5000 from the second player on the npc at FullHealth; its health after.
    private long HitAndTick(FieldPlayer caster) {
        Stat stat = npc.Stats.Values[BasicAttribute.Health];
        stat.Total = FullHealth;
        stat.Current = FullHealth;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 5000,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        npc.ApplyDamage(caster, new DamageRecord(skill, attack), attack);

        AdditionalEffectMetadata poison = DisabledBuffTests.Effect(1) with {
            Dot = new AdditionalEffectMetadataDot(new AdditionalEffectMetadataDot.DotDamage(AttackType.None, Element.None, UseGrade: false,
                Rate: 0, HpValue: 5000, SpValue: 0, EpValue: 0, DamageByTargetMaxHp: 0, RecoverHpByDamage: 0, IsConstDamage: true, NotKill: false), null),
        };
        Buff tick = DisabledBuffTests.Held(poison, true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(tick, caster);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(tick, npc);
        typeof(Buff).GetMethod("ApplyDotDamage", Any)!.Invoke(tick, null);

        // The hit's reaction is not under test: it leaves the queue.
        var hits = (NpcControlRules.PendingHits) typeof(MovementState).GetField("pendingHits", Any)!.GetValue(npc.MovementState)!;
        hits.Apply((_, _) => true);
        return stat.Current;
    }

    // An npc with the always_full_hp tag (training dummies, the Archeon cannons, a raid boss) keeps its full health under hits and dot ticks; the
    // damage still counts as its dealer's. An npc without the tag loses it.
    [Test]
    public void AlwaysFullHp_KeepsItsHealth() {
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(HitAndTick(player), Is.EqualTo(FullHealth - 10000), "without the tag");

        UseRow(Tagged(KeepWindowNpc(), "keep_battle", "no_die", "always_full_hp"));
        Assert.That(HitAndTick(player), Is.EqualTo(FullHealth), "with the tag");
        Assert.That(npc.CreditedDamage().Single(dealer => dealer.ObjectId == player.ObjectId).Damage, Is.GreaterThanOrEqualTo(20000));
    }

    // Every npc row: a hit and a dot tick leave its health full exactly when it has the always_full_hp tag.
    [Test]
    public void AlwaysFullHp_EveryRow_KeepsItsHealth() {
        List<NpcMetadata> all = Rows();
        // The rows keep the dummy's drop info: the test field holds no drop tables, and only the health is under test.
        NpcMetadataDropInfo drops = Spawn(KeepWindowNpc()).Value.Metadata.DropInfo;
        FieldPlayer player = SecondPlayer().Session.Player;
        int tagged = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            UseRow(row with { DropInfo = drops });
            bool has = row.Basic.HasPropertyTag("always_full_hp");
            if (has) tagged++;
            long after = HitAndTick(player);
            if ((after == FullHealth) != has) failures.Add($"{row.Id} health {after} of {FullHealth}");
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {tagged} with always_full_hp");
        Assert.That(tagged, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    private static readonly MethodInfo Regen = typeof(FieldNpc).GetMethod("RegenAfterBattle", Any)!;

    private ConcurrentDictionary<int, DamageRecordTarget> Dealers() =>
        (ConcurrentDictionary<int, DamageRecordTarget>) typeof(Actor<Npc>).GetField("DamageDealers", Any)!.GetValue(npc)!;

    // The npc fights the player at half its health, its battle ends and a minute passes; its health then.
    private long HealthAfterABattle(FieldPlayer player) {
        Stat stat = npc.Stats.Values[BasicAttribute.Health];
        stat.Total = FullHealth;
        stat.Current = FullHealth / 2;
        Dealers().TryAdd(player.ObjectId, new DamageRecordTarget(npc));
        // Its last update in battle, and the ones after it.
        typeof(FieldNpc).GetField("wasInBattle", Any)!.SetValue(npc, true);
        for (int second = 0; second < 60; second++) {
            SetTick(Field.FieldTick + 1000);
            Regen.Invoke(npc, [Field.FieldTick]);
        }
        return stat.Current;
    }

    // An npc with the no_regen_hp tag stays at the health its battle left it with, and whoever hurt it stays its dealer;
    // one without the tag regains it.
    [Test]
    public void NoRegenHp_KeepsItsWounds() {
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(npc.BattleState.InBattle, Is.False);
        Assert.That(HealthAfterABattle(player), Is.GreaterThan(FullHealth * 3 / 4), "without the tag");

        UseRow(Tagged(KeepWindowNpc(), "keep_battle", "no_regen_hp"));
        Assert.That(HealthAfterABattle(player), Is.EqualTo(FullHealth / 2), "with the tag");
        Assert.That(Dealers().ContainsKey(player.ObjectId), Is.True);
    }

    // An npc with the no_regen_hp tag that something else brought back to full health out of battle has no dealers any more,
    // as any npc at full health: who hurt it before that has no part in its next fight. In battle they stay.
    [Test]
    public void NoRegenHp_HealedToFull_ForgetsItsDealers() {
        Spawn(Tagged(KeepWindowNpc(), "keep_battle", "no_regen_hp"));
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(HealthAfterABattle(player), Is.EqualTo(FullHealth / 2));
        Assert.That(Dealers().ContainsKey(player.ObjectId), Is.True, "wounded");

        npc.Stats.Values[BasicAttribute.Health].Current = FullHealth;
        for (int second = 0; second < 5; second++) {
            SetTick(Field.FieldTick + 1000);
            Regen.Invoke(npc, [Field.FieldTick]);
        }
        Assert.That(Dealers(), Is.Empty, "at full health");
    }

    // Every npc row: its health comes back after a battle exactly when it has no no_regen_hp tag. Among the tagged ones
    // are the gates of room 21002001 and the door of room 29070001.
    [Test]
    public void NoRegenHp_EveryRow_KeepsItsWounds() {
        List<NpcMetadata> all = Rows();
        Spawn(KeepWindowNpc());
        FieldPlayer player = SecondPlayer().Session.Player;
        var tagged = new List<int>();
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            UseRow(row);
            bool has = row.Basic.HasPropertyTag("no_regen_hp");
            if (has) tagged.Add(row.Id);
            long after = HealthAfterABattle(player);
            if ((after == FullHealth / 2) != has) failures.Add($"{row.Id} health {after} of {FullHealth}");
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {tagged.Count} with no_regen_hp");
        Assert.That(tagged, Is.SupersetOf(new[] { 24000201, 24000208, 24000209, 24000210, 24000211, 24000214, 24000215, 21450035 }));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    // A running event that gives every npc of the field a drop box.
    private void UseEventDrop() => test.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata> {
        [280001] = new(280001, GameEventType.NpcEventDrop, DateTime.Now.AddDays(-1), DateTime.Now.AddDays(1), TimeSpan.Zero, TimeSpan.Zero, [],
            new NpcEventDrop(0, 0, 0, 0, [], true, [700000001], 0), "", "", "", ""),
    }));

    // An npc with the no_event_drop tag gives no event's drop box; one without the tag does.
    [Test]
    public void NoEventDrop_GivesNoEventBox() {
        Spawn(KeepWindowNpc());
        UseEventDrop();
        Assert.That(npc.EventDropIds(), Is.EqualTo(new[] { 700000001 }), "without the tag");

        UseRow(Tagged(KeepWindowNpc(), "no_event_drop"));
        Assert.That(npc.EventDropIds(), Is.Empty, "with the tag");
    }

    [Test]
    public void NoEventDrop_EveryRow_GivesNoEventBox() {
        List<NpcMetadata> all = Rows();
        Spawn(KeepWindowNpc());
        UseEventDrop();
        int tagged = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            UseRow(row);
            bool has = row.Basic.HasPropertyTag("no_event_drop");
            if (has) tagged++;
            if ((npc.EventDropIds().Length == 0) != has) failures.Add($"{row.Id}");
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {tagged} with no_event_drop");
        Assert.That(tagged, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    private const int DebuffId = 90000101, BuffId = 90000102;

    // The test field's effect data: a debuff and a buff, both 10 s.
    private void UseDebuffData() {
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach ((int id, BuffType type) in new[] { (DebuffId, BuffType.Debuff), (BuffId, BuffType.Buff) }) {
            AdditionalEffectMetadata effect = BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { Type = type, DurationTick = 10000 });
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, (short) 1), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
    }

    // Whether the npc holds the effect after the caster adds it; it is taken off again.
    private bool Holds(IActor caster, int id) {
        npc.Buffs.AddBuff(caster, npc, id, 1, Field.FieldTick, notifyField: false);
        bool held = npc.Buffs.HasBuff(id);
        npc.Buffs.Remove(id, caster.ObjectId, broadcast: false);
        Assert.That(npc.Buffs.HasBuff(id), Is.False, "taken off");
        return held;
    }

    // An npc with the immune_debuff tag (the airship Balrog's crimson parts) takes no debuff, from a player or from
    // itself, and still takes a buff; an npc without the tag takes both.
    [Test]
    public void ImmuneDebuff_TakesNoDebuff() {
        Spawn(KeepWindowNpc());
        UseDebuffData();
        FieldPlayer player = SecondPlayer().Session.Player;
        Assert.That(Holds(player, DebuffId), Is.True, "a debuff without the tag");
        Assert.That(Holds(player, BuffId), Is.True, "a buff without the tag");

        UseRow(Tagged(KeepWindowNpc(), "battle_on_spawn", "keep_battle", "no_die", "immune_debuff"));
        Assert.That(Holds(player, DebuffId), Is.False, "a debuff from a player");
        Assert.That(Holds(npc, DebuffId), Is.False, "a debuff from itself");
        Assert.That(Holds(player, BuffId), Is.True, "a buff");
    }

    // Every npc row: a player's debuff is held exactly when the row has no immune_debuff tag; a buff always is.
    [Test]
    public void ImmuneDebuff_EveryRow_TakesNoDebuff() {
        List<NpcMetadata> all = Rows();
        Spawn(KeepWindowNpc());
        UseDebuffData();
        FieldPlayer player = SecondPlayer().Session.Player;
        int tagged = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            UseRow(row);
            bool has = row.Basic.HasPropertyTag("immune_debuff");
            if (has) tagged++;
            if (Holds(player, DebuffId) == has) failures.Add($"{row.Id} debuff held {!has}");
            if (!Holds(player, BuffId)) failures.Add($"{row.Id} buff not held");
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {tagged} with immune_debuff");
        Assert.That(tagged, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join(", ", failures.Take(10))}");
    }

    // The ingest reads the <combat> block the file parser skips.
    [Test]
    public void Ingest_ReadsTheCombatBlock() {
        NpcMetadataCombat? combat = NpcMapper.ParseCombat("<npc><environment><combat combatAbandonTick=\"999999\" " +
            "impossibleCombatAbandonTick=\"999999\" ignoreExtendLifeTime=\"true\" canShowHideTarget=\"1\" /></environment></npc>");
        Assert.That(combat, Is.EqualTo(new NpcMetadataCombat(999999, 999999, true, true)));
        Assert.That(NpcMapper.ParseCombat("<npc><combat combatAbandonTick=\"0\" impossibleCombatAbandonTick=\"0\" " +
            "ignoreExtendLifeTime=\"false\" canShowHideTarget=\"false\" /></npc>"), Is.EqualTo(new NpcMetadataCombat(0, 0, false, false)));
        Assert.That(NpcMapper.ParseCombat("<npc><basic /></npc>"), Is.Null);
    }

    // Every row's combat block as the data has it: present on every pack row, and canShowHideTarget on the rows the
    // data sets it on (39 in the server data).
    [Test]
    public void Combat_EveryRow_IsRead() {
        List<NpcMetadata> all = Rows();
        Assert.That(all.Count(row => row.Combat?.CanShowHideTarget == true), Is.GreaterThan(0));
        Assert.That(all.Count(row => row.Combat == null), Is.LessThan(all.Count / 10));
        TestContext.Out.WriteLine($"{all.Count} rows: {all.Count(row => row.Combat == null)} without a combat block, " +
            $"{all.Count(row => row.Combat?.CanShowHideTarget == true)} canShowHideTarget, " +
            $"{all.Count(row => row.Combat?.IgnoreExtendLifeTime == true)} ignoreExtendLifeTime, " +
            $"{all.Count(row => row.Combat?.AbandonTick > 0)} with an abandon tick");
    }

    // A type 1 push of 200 from the origin (the npc stands at x 1000), breaking any hitImmune.
    private const float PushDistance = 200;
    private static readonly NpcControlRules.HitSource FromTheOrigin = new(Vector3.Zero, Vector3.Zero, Vector3.UnitX);

    private static SkillMetadataAttack PushAttack() {
        return (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            HitImmuneBreak = 100_000,
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 1, HitSpeed: 1, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false,
                Push: new SkillMetadataPush(Type: 1, EaseType: 1, ApplyField: 1, Distance: PushDistance, UpDistance: 50, Down: 0,
                    Fall: false, Duration: 0.4f, Probability: 1, Priority: 0, PriorityHitImmune: 0)),
        };
    }

    private static NpcMetadata Pushable(float? knockback) => TriggerNpcSpawnTests.Npc(MobId, 0) with {
        Push = knockback is { } value ? new NpcMetadataPush(Back: 1, Up: 1, Knockback: value) : null,
    };

    // The npc is hit by PushAttack from where it stands at x 1000: its state at the hit, the hit's lift, and how far it
    // moved once the push's slide is over.
    private (ActorState State, float Moved, float Lift) Pushed() {
        npc.Position = new Vector3(1000, 0, 0);
        npc.MovementState.QueueHit(FromTheOrigin, PushAttack());
        npc.MovementState.ApplyHits();
        (ActorState state, float lift) = (npc.MovementState.State, npc.MovementState.HitEntry?.Lift ?? -1);
        npc.MovementState.Update(Field.FieldTick + 1000);
        return (state, npc.Position.X - 1000, lift);
    }

    // The npc's <push knockback> scales a hit's push: 1 moves it the skill's distance, 0.5 half of it, 0 not at all
    // (the heavy statues, golems and shield soldiers). A row without a push row is pushed the full distance.
    [Test]
    public void Knockback_ScalesTheHitPush() {
        string[] sequences = ["Idle_A", "Damg_A", "Damg_B"];
        var cases = new (float? Knockback, float Moved, float Lift)[] { (null, 200, 50), (1, 200, 50), (0.5f, 100, 25), (0, 0, 0) };
        foreach ((float? knockback, float moved, float lift) in cases) {
            Spawn(Pushable(knockback), sequences);
            npc.MovementState.Update(Field.FieldTick); // no Regen_A: out of the spawn state
            (ActorState state, float actualMoved, float actualLift) = Pushed();
            Assert.Multiple(() => {
                Assert.That(state, Is.EqualTo(ActorState.Hit), $"knockback {knockback}");
                Assert.That(actualMoved, Is.EqualTo(moved).Within(1), $"knockback {knockback}");
                Assert.That(actualLift, Is.EqualTo(lift).Within(0.01f), $"knockback {knockback}");
            });
        }
    }

    // The ingest reads the <push> row the file parser skips.
    [Test]
    public void Ingest_ReadsThePushRow() {
        Assert.That(NpcMapper.ParsePush("<npc><environment><push back=\"0.5\" up=\"1\" knockback=\"0.5\" /><pushprob /></environment></npc>"),
            Is.EqualTo(new NpcMetadataPush(0.5f, 1, 0.5f)));
        Assert.That(NpcMapper.ParsePush("<npc><push back=\"1\" /></npc>"), Is.EqualTo(new NpcMetadataPush(1, 0, 0)));
        Assert.That(NpcMapper.ParsePush("<npc><basic /></npc>"), Is.Null);
    }

    // Every row the data has: a monster that reacts to the hit (friendly 0, class below 3) moves the push distance
    // times its knockback; any other row is not moved.
    [Test]
    public void Knockback_EveryRow_ScalesThePush() {
        List<NpcMetadata> all = Rows();
        Spawn(Pushable(1), ["Idle_A", "Damg_A", "Damg_B"]);
        npc.MovementState.Update(Field.FieldTick); // no Regen_A: out of the spawn state
        var failures = new List<string>();
        var counts = new Dictionary<string, int>();
        foreach (NpcMetadata row in all) {
            UseRow(row);
            bool reacts = row.Basic.Friendly == 0 && row.Basic.Class < 3;
            float expected = reacts ? PushDistance * (row.Push?.Knockback ?? 1) : 0;
            (_, float moved, _) = Pushed();
            string key = reacts ? $"knockback {row.Push?.Knockback.ToString() ?? "none"}" : "does not react";
            counts[key] = counts.GetValueOrDefault(key) + 1;
            if (Math.Abs(moved - expected) > 1) {
                failures.Add($"{row.Id} knockback {row.Push?.Knockback}: moved {moved}, expected {expected}");
            }
        }
        TestContext.Out.WriteLine($"{all.Count} rows: " + string.Join(", ", counts.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value}")));
        Assert.That(counts.Keys.Any(key => key.StartsWith("knockback 0")), Is.True, "rows with knockback below 1");
        Assert.That(failures, Is.Empty, $"{failures.Count} rows: " + string.Join("; ", failures.Take(20)));
    }

    // ---- Npc against npc: the last-sight box and the trigger agents (BattleState.ShouldTargetActor).

    private const int FoeId = 21000426;

    // npc 29000140 (the Devilin Warrior of Tria Battlefield): sight 150, last sight 4000 (npc data distance).
    private static NpcMetadata DevilinDistance() => TriggerNpcSpawnTests.Npc(MobId, 0) with {
        Basic = TriggerNpcSpawnTests.Npc(MobId, 0).Basic with { AttackGroup = 1 },
        Distance = new NpcMetadataDistance(Avoid: 0, Sight: 150, SightHeightUp: 300, SightHeightDown: 300,
            LastSightRadius: 4000, LastSightHeightUp: 525, LastSightHeightDown: 225),
    };

    // An npc of the given side that every attack group fights.
    private FieldNpc SpawnFoe(int friendly, Vector3 position) {
        NpcMetadata foe = TriggerNpcSpawnTests.Npc(FoeId + friendly, friendly);
        foe = foe with { Basic = foe.Basic with { DefenseGroup = -1 } };
        FieldNpc spawned = Field.SpawnNpc(foe, position, Vector3.Zero)!;
        Assert.That(spawned, Is.Not.Null);
        spawned.Position = position;
        return spawned;
    }

    // Whether the npc, without a target, takes the foe at the offset from it.
    private bool TakesNpc(FieldNpc foe, Vector3 offset) {
        npc.BattleState.ForceTarget(null!);
        foe.Position = npc.Position + offset;
        Tick(600);
        return npc.BattleState.Target == foe;
    }

    // Retail Tria Battlefield: the Devilin Warrior (sight 150, in battle from its spawn) took a guard over 2700 away,
    // inside its last sight (4000) on x and y; one past the last sight on x is not taken. Taken, it is kept there.
    [Test]
    public void NpcTarget_InBattle_TakenInTheLastSightBox() {
        Spawn(DevilinDistance());
        npc.BattleState.KeepBattle = true;
        FieldNpc guard = SpawnFoe(1, Vector3.Zero);
        Assert.That(TakesNpc(guard, new Vector3(2700, 2700, 0)), Is.True, "2700 on x and y (3818 straight)");
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(guard), "kept");
        Assert.That(TakesNpc(guard, new Vector3(4020, 0, 0)), Is.False, "4020 on x");
        Assert.That(TakesNpc(guard, new Vector3(1000, 0, 700)), Is.False, "700 above");
    }

    // With no target node the nearest npc in the box is taken (29000143 took its nearest guard), whichever the field
    // lists first.
    [Test]
    public void NpcTarget_TakesTheNearest() {
        Spawn(DevilinDistance());
        npc.BattleState.KeepBattle = true;
        FieldNpc far = SpawnFoe(1, Vector3.Zero);
        FieldNpc near = SpawnFoe(1, Vector3.Zero);
        far.Position = npc.Position + new Vector3(2000, 0, 0);
        near.Position = npc.Position + new Vector3(1200, 1200, 0);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(near));
        npc.BattleState.ForceTarget(null!);
        far.Position = npc.Position + new Vector3(1200, 1200, 0);
        near.Position = npc.Position + new Vector3(2000, 0, 0);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(far));
    }

    // With no target node a player in the sight stays the pick over an npc foe farther away in the box; a nearer npc
    // foe is taken.
    [Test]
    public void NpcTarget_PlayerInSightBeforeAFartherNpc() {
        Spawn(DevilinDistance());
        npc.BattleState.KeepBattle = true;
        FieldPlayer player = SecondPlayer().Session.Player;
        player.Position = npc.Position + new Vector3(100, 0, 0);
        FieldNpc guard = SpawnFoe(1, Vector3.Zero);
        Assert.That(TakesNpc(guard, new Vector3(2000, 0, 0)), Is.False);
        Assert.That(npc.BattleState.Target, Is.SameAs(player), "player 100 away, guard 2000 away");
        Assert.That(TakesNpc(guard, new Vector3(50, 0, 0)), Is.True, "guard 50 away");
    }

    // An idle npc takes an npc foe in its sight only, as it takes a player: the box is for an npc in battle.
    [Test]
    public void NpcTarget_Idle_TakenInItsSightOnly() {
        Spawn(DevilinDistance());
        FieldNpc guard = SpawnFoe(1, Vector3.Zero);
        Assert.That(TakesNpc(guard, new Vector3(2700, 2700, 0)), Is.False, "in the box, past the sight");
        Assert.That(TakesNpc(guard, new Vector3(140, 0, 0)), Is.True, "in the sight");
    }

    // An idle npc joins the fight of an ally in battle in its sight, and then takes a foe in its box; an ally in battle
    // past its sight, or one in its sight but out of battle, does not pull it.
    [Test]
    public void NpcTarget_JoinsAnAllyInBattleInItsSight() {
        Spawn(DevilinDistance());
        FieldNpc guard = SpawnFoe(1, Vector3.Zero);
        NpcMetadata side = TriggerNpcSpawnTests.Npc(MobId + 1, 0);
        FieldNpc ally = Field.SpawnNpc(side with { Basic = side.Basic with { AttackGroup = 1 } }, npc.Position, Vector3.Zero)!;
        ally.Position = npc.Position + new Vector3(100, 0, 0);
        Assert.That(TakesNpc(guard, new Vector3(2000, 0, 0)), Is.False, "ally out of battle");
        ally.BattleState.ForceTarget(guard);
        Assert.That(TakesNpc(guard, new Vector3(2000, 0, 0)), Is.True, "ally in battle 100 away");
        ally.Position = npc.Position + new Vector3(300, 0, 0);
        Assert.That(TakesNpc(guard, new Vector3(2000, 0, 0)), Is.False, "ally in battle past the sight (150)");
    }

    // ---- The pull on maps of retail traffic, with the npc data rows at the places of that traffic.

    private static NpcMetadata RowNpc(int id) {
        NpcMetadata? row = Rows().FirstOrDefault(r => r.Id == id);
        Assert.That(row, Is.Not.Null, $"npc {id}");
        return TriggerNpcSpawnTests.Npc(id, row!.Basic.Friendly) with { Basic = row.Basic, Distance = row.Distance, Action = row.Action };
    }

    private FieldNpc SpawnRow(int id, Vector3 offset) {
        FieldNpc spawned = Field.SpawnNpc(RowNpc(id), npc.Position + offset, Vector3.Zero)!;
        Assert.That(spawned, Is.Not.Null);
        spawned.Position = npc.Position + offset;
        return spawned;
    }

    // 52000076 (the escort to the fortress): a south scorpion (24002995, sight 600, last sight 1800) stayed idle for 16 s
    // with the escort (21900093) 828 away and the north group in battle 765 away; it joined when the escort came 559
    // near, and another joined with the escort 610 away through an ally in battle 433 from it.
    [Test]
    public void NpcTarget_EscortMap_SouthGroupWaitsForItsSight() {
        Spawn(RowNpc(24002995));
        FieldNpc escort = SpawnRow(21900093, new Vector3(308, 769, 0));
        FieldNpc north = SpawnRow(24002995, new Vector3(-150, 750, 0));
        north.BattleState.ForceTarget(escort);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "escort 828 away, ally in battle 765 away");
        Assert.That(TakesNpc(escort, new Vector3(62, 556, 0)), Is.True, "escort 559 away");
        north.Position = npc.Position + new Vector3(10, 433, 0);
        Assert.That(TakesNpc(escort, new Vector3(448, 414, 0)), Is.True, "escort 610 away, ally in battle 433 away");
    }

    // 52000076: the escort (21900093, sight 2500, last sight 3500) spawned with a scorpion left behind it 3253 away, and
    // later with one 3446 ahead, both in its last-sight box with no ally in battle; it walked on and went into battle
    // only with a scorpion in its sight (765-1671 away), so it keeps its path.
    [Test]
    public void NpcTarget_EscortMap_EscortKeepsItsPathPastItsSight() {
        Spawn(RowNpc(21900093));
        FieldNpc behind = SpawnRow(24002992, new Vector3(22, 3253, 0));
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "a scorpion behind 3253 away");
        Assert.That(TakesNpc(behind, new Vector3(3399, 569, 0)), Is.False, "a scorpion ahead 3446 away");
        Assert.That(TakesNpc(behind, new Vector3(150, 750, 0)), Is.True, "a scorpion 765 away");
    }

    // 52010038 (the sky fortress): 29000321 (sight 200, last sight 1800) stayed idle with 29000327 1281 away on its
    // floor and no ally in battle by it; it takes one in its sight.
    [Test]
    public void NpcTarget_SkyFortress_GuardWaitsForItsSight() {
        Spawn(RowNpc(29000321));
        FieldNpc foe = SpawnRow(29000327, new Vector3(1200, 450, 0));
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "1281 away");
        Assert.That(TakesNpc(foe, new Vector3(100, 100, 0)), Is.True, "141 away");
    }

    // 52000068 (Tria Battlefield): a demon (29000136, sight 1000, last sight 1800) took a guard (21810023) 1365 away when
    // the demon beside it (29000137, 636 away) went into battle; 29000143 (in battle from its spawn, last sight 4000)
    // took its nearest guard 1515 away with no ally by it.
    [Test]
    public void NpcTarget_TriaBattlefield_DemonsJoinTheirFight() {
        Spawn(RowNpc(29000136));
        FieldNpc guard = SpawnRow(21810023, new Vector3(1242, 567, 0));
        FieldNpc beside = SpawnRow(29000137, new Vector3(450, -450, 0));
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "the demon beside out of battle");
        beside.BattleState.ForceTarget(guard);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(guard), "the demon beside in battle");

        Spawn(RowNpc(29000143));
        FieldNpc nearest = SpawnRow(21810023, new Vector3(1265, 828, 0));
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(nearest), "in battle from its spawn");
    }

    // 52000068: the Devilin Warrior (29000140, sight 150, last sight 4000) went into battle 0.08 s after the demons by it
    // (29000138, sight 1000, 765 to 912 away) did, with no foe and no ally in battle in its own sight: it joins an ally
    // that has it in its sight, and then takes a guard in its box.
    [Test]
    public void NpcTarget_TriaBattlefield_WarriorJoinsWhenTheDemonsSeeIt() {
        Spawn(RowNpc(29000140));
        FieldNpc guard = SpawnRow(21810023, new Vector3(3750, 150, 0));
        FieldNpc demon = SpawnRow(29000138, new Vector3(750, 150, 0));
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "the demon 765 away out of battle");
        demon.BattleState.ForceTarget(guard);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(guard), "the demon 765 away in battle");
        Assert.That(TakesNpc(guard, new Vector3(3750, 150, 0)), Is.True, "still with the demon in battle");
        demon.Position = npc.Position + new Vector3(1200, 0, 0);
        Assert.That(TakesNpc(guard, new Vector3(3750, 150, 0)), Is.False, "the demon in battle 1200 away, past both sights");
    }

    // tria_seige: an agent that is on cuts the ally off as it cuts off a foe: the warrior does not join a demon in battle
    // across it, and does once the agent goes off.
    [Test]
    public void NpcTarget_NoJoinAcrossAnAgentThatIsOn() {
        Navigation navigation = Corridor();
        Spawn(RowNpc(29000140), navigation: navigation);
        npc.Position = new Vector3(400, 0, 0);
        FieldNpc guard = SpawnRow(21810023, new Vector3(2000, 0, 0));
        FieldNpc demon = SpawnRow(29000138, new Vector3(-800, 0, 0));
        navigation.SetAgent(8000, Vector3.Zero, 1, true);
        demon.BattleState.ForceTarget(guard);
        Assert.That(TakesNpc(guard, new Vector3(2000, 0, 0)), Is.False, "the demon in battle 800 away across the agent");
        navigation.SetAgent(8000, Vector3.Zero, 1, false);
        Assert.That(TakesNpc(guard, new Vector3(2000, 0, 0)), Is.True, "agent off");
    }

    // 52100031: the cannon (21421420, walk and run 0, sight 3000) was in battle from 25 s while 21421425 (sight 450, last
    // sight 9000) 1092 from it stayed idle 52 s: an ally that cannot move does not call. In the npc's own sight it
    // still pulls it, as any ally there does.
    [Test]
    public void NpcTarget_SiegeMap_CannonDoesNotCall() {
        Spawn(RowNpc(21421425));
        FieldNpc foe = SpawnRow(21421408, new Vector3(3000, 0, 0));
        FieldNpc cannon = SpawnRow(21421420, new Vector3(1092, 0, 0));
        cannon.BattleState.ForceTarget(foe);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "the cannon in battle 1092 away");
        cannon.Position = npc.Position + new Vector3(400, 0, 0);
        Assert.That(TakesNpc(foe, new Vector3(3000, 0, 0)), Is.True, "the cannon in battle 400 away");
    }

    // 52100031: 21421421 (sight 450, last sight 9000) took 21421408 3334 away with an ally (21421422) in battle 250
    // from it; with that ally out of battle it waits.
    [Test]
    public void NpcTarget_SiegeMap_JoinsThroughItsAlly() {
        Spawn(RowNpc(21421421));
        FieldNpc foe = SpawnRow(21421408, new Vector3(3309, 411, 0));
        FieldNpc ally = SpawnRow(21421422, new Vector3(207, 140, 0));
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.Null, "ally out of battle");
        ally.BattleState.ForceTarget(foe);
        Tick(600);
        Assert.That(npc.BattleState.Target, Is.SameAs(foe), "ally in battle 250 away");
    }

    // A navmesh over map x -3000..3000 (map y -4000..4000): three quads joined at the given x (-100 and 100 by
    // default), the middle one the corridor an agent at the origin stands in.
    internal static Navigation Corridor(int joinLeft = -100, int joinRight = 100) {
        int[] xs = [-3000, joinLeft, joinRight, 3000];
        var verts = new List<int>();
        var polys = new List<int>();
        for (int i = 0; i < 3; i++) {
            int v = verts.Count / 3;
            int c0 = xs[i] / 10 + 400, c1 = xs[i + 1] / 10 + 400;
            verts.AddRange([c0, 0, 0, c0, 0, 800, c1, 0, 800, c1, 0, 0]);
            // The neighbour of edge j is at nvp + j: edge 0 (the x0 side) joins the quad before, edge 2 (x1) the one after.
            polys.AddRange([v, v + 1, v + 2, v + 3, 0xffff, 0xffff, i == 0 ? 0xffff : i - 1, 0xffff, i == 2 ? 0xffff : i + 1, 0xffff, 0xffff, 0xffff]);
        }
        var option = new DtNavMeshCreateParams {
            verts = verts.ToArray(),
            vertCount = verts.Count / 3,
            polys = polys.ToArray(),
            polyAreas = new int[3],
            polyFlags = [1, 1, 1],
            polyCount = 3,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.3f,
            walkableClimb = 0.5f,
            bmin = new RcVec3f(-40, 0, -40),
            bmax = new RcVec3f(40, 1, 40),
            cs = 0.1f,
            ch = 0.1f,
            buildBvTree = true,
            offMeshConVerts = [],
            offMeshConRad = [],
            offMeshConDir = [],
            offMeshConAreas = [],
            offMeshConFlags = [],
            offMeshConUserID = [],
        };
        return TriggerHallGameTests.MeshNavigation(option);
    }

    // An agent that is on closes the corridor under its cube: the two sides are cut off while it is on, joined again
    // when it goes off. An agent with no place (data from before agents kept theirs) closes nothing.
    [Test]
    public void Agent_ClosesTheCorridorWhileOn() {
        using Navigation navigation = Corridor();
        Vector3 left = new(-1000, 0, 0), right = new(1000, 0, 0);
        Assert.That(navigation.AgentsCutOff(left, right), Is.False, "no agent");
        navigation.SetAgent(8000, null, 1, true);
        Assert.That(navigation.AgentsOn, Is.False, "no place");
        navigation.SetAgent(8000, Vector3.Zero, 1, true);
        Assert.That(navigation.AgentsCutOff(left, right), Is.True, "on");
        Assert.That(navigation.AgentsCutOff(left, left + new Vector3(-500, 300, 0)), Is.False, "same side");
        navigation.SetAgent(8000, new Vector3(0, 0, 2000), 1, true);
        Assert.That(navigation.AgentsCutOff(left, right), Is.False, "cube above the floor");
        navigation.SetAgent(8000, Vector3.Zero, 1, true);
        navigation.SetAgent(8000, Vector3.Zero, 1, false);
        Assert.That(navigation.AgentsCutOff(left, right), Is.False, "off");
    }

    // A corridor poly wider than the agent's cube (x -100 to 500, its centre 200 off the agent at the origin) is
    // closed by the agent standing on it: the sides are cut off. So is one 120 under the agent's base (a bridge's floor
    // under its agents). One the cube only touches is not (the corridor from x 70, the cells being 10 wide, and the
    // agent at x -5, its cube's side at 70).
    [Test]
    public void Agent_ClosesAWidePolyItStandsOn() {
        Vector3 left = new(-1000, 0, 0), right = new(1000, 0, 0);
        using (Navigation navigation = Corridor(-100, 500)) {
            navigation.SetAgent(8000, Vector3.Zero, 1, true);
            Assert.That(navigation.AgentsCutOff(left, right), Is.True, "wide poly under the cube");
            navigation.SetAgent(8000, new Vector3(0, 0, 2000), 1, true);
            Assert.That(navigation.AgentsCutOff(left, right), Is.False, "cube above the floor");
        }
        using (Navigation navigation = Corridor(-100, 500)) {
            navigation.SetAgent(8000, new Vector3(0, 0, 120), 1, true);
            Assert.That(navigation.AgentsCutOff(left, right), Is.True, "floor 120 under the agent's base (a bridge)");
        }
        using (Navigation navigation = Corridor(70, 500)) {
            navigation.SetAgent(8000, new Vector3(-5, 0, 0), 1, true);
            Assert.That(navigation.AgentsCutOff(new Vector3(300, 0, 0), right), Is.False, "poly beside the cube");
        }
    }

    // Tria Battlefield's own navmesh (52000068_qd, read as NpcReachLabelTests does): its agents 8000-8004 (one block
    // each, at x 3150, y 1050 to 1650) cut the demons' spawn (2001 at 900,1350) off from the guards' (1001 at 4650,1500)
    // while they are on, and only then.
    [Test]
    public void Agent_TriaBattlefieldCorridor() {
        using Navigation navigation = NpcReachLabelTests.LoadMap("52000068_qd");
        Vector3 devilin = new(900, 1350, 2850), guard = new(4650, 1500, 2850);
        Assert.That(navigation.AgentsCutOff(devilin, guard), Is.False, "no agent");
        for (int i = 0; i < 5; i++) {
            navigation.SetAgent(8000 + i, new Vector3(3150, 1050 + 150 * i, 2850), 1, true);
        }
        Assert.That(navigation.AgentsCutOff(devilin, guard), Is.True, "agents on");
        for (int i = 0; i < 5; i++) {
            navigation.SetAgent(8000 + i, new Vector3(3150, 1050 + 150 * i, 2850), 1, false);
        }
        Assert.That(navigation.AgentsCutOff(devilin, guard), Is.False, "agents off");
    }

    // tria_seige: the armies stand on both sides of the agents while its cutscene runs; no npc takes a foe beyond them
    // until they go off (set_agent), then it does.
    [Test]
    public void NpcTarget_NotTakenAcrossAnAgentThatIsOn() {
        Navigation navigation = Corridor();
        Spawn(DevilinDistance(), navigation: navigation);
        npc.BattleState.KeepBattle = true;
        FieldNpc guard = SpawnFoe(1, new Vector3(-1000, 0, 0));
        Assert.That(npc.Position.X, Is.EqualTo(1000).Within(1));
        navigation.SetAgent(8000, Vector3.Zero, 1, true);
        Assert.That(TakesNpc(guard, new Vector3(-2000, 0, 0)), Is.False, "agent on");
        navigation.SetAgent(8000, Vector3.Zero, 1, false);
        Assert.That(TakesNpc(guard, new Vector3(-2000, 0, 0)), Is.True, "agent off");
    }

    // The map's agents start as the map data places them (Ms2TriggerAgent.Enabled), so the field closes the corridor
    // from its start when the map has it on.
    [Test]
    public void Agent_StartsAsTheMapPlacesIt() {
        Vector3 left = new(-1000, 0, 0), right = new(1000, 0, 0);
        using (Navigation navigation = Corridor()) {
            navigation.StartAgents([new Ms2TriggerAgent(8000, true, Enabled: true, Position: Vector3.Zero)]);
            Assert.That(navigation.AgentsCutOff(left, right), Is.True, "enabled");
        }
        using (Navigation navigation = Corridor()) {
            navigation.StartAgents([new Ms2TriggerAgent(8000, true, Enabled: false, Position: Vector3.Zero)]);
            Assert.That(navigation.AgentsCutOff(left, right), Is.False, "not enabled");
        }
    }

    // Every npc row whose last sight reaches past its sight and that fights npcs (attack group set, friendly or
    // hostile), in battle: a foe inside the last-sight box, outside the sight, is taken and kept; one past the box is
    // not. A row with no sight takes none (KR and NA: 29000322 of 52010038, which retail never had enter battle).
    [Test]
    public void NpcTarget_EveryRow_TakenInsideItsLastSightBox() {
        List<NpcMetadata> all = Rows();
        Spawn(DevilinDistance());
        npc.BattleState.KeepBattle = true;
        // Past every sight (up to 58000), so a player in sight does not stay the pick.
        test.Session.Player.Position = new Vector3(-500000, 0, 0);
        FieldNpc[] foes = [SpawnFoe(1, Vector3.Zero), SpawnFoe(0, Vector3.Zero)];
        int checkedRows = 0, blindRows = 0;
        var failures = new List<string>();
        foreach (NpcMetadata row in all) {
            NpcMetadataDistance d = row.Distance;
            if (row.Basic.Friendly > 1 || row.Basic.AttackGroup == 0 || d.LastSightRadius <= d.Sight + 50) {
                continue;
            }
            UseRow(row);
            FieldNpc foe = foes[row.Basic.Friendly];
            foreach (FieldNpc other in foes) {
                other.Position = new Vector3(-50000, 0, 0);
            }
            float corner = (d.LastSightRadius - 1) * 0.9f;
            if (d.Sight <= 0) {
                blindRows++;
                if (TakesNpc(foe, new Vector3(corner, corner, 0)) || TakesNpc(foe, new Vector3(50, 0, 0))) {
                    failures.Add($"{row.Id} with no sight took a foe (last sight {d.LastSightRadius})");
                }
                continue;
            }
            checkedRows++;
            if (!TakesNpc(foe, new Vector3(corner, corner, 0))) {
                failures.Add($"{row.Id} not taken at {corner} on x and y (sight {d.Sight}, last sight {d.LastSightRadius})");
                continue;
            }
            Tick(600);
            if (npc.BattleState.Target != foe) {
                failures.Add($"{row.Id} not kept at {corner} on x and y");
            }
            if (TakesNpc(foe, new Vector3(d.LastSightRadius + 20, 0, 0))) {
                failures.Add($"{row.Id} taken past the box at {d.LastSightRadius + 20}");
            }
        }
        TestContext.Out.WriteLine($"{all.Count} rows: {checkedRows} fight npcs with a last sight past their sight, {blindRows} with no sight");
        Assert.That(checkedRows, Is.GreaterThan(0));
        Assert.That(blindRows, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"{failures.Count} failures, first: {string.Join("; ", failures.Take(10))}");
    }
}
