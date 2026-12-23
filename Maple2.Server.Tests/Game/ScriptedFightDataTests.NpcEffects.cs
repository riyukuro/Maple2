using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// The effects scripts give npcs (add_buff with ignore_player and is_skill_set): Turka's tube in the second phase of
// 02020140 and 02020142, the bonus trains and 44100004 of 02200002.
public partial class ScriptedFightDataTests {
    private const int Turka = 23000121;
    private const int TurkaQuest = 23000132;
    private const int Train = 11001898;
    private const int TubeRing = 99999727;
    private const int TrainHit = 60170051;
    // The skills of the auras a script gives the bosses of 02000431, 02000432 and 02100009.
    private static readonly int[] AuraSkills = [40501007, 40501018, 40501028, 50100881, 50100882, 50100883, 50100884];

    // Every row of the pack's scripts with both flags, run as the script runs it: the npc of the spawn point it names holds
    // the effect afterwards, cast by itself, and no other npc and no player does.
    [Test]
    public void EveryRowForNpcsWithTheSkillSetFlagGivesItsEffect() {
        List<(string Map, string Script, XmlElement Action)> rows = SkillSetRows(forNpcs: true);
        foreach ((string map, string script, XmlElement action) in rows) {
            int spawnId = int.Parse(action.GetAttribute("box_ids"));
            int effect = int.Parse(action.GetAttribute("skill_id"));
            Enter(map, [], []);
            int npcId = map.EndsWith("_bonus") ? Train : map == "02020142_bf" ? TurkaQuest : Turka;
            FieldNpc named = Spawn(npcId, spawnId, new Vector3(3000, 0, 0), ai: false);
            FieldNpc other = Spawn(Turka, spawnId + 1, new Vector3(-3000, 0, 0), ai: false);
            Action(action.OuterXml);
            string row = $"{map} {script} {action.OuterXml}";
            TestContext.Out.WriteLine(row);
            Assert.That(named.Buffs.EnumerateBuffs(effect).Select(buff => (buff.Caster.ObjectId, (int) buff.Level)),
                Is.EqualTo(new[] { (named.ObjectId, int.Parse(action.GetAttribute("level"))) }), row);
            Assert.That(other.Buffs.HasBuff(effect), Is.False, row);
            Assert.That(test.Session.Player.Buffs.HasBuff(effect), Is.False, row);
        }
        if (Environment.GetEnvironmentVariable("LOCALE") == "KR") {
            Assert.That(rows, Has.Count.EqualTo(14));
        }
    }

    // The rows for players with the skill-set flag: a player in the box takes the effects that have a skill set (KR: the 8
    // rows of the wedding hall) and no other.
    [Test]
    public void ARowForPlayersWithTheSkillSetFlagGivesOnlyEffectsWithASkillSet() {
        List<(string Map, string Script, XmlElement Action)> rows = SkillSetRows(forNpcs: false);
        int given = 0;
        foreach ((string map, string script, XmlElement action) in rows) {
            int box = int.Parse(action.GetAttribute("box_ids").Split(',')[0]);
            int id = int.Parse(action.GetAttribute("skill_id"));
            Enter(map, [box], []);
            Assert.That(skillStorage!.TryGetEffect(id, short.Parse(action.GetAttribute("level")), out AdditionalEffectMetadata? effect), Is.True);
            bool hasSet = effect!.Property.SkillSetId > 0;
            given += hasSet ? 1 : 0;
            Action(action.OuterXml);
            Assert.That(test.Session.Player.Buffs.HasBuff(id), Is.EqualTo(hasSet), $"{map} {script} {action.OuterXml}");
            Assert.That(hasSet, Is.EqualTo(map == "84000006_wd"), $"{map} {id}");
        }
        TestContext.Out.WriteLine($"{given} of {rows.Count} rows");
        if (Environment.GetEnvironmentVariable("LOCALE") == "KR") {
            Assert.That((given, rows.Count), Is.EqualTo((8, 50)));
        }
    }

    private static List<(string Map, string Script, XmlElement Action)> SkillSetRows(bool forNpcs) {
        var rows = new List<(string Map, string Script, XmlElement Action)>();
        foreach (TriggerMetadata script in scripts!) {
            var document = new XmlDocument();
            document.LoadXml(script.Xml);
            rows.AddRange(document.SelectNodes("//action[@name='add_buff']")!.Cast<XmlElement>()
                .Where(action => On(action, "is_skill_set") && On(action, "ignore_player") == forNpcs)
                .Select(action => (script.MapXBlock.ToLower(), script.Name, action)));
        }
        Assert.That(rows, Is.Not.Empty);
        return rows;

        static bool On(XmlElement action, string name) => action.GetAttribute(name).ToLower() is "1" or "true";
    }

    // The tube of a level: every 800 ms Turka heals and the ring from the inner radius to 1050 hits whoever stands in it;
    // the players in the middle are safe. The first phase's ring (50004566) only weakens them.
    [TestCase(50004566, 500, 10001, false)]
    [TestCase(50004563, 650, 20001, true)]
    [TestCase(50004564, 550, 30001, true)]
    [TestCase(50004565, 400, 50001, true)]
    public void TurkasTube_HealsAndHitsTheEdge(int effect, int inner, int heal, bool hurts) {
        foreach (int npcId in new[] { Turka, TurkaQuest }) {
            foreach (int distance in new[] { 0, inner - 60, inner + 60, 1000, 1150 }) {
                Enter("02020140_bf", [], []);
                FieldNpc boss = Spawn(npcId, 102, Vector3.Zero, ai: false);
                Stat health = boss.Stats.Values[BasicAttribute.Health];
                health.Add(-health.Total / 2);
                long before = health.Current;
                FieldPlayer player = test.Session.Player;
                player.Position = new Vector3(distance, 0, 0);
                Stat own = player.Stats.Values[BasicAttribute.Health];
                long full = own.Current;
                Action($"""<action name="add_buff" box_ids="102" skill_id="{effect}" level="1" ignore_player="1" is_skill_set="1" />""");
                Until(() => false, 8000);
                long healed = health.Current - before;
                long lost = full - own.Current;
                Note($"{npcId} {effect} at {distance}: {lost / 8} a second of defense {player.Stats.Values[BasicAttribute.Defense].Total} and magic resistance " +
                     $"{player.Stats.Values[BasicAttribute.MagicalRes].Total}, weakened {player.Buffs.HasBuff(50000155)}, Turka {boss.Stats.Values[BasicAttribute.MagicalAtk].Total} heals {healed / 8} of {health.Total}");
                bool inRing = distance > inner && distance < 1050;
                Assert.That(healed, Is.InRange(9 * heal, 11 * heal), Log());
                Assert.That(player.Buffs.HasBuff(50000155), Is.EqualTo(inRing), Log());
                // Ten hits, each with Turka's own attack: more than the 1 a hit of the field had.
                Assert.That(lost, inRing && hurts ? Is.GreaterThan(1000) : Is.EqualTo(0), Log());
            }
        }
    }

    // The tube's script with Turka on its spawn point: with a support marble alive the tube comes 3.5 s after the second
    // part of the phase began, its safe middle shrinks twice, about 20 s apart, and at the end her defense goes up. With
    // the last support dead every effect goes, and no more is healed: the fight goes on as before.
    [TestCase("02020140_bf", Turka, true)]
    [TestCase("02020142_bf", TurkaQuest, false)]
    public void TurkasTube_GrowsUntilTheSupportsDie(string map, int npcId, bool warns) {
        int[] tubes = [50004566, 50004563, 50004564, 50004565, 50000348];
        Enter(map, [], [], (104, "2phasetubeattackcheck"));
        FieldNpc boss = Spawn(npcId, 102, Vector3.Zero, ai: false);
        var came = new Dictionary<int, double>();
        long from = Field.FieldTick;
        void Watch() {
            foreach (int tube in tubes.Where(tube => Holds(boss, tube) && !came.ContainsKey(tube))) {
                came[tube] = (Field.FieldTick - from) / 1000.0;
                Note($"{tube} on");
            }
        }
        Until(() => false, 500);
        Field.UserValues.Set(104, "2PhaseTubeStep", 1);
        Field.UserValues.Set(104, "MarbleTurkaSupportMany", 1);
        Assert.That(Until(() => { Watch(); return came.ContainsKey(50004566); }, 10_000), Is.True, Log());
        Field.UserValues.Set(104, "2PhaseTubeStep", 2);
        Until(() => { Watch(); return false; }, 80_000);
        Assert.That(came.Keys, Is.EqualTo(warns ? tubes : tubes[..4]), Log());
        Assert.That(tubes[..4].Where(tube => Holds(boss, tube)), Is.EqualTo(new[] { 50004565 }), "one tube at a time");
        Assert.That(came[50004564] - came[50004563], Is.InRange(8, 25), Log());
        Assert.That(came[50004565] - came[50004564], Is.InRange(8, 25), Log());

        Field.UserValues.Set(104, "MarbleTurkaSupportMany", 0);
        Assert.That(Until(() => !tubes.Any(tube => Holds(boss, tube)), 5000), Is.True, Log());
        Stat health = boss.Stats.Values[BasicAttribute.Health];
        health.Add(-health.Total / 2);
        long before = health.Current;
        Until(() => false, 10_000);
        Assert.That(health.Current, Is.EqualTo(before), "no more heals");
    }

    // The auras scripts give a boss (the rows without the flag): the boss is the caster, so each skill finds its side, the
    // monsters next to the boss or the players. From the field, which has no side, none of them reached anyone.
    [TestCase("02000431_bf", 40501006, 40501007, false)]
    [TestCase("02000432_bf", 40501001, 40501002, false)]
    [TestCase("02000432_bf", 40501003, 40501004, false)]
    [TestCase("02100009_bf", 50000196, 50000197, false)]
    [TestCase("02100009_bf", 50000198, 50000199, false)]
    [TestCase("02100009_bf", 50000200, 50000201, true)]
    [TestCase("02100009_bf", 50000202, 50000203, true)]
    public void AnAuraOfABossReachesItsSide(string map, int effect, int given, bool toPlayers) {
        Enter(map, [], []);
        FieldNpc boss = Spawn(Turka, 2001, Vector3.Zero, ai: false);
        FieldNpc near = Spawn(Turka, 2002, new Vector3(300, 0, 0), ai: false);
        FieldNpc far = Spawn(Turka, 2003, new Vector3(3000, 0, 0), ai: false);
        FieldPlayer player = test.Session.Player;
        player.Position = new Vector3(0, 300, 0);
        Action($"""<action name="add_buff" box_ids="2001" skill_id="{effect}" level="1" ignore_player="1" is_skill_set="0" />""");
        Until(() => false, 5000);
        Assert.Multiple(() => {
            Assert.That(boss.Buffs.EnumerateBuffs(effect).Single().Caster, Is.SameAs(boss));
            Assert.That(near.Buffs.HasBuff(given), Is.EqualTo(!toPlayers), "the monster next to the boss");
            Assert.That(player.Buffs.HasBuff(given), Is.EqualTo(toPlayers), "the player");
            Assert.That(far.Buffs.HasBuff(given), Is.False, "out of reach");
        });
    }
}
