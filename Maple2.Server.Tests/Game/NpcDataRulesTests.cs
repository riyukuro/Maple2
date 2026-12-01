using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.File.Ingest.Utils;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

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

    private FieldNpc Spawn(NpcMetadata metadata) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int,
            IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, TriggerNpcSpawnTests.NpcTable(metadata));
        SetTick(1_000_000);
        npc = Field.SpawnNpc(metadata, new Vector3(1000, 0, 0), Vector3.Zero)!;
        Assert.That(npc, Is.Not.Null);
        test.Session.Player.Position = new Vector3(20000, 0, 0);
        test.TakeSent();
        return npc;
    }

    private static List<NpcMetadata>? rows;

    // Every npc row of the data pack, mapped once for the class.
    private static List<NpcMetadata> Rows() {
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
        var mapper = new NpcMapper(reader, "en", playedReader);
        mapper.Process();
        rows = mapper.Results.ToList();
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
            UseRow(row);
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
}
