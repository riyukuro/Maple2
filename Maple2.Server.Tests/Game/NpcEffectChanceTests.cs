using System.Reflection;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The chance of an effect holds for an npc's attack too: 39 npc skills have one below 1 (50000046 gives its effect to
// 0.3 of its hits). It was rolled for a player's effects only, so an npc gave it on every hit.
public class NpcEffectChanceTests {
    private static FieldNpc Npc(FieldPlayer near) {
        FieldNpc npc = NpcRankDamageTests.Npc(1);
        typeof(Actor<Npc>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(npc, near.Session.Field);
        return npc;
    }

    [TestCase(0.1f, 280, 530)]
    [TestCase(0.3f, 1020, 1380)]
    [TestCase(0.6f, 2210, 2590)]
    [TestCase(1f, 4000, 4000)]
    public void AnNpcsEffectIsGivenAtItsChance(float chance, int min, int max) {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldPlayer target = test.Session.Player;
        FieldNpc npc = Npc(target);
        BeginCondition condition = BeginConditionRowTests.Plain with { Probability = chance };
        int given = 0;
        for (int i = 0; i < 4000; i++) {
            if (condition.Check(npc, target, target)) {
                given++;
            }
        }
        Assert.That(given, Is.InRange(min, max));
    }
}
