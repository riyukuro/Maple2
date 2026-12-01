using System.Collections.Generic;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// The client refuses a cast while its player is grabbed, plays an instrument, falls (a skill with a sequence) or swims
// (a disableWater skill). The server holds none of it as a rule: such a cast is taken, and logged with the switch on.
// The ids are made up.
public class SkillGateWatchTests : TriggerTestBase {
    private const int Plain = 90000941, Sequenced = 90000942, Water = 90000943, Excused = 90000944;

    private sealed class Sink : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private static SkillMetadata Skill(int id, string sequence = "", bool disableWater = false, int mainType = 0) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty(sequence, 1, 0, false), [], new Dictionary<string, byte>());
        return skill with {
            Property = skill.Property with { DisableWater = disableWater, MainType = mainType },
            Data = skill.Data with { Motions = [motion] },
        };
    }

    private Sink log = null!;
    private bool on;
    private ILogger logger = null!;

    [SetUp]
    public void Watch() {
        on = SkillGateWatch.On;
        logger = SkillGateWatch.Logger;
        log = new Sink();
        SkillGateWatch.On = true;
        SkillGateWatch.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger();
    }

    [TearDown]
    public void Unwatch() {
        SkillGateWatch.On = on;
        SkillGateWatch.Logger = logger;
    }

    private void Enter() {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
        QuestConditionWiringTests.SetSkills(test, Skill(Plain), Skill(Sequenced, "Attack_01_A"), Skill(Water, disableWater: true),
            Skill(Excused, "Attack_01_A", mainType: 12));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        test.TakeSent();
    }

    // True when the cast was taken.
    private bool Cast(int skillId, long uid) {
        new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(uid);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(skillId);
            writer.WriteShort(1);
            writer.WriteByte(0);
            writer.Write(test.Session.Player.Position);
            writer.Write(Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(0);
            writer.WriteLong(0);
        }));
        return test.Session.Player.ActiveSkills.Get(uid) != null;
    }

    // mypc.cpp:2436-2441, 2492; skillslot.cpp:3031-3033.
    [TestCase(ActorState.GrabTarget, Plain, "grabbed")]
    [TestCase(ActorState.PlayInstrument, Plain, "instrument")]
    [TestCase(ActorState.Fall, Sequenced, "falling")]
    [TestCase(ActorState.Swim, Water, "disableWater on water")]
    [TestCase(ActorState.SwimDash, Water, "disableWater on water")]
    public void ACastTheClientRefuses_IsTakenAndLogged(ActorState state, int skillId, string gate) {
        Enter();
        test.Session.Player.State = state;
        Assert.Multiple(() => {
            Assert.That(Cast(skillId, 1), Is.True);
            Assert.That(log.Events, Has.Count.EqualTo(1));
            Assert.That(log.Events[0].RenderMessage(), Does.Contain(gate));
        });
    }

    // A falling cast without a sequence, a main type the falling check lets through, a plain skill on water and any
    // skill standing are what the client sends too.
    [TestCase(ActorState.Fall, Plain)]
    [TestCase(ActorState.Fall, Excused)]
    [TestCase(ActorState.Swim, Plain)]
    [TestCase(ActorState.Idle, Water)]
    public void ACastTheClientSends_IsTakenUnlogged(ActorState state, int skillId) {
        Enter();
        test.Session.Player.State = state;
        Assert.Multiple(() => {
            Assert.That(Cast(skillId, 1), Is.True);
            Assert.That(log.Events, Is.Empty);
        });
    }

    [Test]
    public void OffByDefault_NothingIsLogged() {
        Enter();
        SkillGateWatch.On = false;
        test.Session.Player.State = ActorState.GrabTarget;
        Assert.Multiple(() => {
            Assert.That(Cast(Plain, 1), Is.True);
            Assert.That(log.Events, Is.Empty);
        });
    }
}
