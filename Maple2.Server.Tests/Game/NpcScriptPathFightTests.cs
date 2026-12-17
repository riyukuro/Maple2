using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// A friendly npc that a trigger's MoveNpc walks along a path fights the monsters that come in its sight, as it does off
// the path. GMS2 retail, Root of Darkness (52000076, script main state 07): the trigger moves Lennon (21900093, friendly
// 1, attack group 2, defense group 1) onto path 2002_AB; box 127 detects him and spawns three 24002994 (friendly 0,
// attack group 1, defense group 2) at about (2700,-750,6449). 0.45 s after they are added Lennon's control rows turn to
// battle at (2550,0,6599), 300 units short of the path's last waypoint, and 0.6 s later he casts 49061011. After the
// fight the script walks him on (MoveNpc 2002_C).
[NonParallelizable]
public class NpcScriptPathFightTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string AiPath = "AI_StateTest.xml";
    private const int AllyId = 21000001;
    private const int MobId = 21000002;

    private FieldNpc ally = null!;
    private FieldNpc mob = null!;

    private void Spawn(float mobDistance) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        NpcMetadata allyData = AiStateTests.Npc(AllyId);
        allyData = allyData with {
            Basic = allyData.Basic with { Friendly = 1, AttackGroup = 2, DefenseGroup = 1 },
            Distance = new NpcMetadataDistance(0, 2500, 300, 300, 2500, 300, 300),
        };
        NpcMetadata mobData = AiStateTests.Npc(MobId);
        mobData = mobData with {
            Basic = mobData.Basic with { Friendly = 0, AttackGroup = 1, DefenseGroup = 2 },
            Distance = new NpcMetadataDistance(0, 100, 300, 300, 100, 300, 300),
        };
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.NpcTable(["Idle_A", "Walk_A", "Run_A", "Attack_Idle_A"], allyData, mobData));
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(AiPath, [], [], [], [], false, "", "")));
        SetTick(1_000_000);
        test.Session.Player.Position = new Vector3(20000, 0, 0);
        ally = Field.SpawnNpc(allyData, new Vector3(1000, 0, 0), Vector3.Zero)!;
        Assert.That(ally, Is.Not.Null);
        // A two-waypoint loop away from the mob, as 2002_AB (IsLoop true).
        ally.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_2002_AB", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(1000, -600, 0), Vector3.Zero, "Run_A", "", 0, false),
            new MS2WayPoint("w2", true, new Vector3(1000, 0, 0), Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);
        Assert.That(ally.OnScriptPath, Is.True);
        mob = Field.SpawnNpc(mobData, new Vector3(1000 + mobDistance, 0, 0), Vector3.Zero)!;
        Assert.That(mob, Is.Not.Null);
        Assert.That(Field.Mobs.ContainsKey(mob.ObjectId), Is.True, "a friendly 0 npc is a monster");
        test.TakeSent();
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    private void Run(int ms) {
        for (int elapsed = 0; elapsed < ms; elapsed += 100) {
            SetTick(Field.FieldTick + 100);
            ally.Update(Field.FieldTick);
        }
    }

    // The monster spawns in the ally's sight while the ally walks the script's loop: the ally takes it as its target.
    // Before, the ally held to the path (no monster search, a monster target let go of) and never fought.
    [Test]
    public void FriendlyOnScriptPath_TakesAMonsterInSight() {
        Spawn(400);
        Run(2000);
        Assert.That(ally.BattleState.Target, Is.SameAs(mob));
        Assert.That(ally.BattleState.InBattle, Is.True);
        Assert.That(ally.OnScriptPath, Is.True, "the script's path is kept for after the fight");
    }

    // A monster target the ally already has is kept while it is on the script's path.
    [Test]
    public void FriendlyOnScriptPath_KeepsItsMonsterTarget() {
        Spawn(400);
        ally.BattleState.ForceTarget(mob);
        Run(1000);
        Assert.That(ally.BattleState.Target, Is.SameAs(mob));
    }

    // Once the monster is gone the ally leaves the battle and walks on along the script's path, not back to its spawn.
    [Test]
    public void FriendlyOnScriptPath_WalksOnAlongThePathAfterTheFight() {
        Spawn(400);
        Run(2000);
        Assert.That(ally.BattleState.Target, Is.SameAs(mob));
        // The field's scheduler does not run here: the monster leaves the field as RemoveNpcNow takes it out.
        Assert.That(Field.Mobs.TryRemove(mob.ObjectId, out _), Is.True);
        Run(3000);
        Assert.That(ally.BattleState.InBattle, Is.False);
        Assert.That(ally.OnScriptPath, Is.True);
        Assert.That(ally.Patrol?.Name, Is.EqualTo("MS2PatrolData_2002_AB"));
        Assert.That(typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(ally), Is.Not.Null, "a leg of the path runs");
        Assert.That(typeof(FieldNpc).GetField("hasBeenBattling", Any)!.GetValue(ally), Is.EqualTo(false), "no walk back to the spawn");
    }
}
