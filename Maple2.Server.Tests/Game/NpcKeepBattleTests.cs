using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// The keep_battle property tag on a running npc (BattleState.KeepBattleTag): the battle goes on after the npc lets go
// of its target, and with no target the npc searches its last-sight window, so its battle tree's target node takes
// back the player who came back inside it. KR and NA 21001030/21001031: friendly, sight
// 300, last sight 450, tags battle_on_spawn and keep_battle, and AI_KritiasSlime_MiniPuzzle_TypeA/B's battle tree, a
// standby (limit 10, cooltime 100, initialCooltime 1, faceTarget) holding `<node name="target" type="near"
// target="friendly" from="10" to="600" />`.
[NonParallelizable]
public class NpcKeepBattleTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string AiPath = "AI_StateTest.xml";
    private const int NpcId = 21000001;

    private FieldNpc npc = null!;

    private static readonly Entry[] MiniPuzzleBattle = [
        new StandbyNode("standby", [new TargetNode("target", [], NodeTargetType.Near, 0, 0, 0, 0, 10, 600, Vector3.Zero,
            NodeAiTarget.Friendly, false, 0, 0, false)], 10, 0, "", Vector3.Zero, 1, 1, 100, false),
    ];

    private void Spawn(params string[] tags) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        NpcMetadata metadata = AiStateTests.Npc(NpcId);
        metadata = metadata with {
            Basic = metadata.Basic with { Friendly = 1, PropertyTags = tags },
            Distance = new NpcMetadataDistance(0, 300, 150, 150, 450, 150, 150),
        };
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.NpcTable([], metadata));
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(AiPath, [], MiniPuzzleBattle, [], [], false, "", "")));
        SetTick(1_000_000);
        test.Session.Player.Position = new Vector3(20000, 0, 0);
        npc = Field.SpawnNpc(metadata, new Vector3(1000, 0, 0), Vector3.Zero)!;
        Assert.That(npc, Is.Not.Null);
        test.TakeSent();
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    // The player stands the given distance from the npc for the given ms; the npc's battle state and AI run in 100 ms
    // steps, in FieldNpc.Update's order (battle state, AI, movement).
    private void Stand(float distance, int ms) {
        test.Session.Player.Position = npc.Position + new Vector3(distance, 0, 0);
        for (int elapsed = 0; elapsed < ms; elapsed += 100) {
            SetTick(Field.FieldTick + 100);
            npc.BattleState.Update(Field.FieldTick);
            npc.AiState.Update(Field.FieldTick);
            npc.MovementState.Update(Field.FieldTick);
        }
    }

    // The player steps far past the last sight, comes back to 500 (still past it) and then to 400, between the sight
    // and the last sight: the npc stays in battle and takes the player back at 400.
    [Test]
    public void KeepBattle_TakesBackAPlayerWhoCameBackInsideTheLastSight() {
        Spawn(BattleState.BattleOnSpawnTag, BattleState.KeepBattleTag, "no_die");
        Stand(200, 2000);
        Assert.That(npc.BattleState.Target, Is.SameAs(test.Session.Player), "taken at 200");

        Stand(2000, 2000);
        Assert.That(npc.BattleState.TargetId, Is.Zero, "let go past the last sight");
        Assert.That(npc.BattleState.InBattle, Is.True, "still in battle");

        Stand(500, 2000);
        Assert.That(npc.BattleState.TargetId, Is.Zero, "not taken past the last sight");

        Stand(400, 2000);
        Assert.That(npc.BattleState.Target, Is.SameAs(test.Session.Player), "taken back at 400");
        Assert.That(npc.BattleState.InBattle, Is.True);
    }

    // Without keep_battle the battle ends when the target is let go, and the npc's own search reaches only its sight.
    [Test]
    public void BattleOnSpawnOnly_LosesAPlayerWhoCameBackPastTheSight() {
        Spawn(BattleState.BattleOnSpawnTag);
        Stand(200, 2000);
        Assert.That(npc.BattleState.Target, Is.SameAs(test.Session.Player), "taken at 200");

        Stand(2000, 2000);
        Assert.That(npc.BattleState.InBattle, Is.False, "the battle ends");

        Stand(400, 2000);
        Assert.That(npc.BattleState.TargetId, Is.Zero, "not taken at 400");
    }
}
