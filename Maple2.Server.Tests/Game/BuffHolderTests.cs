using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;

namespace Maple2.Server.Tests.Game;

/// <summary>The holder of a buff another actor gives: the client puts a buff on the actor the packet names as its owner
/// (scenestategame.cpp, OnBuff), and its regions lie at that actor.</summary>
[NonParallelizable]
public class BuffHolderTests : NpcCastFixture {
    private const int MarkId = 50005306, PalmId = 99999812;

    private static void Know(FieldManager field, AdditionalEffectMetadata effect) {
        var skills = (SkillMetadataStorage) typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.GetValue(field)!;
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, (short) 1), effect]);
    }

    // As the data's 50005306: 33 s, every 8 s one region 99999812 at the holder.
    private static AdditionalEffectMetadata Mark() {
        var splash = (SkillEffectMetadataSplash) RuntimeHelpers.GetUninitializedObject(typeof(SkillEffectMetadataSplash)) with { Interval = 2500, RemoveDelay = 1500 };
        return BuffAttributeTests.Effect(MarkId, DisabledBuffTests.Property with { DurationTick = 33000, IntervalTick = 8000 }) with {
            Dot = new AdditionalEffectMetadataDot(null, null),
            Skills = [new SkillEffectMetadata(1, [new SkillEffectMetadata.Skill(PalmId, 1)], null, splash)],
        };
    }

    private static ConcurrentDictionary<int, FieldSkill> Regions(FieldManager field) {
        var info = typeof(FieldManager).GetField("fieldSkills", Any)!;
        if (info.GetValue(field) is not ConcurrentDictionary<int, FieldSkill> held) {
            info.SetValue(field, held = new ConcurrentDictionary<int, FieldSkill>());
        }
        return held;
    }

    // Nine seconds: the first region and the one after the interval.
    private static void RunMark(IActor holder, long start) {
        for (int i = 0; i <= 90; i++) {
            foreach (Buff buff in holder.Buffs.EnumerateBuffs(MarkId)) {
                buff.Update(start + i * 100);
            }
        }
    }

    // An ai buff node with isTarget: the npc's target holds the buff and the npc is its caster.
    [Test]
    public void AiTargetBuff_IsHeldByTheTarget() {
        StartCaster(["Idle_A", "Attack_Idle_A"], Skill(PalmId, ("Idle_A", "p0")));
        Know(Field, Mark());
        Regions(Field);
        var node = new AiMetadata.BuffNode("buff", [], MarkId, NodeBuffType.Add, 0, 100, 0, 0, true, false);
        typeof(AiState).GetMethod("ProcessNode", Any, [typeof(AiMetadata.BuffNode)])!.Invoke(npc.AiState, [node]);

        FieldPlayer player = test.Session.Player;
        Buff buff = player.Buffs.EnumerateBuffs(MarkId).Single();
        RunMark(player, Field.FieldTick);

        Assert.That(player.Position.X, Is.Not.EqualTo(npc.Position.X));
        Assert.Multiple(() => {
            Assert.That(buff.Owner, Is.SameAs(player), "holder");
            Assert.That(buff.Caster, Is.SameAs(npc), "caster");
            Assert.That(Regions(Field).Values.Select(region => region.Position).Distinct(), Is.EqualTo(new[] { player.Position }), "region place");
        });
    }
}
