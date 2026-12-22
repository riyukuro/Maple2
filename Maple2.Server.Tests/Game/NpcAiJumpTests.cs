using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using static Maple2.Model.Metadata.AiMetadata;
using static Maple2.Server.Tests.Game.NpcStepJumpTests;

namespace Maple2.Server.Tests.Game;

// What an AI file has after a jump node waits for the landing: retail starts it about 0.25 s before the end of the
// flight time in the jump packet (AiJump.LandingLead), and the flying npc keeps the jump's state and serial.
public class NpcAiJumpTests : NpcCastFixture {
    private const int Smash = 1;
    private const int Start = 1_000_000;

    // Distance and speed of recorded jumps with the time from the jump to the next skill there. The last one is shorter
    // than the lead: the skill comes with the next update.
    [TestCase(3736f, 2000, 1.62, TestName = "TheSkillAfterAJumpStartsAtTheLanding(1.87 s flight)")]
    [TestCase(1040f, 1300, 0.55, TestName = "TheSkillAfterAJumpStartsAtTheLanding(0.8 s flight)")]
    [TestCase(300f, 2000, 0.05, TestName = "TheSkillAfterAJumpStartsAtTheLanding(0.15 s flight)")]
    public void TheSkillAfterAJumpStartsAtTheLanding(float distance, int speed, double wait) {
        Jumper(distance, speed, [], [Attack()]);
        (long jump, long next, _) = Run(3000, () => npc.MovementState.State == ActorState.PcSkill);
        Assert.That((next - jump) / 1000.0, Is.EqualTo(wait).Within(0.06));
    }

    // The same when the skill is the jump node's child.
    [Test]
    public void TheSkillUnderAJumpStartsAtTheLanding() {
        Jumper(2000, 2000, [Attack()], []);
        (long jump, long next, _) = Run(3000, () => npc.MovementState.State == ActorState.PcSkill);
        Assert.That((next - jump) / 1000.0, Is.EqualTo(0.75).Within(0.06));
    }

    // A stand after the jump runs its whole time from the landing on.
    [TestCase(true)]
    [TestCase(false)]
    public void AStandAfterAJumpStartsAtTheLanding(bool child) {
        Entry[] rest = [new StandbyNode("standby", child ? [Attack()] : [], 1000, 100, "", Vector3.Zero, 1, 0, 0, false)];
        Jumper(2000, 2000, child ? rest : [], child ? [] : [.. rest, Attack()]);
        (long jump, long next, _) = Run(5000, () => npc.MovementState.State == ActorState.PcSkill);
        Assert.That((next - jump) / 1000.0, Is.EqualTo(1.75).Within(0.11));
    }

    // The control blocks of the flight: the jump's state and serial with sequence -1 and no velocity; the state ends with a
    // new serial at the landing, also when the npc then only stands.
    [Test]
    public void TheFlightKeepsTheJumpsStateAndSerial() {
        Jumper(2000, 2000, [], [new StandbyNode("standby", [], 5000, 100, "", Vector3.Zero, 1, 0, 0, false)]);
        (long jump, _, List<(long Tick, ParsedControl Block)> blocks) = Run(2000, () => false, sendEach: true);
        ParsedControl own = blocks.First(sent => sent.Block.Seq == -2).Block;
        ParsedControl[] flight = blocks.Where(sent => sent.Tick > jump && sent.Tick < jump + 750).Select(sent => sent.Block).ToArray();
        ParsedControl[] after = blocks.Where(sent => sent.Tick > jump + 800).Select(sent => sent.Block).ToArray();
        Assert.Multiple(() => {
            Assert.That(own.State, Is.EqualTo(ActorState.Jump));
            Assert.That(flight, Has.Length.GreaterThan(5));
            Assert.That(flight.Select(block => (block.State, block.Seq, block.Serial, Moves: block.Vel.Length() > 1)).Distinct(),
                Is.EqualTo(new[] { (ActorState.Jump, (short) -1, own.Serial, false) }));
            Assert.That(after, Is.Not.Empty);
            Assert.That(after.Select(block => block.State), Has.None.EqualTo(ActorState.Jump));
            Assert.That(after[0].Serial, Is.Not.EqualTo(own.Serial));
        });
    }

    // Without another reason for a block, the landing itself sends the one that ends the client's jump state.
    [Test]
    public void TheLandingSendsTheBlockThatEndsTheJumpState() {
        Jumper(2000, 2000, [], [new StandbyNode("standby", [], 5000, 100, "", Vector3.Zero, 1, 0, 0, false)]);
        (long jump, _, List<(long Tick, ParsedControl Block)> blocks) = Run(2000, () => false);
        (long tick, ParsedControl first) = blocks.First(sent => sent.Tick > jump && sent.Block.State != ActorState.Jump);
        Assert.That((tick - jump) / 1000.0, Is.EqualTo(0.75).Within(0.06));
        Assert.That(first.State, Is.EqualTo(ActorState.Idle));
    }

    // The arc rises far above the npc's sight window (300 up and down here): it keeps its target all the same.
    [Test]
    public void AHighJumpKeepsTheBattle() {
        Jumper(2000, 2000, [], [Attack()]);
        var battle = new List<bool>();
        float top = 0;
        Run(1500, () => {
            battle.Add(npc.BattleState.InBattle && npc.BattleState.TargetId == test.Session.Player.ObjectId);
            top = System.Math.Max(top, npc.Position.Z);
            return false;
        });
        Assert.That(top, Is.GreaterThan(1000));
        Assert.That(battle, Is.All.True);
    }

    // A target that is gone in the middle of the jump ends the battle there, as on the ground: only the range does not count.
    [TestCase("hides")]
    [TestCase("dies")]
    [TestCase("leaves")]
    public void ATargetGoneDuringTheJumpEndsTheBattle(string how) {
        Jumper(2000, 2000, [], [Attack()]);
        int updates = 0;
        bool before = false;
        bool after = true;
        Run(600, () => {
            updates++;
            if (updates == 4) {
                before = npc.BattleState.InBattle;
                switch (how) {
                    case "hides":
                        test.Session.Player.InvisibleFromNpc = true;
                        break;
                    case "dies":
                        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);
                        break;
                    default:
                        Field.Players.Remove(test.Session.Player.ObjectId, out _);
                        // In the rig the npc has the player's object id, on a server no two actors share one.
                        Field.Mobs.Remove(npc.ObjectId, out _);
                        break;
                }
            }
            if (updates == 7) {
                after = npc.BattleState.InBattle;
                Assert.That(npc.MovementState.IsJumping, Is.True);
            }
            return false;
        });
        Assert.That((before, after), Is.EqualTo((true, false)));
    }

    private static SkillNode Attack() => new("skill", [], Smash, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false);

    // An npc whose battle tree jumps so far from its place at x 1000 and then goes on with the children or siblings.
    private void Jumper(float distance, int speed, Entry[] children, Entry[] siblings) {
        CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill([new NpcMetadataSkill.Entry(Smash, 1, 100)], 0)) with { AiPath = "AI_Named.xml" };
        CasterTrees = [new AiMetadata("AI_Named.xml", [], [
            new JumpNode("jump", children, new Vector3(1000 - distance, 0, 0), speed, 1f, NodeJumpType.JumpA, 0, false), .. siblings,
        ], [], [])];
        SpawnAt = new Vector3(1000, 0, 0);
        StartCaster(["Idle_A", "Attack_01_A"], Skill(Smash, ("Attack_01_A", "Hit")));
    }

    // Updates every 50 ms: the tick of the first jump block, the first tick from then on at which what waits for the
    // landing is there, and every control block of the npc with its tick.
    private (long Jump, long Next, List<(long Tick, ParsedControl Block)> Blocks) Run(int milliseconds, System.Func<bool> next, bool sendEach = false) {
        var blocks = new List<(long Tick, ParsedControl Block)>();
        long jump = 0;
        long nextTick = 0;
        for (long tick = Start + 50; tick <= Start + milliseconds && nextTick == 0; tick += 50) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.SendControl |= sendEach;
            npc.Update(tick);
            Sent(SendOp.NpcControl, out List<byte[]> packets);
            foreach (ParsedControl block in ParseNpcControls(packets).Where(block => block.ObjectId == npc.ObjectId)) {
                blocks.Add((tick, block));
                if (jump == 0 && block.Seq == -2) {
                    jump = tick;
                }
            }
            if (jump > 0 && next()) {
                nextTick = tick;
            }
        }
        Assert.That(jump, Is.GreaterThan(0), "the npc jumps");
        return (jump, nextTick, blocks);
    }
}
