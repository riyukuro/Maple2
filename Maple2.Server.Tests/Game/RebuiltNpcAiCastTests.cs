using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;

namespace Maple2.Server.Tests.Game;

// A mob on a tree the fork built (RebuiltNpcAi) fights in the field: it runs from 1000 units into its skill's reach,
// casts, stands and casts again.
public class RebuiltNpcAiCastTests : NpcCastFixture {
    [Test]
    public void AMobRunsUpAndCastsAgainAndAgain() {
        NpcMetadata mob = AiStateTests.Npc(CasterId, new NpcMetadataSkill([new NpcMetadataSkill.Entry(1, 1, 0)], 0)) with {
            AiPath = "AI_DefaultNew.xml",
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 400, [], 0, ""),
        };
        var ai = new RebuiltNpcAi(true, true, new Dictionary<int, NpcBattlePatterns.Pattern>(),
            new Dictionary<(int, short), NpcSkillShape> { [(1, 1)] = new("Attack_01_A", true) });
        CasterMetadata = ai.Apply([mob])[0];
        CasterTrees = ai.Trees.Values.ToArray();
        string[] sequences = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A", "Attack_01_A"];
        StartCaster(sequences, sequences.ToDictionary(name => name, _ => new[] { ("end", 1f) }), Skill(1, ("Attack_01_A", "")));

        FieldInfo castField = typeof(MovementState).GetField("castSkill", Any)!;
        var casts = new List<(long Tick, float Distance)>();
        object? last = null;
        for (long tick = 1_000_050; tick <= 1_020_000; tick += 50) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Update(tick);
            object? cast = castField.GetValue(npc.MovementState);
            if (cast != null && !ReferenceEquals(cast, last)) {
                casts.Add((tick, Vector3.Distance(npc.Position, test.Session.Player.Position)));
            }
            last = cast;
        }
        Assert.That(test.Errors, Is.Empty);
        Assert.That(casts, Has.Count.GreaterThan(3));
        Assert.That(casts[0].Distance, Is.LessThan(450), "it ran up before the first cast");
        // The motion is 1 s and the stand after it 1 s.
        long[] gaps = casts.Zip(casts.Skip(1), (a, b) => b.Tick - a.Tick).ToArray();
        Assert.That(gaps, Is.All.InRange(1900, 2700));
    }
}
