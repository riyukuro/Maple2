using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class PetPickRulesTests {
    private static readonly PetLootConfig None = new(false, false, false, false, false, false, false, false, 1, false);

    [Test]
    public void LootFlagsTakeEachItemClass() {
        // (item id, property type, the one flag that takes it)
        (int Id, int Type, PetLootConfig Only)[] rows = [
            (90000001, 4, None with { Mesos = true }),
            (90000003, 4, None with { Mesos = true }),
            (90000004, 4, None with { Merets = true }),
            (90000006, 4, None with { Currency = true }),
            (90000027, 4, None with { Currency = true }),
            (90000099, 4, None with { Other = true }),
            (20000001, 2, None with { Consumable = true }),
            (40100001, 13, None with { Gemstone = true }),
            (40100002, 14, None with { Gemstone = true }),
            (61000001, 11, None with { Enabled = true }),
            (30000001, 9, None with { Other = true }),
        ];
        foreach ((int id, int type, PetLootConfig only) in rows) {
            Assert.That(PetPickRules.Takes(only, id, type, 1), Is.True, $"{id} type {type}");
            Assert.That(PetPickRules.Takes(None, id, type, 1), Is.False, $"{id} type {type} with no flag");
        }
    }

    [Test]
    public void EquipmentNeedsTheRarityFloor() {
        PetLootConfig rare = None with { Equipment = true, Rarity = 3 };
        Assert.That(PetPickRules.Takes(rare, 11200001, 1, 2), Is.False);
        Assert.That(PetPickRules.Takes(rare, 11200001, 1, 3), Is.True);
        Assert.That(PetPickRules.Takes(rare, 11200001, 1, 4), Is.True);
        Assert.That(PetPickRules.Takes(rare with { Equipment = false }, 11200001, 1, 6), Is.False);
    }

    [Test]
    public void SpecialOrbsAreAlwaysTaken() {
        foreach (int id in new[] { 0x55d4a88, 0x55d4a89, 0x55d4a8a, 0x55d4a93 }) {
            Assert.That(PetPickRules.Takes(None, id, 4, 0), Is.True, $"{id}");
        }
    }

    [Test]
    public void OnlyTheOwnersOrOpenDrops() {
        Assert.That(PetPickRules.Eligible(0, 7, 21, false, false), Is.True);
        Assert.That(PetPickRules.Eligible(7, 7, 21, false, false), Is.True);
        Assert.That(PetPickRules.Eligible(8, 7, 21, false, false), Is.False);
        // An item a player put down: only with the dropped flag, never the owner's own.
        Assert.That(PetPickRules.Eligible(0, 7, 1005, false, false), Is.False);
        Assert.That(PetPickRules.Eligible(0, 7, 1005, false, true), Is.True);
        Assert.That(PetPickRules.Eligible(0, 7, 1005, true, true), Is.False);
    }

    [Test]
    public void PetFlagsCarryTheBattleBitOnlyAtTheDropOrInAFight() {
        // Retail: every summoned pet's first block has the flags at 0; the bit rises at the drop and falls after the pick.
        Assert.That(PetPickRules.Flags(false, false), Is.EqualTo(0));
        Assert.That(PetPickRules.Flags(false, true), Is.EqualTo(NpcControlRules.BattleFlag));
        Assert.That(PetPickRules.Flags(true, false), Is.EqualTo(NpcControlRules.BattleFlag));
        // An npc's flags stay as they were.
        Assert.That(NpcControlRules.Flags(true, false), Is.EqualTo(NpcControlRules.BattleFlag));
        Assert.That(NpcControlRules.Flags(false, true), Is.EqualTo(NpcControlRules.BattleFlag));
        Assert.That(NpcControlRules.Flags(false, false), Is.EqualTo(0));
    }

    [Test]
    public void PickingPetSendsSummonItemPick() {
        Assert.That(PetPickRules.WireState(ActorState.Walk, true), Is.EqualTo(ActorState.SummonItemPick));
        Assert.That(PetPickRules.WireState(ActorState.Idle, true), Is.EqualTo(ActorState.SummonItemPick));
        Assert.That((int) ActorState.SummonItemPick, Is.EqualTo(0x32));
        Assert.That(PetPickRules.WireState(ActorState.Walk, false), Is.EqualTo(ActorState.Walk));
        // A held state (a hit, the revive state) is not covered.
        Assert.That(PetPickRules.WireState(ActorState.SummonRevive, true), Is.EqualTo(ActorState.SummonRevive));
        Assert.That(PetPickRules.WireState(ActorState.None, true), Is.EqualTo(ActorState.None));
    }
}
