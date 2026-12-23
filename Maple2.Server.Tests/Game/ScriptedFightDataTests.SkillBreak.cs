using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;

namespace Maple2.Server.Tests.Game;

// The skill breaks of the four Eye of Lapenta dungeons: each boss raises its shield, the players' lapenshard dot breaks
// it early, late or not at all, and the boss, the scripts and the dungeon missions go on from there.
public partial class ScriptedFightDataTests {
    private const int Reward = 70002171;
    private const int Failed = 70002181;

    // One shield: the effect and its level, and the dot of the worn lapenshard that breaks it.
    private record Break(int Shield, short Level, int Dot);
    private static readonly Break Eupheria = new(62100024, 1, 120010006);
    private static readonly Break Lapenta = new(62100016, 1, 120030007);
    private static readonly Break Ishura = new(50004546, 1, 120020093);

    // Each boss raises its shield; from delay milliseconds after that on, the players' lapenshard dot (level 10) ticks it
    // down, when a delay is given. Returns when the first shield of each boss is gone, with its result checked at that time.
    private void PlayBreak(int? delay, params (FieldNpc Boss, Break Shield)[] fights) {
        var raised = new Dictionary<FieldNpc, long>();
        var over = new HashSet<FieldNpc>();
        bool played = Until(() => {
            foreach ((FieldNpc boss, Break shield) in fights) {
                if (over.Contains(boss)) {
                    continue;
                }
                bool holds = Holds(boss, shield.Shield);
                if (!raised.TryGetValue(boss, out long since)) {
                    if (holds) {
                        raised[boss] = Field.FieldTick;
                        Buff held = boss.Buffs.EnumerateBuffs(shield.Shield).Single();
                        Note($"{boss.SpawnPointId} shield {held.ShieldHealth}, {held.EndTick - Field.FieldTick} ms");
                        Assert.That(held.Level, Is.EqualTo(shield.Level));
                        Assert.That(Value(boss, "remainShieldHP"), Is.EqualTo(held.ShieldHealth));
                    }
                } else if (!holds) {
                    over.Add(boss);
                    Note($"{boss.SpawnPointId} shield gone: success {Value(boss, "brokenShieldSuccess")} fail {Value(boss, "brokenShieldFail")} left {Value(boss, "brokenShieldRemainTick")}");
                    Assert.That((Value(boss, "remainShieldHP"), Value(boss, "brokenShieldSuccess"), Value(boss, "brokenShieldFail")),
                        Is.EqualTo(delay == null ? (0, 0, 1) : (0, 1, 0)), Log());
                } else if (delay != null && Field.FieldTick - since >= delay) {
                    boss.Buffs.AddBuff(test.Session.Player, boss, shield.Dot, 10, Field.FieldTick);
                }
            }
            return over.Count == fights.Length;
        }, 80_000);
        Assert.That(played, Is.True, () => $"every shield went up and down\n{Log()}\n{string.Join('\n', fights.Select(fight => State(fight.Boss)))}");
    }

    // The NA pack lists one skill for each of these bosses, so their AI cannot fight there.
    private static void NeedsSkills(params int[] npcIds) {
        foreach (int id in npcIds) {
            if (npcRows!.TryGetValue(id, out NpcMetadata? row) && row.Skill.Entries.Length <= 1) {
                Assert.Ignore($"the data pack gives npc {id} no skills to fight with");
            }
        }
    }

    // 02020101, Eupheria (spawn 101). Broken: she takes the 15 s effect and calls her helpers (trigger 900003); with 8 s left
    // mission 23038004 is met as well. Not broken: her big attack gives her 70002181, by which the script fails the raid.
    [TestCase(1000, true, true)]
    [TestCase(9000, true, false)]
    [TestCase(null, false, false)]
    public void Eupheria_02020101(int? delay, bool broken, bool inTime) {
        Enter("02020101_bf", [], [23038004, 23038005], (1, "skillbreakmission"), (2, "skillbreakmission2"), (3, "skillbreak"));
        FieldNpc boss = Spawn(23501001, 101, new Vector3(300, 0, 0));
        // Her first skill break comes between 80 % and 60 % health.
        Stat health = boss.Stats.Values[BasicAttribute.Health];
        health.Add(-health.Total * 3 / 10);
        PlayBreak(delay, (boss, Eupheria));
        Until(() => Holds(boss, broken ? Reward : Failed), 15_000);
        Until(() => false, 1000);
        Assert.Multiple(() => {
            Assert.That(Holds(boss, Reward), Is.EqualTo(broken), Log());
            Assert.That(Field.UserValues.Get(900003, "summon"), Is.EqualTo(broken ? 1 : 0));
            Assert.That(Cleared(23038004), Is.EqualTo(inTime));
            Assert.That(Cleared(23038005), Is.EqualTo(broken));
            Assert.That(log.Any(line => line.Contains(" skillbreak: ")), Is.True, Log());
        });
    }

    // 02020111, the four Blue Lapentas (spawns 111 to 114, the second set 115 to 118) around Landevian (101). All four
    // broken: each tells its SkillBreakSuccess, the script stuns the boss and each leaves 8 s after its last cast; the first
    // one with 8 s left also gives mission 23039004. One not broken: it sets off Lapenta_Attack, and the boss gets 70002181.
    [TestCase(false, 1000, true, true)]
    [TestCase(false, 9000, true, false)]
    [TestCase(false, null, false, false)]
    [TestCase(true, 1000, true, true)]
    [TestCase(true, 9000, true, false)]
    [TestCase(true, null, false, false)]
    public void Lapentas_02020111(bool second, int? delay, bool broken, bool inTime) {
        Enter("02020111_bf", [1001], [23039004, 23039005], (900104, "skillbreaksuccess_1"), (900105, "skillbreaksuccess_2"), (900005, "lapenta_attack"),
            (900006, "lapenta_attack_2"), (5, "skillbreak"), (900012, "skillbreakmission"));
        Field.UserValues.Set(900012, "SkillBreakMissionReset", 1);
        FieldNpc boss = Spawn(23501011, 101, new Vector3(1500, 0, 0), ai: false);
        int[] ids = [21440002, 21440005, 21440014, 21440015, 21440016, 21440017, 21440018, 21440019];
        Vector3[] spots = [new(400, 0, 0), new(-400, 0, 0), new(0, 400, 0), new(0, -400, 0)];

        FieldNpc[] first = Wave(0);
        if (second) {
            // The second set comes after the first one was broken.
            PlayBreak(1000, first.Select(lapenta => (lapenta, Lapenta)).ToArray());
            Assert.That(Until(() => first.All(lapenta => !Field.Mobs.ContainsKey(lapenta.ObjectId)), 25_000), Is.True, "the first set left");
            Assert.That(Until(() => !Holds(boss, Reward), 20_000), Is.True);
            missions[23039004] = new DungeonMission(missions[23039004].Metadata);
        }
        FieldNpc[] wave = second ? Wave(4) : first;
        PlayBreak(delay, wave.Select(lapenta => (lapenta, Lapenta)).ToArray());
        int trigger = second ? 900105 : 900104;
        int[] keys = Enumerable.Range(second ? 5 : 1, 4).ToArray();
        if (broken) {
            Assert.That(Until(() => Holds(boss, Reward), 10_000), Is.True, Log());
            Assert.That(keys.Select(key => Field.UserValues.Get(trigger, $"SkillBreakSuccess_{key}")), Is.All.EqualTo(1));
            Until(() => false, 1000);
            Assert.That(Cleared(23039004), Is.EqualTo(inTime), Log());
            Assert.That(Until(() => wave.All(lapenta => !Field.Mobs.ContainsKey(lapenta.ObjectId)), 15_000), Is.True, "they leave");
            Assert.That(Holds(boss, Failed), Is.False);
            return;
        }
        Assert.That(Until(() => Holds(boss, Failed), 15_000), Is.True, Log());
        Assert.Multiple(() => {
            Assert.That(log.Any(line => line.Contains(second ? "lapenta_attack_2: " : "lapenta_attack: ")), Is.True, Log());
            Assert.That(Holds(boss, Reward), Is.False);
            Assert.That(Cleared(23039004), Is.False);
            Assert.That(keys.Select(key => Field.UserValues.Get(trigger, $"SkillBreakSuccess_{key}")), Is.All.EqualTo(0));
        });
        // Those not broken leave 8 s later, all but the first set's first one: its AI has the dot 62100017 (all of its health
        // a second) in place of the step that takes it away, and an npc with the tag no_die keeps 1 health.
        FieldNpc[] leaving = second ? wave : wave[1..];
        Assert.That(Until(() => leaving.All(lapenta => !Field.Mobs.ContainsKey(lapenta.ObjectId)), 15_000), Is.True,
            () => $"they leave\n{Log()}\n{string.Join('\n', wave.Select(State))}");
        if (!second) {
            Assert.That(first[0].Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(1));
        }

        FieldNpc[] Wave(int from) => Enumerable.Range(from, 4).Select(i => Spawn(ids[i], 111 + i, spots[i - from])).ToArray();
    }

    // 02020120, Ishura (spawn 99). Broken: she takes the 15 s effect and SkillBreakSuccess (trigger 124) gives mission
    // 23037005; with 8 s left also 23037004. Not broken: SkillBreakStart (trigger 123), then the big attack puts 50000367 on.
    [TestCase(1000, true, true)]
    [TestCase(9000, true, false)]
    [TestCase(null, false, false)]
    public void Ishura_02020120(int? delay, bool broken, bool inTime) {
        Enter("02020120_bf", [199], [23037004, 23037005], (1, "dungeonmissioncheckskillbreaktime"), (124, "dungeonmissioncheckskillbreakclear"));
        NeedsSkills(23000113);
        FieldNpc boss = Spawn(23000113, 99, new Vector3(300, 0, 0));
        Assert.That(Until(() => boss.AiExtraData.ContainsKey("FinalSkillBreakPhaseStop"), 20_000), Is.True, "the fight began");
        // After the summons of the first phase's stages (StageCheck 1 to 6) comes the skill break.
        boss.AiExtraData["StageCheck"] = 7;
        boss.AiExtraData["MonsterNumber"] = -1;
        boss.AiExtraData["SkillBreakPhaseOn"] = 1;
        PlayBreak(delay, (boss, Ishura));
        if (broken) {
            Assert.That(Until(() => Holds(boss, Reward), 15_000), Is.True, Log());
        } else {
            Assert.That(Until(() => Holds(boss, 50000367), 15_000), Is.True, Log());
        }
        Until(() => false, 1000);
        Assert.Multiple(() => {
            Assert.That(Holds(boss, Reward), Is.EqualTo(broken));
            Assert.That(Field.UserValues.Get(123, "SkillBreakStart"), Is.EqualTo(broken ? 0 : 1));
            Assert.That(Cleared(23037005), Is.EqualTo(broken), Log());
            Assert.That(Cleared(23037004), Is.EqualTo(inTime), Log());
        });
    }

    // 02020130, Ishura (701), Eupheria (702) and Landevian (703) at once: mission 23040004 wants every shield broken with 6 s
    // left. Not broken: each boss's big attack puts 50000264 on it.
    [TestCase(500, true, true)]
    [TestCase(9000, true, false)]
    [TestCase(null, false, false)]
    public void AllThree_02020130(int? delay, bool broken, bool inTime) {
        Enter("02020130_bf", [601], [23040004, 23040005], (1, "dungeonmissioncheckskillbreaktime"), (2, "dungeonmissioncheckskillbreakclear"));
        NeedsSkills(23000118, 23000116, 23000117);
        FieldNpc[] bosses = [
            Spawn(23000118, 701, new Vector3(200, 0, 0)), Spawn(23000116, 702, new Vector3(-200, 0, 0)), Spawn(23000117, 703, new Vector3(0, 200, 0)),
        ];
        Assert.That(Until(() => bosses.All(boss => boss.AiExtraData.ContainsKey("WhereBattleZone")), 20_000), Is.True, "the fight began");
        foreach (FieldNpc boss in bosses) {
            boss.AiExtraData["SkillBreak_StartOk"] = 2;
        }
        PlayBreak(delay, (bosses[0], Ishura with { Level = 2 }), (bosses[1], Eupheria with { Level = 2 }), (bosses[2], Lapenta with { Level = 2 }));
        int result = broken ? Reward : 50000264;
        Assert.That(Until(() => bosses.All(boss => Had(boss, result)), 15_000), Is.True, Log());
        Until(() => false, 3000);
        Assert.Multiple(() => {
            Assert.That(bosses.Select(boss => Had(boss, Reward)), Is.All.EqualTo(broken));
            Assert.That(Cleared(23040005), Is.EqualTo(broken), Log());
            Assert.That(Cleared(23040004), Is.EqualTo(inTime), Log());
        });
    }

    // The players' own way to the break: a player with the worn blue lapenshard's effect 120020092 (level 9) hits Ishura
    // with a skill every 300 ms. Each hit is refused (a normal hit of 0) and starts the dot, and the dot breaks the shield.
    [Test]
    public void APlayersHitsBreakIshurasShield() {
        Enter("02020120_bf", [], []);
        FieldNpc boss = Spawn(23000113, 99, new Vector3(300, 0, 0));
        FieldPlayer player = test.Session.Player;
        Assert.That(player.Buffs.AddBuff(player, player, 120020092, 9, Field.FieldTick), Is.True);
        Assert.That(boss.Buffs.AddBuff(boss, boss, Ishura.Shield, 1, Field.FieldTick), Is.True);
        long health = boss.Stats.Values[BasicAttribute.Health].Current;
        long raised = Field.FieldTick;
        int hits = 0;
        Until(() => {
            if ((Field.FieldTick - raised) % 300 == 0) {
                Hit(boss);
                hits++;
            }
            return !Holds(boss, Ishura.Shield);
        }, 16_000);
        Note($"{hits} hits, {Field.FieldTick - raised} ms, health {health} to {boss.Stats.Values[BasicAttribute.Health].Current}");
        Assert.That((Value(boss, "brokenShieldSuccess"), Value(boss, "brokenShieldFail")), Is.EqualTo((1, 0)), Log());
        Assert.That(boss.Stats.Values[BasicAttribute.Health].Current, Is.InRange(health - 13346, health), "only the rest of the last tick");
    }

    private void Hit(FieldNpc boss) {
        const int skillId = 10000001;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 1, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        boss.ApplyDamage(test.Session.Player, new DamageRecord(new SkillMetadata(skillId, 1, null, property, null!, null!), attack) { SkillId = skillId }, attack);
    }
}
