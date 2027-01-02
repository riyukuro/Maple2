using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// Effects whose event skills set each other off: the game's own never do so for long, a server pack's can. The server
// ends such a chain; before, it ran on inside one hit until the stack overflowed and the server was gone.
public class EffectChainTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Self = 90000001, Watcher = 90000002, Other = 90000003;

    private TestGameSession test = null!;
    private FieldPlayer Player => test.Session.Player;

    private static readonly AdditionalEffectMetadataProperty Plain = DisabledBuffTests.Property with { DurationTick = 10000 };

    // An event skill of a buff: on the event for the effect named, the holder gets the given ones.
    private static SkillEffectMetadata On(EventConditionType type, int effectId, int stacks, params int[] given) {
        var always = new BeginCondition(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
            new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);
        var owner = new BeginConditionTarget([], new BeginConditionTarget.EventCondition(type, false, [], [effectId], []), [], [], [],
            new Dictionary<MasteryType, int>(), [], []);
        return new SkillEffectMetadata(0, given.Select(id => new SkillEffectMetadata.Skill(id, 1)).ToArray(),
            new SkillEffectMetadataCondition(always with { Owner = owner }, SkillTargetType.Owner, SkillTargetType.Owner, stacks, false), null);
    }

    private void Start(params AdditionalEffectMetadata[] effects) {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = test.Session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach (AdditionalEffectMetadata effect in effects) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);
        test.TakeSent();
    }

    private void Give(int id) => Player.Buffs.AddBuff(Player, Player, id, 1, 1000);

    private int Stacks(int id) => Player.Buffs.EnumerateBuffs(id).Single().Stacks;

    // A buff that gives itself one more stack at each new stack.
    private static AdditionalEffectMetadata GivesItself(int maxCount) =>
        BuffAttributeTests.Effect(Self, Plain with { MaxCount = maxCount }) with { Skills = [On(EventConditionType.OnBuffStacksReached, Self, 1, Self)] };

    [Test]
    public void AShortChain_RunsToItsEnd() {
        Start(GivesItself(20));
        Give(Self);
        Give(Self);
        Assert.That(Stacks(Self), Is.EqualTo(20));
    }

    [Test]
    public void AChainThatCallsItself_EndsAtTheLimit() {
        Start(GivesItself(400));
        Give(Self);
        Give(Self);
        Assert.That(Stacks(Self), Is.LessThan(BuffManager.MaxEventDepth + 3));

        // The next one starts anew.
        int before = Stacks(Self);
        Give(Self);
        Assert.That(Stacks(Self), Is.GreaterThan(before));
    }

    // Each loss gives the lost effect back twice, and the second time takes off the first: this doubles at each step and
    // never ended, so the number of steps is limited as well as their depth.
    [Test]
    public void AChainThatDoubles_Ends() {
        Start(BuffAttributeTests.Effect(Other, Plain with { ResetCondition = BuffResetCondition.Replace }),
            BuffAttributeTests.Effect(Watcher, Plain) with { Skills = [On(EventConditionType.OnEffectRemoved, Other, 0, Other, Other)] });
        Give(Watcher);
        Give(Other);
        test.TakeSent();

        Player.Buffs.Remove(Other, Player.ObjectId);

        Assert.That(Player.Buffs.EnumerateBuffs(Watcher).Count(), Is.EqualTo(1));
        Assert.That(test.TakeSent().Count, Is.GreaterThan(BuffManager.MaxEventDepth).And.LessThan(5 * BuffManager.MaxChainedEvents));
    }
}
