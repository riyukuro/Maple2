using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// Room 20006001 (02000356), the Shadow Altar of the quest A Critical Moment (50001609): its mobs and its Devorak with
// the data pack's AI and skills on a flat field.
public partial class ScriptedFightDataTests {
    private const int AltarDevorak = 23100007;

    // The room's two mobs (Dire Stirge, Junior Devorak) come from afar and cast. The GMS2 data gives each one skill, and
    // their AI file asks for the reach of the third first: they only stood. 21000996 is the same with another file.
    // Only the first one's hit shows here: a shot (21400189) flies on the real clock, which this fight outruns.
    [TestCase(21499190, true)]
    [TestCase(21400189, false)]
    [TestCase(21000996, false)]
    public void AMobWithAShortSkillListComesAndCasts(int npcId, bool hits) {
        Enter("02000356_bf", [], []);
        FieldNpc mob = Spawn(npcId, 1001, new Vector3(900, 0, 0));
        Stat health = test.Session.Player.Stats.Values[BasicAttribute.Health];
        long full = health.Current;

        Assert.That(Until(() => mob.MovementState.State == ActorState.PcSkill, 60_000), Is.True, "a cast: " + State(mob) + Log());
        Assert.That(mob.Position.X, Is.LessThan(900), "it came up");
        if (hits) {
            Assert.That(Until(() => health.Current < full, 60_000), Is.True, "a hit: " + State(mob) + Log());
        }
    }

    // Devorak hits a player who lives, and a dead one no more: its casts go past them.
    [Test]
    public void DevorakLeavesADeadPlayerAlone() {
        Enter("02000356_bf", [], []);
        FieldNpc boss = Spawn(AltarDevorak, 1099, new Vector3(300, 0, 0));
        Stat health = test.Session.Player.Stats.Values[BasicAttribute.Health];
        long full = health.Current;
        Assert.That(Until(() => health.Current < full, 60_000), Is.True, "a living player is hit: " + State(boss) + Log());

        // The death reads the penalty count of the character.
        typeof(ConfigManager).GetField("session", Any)!.SetValue(test.Session.Config, test.Session);
        typeof(Actor<Player>).GetProperty(nameof(Actor<Player>.IsDead))!.SetValue(test.Session.Player, true);
        long left = health.Current;
        long taken = test.Session.Player.DamageTaken;
        Until(() => false, 60_000);

        Assert.That(test.Session.Player.IsDead, Is.True);
        Assert.That((health.Current, test.Session.Player.DamageTaken), Is.EqualTo((left, taken)), State(boss));
    }
}
