using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// StateSkill 0 (StateSkill::UseStateSkill, stateskill.cpp:1999): the client sends it only with the skill's own
// state, a glide only with its glider item, and never for a summon; its other checks are those of any skill
// (MyPC::vfunc_102, CSkillSystem), so a state cast passes the same cast checks as a use (SkillCastCheck).
public class StateSkillCastTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int SkillId = 20000011;

    private static SkillMetadata StateSkill(ActorState state, int mainType = 0, bool noPlayerSource = false, int[]? maps = null, int skillId = SkillId,
            Func<BeginCondition, BeginCondition>? condition = null) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(skillId);
        BeginCondition begin = skill.Data.Condition with { Maps = maps ?? [] };
        return skill with {
            Property = skill.Property with { State = state, MainType = mainType, NoPlayerSource = noPlayerSource },
            Data = skill.Data with { Condition = condition?.Invoke(begin) ?? begin },
        };
    }

    private void Begin(params SkillMetadata[] skills) => Begin(climb: true, skills);

    private void Begin(bool climb, params SkillMetadata[] skills) => Begin(climb, fly: false, skills);

    private void Begin(bool climb, bool fly, params SkillMetadata[] skills) {
        Start();
        MapMetadata map = TestGameSession.Map(2000001);
        test.EnterMap(map with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
            Property = map.Property with { CanClimb = climb, CanFly = fly },
        });
        QuestConditionWiringTests.SetSkills(test, skills);
        test.TakeSent();
    }

    // Sends the state cast; true when it was taken (added and no SkillUseFailed answered).
    private bool Send(ActorState state, long uid = 5, long itemUid = 0, int skillId = SkillId) {
        new StateSkillHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(uid);
            writer.WriteInt(0);
            writer.WriteInt(skillId);
            writer.WriteShort(1);
            writer.WriteInt((int) state);
            writer.WriteInt(0);
            writer.WriteLong(itemUid);
        }));
        bool failed = test.TakeSent().Any(p => TestGameSession.Op(p) == SendOp.SkillUseFailed);
        bool added = test.Session.Player.ActiveSkills.Get(uid) != null;
        Assert.That(added, Is.EqualTo(!failed));
        return added;
    }

    [Test]
    public void TheSkillsOwnState_IsTaken_AnotherIsNot() {
        Begin(StateSkill(ActorState.Climb));
        Assert.Multiple(() => {
            Assert.That(Send(ActorState.Glide, uid: 1), Is.False);
            Assert.That(Send(ActorState.Climb, uid: 2), Is.True);
        });
    }

    [Test]
    public void ASkillOfNoState_IsNotTaken() {
        Begin(StateSkill(ActorState.None));
        Assert.That(Send(ActorState.Climb), Is.False);
    }

    // The client's state comes from the main type (FUN_1407e9bd0); the data pack's state stands in without it.
    [Test]
    public void TheMainType_GivesTheState() {
        Begin(StateSkill(ActorState.None, mainType: 13));
        Assert.Multiple(() => {
            Assert.That(Send(ActorState.Hold, uid: 1), Is.False);
            Assert.That(Send(ActorState.Climb, uid: 2), Is.True);
        });
    }

    // A state skill of a main type (a played client's skill has no data state) is the player's state skill, so its
    // cost each second is taken; it stands at the player (the client syncs its position first, stateskill.cpp:2004) and
    // starts its cooldown (MyPC::vfunc_102, mypc.cpp:1230). Before, none of the three: no state skill, a cast at the
    // origin, no cooldown.
    [Test]
    public void AMainTypeStateSkill_IsTheStateSkillAtThePlayerWithItsCooldown() {
        Begin(StateSkill(ActorState.None, mainType: 13, condition: begin => begin with { CooldownTime = 5 }));
        var position = new System.Numerics.Vector3(1500, 2000, 300);
        test.Session.Player.Position = position;
        Assert.That(Send(ActorState.Climb), Is.True);
        Maple2.Server.Game.Model.Skill.SkillRecord? state = test.Session.Player.ActiveSkills.StateSkill;
        Assert.Multiple(() => {
            Assert.That(state?.CastUid, Is.EqualTo(5));
            Assert.That(state?.CastPosition, Is.EqualTo(position));
            Assert.That(state?.SentPosition, Is.EqualTo(position));
            Assert.That(test.Session.Config.GetSkillCooldown(SkillId), Is.Not.Null);
        });
    }

    // A climb is taken only on a field with checkClimb (FUN_14176a8c0 answer 0x10).
    [Test]
    public void AClimb_IsNotTakenOnAFieldWithoutCheckClimb() {
        Begin(climb: false, StateSkill(ActorState.Climb, mainType: 13));
        Assert.That(Send(ActorState.Climb), Is.False);
    }

    // A glide with its glider is taken only on a field with checkFly, or by a GM anywhere (FUN_14176a8c0 answer 0xf).
    private const int Glider = 50000911;

    private long BeginGlide(bool fly, AdminPermissions admin = AdminPermissions.None) {
        // A glider item's skill is of the type that needs no learning in the global data.
        SkillMetadata glide = StateSkill(ActorState.Glide);
        Begin(climb: true, fly, glide with { Property = glide.Property with { Type = SkillType.Consumable } });
        test.Session.Player.Value.Account.AdminPermissions = admin;
        ItemMetadata glider = TestGameSession.Metadata(Glider, type: StateSkillHandler.GliderType);
        test.Register(glider);
        Assert.That(test.Session.Item.Inventory.Add(new Item(glider), commit: true), Is.True);
        test.TakeSent();
        return test.Session.Item.Inventory.Find(Glider).Single().Uid;
    }

    [Test]
    public void AGlide_IsTakenOnAFieldWithCheckFly() {
        long glider = BeginGlide(fly: true);
        Assert.That(Send(ActorState.Glide, itemUid: glider), Is.True);
    }

    [Test]
    public void AGlide_IsNotTakenOnAFieldWithoutCheckFly() {
        long glider = BeginGlide(fly: false);
        Assert.That(Send(ActorState.Glide, itemUid: glider), Is.False);
    }

    [Test]
    public void AGmGlide_IsTakenOnAFieldWithoutCheckFly() {
        long glider = BeginGlide(fly: false, AdminPermissions.GameMaster);
        // Of the global client only by the GM glide skill, which this one is not.
        Assert.That(Send(ActorState.Glide, itemUid: glider), Is.EqualTo(!Maple2.Tools.ClientVersion.IsGms2));
    }

    // The global client glides without a glider item by a glide that has to be learned (a skill book teaches it); it
    // refuses the cast of one that is not (JobSystemCli::vfunc_2). The Korean client never sends a glide without its item.
    [TestCase((short) 0, false)]
    [TestCase((short) 1, true)]
    public void AnActiveGlideOfTheGlobalClient_IsTakenOnlyWhenLearned(short learned, bool taken) {
        if (!Maple2.Tools.ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
        Begin(climb: true, fly: true, StateSkill(ActorState.Glide));
        if (learned > 0) {
            test.Session.Config.Skill.SkillInfo.AddExtraSkill(SkillId, learned, notify: false);
        }
        Assert.That(Send(ActorState.Glide), Is.EqualTo(taken));
    }

    [Test]
    public void ASummon_IsNotTaken() {
        Begin(StateSkill(ActorState.Summon));
        Assert.That(Send(ActorState.Summon), Is.False);
    }

    [Test]
    public void AGlideWithoutItsItem_IsNotTaken() {
        Begin(StateSkill(ActorState.Glide));
        Assert.That(Send(ActorState.Glide), Is.False);
    }

    [Test]
    public void ADeadPlayer_CastsNoStateSkill() {
        Begin(StateSkill(ActorState.Climb));
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);
        Assert.That(Send(ActorState.Climb), Is.False);
    }

    [Test]
    public void ASkillForOtherFields_IsNotTakenHere() {
        Begin(StateSkill(ActorState.Climb, maps: [2000002]));
        Assert.That(Send(ActorState.Climb), Is.False);
    }

    [Test]
    public void ASkillNoClientPathGives_IsNotTaken() {
        Begin(StateSkill(ActorState.Climb, noPlayerSource: true));
        Assert.That(Send(ActorState.Climb), Is.False);
    }

    // The begin condition tests of FUN_14176a8c0 (SkillCastRules.ConditionRefusal): field 2000001 here has no checkFly,
    // is not on the shadow continent, and the player rides nothing. Skill 20000011 is the client's one unchecked cast.
    private const int OtherSkillId = 20000012;

    [Test]
    public void AFlyFieldSkill_IsNotTakenOnAFieldWithoutFlight_ButTheUncheckedCastIs() {
        Begin(StateSkill(ActorState.Climb, skillId: OtherSkillId, condition: c => c with { OnlyFlyableMap = true }),
            StateSkill(ActorState.Climb, condition: c => c with { OnlyFlyableMap = true }));
        Assert.Multiple(() => {
            Assert.That(Send(ActorState.Climb, uid: 1, skillId: OtherSkillId), Is.False);
            Assert.That(Send(ActorState.Climb, uid: 2), Is.True);
        });
    }

    [Test]
    public void AShadowWorldSkill_IsNotTakenOffTheShadowContinent() {
        Begin(StateSkill(ActorState.Climb, skillId: OtherSkillId, condition: c => c with { OnlyShadowWorld = true }));
        Assert.That(Send(ActorState.Climb, skillId: OtherSkillId), Is.False);
    }

    [Test]
    public void ABattleMountSkill_IsNotTakenOffABattleMount() {
        Begin(StateSkill(ActorState.Climb, skillId: OtherSkillId, condition: c => c with { OnlyOnBattleMount = true }));
        Assert.That(Send(ActorState.Climb, skillId: OtherSkillId), Is.False);
    }

    [Test]
    public void ALivingPlayerWithNoHealth_CastsNothing() {
        Begin(StateSkill(ActorState.Climb, skillId: OtherSkillId));
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 0;
        Assert.That(Send(ActorState.Climb, skillId: OtherSkillId), Is.False);
    }

    [Test]
    public void StateOf_FollowsTheClientsMainTypes() {
        Assert.Multiple(() => {
            Assert.That(SkillCastRules.StateOf(7), Is.EqualTo(ActorState.Glide));
            Assert.That(SkillCastRules.StateOf(10), Is.EqualTo(ActorState.Summon));
            Assert.That(SkillCastRules.StateOf(11), Is.EqualTo(ActorState.SwimDash));
            Assert.That(SkillCastRules.StateOf(12), Is.EqualTo(ActorState.Hold));
            Assert.That(SkillCastRules.StateOf(13), Is.EqualTo(ActorState.Climb));
            Assert.That(SkillCastRules.StateOf(0), Is.EqualTo(ActorState.None));
            Assert.That(SkillCastRules.StateRefuses(ActorState.Glide, 7, ActorState.None, 99), Is.False);
            Assert.That(SkillCastRules.StateRefuses(ActorState.Glide, 0, ActorState.Glide, 0), Is.True);
        });
    }

    // The global client glides without a glider item; the skill of a glider still needs its item.
    [TestCase(false, SkillType.Active, true)]
    [TestCase(false, SkillType.Consumable, true)]
    [TestCase(true, SkillType.Active, false)]
    [TestCase(true, SkillType.Consumable, true)]
    public void AGlideWithoutAnItem(bool global, SkillType type, bool refused) =>
        Assert.That(SkillCastRules.StateRefuses(global, ActorState.Glide, 7, ActorState.None, 0, type), Is.EqualTo(refused));

    // A held state skill pays its EP at entry (the handler's SkillCastConsume) and again every StateSkillTickMs while
    // it is held (FieldPlayer's state skill tick). The client's own check once a second takes nothing; it leaves the
    // state when the EP shown is under the level's ep (StateMoveSkill::FUN_1417df6a0, statemanager.cpp:782-793).
    private Stat BeginEpState(long ep, long current, int mainType = 0) {
        SkillMetadata skill = StateSkill(mainType == 0 ? ActorState.Climb : ActorState.None, mainType);
        Begin(skill with {
            Data = skill.Data with { Consume = skill.Data.Consume with { Stat = new Dictionary<BasicAttribute, long> { [BasicAttribute.Stamina] = ep } } },
        });
        Stat stamina = test.Session.Player.Stats.Values[BasicAttribute.Stamina];
        (stamina.Total, stamina.Current) = (120, current);
        test.Session.Player.State = ActorState.Climb;
        // What a stamina use reads from the player: its field and its refill clock.
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, test.Session.Field);
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(test.Session.Player, new RegenClock());
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(test.Session.Player, Serilog.Log.Logger.ForContext<FieldPlayer>());
        return stamina;
    }

    // The state tick of the player's field update at tick.
    private void StateTick(long tick) {
        MethodInfo update = typeof(FieldPlayer).GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
            .Single(method => method.Name.Contains("UpdateStateSkill"));
        ParameterInfo[] parameters = update.GetParameters();
        object closure = Activator.CreateInstance(parameters[0].ParameterType.GetElementType()!)!;
        closure.GetType().GetField("tickCount")!.SetValue(closure, tick);
        object[] args = [closure];
        update.Invoke(test.Session.Player, args);
    }

    [Test]
    public void AHeldEpState_PaysAtEntryAndEverySecond() {
        Stat stamina = BeginEpState(ep: 20, current: 120);
        long entry = test.Session.Field!.FieldTick;
        Assert.That(Send(ActorState.Climb), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(100));
        StateTick(entry + SkillCastRules.StateSkillTickMs - 1);
        Assert.That(stamina.Current, Is.EqualTo(100));
        StateTick(entry + SkillCastRules.StateSkillTickMs);
        Assert.That(stamina.Current, Is.EqualTo(80));
        StateTick(entry + 2 * SkillCastRules.StateSkillTickMs);
        Assert.That(stamina.Current, Is.EqualTo(60));
        Assert.That(test.Session.Player.ActiveSkills.StateSkill, Is.Not.Null);
    }

    // The same for a skill of a main type with no data state (a played client's skill): the tick compares the player's
    // state with the main type's (SkillCastRules.ExpectedState). Before, it compared the data state (none), so the
    // first tick cancelled the skill and took nothing.
    [Test]
    public void AHeldMainTypeState_PaysEverySecond() {
        Stat stamina = BeginEpState(ep: 20, current: 120, mainType: 13);
        long entry = test.Session.Field!.FieldTick;
        Assert.That(Send(ActorState.Climb), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(100));
        StateTick(entry + SkillCastRules.StateSkillTickMs);
        Assert.That(stamina.Current, Is.EqualTo(80));
        Assert.That(test.Session.Player.ActiveSkills.StateSkill?.CastUid, Is.EqualTo(5));
        test.Session.Player.State = ActorState.Idle;
        StateTick(entry + 2 * SkillCastRules.StateSkillTickMs);
        Assert.That(stamina.Current, Is.EqualTo(80), "out of its state: nothing taken");
        Assert.That(test.Session.Player.ActiveSkills.StateSkill, Is.Null, "and it ends");
    }

    // A tick that finds less than the level's ep ends the state, takes nothing and cancels the cast (the client's check
    // of the same EP ends it too). No refill comes between the two, here or on the field (FORK.md).
    [Test]
    public void AHeldEpStateTickWithTooLittleEp_EndsTheStateAndTakesNothing() {
        Stat stamina = BeginEpState(ep: 20, current: 39);
        long entry = test.Session.Field!.FieldTick;
        Assert.That(Send(ActorState.Climb), Is.True);
        Assert.That(stamina.Current, Is.EqualTo(19));
        test.TakeSent();
        StateTick(entry + SkillCastRules.StateSkillTickMs);
        Assert.That(stamina.Current, Is.EqualTo(19));
        Assert.That(test.Session.Player.ActiveSkills.StateSkill, Is.Null);
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.SkillCancel));
    }
}
