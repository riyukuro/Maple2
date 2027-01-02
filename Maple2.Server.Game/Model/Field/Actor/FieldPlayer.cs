using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Model.Validators;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.Scheduler;
using System.Numerics;

namespace Maple2.Server.Game.Model;

public class FieldPlayer : Actor<Player> {
    public readonly GameSession Session;
    // The put-down liftables this player's map load brought (FieldManager.CubesToLoad), until it stands in the field.
    public List<FieldLiftable>? LoadedLifts;

    // The last portal that asks first (FieldPortal.AsksFirst) whose box held the player on this field; 0 for none.
    public int AskedPortalId;
    // A portal use that came while the last state sync had the player out of the portal's box (MoveFieldHandler): the
    // client sends the use once, as soon as its own position is in the box, and its syncs can trail it by up to a second
    // (a ladder climb makes a sync record once a second). The next sync that has the player in the box uses the portal.
    public PortalUseHold? HeldPortalUse;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => Session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    // The client marks a state sync with the cell of a fall return cube only while it stands on that cube (not in a fall);
    // every other sync carries int.MaxValue there (MyPC state sync, mypc.cpp). So this is the last fall return cube stood on.
    public Vector3 LastGroundPosition;
    // The player was sent back to LastGroundPosition and has not stood on a fall return cube since: the point is not used
    // for a second return (its floor can be gone, a trigger hides it). Cleared by the next marked sync.
    public bool LastGroundSpent;
    // Sent back to LastGroundPosition and not yet seen inside the bounding box: a sync still out of the box is from
    // before the move, not a new fall.
    public bool FallReturnSent;
    // The positions the client synced in the last second, on foot and on a mount: one window, so that the first
    // positions of either are measured from the last ones of the other.
    public readonly MoveWindow Moves = new();
    public readonly ClimbWatch Climb = new(); // how much they rise
    public readonly MoveLog MoveLog = new();
    public readonly LogGate StunLog = new(); // its requests while stunned (PlayerControlRules)
    public readonly TrophyMoveBudget TrophyMoves = new(); // how much of the synced moves counts for movement trophies

    public override StatsManager Stats => Session.Stats;
    public override BuffManager Buffs => Session.Buffs;
    public override IPrism Shape => new Prism(new Circle(new Vector2(Position.X, Position.Y), 10), Position.Z, 100);
    private ActorState state;
    public ActorState State {
        get => state;
        set {
            if (state == value) return;
            state = value;
            Buffs.ClearOnState(value);
            RaiseFlag(PlayerObjectFlag.State);
            StateSyncTimeTracking = 0; // Reset time tracking on state change
        }
    }
    // A cast taken since the last state sync: its client is in the skill state already, and the sync that says so is
    // still to come.
    private volatile bool castSinceSync;
    // The last cast taken and the field tick its motion is over at (long.MaxValue when its length is not known), and the
    // cast whose motion the client played to its end.
    public long LastCastUid { get; private set; }
    private long motionEndTick = long.MaxValue;
    private long playedOutUid;
    public void CastTaken(long castUid = 0, long motionMs = 0) {
        LastCastUid = castUid;
        motionEndTick = motionMs > 0 ? Field.FieldTick + motionMs : long.MaxValue;
        castSinceSync = true;
    }
    // Whether the player still holds a region the cast placed that depends on its caster's state (FieldSkill,
    // dependOnCasterState).
    public bool HoldsRegion(long castUid) =>
        SkillCastRules.HoldsRegions(State, castSinceSync, castUid != 0 && castUid == playedOutUid, IsDead, Buffs.Stunned);
    // The last state sync, for the hold of a lost connection (HeldPose).
    public StateSync? LastSync { get; private set; }
    // The actor the last state sync names for a hold or a grab (AiTargetState), else 0.
    public int StateActorId { get; private set; }
    private bool isDead;
    private long deadSinceTick; // when the player last died
    public override bool IsDead {
        get => isDead;
        protected set {
            if (Session.Field is null) return;
            if (value == isDead) return;
            isDead = value;
            RaiseFlag(PlayerObjectFlag.Dead);
            if (!isDead) {
                DeathState = DeathState.Alive;
            } else {
                deadSinceTick = Environment.TickCount64;
                if (Session.Field.Metadata.Property.OnlyDarkTomb) {
                    DeathState = DeathState.Metal;
                } else {
                    DeathState = PenaltyDarkens() ? DeathState.Metal : DeathState.FirstDeath;
                }
            }
        }
    }
    // The first tombstone: a death while no death penalty count runs (client PC::vfunc_137). Only that one takes the
    // pet's hits (Revival 3); a death inside the penalty time is the dark (metal) tombstone.
    private bool PenaltyDarkens() => TombstoneRules.PenaltyRuns(Session.Config.DeathCount, Session.Config.DeathPenaltyEndTick, Session.Field!.FieldTick);
    /// <summary>How long the player has been dead at <paramref name="tickCount"/> (0 while alive).</summary>
    public long DeadMs(long tickCount) => isDead ? tickCount - deadSinceTick : 0;

    public ActorSubState SubState { get; set; }
    // The proxy fields to send in the next update. They are raised on the session's thread (equips, level, job, moves)
    // and on the field's (state, death), and the field's update takes them all at once before it sends them, so a
    // flag raised while an update goes out waits for the next one instead of being cleared with it.
    private int flag;
    public PlayerObjectFlag Flag {
        get => (PlayerObjectFlag) Volatile.Read(ref flag);
        set => Volatile.Write(ref flag, (int) value);
    }
    public void RaiseFlag(PlayerObjectFlag value) => Interlocked.Or(ref flag, (int) value);
    private long flagTick;
    // Fields with autoRevivalType 1 or 2 and an autoRevivalTime: the client opens no revival dialog there
    // (MyPC::vfunc_137, mypc.cpp:1351), so the server revives the player when the time is over.
    private int autoReviveDelay;
    private long autoReviveTick;
    // The pending server revive stays in this field (a survival lobby death): no revival return map.
    private bool reviveInField;
    // The client makes a revived player invincible for UserRevivalInvincibleTick (CSceneStateGame::OnRevival,
    // scenestategame.cpp:7408) and a player back from a pocket realm for UserPortalInvincibleTick (InvincibleEffect,
    // scenestategame.cpp:4280). Monster damage is ours, so the server keeps the same window. The client ends it
    // only when the time is over (PC::FUN_1416615f0, pc.cpp:2612), not on a skill or an attack, so neither does
    // the server.
    private long invincibleUntil;
    private readonly HealthSyncClock healthSync = new();
    private long healthSyncTick; // the tick of the last Update

    private long battleTick;
    private long battleStartTick; // when InBattle last turned on
    private bool battleStanceDropped; // the client dropped its stance on its own since the last battle action
    // The party buffs follow the party members in the field; checked once a second.
    private const int PartyBuffIntervalMs = 1000;
    private long partyBuffTick;
    // At home rest exp grows every RestExpRules.TickMs, the first time one tick after entering; in a major city too
    // while a type 12 special effect is held (RestsIn).
    private long restExpTick;

    // Whether rest exp grows in a map: at home, or in a major city with a type 12 effect (SpecialEffectRules.RestCities).
    internal static bool RestsIn(int mapId, BuffManager buffs) {
        return mapId == Constant.DefaultHomeMapId
               || SpecialEffectRules.RestCity(mapId) && buffs.TakeSpecialEffects(SpecialEffectRules.Rest).Count > 0;
    }

    // The emotion skill of the last state sync (0: none), the tick its time was last counted at and the time not
    // counted yet (see TrophyTimeRules).
    private int emotionSkillId;
    private long emotionTick;
    private long emotionMs;
    private bool inBattle;

    // Key: Attribute, Value: RegenAttribute, RegenInterval
    private readonly Dictionary<BasicAttribute, Tuple<BasicAttribute, BasicAttribute>> regenStats;
    private readonly RegenClock regenClock = new();

    private readonly Dictionary<ActorState, float> stateSyncDistanceTracking;
    private long StateSyncTimeTracking { get; set; }
    private long StateSyncTrackingTick { get; set; }
    // Time since the client last synced its position.
    public long SinceStateSync => Field.FieldTick - StateSyncTrackingTick;

    private long LastCurrentBlockUpdateTick { get; set; }

    public FieldEntity? StandingOnBlock { get; set; }

    public Tombstone? Tombstone { get; set; }
    // The tick of the last spirit and stamina orb this player's hits dropped (NpcHitRewardRules). Hits land from the
    // session thread and the field thread: longs read and written with Interlocked; a race can at worst drop one orb early.
    public long SpiritOrbTick;
    public long StaminaOrbTick;
    // Pk field kills since this player's last death in the field (FieldManager.PkKill's streak notices).
    public int PkStreak { get; set; }

    public DeathState DeathState {
        get => Value.Character.DeathState;
        set {
            if (value != Value.Character.DeathState) {
                Session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
                    AccountId = Session.AccountId,
                    CharacterId = Session.CharacterId,
                    DeathState = (int) value,
                    Async = true,
                });
            }
            Value.Character.DeathState = value;
        }
    }

    #region DebugFlags
    private bool debugAi = false;
    public bool DebugSkills = false;
    // GM toggles (chat commands of the client's GM hotkeys); cleared when the account stops being a GM.
    // Kept on the session: a field entry makes a new FieldPlayer and the toggle has to stay on.
    public bool InvisibleFromNpc {
        get => Session.GmInvisibleFromNpc;
        set => Session.GmInvisibleFromNpc = value;
    }
    public bool DeathPower {
        get => Session.GmDeathPower;
        set => Session.GmDeathPower = value;
    }
    #endregion

    public int TagId = 1;
    public AdminPermissions AdminPermissions {
        get => Value.Account.AdminPermissions;
        set => Value.Account.AdminPermissions = value;
    }

    private readonly EventQueue scheduler;

    public FieldPlayer(GameSession session, Player player) : base(session.Field!, player.ObjectId, player, session.NpcMetadata) {
        Session = session;
        Animation = Session.Animation;

        regenStats = new Dictionary<BasicAttribute, Tuple<BasicAttribute, BasicAttribute>>();

        stateSyncDistanceTracking = new Dictionary<ActorState, float>();
        StateSyncTimeTracking = 0;
        StateSyncTrackingTick = Environment.TickCount64;

        scheduler = new EventQueue(Logger);
        scheduler.ScheduleRepeated(() => {
            session.ConditionUpdate(ConditionType.stay_map, codeLong: session.Field!.MapId);
        }, TimeSpan.FromSeconds(60), skipFirst: true);
        scheduler.Start();
    }

    protected override void Dispose(bool disposing) {
        scheduler.Stop();
    }

    public static implicit operator Player(FieldPlayer fieldPlayer) => fieldPlayer.Value;

    public bool InBattle {
        get => inBattle;
        set {
            if (value != inBattle) {
                inBattle = value;
                if (value) {
                    // The broadcast below gives the client its stance back (CSceneStateGame::OnUserBattle).
                    battleStartTick = Environment.TickCount64;
                    battleStanceDropped = false;
                }
                Session.Field?.Broadcast(SkillPacket.InBattle(this));
            }

            // A battle action with InBattle already on sends nothing, so a stance the client dropped stays dropped
            // (a cube liftup, a hit): only a battle cast brings it back (BattleCastShowsStance).
            if (inBattle) {
                battleTick = Environment.TickCount64;
            }
        }
    }

    /// <summary>The client drops its battle stance on its own: an instrument play starts (stateplayinstrumentdata.cpp:244)
    /// or a sync enters an idle sub-state that drops it (BattleStanceRules.DropsStance).</summary>
    public void DropBattleStance() => battleStanceDropped = true;

    /// <summary>A cast of a battle skill: the client takes its stance at the cast's start (stateskill.cpp:432).</summary>
    public void BattleCastShowsStance() => battleStanceDropped = false;

    // Tests: as if the stance had turned on ms earlier.
    internal void BackdateBattleStart(long ms) => battleStartTick -= ms;

    /// <summary>The client shows the battle stance at <paramref name="tickCount"/> for sure (BattleStanceRules).</summary>
    public bool ShowsBattleStance(long tickCount) => BattleStanceRules.Refuses(inBattle, battleStanceDropped, tickCount - battleStartTick);

    public bool DebugAi {
        get => debugAi;
        set {
            if (value) {
                Field.BroadcastAiType(Session);
            }

            debugAi = value;
        }
    }

    // The party buffs (PartyBuff) at the level the party members in this field give; none outside a party, alone, or
    // in a PvP field (the exp and meso buff is removed in one). The returning-user party buff counts the same members.
    private void UpdatePartyBuffs() {
        int partyId = Session.Party.Id;
        MentorRole[] others = partyId == 0 || Field.Metadata.Property.Type == MapType.Pvp ? []
            : Field.Players.Values.Where(other => other != this && other.Session.Party.Id == partyId)
                .Select(other => other.Value.Character.MentorRole).ToArray();
        short level = PartyBuff.Level(others.Length);

        ConstantsTable constants = Session.ServerTableMetadata.ConstantsTable;
        foreach (int buffId in new[] { constants.partyBuffID0, constants.partyBuffID1 }) {
            if (buffId == 0) {
                continue;
            }
            short current = Buffs.EnumerateBuffs(buffId).Select(buff => buff.Level).DefaultIfEmpty((short) 0).Max();
            if (current == level) {
                continue;
            }
            if (current > 0) {
                Buffs.Remove(buffId, ObjectId);
            }
            if (level > 0) {
                Buffs.AddBuff(this, this, buffId, level, Field.FieldTick);
            }
        }

        // The returning-user party buff (PartyBuff.ReturnUser), also taken away once the season ends.
        int returnUserBuffId = constants.returnUserPartyBuffID0;
        if (returnUserBuffId != 0) {
            bool held = Buffs.EnumerateBuffs(returnUserBuffId).Count > 0;
            bool given = PartyBuff.ReturnUser(Value.Character.MentorRole, others) && Session.Mentoring.SeasonRuns;
            if (held && !given) {
                Buffs.Remove(returnUserBuffId, ObjectId);
            } else if (given && !held) {
                Buffs.AddBuff(this, this, returnUserBuffId, 1, Field.FieldTick);
            }
        }
    }

    // The tick of a dead player: a broken tombstone gets the player up, else the auto revive counts down.
    internal void UpdateDeath(long tickCount) {
        if (Tombstone == null) {
            return;
        }
        if (Tombstone.HitsRemaining == 0) {
            // The player gets up where it fell, or by the safe revive on a map that closes the revives in place.
            Revive(instant: RevivalRules.TombBreakRevivesInPlace(Field.Metadata.Property.NoRevivalHere));
            return;
        }
        if (autoReviveDelay > 0) {
            autoReviveTick = tickCount + autoReviveDelay;
            autoReviveDelay = 0;
        } else if (autoReviveTick != 0 && tickCount >= autoReviveTick) {
            Revive();
        }
    }

    // The raised proxy fields go to the field in one update, at most every 2 s.
    internal void SendFlag(long tickCount) {
        if (Flag == PlayerObjectFlag.None || tickCount <= flagTick) {
            return;
        }
        var raised = (PlayerObjectFlag) Interlocked.Exchange(ref flag, 0);
        Field.Broadcast(ProxyObjectPacket.UpdatePlayer(this, raised));
        flagTick = (long) (tickCount + TimeSpan.FromSeconds(2).TotalMilliseconds);
    }

    public override void Update(long tickCount) {
        base.Update(tickCount);
        UpdateHealthSync(tickCount);
        Session.GameEvent.Update(tickCount);
        Session.UpdateWindows(tickCount);
        Session.UpdateBlocks();
        scheduler.InvokeAll();

        SendFlag(tickCount);

        Session.ExpireMagicGuide(tickCount);

        UpdateTimeConditions();

        if (tickCount >= partyBuffTick) {
            partyBuffTick = tickCount + PartyBuffIntervalMs;
            UpdatePartyBuffs();
            Session.Stats.RefreshExpiry();
            // Chosen here: an expired recall's notice is closed on this once-a-second tick (the notify dialog's
            // own timing is not decompiled; the answer is refused once the end time has passed).
            Session.CloseExpiredRecalls(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Session.UgcMarket.ExpireDue(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        if (Field.MapId == Constant.DefaultHomeMapId || SpecialEffectRules.RestCity(Field.MapId)) {
            if (restExpTick == 0) {
                restExpTick = tickCount + RestExpRules.TickMs;
            } else if (tickCount >= restExpTick) {
                restExpTick = tickCount + RestExpRules.TickMs;
                if (RestsIn(Field.MapId, Buffs)) {
                    Session.Exp.TickRestExp();
                }
            }
        }

        if (IsDead) {
            UpdateDeath(tickCount);
            return;
        }

        if (InBattle && tickCount - battleTick > Constants.UserBattleDurationTick) {
            InBattle = false;
        }

        UpdateStateSkill();

        if (IsDead) {
            return;
        }
        // Loops through each registered regen stat and applies regen
        var statsToRemove = new List<BasicAttribute>();
        foreach (BasicAttribute attribute in regenStats.Keys) {
            Stat stat = Stats.Values[attribute];
            Stat regen = Stats.Values[regenStats[attribute].Item1];
            Stat interval = Stats.Values[regenStats[attribute].Item2];

            if (stat.Current >= stat.Total) {
                // Removes stat from regen stats so it won't be listened for
                statsToRemove.Add(attribute);
                continue;
            }

            if (regenClock.TryTick(attribute, tickCount, interval.Current)) {
                switch (attribute) {
                    case BasicAttribute.Health:
                        RecoverHp((int) regen.Total);
                        continue;
                    case BasicAttribute.Spirit:
                        SendDpsNaturalRecovery(attribute, RecoverSp((int) regen.Total));
                        continue;
                    case BasicAttribute.Stamina:
                        SendDpsNaturalRecovery(attribute, RecoverStamina((int) regen.Total));
                        continue;
                }
                Session.Send(StatsPacket.Update(this, attribute));
            }
        }
        foreach (BasicAttribute attribute in statsToRemove) {
            regenStats.Remove(attribute);
        }
        CheckRegen();
        return;

        void UpdateStateSkill() {
            SkillRecord? stateSkill = ActiveSkills.StateSkill;
            if (stateSkill == null) {
                return;
            }

            if (stateSkill.StateNextTick > tickCount) {
                return;
            }

            // The state of the skill is its main type's when it has one (a played client's skill has no data state).
            if (SkillCastRules.ExpectedState(stateSkill.Metadata.Property.MainType, stateSkill.Metadata.Property.State) != State) {
                Field.Broadcast(SkillPacket.Cancel(stateSkill));
                ActiveSkills.StateSkill = null;
                return;
            }

            stateSkill.StateNextTick = SkillCastRules.NextStateTick(tickCount);
            if (!SkillCastConsume(stateSkill)) {
                ActiveSkills.StateSkill = null;
                Field.Broadcast(SkillPacket.Cancel(stateSkill));
            }
        }
    }

    // Play time counts once a minute for the whole session, across maps. Emotion time counts while the last state
    // sync holds the player in an emotion (sitting sends no further change), by the emotion's name.
    private void UpdateTimeConditions() {
        long now = Environment.TickCount64;
        int minutes = TrophyTimeRules.PlayMinutes(ref Session.PlayTimeTick, now);
        if (minutes > 0) {
            Session.ConditionUpdate(ConditionType.playtime, counter: minutes);
        }

        if (emotionSkillId == 0) {
            return;
        }
        long elapsed = now - emotionTick;
        emotionTick = now;
        int seconds = TrophyTimeRules.EmotionSeconds(ref emotionMs, elapsed);
        if (seconds > 0 && Field.SkillMetadata.TryGet(emotionSkillId, 1, out SkillMetadata? emote) && !string.IsNullOrEmpty(emote.Property.Emotion)) {
            Session.ConditionUpdate(ConditionType.emotiontime, counter: seconds, codeString: emote.Property.Emotion);
        }
    }

    // stay_cube is a time condition (the client groups it with playtime, stay_map and survive_cube): one second on
    // a cube, in any state. The code is the map, the target the cube's material (grass, snow, glass in the quests).
    internal static void ReportStayCube(GameSession session, FieldEntity? block) {
        MapAttribute? attribute = block switch {
            FieldMeshColliderEntity mesh => mesh.MapAttribute,
            FieldBoxColliderEntity { IsFluid: false } box => box.MapAttribute,
            _ => null,
        };
        if (attribute == null || session.Field == null) {
            return;
        }
        session.ConditionUpdate(ConditionType.stay_cube, codeLong: session.Field.MapId, targetString: attribute.Value.ToString());
    }

    // survive_cube is the same kind of time condition: one second alive in a liquid, with the map as the code and the
    // liquid as the target (trophy 22210016: 60 in lava). Lava is a fluid cube, which stay_cube skips. Chosen here: the
    // liquids are those of the player's cell and of the cell under the feet, so standing in shallow lava counts as well
    // as swimming in it; a death adds nothing but does not reset the sum. A liquid in both cells counts once.
    internal static void ReportSurviveCube(GameSession session, bool dead, IEnumerable<LiquidType> liquids) {
        if (dead || session.Field == null) {
            return;
        }
        foreach (LiquidType liquid in liquids.Distinct()) {
            if (liquid != LiquidType.none) {
                session.ConditionUpdate(ConditionType.survive_cube, codeLong: session.Field.MapId, targetString: liquid.ToString());
            }
        }
    }

    // maxPerSecond: the farthest the fastest honest move goes in a second (TrophyMoveBudget); a ride's from RideSync.
    public void OnStateSync(StateSync stateSync, float maxPerSecond = MoveRules.MaxDistance) {
        LastSync = stateSync;
        int syncEmotion = TrophyTimeRules.EmotionSkillId(stateSync);
        if (syncEmotion != emotionSkillId) {
            emotionSkillId = syncEmotion;
            emotionTick = Environment.TickCount64;
            emotionMs = 0;
        }

        if (Position != stateSync.Position) {
            RaiseFlag(PlayerObjectFlag.Position);
        }

        float syncDistance = Vector3.Distance(Position, stateSync.Position); // distance between old player position and new state sync position
        long syncTick = Field.FieldTick - StateSyncTrackingTick; // time elapsed since last state sync
        StateSyncTrackingTick = Field.FieldTick;
        float countedDistance = TrophyMoves.Take(syncDistance, Environment.TickCount64,
            stateSync.State == ActorState.Fall ? maxPerSecond * TrophyMoveBudget.FallFactor : maxPerSecond);

        Position = stateSync.Position;
        Rotation = new Vector3(0, 0, stateSync.Rotation / 10f);

        if (stateSync.State != ActorState.PcSkill && (State == ActorState.PcSkill || castSinceSync)
            && SkillCastRules.PlayedOut(Field.FieldTick, motionEndTick)) {
            playedOutUid = LastCastUid;
        }
        State = stateSync.State;
        SubState = stateSync.SubState;
        castSinceSync = false;
        if (BattleStanceRules.DropsStance(State, SubState)) {
            DropBattleStance();
        }
        StateActorId = AiTargetState.ActorOf(stateSync);

        // The client's owner stands on the ground (not in a fall or a jump): a pet summoned on the field entry goes there.
        if (stateSync.State is ActorState.Idle or ActorState.Walk or ActorState.Land) {
            Session.Pet?.OwnerLanded(stateSync.Position);
        }

        if (stateSync.SyncNumber != int.MaxValue) {
            LastGroundPosition = stateSync.Position;
            LastGroundSpent = false;
        }

        LastCurrentBlockUpdateTick += syncTick;
        if (LastCurrentBlockUpdateTick >= 1000) { // 1 second
            LastCurrentBlockUpdateTick = 0;
            Session.Field?.AccelerationStructure?.FindBlockUnderPlayer(Position, entity => {
                StandingOnBlock = entity;
                ReportStayCube(Session, entity);
            });
            if (Session.Field?.AccelerationStructure is { HasFluids: true } fluids) {
                var liquids = new HashSet<LiquidType>();
                fluids.QueryFluidsAt(Position, fluid => liquids.Add(fluid.LiquidType));
                ReportSurviveCube(Session, IsDead, liquids);
            }
        }

        // Condition updates
        // Distance conditions count one for each 100 game units (TrophyMoveRules), time conditions one for each second.
        switch (stateSync.State) {
            case ActorState.Fall:
                if (UpdateStateSyncTracking() is int fallCounts and > 0) {
                    Session.ConditionUpdate(ConditionType.fall, fallCounts, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.SwimDash:
            case ActorState.Swim:
                if (UpdateStateSyncTracking() is int swimCounts and > 0) {
                    Session.ConditionUpdate(ConditionType.swim, swimCounts, codeLong: Value.Character.MapId);
                }

                if (UpdateStateSyncTimeTracking()) {
                    // The rows name the map as the code (10003442: code 02000554) or as the target (50001583).
                    Session.ConditionUpdate(ConditionType.swimtime, targetLong: Value.Character.MapId, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.Walk:
                if (UpdateStateSyncTracking() is int runCounts and > 0) {
                    Session.ConditionUpdate(ConditionType.run, runCounts, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.Crawl:
                if (UpdateStateSyncTracking() is int crawlCounts and > 0) {
                    Session.ConditionUpdate(ConditionType.crawl, crawlCounts, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.Glide:
                if (UpdateStateSyncTracking() is int glideCounts and > 0) {
                    // The rows name the map as the code (30000384: code 02000258) or as the target (60110230, the
                    // Mushking Royale maps, as laddertime 60110115 does).
                    Session.ConditionUpdate(ConditionType.glide, glideCounts, targetLong: Value.Character.MapId, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.Climb:
                if (UpdateStateSyncTracking() is int climbCounts and > 0) {
                    Session.ConditionUpdate(ConditionType.climb, climbCounts, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.Rope:
                if (UpdateStateSyncTimeTracking()) {
                    Session.ConditionUpdate(ConditionType.ropetime, targetLong: Value.Character.MapId);
                }
                break;
            case ActorState.Ladder:
                if (UpdateStateSyncTimeTracking()) {
                    Session.ConditionUpdate(ConditionType.laddertime, targetLong: Value.Character.MapId);
                }
                break;
            case ActorState.Hold:
                if (UpdateStateSyncTimeTracking()) {
                    // The row with a code names the map as the code (21300021: code 65000003).
                    Session.ConditionUpdate(ConditionType.holdtime, targetLong: Value.Character.MapId, codeLong: Value.Character.MapId);
                }
                break;
            case ActorState.Ride:
                if (UpdateStateSyncTracking() is int ridingCounts and > 0) {
                    Session.ConditionUpdate(ConditionType.riding, ridingCounts, codeLong: Value.Character.MapId);
                }
                break;
                // TODO: Any more condition states?
        }

        Field.EnsurePlayerPosition(this);
        UseHeldPortal();
        return;

        bool UpdateStateSyncTimeTracking() {
            StateSyncTimeTracking += syncTick;
            if (StateSyncTimeTracking >= 1000) {
                StateSyncTimeTracking = 0;
                return true;
            }
            return false;
        }

        int UpdateStateSyncTracking() {
            stateSyncDistanceTracking.TryGetValue(state, out float totalDistance);
            int counts = TrophyMoveRules.Counts(ref totalDistance, countedDistance);
            stateSyncDistanceTracking[state] = totalDistance;
            return counts;
        }
    }

    // The held portal use goes when a sync has the player in the box, on the field it was sent on and within
    // PortalUseHold.WindowMs of it; it is used once, and a later sync out of the box keeps it waiting.
    private void UseHeldPortal() {
        if (HeldPortalUse is not { } held) return;
        if (held.Field != Field || Field.FieldTick - held.Tick > PortalUseHold.WindowMs) {
            HeldPortalUse = null;
            return;
        }
        if (!Field.TryGetPortal(held.PortalId, out FieldPortal? portal)) {
            HeldPortalUse = null;
            return;
        }
        if (IsDead || !portal.Reaches(this)) return;
        HeldPortalUse = null;
        Field.UsePortal(Session, held.PortalId, held.Code);
    }

    // A dead player takes no hits, nor does one inside the window after a revival.
    // Each field tick: the clock of the hit health follows the tick, and a held health that is due goes.
    public void UpdateHealthSync(long tickCount) {
        healthSyncTick = tickCount;
        if (healthSync.Due(tickCount)) {
            SendHealth();
        }
    }

    // On leaving the field: a held hit health goes now, as this actor's Update does not run again (the next field
    // makes a new actor with a new clock).
    public void FlushHealth() {
        if (healthSync.Flush(healthSyncTick)) {
            SendHealth();
        }
    }

    public static bool TakesDamage(bool isDead, long tick, long invincibleUntil) => !isDead && tick >= invincibleUntil;

    // A new window never shortens one that is still running.
    public static long InvincibleUntil(long current, long tick, int window) => Math.Max(current, tick + window);

    // An arrival from a pocket realm (GameSession.InvincibleArrival): the client shows the invincible effect for
    // UserPortalInvincibleTick from the packet on.
    public void PortalInvincible() {
        invincibleUntil = InvincibleUntil(invincibleUntil, Field.FieldTick, Session.ServerTableMetadata.ConstantsTable.UserPortalInvincibleTick);
        Session.Send(PortalPacket.InvincibleEffect());
    }

    public override void ApplyDamage(IActor caster, DamageRecord damage, SkillMetadataAttack attack) {
        // Hide and Seek: a seeker's hit lands on the hider's object, never on the player (HideAndSeekField.Hit).
        if (caster is FieldPlayer seeker && Field.HideAndSeek?.Hit(seeker, this, damage, attack) == true) {
            return;
        }
        if (!TakesDamage(IsDead, Field.FieldTick, invincibleUntil)) {
            if (caster is FieldPlayer && Field.RankDuel != null) {
                Logger.Information("Rank duel hit on {Target} by {Caster}, skill {SkillId}: not taken (dead {Dead}, invincible {Ms} ms more)",
                    Value.Character.Name, ((FieldPlayer) caster).Value.Character.Name, damage.SkillId, IsDead, invincibleUntil - Field.FieldTick);
            }
            return;
        }
        long healthBefore = Stats.Values[BasicAttribute.Health].Current;
        base.ApplyDamage(caster, damage, attack);
        // The client moves the player by the hit's push (PC::vfunc_107), whatever it does with it: known to the move check.
        if (SuperArmorRules.PushOn(attack.Damage.Push, Field.Metadata.Property.Type) is { } push) {
            float toHitPoint = Vector3.Distance(Position, damage.Position);
            Moves.Allow(MoveRules.PushDistance(push.Type, push.Distance, toHitPoint), Environment.TickCount64, (long) (push.Duration * 1000));
        }
        // One line per hit between rank duelists: what each hit did (the damage type shows a miss, a block or an
        // invincible hit) and the health it took.
        if (caster is FieldPlayer duelist && Field.RankDuel != null && damage.Targets.TryGetValue(ObjectId, out DamageRecordTarget? hit)) {
            Logger.Information("Rank duel hit on {Target} by {Caster}, skill {SkillId}: {Hits}, health {Before} -> {After}",
                Value.Character.Name, duelist.Value.Character.Name, damage.SkillId,
                string.Join(",", hit.Damage.Select(entry => $"{entry.Type}:{entry.Amount}")), healthBefore, Stats.Values[BasicAttribute.Health].Current);
        }
        Ride? ride = Session.Ride?.Ride;
        if (ride != null && RideShare.DismountsOnHit(attack.UnrideOnHit, ride.Metadata.Basic.Type, ride.OwnerId == ObjectId,
                Stats.Values[BasicAttribute.Health].Current < healthBefore)) {
            Session.Ride.Dismount(RideOffType.UnRideSkill);
        }
        // A hit that takes health makes the player let go of the object weapon it holds, unless the attack keeps it
        // (releaseObjectWeaponOnHit 0, as on most npc attacks). The client drops it only on its own states (death, a
        // mount, a glide), so the drop goes to the field as the drop request's answer does.
        if (Session.HeldLiftup != null && !attack.KeepObjectWeaponOnHit && Stats.Values[BasicAttribute.Health].Current < healthBefore) {
            Session.HeldLiftup = null;
            Field.Broadcast(CubePacket.LiftupDrop(this));
        }
        if (Stats.Values[BasicAttribute.Health].Current != healthBefore) {
            // The health a hit takes goes to the world like any other health change, so the party frames of
            // members in other fields follow it (only heals, regen and non-skill damage were sent). Hits in a
            // fight are many: the first goes at once, the rest are held and the latest health goes from Update
            // when the interval ends; the hit that takes the last health goes at once.
            if (healthSync.Changed(healthSyncTick, force: Stats.Values[BasicAttribute.Health].Current <= 0)) {
                SendHealth();
            }
        }
        // A hit between players in a PvP zone grows the attacker's damage row.
        if (caster is FieldPlayer survivor && Field.Survival != null) {
            Field.Survival.Damage(survivor, this, damage.SkillMetadata.Id);
        }
        // A hit that takes health between rank duelists, for the kill credit.
        if (caster is FieldPlayer rankDuelist && Field.RankDuel != null && healthBefore > Stats.Values[BasicAttribute.Health].Current) {
            Field.RankDuel.Damage(rankDuelist, this);
        }
        if (caster is FieldPlayer attacker && Field.PvpZone != null) {
            long taken = healthBefore - Stats.Values[BasicAttribute.Health].Current;
            if (taken > 0) {
                Field.PvpZone.Damage(attacker, this, taken);
            }
        }
        PkKilledBy(caster, healthBefore);
        if (caster is not FieldPlayer) {
            // Boom Boom Ocean: a hit by a skill the game scores (the field's projectiles), when it lands.
            if (damage.Targets.TryGetValue(ObjectId, out DamageRecordTarget? hitRecord)
                && BoomBoomOceanGame.HitLands(hitRecord.Damage.Select(hit => hit.Type))) {
                Field.BoomBoomOceanScored(this, damage.SkillMetadata.Id, KilledByHit(healthBefore, Stats.Values[BasicAttribute.Health].Current));
            }
            // A hit by a monster's or the map's skill counts for skill_damage_npc with the skill id as the code
            // (70400009 "Get attacked by a seedling at the Maple Arcade" 49230005, 21233002 "Get trapped in the
            // $npc:23000018$'s water prison" 99999981).
            Session.ConditionUpdate(ConditionType.skill_damage_npc, codeLong: damage.SkillMetadata.Id);
            // The hit that takes the last health also counts for skill_die with the same code (21233007 "Deadly
            // Whirlwind" 70000500, 21233011 "Spinning Laser" 50100394/50100405/50100406).
            if (KilledByHit(healthBefore, Stats.Values[BasicAttribute.Health].Current)) {
                Session.ConditionUpdate(ConditionType.skill_die, codeLong: damage.SkillMetadata.Id);
            }
        }
    }

    private void SendHealth() {
        Session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
            AccountId = Session.AccountId,
            CharacterId = Session.CharacterId,
            Health = new HealthUpdate {
                CurrentHp = Stats.Values[BasicAttribute.Health].Current,
                TotalHp = Stats.Values[BasicAttribute.Health].Total,
            },
            Async = true,
        });
    }

    // The hit or dot tick of another player that takes the last health on a pk field (FieldManager.PkKill). A dot's
    // last tick (Buff.ApplyDotDamage) counts as its caster's kill like a hit: Chosen here, no source says otherwise.
    public void PkKilledBy(IActor caster, long healthBefore) {
        if (caster is FieldPlayer pker && KilledByHit(healthBefore, Stats.Values[BasicAttribute.Health].Current)) {
            Field.PkKill(pker, this);
        }
    }

    // A hit kills when it takes a living player's health to 0; a later hit in the same tick finds no health left.
    public static bool KilledByHit(long healthBefore, long healthAfter) => healthBefore > 0 && healthAfter <= 0;

    protected override void OnDeath() {
        if (Session.Field is null) return;
        Session.Field.DesignLab?.PlayerDied(this);
        Field.Broadcast(SetCraftModePacket.Stop(ObjectId));

        Session.HeldCube = null;
        // A magic guide's fire (GameSession.EndMagicGuide) is not placed after its owner's death.
        Session.DropMagicGuideFire();
        InBattle = false;
        PkStreak = 0;
        // The hits a tombstone takes grow with deaths in a row (each within timeResetDead of the one before),
        // not with the death penalty count: KMS2 gives 5, 10, 15 to a character below the penalty level.
        Tombstone = new Tombstone(this, DeathStreaks.Count(Value.Character.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Constants.timeResetDead));
        if (RideShare.DismountsOnDeath(Session.Ride.RideType)) {
            Session.Ride.Dismount(RideOffType.Dead);
        }
        bool darkTomb = Session.Field.Metadata.Property.OnlyDarkTomb || PenaltyDarkens();
        Field.Broadcast(DeadUserPacket.Dead(ObjectId, darkTomb));

        Buffs.OnDeath();
        if (Field is DungeonFieldManager dungeonField) {
            dungeonField.CountMissions(this, mission => mission.AddDeath());
        }
        // A duelist who dies in the rank duel's fight loses it; a PvP zone counts the death and the kill.
        Field.RankDuel?.Death(this);
        Field.PvpZone?.Death(this);
        // Read before the game counts the fall: the fall that ends the match is still one in the running game.
        bool inRunningGame = Field.Survival?.InRunningGame(Value.Character.Id) == true;
        Field.Survival?.Death(this);
        // Spring Farm and Boom Boom Ocean: a death takes one of the game's lives.
        Field.SpringFarmDied();
        Field.BoomBoomOceanDied(this);

        // A survival map's lobby death: revived here at the next update, at this field's spawn (Revive below).
        reviveInField = MapleSurvivalRules.ServerRevives(Session.Field.Metadata.Property.Type, Session.Field.Metadata.XBlock, inRunningGame);
        if (reviveInField) {
            autoReviveDelay = 1;
            autoReviveTick = 0;
            return;
        }
        int autoReviveMs = AutoReviveDelayMs(Session.Field.Metadata.Property);
        if (autoReviveMs > 0) {
            autoReviveDelay = autoReviveMs;
            autoReviveTick = 0;
            if (Session.Field.Metadata.Property.AutoRevivalType == AutoReviveType.Countdown) {
                Session.Send(AutoRevivePacket.Countdown(autoReviveMs));
            }
        }
    }

    // The field xml's autoRevivalTime is in seconds: the client only tests it for > 0 (CFieldData::HasAutoRevivalType1/2,
    // fielddata.cpp:827), and the field data holds only 1, 3, 8, 9 and 20. The packet's int is in milliseconds: the
    // countdown dialog adds it to the tick count and shows it divided by 1000 (uiautorevivecountdowndialog.cpp:78).
    public static int AutoReviveDelayMs(MapMetadataProperty property) {
        if (property.AutoRevivalType == AutoReviveType.None || property.AutoRevivalTime <= 0) {
            return 0;
        }
        return property.AutoRevivalTime * 1000;
    }

    private void RestoreLastingBuffs() {
        Session.Config.Skill.UpdatePassiveBuffs();
        Buffs.LoadFieldBuffs();
        Session.Stats.Refresh();
    }

    /// <summary>
    /// Revives the player from death state.
    /// </summary>
    /// <param name="instant">If true, performs an instant revival without moving to spawn point.</param>
    /// <param name="requested">The player asked for it (a new sync number follows RevivalConfirm); false for a revive the server makes.</param>
    public bool Revive(bool instant = false, bool requested = true) {
        // Check if player can be revived
        if (!IsDead || Tombstone == null) {
            return false;
        }

        autoReviveDelay = 0;
        autoReviveTick = 0;
        bool inField = reviveInField;
        reviveInField = false;

        IsDead = false;
        // The original server's order: RevivalCount (a paid revive), RevivalConfirm (every revive), the stats, Revival, then Tombstone.
        if (instant) {
            Session.Send(RevivalPacket.RevivalCount(Session.Config.InstantReviveCount));
        }
        Session.Config.ConfirmRevival(Field.Metadata.Property.DeathPenalty && !Field.NoRewards ? Field.FieldTick + Constants.UserRevivalPaneltyTick : 0);
        if (requested) {
            Session.SendSyncNumber();
        }
        // OnDeath took every buff without keepOnDeath, the lasting ones too: passive skills, gear and set
        // effects, character abilities, prestige, lapenshards, premium club, guild and insignia. A field entry
        // gives them again; a revive must too, or the player keeps the lower stats (a character ability's +31 HP)
        // until the next map. Before the HP fill, so the player comes back at the full total.
        if (RevivalRules.RestoresLastingBuffs(instant, Field.Metadata.Property.RevivalReturnId, Field.Metadata.Id)) {
            RestoreLastingBuffs();
        }
        Field.PvpZone?.Revived(this);
        RecoverHp((int) Stats.Values[BasicAttribute.Health].Total);

        // Handle revival return to different map
        // When the return field cannot be entered (a GM-only or missing map, a field that failed to load), the player
        // has the move error and comes back here: before, the revive stopped with the player alive on the server and
        // no revive packet, the client still showing the death.
        bool conditionUpdated = false;
        if (!instant && !inField && Field.Metadata.Property.RevivalReturnId != 0 && Field.Metadata.Property.RevivalReturnId != Field.Metadata.Id) {
            // The tombstone goes away on the field the player leaves.
            Session.ConditionUpdate(ConditionType.revival);
            conditionUpdated = true;
            Tombstone.Clear();
            bool prepared = Session.PrepareField(Field.Metadata.Property.RevivalReturnId);
            Session.SendFieldEnter(prepared);
            if (RevivalRules.LeftForTheReturnField(prepared, Session.FieldChangeMigrated)) {
                return true;
            }
            RestoreLastingBuffs();
            RecoverHp((int) Stats.Values[BasicAttribute.Health].Total);
        }

        // Send revival packets
        Session.Send(StatsPacket.Init(this));
        Field.Broadcast(RevivalPacket.Revive(ObjectId));
        Tombstone.Clear();
        invincibleUntil = Field.FieldTick + Session.ServerTableMetadata.ConstantsTable.UserRevivalInvincibleTick;
        // A participant of a running PvP zone comes back with the PvP revive buff and the PvP invincible time (the
        // server constants ModePvPReviveBuff and ModePvPInvincibleTime; chosen here: level 1, and the longer of the two
        // invincible times).
        if (Field.PvpZone?.IsParticipant(this) == true) {
            ConstantsTable pvpConstants = Session.ServerTableMetadata.ConstantsTable;
            invincibleUntil = InvincibleUntil(invincibleUntil, Field.FieldTick, pvpConstants.ModePvPInvincibleTime);
            if (pvpConstants.ModePvPReviveBuff > 0) {
                Buffs.AddBuff(this, this, pvpConstants.ModePvPReviveBuff, 1, Field.FieldTick);
            }
        }

        // Move to spawn point if not instant revival
        if (!instant) {
            // The enabled player spawns come first; only a map without one revives at its nearest safe zone.
            Ms2SafeZone? safeZone = SafeZoneRules.ReviveZone(Field.Entities?.SafeZones,
                Field.GetPlayerSpawns().Where(spawn => spawn.Enable).Select(spawn => spawn.Position), Position, Field.ValidPosition);
            if (safeZone != null) {
                MoveToPosition(safeZone.Position, safeZone.Rotation);
            } else if (Field.TryGetPlayerSpawn(-1, out FieldPlayerSpawnPoint? point)) {
                // Same placement as entering the field at a spawn point: 25 above it, and the packet
                // writer adds those 25. MoveToPosition drops the move without a word when the point
                // itself is not on the navigation mesh. The stored position follows what was sent, so
                // the server does not keep the player at the death spot until the next client sync.
                Session.Send(PortalPacket.MoveByPortal(this, point.Position, point.Rotation));
                Position = point.Position + new Vector3(0, 0, 25);
                Rotation = point.Rotation;
            } else {
                Logger.Debug("Revive of {CharacterId} in map {MapId}: no enabled player spawn point, not moved", Value.Character.Id, Field.MapId);
            }
        }

        if (!conditionUpdated) {
            Session.ConditionUpdate(ConditionType.revival);
        }
        Buffs.UpdateEnabled();
        CheckRegen();
        return true;
    }

    /// <summary>
    /// Adds health to player, and sends update packet.
    /// </summary>
    /// <param name="amount"></param>
    /// <returns>The health actually restored (after the maximum cap).</returns>
    public int RecoverHp(int amount) {
        if (amount <= 0) {
            return 0;
        }

        Stat stat = Stats.Values[BasicAttribute.Health];
        long before = stat.Current;
        if (stat.Current < stat.Total) {
            stat.Add(amount);
            Session.Send(StatsPacket.Update(this, BasicAttribute.Health));
        }

        healthSync.Sent(healthSyncTick);
        SendHealth();
        return (int) (stat.Current - before);
    }

    // The killing blow on an npc gives back the killer's item option lines HpOnKill, SpiritOnKill and StaminaOnKill
    // (special 13 to 15, killhprestore/killsprestore/killeprestore) as flat amounts, capped at the maximum. The client
    // computes none of it (it only shows the stats the server sends); chosen here: the last hitter only, and only while
    // alive. In the KR data only HpOnKill is on items: 7,151 random option lines of 1 to 15 health.
    // Each amount actually restored is shown with UiText (0x94), the client's recovery number for type 4/7/10. Chosen
    // here: the client does not say which events send it, so only this restore does (skill heals keep
    // SkillDamagePacket.Heal), and it goes to the killer's session only, not the field.
    public void RestoreOnKill() {
        if (IsDead) {
            return;
        }
        SendRecovered(BasicAttribute.Health, RecoverHp((int) Stats.Values[SpecialAttribute.HpOnKill].Total));
        SendRecovered(BasicAttribute.Spirit, RecoverSp((int) Stats.Values[SpecialAttribute.SpiritOnKill].Total));
        SendRecovered(BasicAttribute.Stamina, RecoverStamina((int) Stats.Values[SpecialAttribute.StaminaOnKill].Total));
    }

    private void SendRecovered(BasicAttribute attribute, int amount) {
        if (amount > 0) {
            Session.Send(UiTextPacket.Recover(ObjectId, attribute, amount));
        }
    }

    /// <summary>
    /// Consumes health and starts regen if not already started.
    /// </summary>
    /// <param name="amount"></param>
    public void ConsumeHp(int amount) {
        if (amount <= 0) {
            return;
        }

        Stat stat = Stats.Values[BasicAttribute.Health];
        stat.Add(-amount);
        DelayHpRegen();

        healthSync.Sent(healthSyncTick);
        SendHealth();
        // One health update to the field, the player too: the original server sends one per loss.
        Field.Broadcast(StatsPacket.Update(this, BasicAttribute.Health));
    }

    /// <summary>
    /// Adds spirit to player, and sends update packet.
    /// </summary>
    /// <param name="amount"></param>
    /// <returns>The spirit actually restored (after the maximum cap).</returns>
    public int RecoverSp(int amount) {
        if (amount <= 0) {
            return 0;
        }

        Stat stat = Stats.Values[BasicAttribute.Spirit];
        long before = stat.Current;
        if (stat.Current < stat.Total) {
            stat.Add(amount);
            Session.Send(StatsPacket.Update(this, BasicAttribute.Spirit));
        }
        return (int) (stat.Current - before);
    }

    /// <summary>
    /// Consumes spirit and starts regen if not already started.
    /// </summary>
    /// <param name="amount"></param>
    public void ConsumeSp(int amount) {
        if (amount <= 0) {
            return;
        }

        Stats.Values[BasicAttribute.Spirit].Add(-amount);
        // Spirit goes to the player alone: the original server sends other players no spirit or stamina.
        Session.Send(StatsPacket.Update(this, BasicAttribute.Spirit));
    }

    /// <summary>
    /// Adds stamina to player, and sends update packet.
    /// </summary>
    /// <param name="amount"></param>
    /// <returns>The stamina actually restored (after the maximum cap).</returns>
    public int RecoverStamina(int amount) {
        if (amount <= 0) {
            return 0;
        }

        Stat stat = Stats.Values[BasicAttribute.Stamina];
        long before = stat.Current;
        if (stat.Current < stat.Total) {
            Stats.Values[BasicAttribute.Stamina].Add(amount);
            Session.Send(StatsPacket.Update(this, BasicAttribute.Stamina));
        }
        return (int) (stat.Current - before);
    }

    /// <summary>
    /// Consumes stamina. The first refill comes RecoveryEPWaitTick plus one StaminaRegenInterval after the use, as
    /// the original server sends it (about 1.5 s). See <see cref="RegenClock"/>.
    /// </summary>
    /// <param name="amount">The amount</param>
    /// <param name="noRegen">If regen shouldn't be started</param>
    public void ConsumeStamina(int amount, bool noRegen = false) {
        if (amount <= 0) {
            return;
        }

        Stats.Values[BasicAttribute.Stamina].Add(-amount);
        DelayStaminaRegen();
        Session.Send(StatsPacket.Update(this, BasicAttribute.Stamina));
    }

    /// <summary>
    /// The player used stamina: the next stamina regen tick comes RecoveryEPWaitTick plus one StaminaRegenInterval
    /// later.
    /// </summary>
    public void DelayStaminaRegen() {
        if (!IsDead) {
            regenClock.Hit(BasicAttribute.Stamina, Field.FieldTick, Constants.RecoveryEPWaitTick);
        }
    }

    /// <summary>
    /// The player lost health (a skill hit, a DoT, a fall, a skill's HP cost): the next health regen tick comes
    /// RecoveryHPWaitTick plus one HpRegenInterval later. See <see cref="RegenClock"/>.
    /// </summary>
    public void DelayHpRegen() {
        if (!IsDead) {
            regenClock.Hit(BasicAttribute.Health, Field.FieldTick, Constants.RecoveryHPWaitTick);
        }
    }

    protected override void OnDamageReceived(IActor caster, long amount) {
        if (amount > 0) {
            DelayHpRegen();
        }
    }

    public void CheckRegen() {
        // Health
        Stat health = Stats.Values[BasicAttribute.Health];
        if (health.Current < health.Total && !regenStats.ContainsKey(BasicAttribute.Health)) {
            regenStats.Add(BasicAttribute.Health, new Tuple<BasicAttribute, BasicAttribute>(BasicAttribute.HpRegen, BasicAttribute.HpRegenInterval));
        }

        // Spirit
        Stat spirit = Stats.Values[BasicAttribute.Spirit];
        if (spirit.Current < spirit.Total && !regenStats.ContainsKey(BasicAttribute.Spirit)) {
            regenStats.Add(BasicAttribute.Spirit, new Tuple<BasicAttribute, BasicAttribute>(BasicAttribute.SpRegen, BasicAttribute.SpRegenInterval));
            // The spirit grid kept running while spirit was full (KMS2 ticks at full spirit too): the first refill after
            // a cost comes at its next tick, not at once. An Archer's tick (7 every 500 ms) is a Rapid Shot's whole cost.
            regenClock.Resume(BasicAttribute.Spirit, Field.FieldTick, Stats.Values[BasicAttribute.SpRegenInterval].Current);
        }

        // Stamina
        Stat stamina = Stats.Values[BasicAttribute.Stamina];
        if (stamina.Current < stamina.Total && !regenStats.ContainsKey(BasicAttribute.Stamina)) {
            regenStats.Add(BasicAttribute.Stamina, new Tuple<BasicAttribute, BasicAttribute>(BasicAttribute.StaminaRegen, BasicAttribute.StaminaRegenInterval));
        }
    }

    public override void KeyframeEvent(string keyName) { }

    // How far the player may go in MoveRules.WindowMs: on foot, or as fast as the mount it is on. A passenger goes at the
    // mount's speed too.
    public float MoveBound() {
        float foot = MoveRules.FootMaxDistance(Stats.Values[BasicAttribute.MovementSpeed].Total);
        return Session.Ride?.Ride is not { } ride ? foot : Math.Max(foot, RideSpeed.MaxDistance(ride.Metadata.Speed,
            Stats.Values[SpecialAttribute.RidingSpeed].Multiplier(), Stats.Values[SpecialAttribute.RidingRunSpeed].Multiplier()));
    }

    // The way the budget of the move check gets back in a second (MoveWindow): the player's in the state it synced, or the
    // mount's.
    public float MovePerSecond(StateSync sync) {
        float foot = MoveRules.FootPerSecond(sync.State, Stats.Values[BasicAttribute.MovementSpeed].Total, Stats.Values[SpecialAttribute.SwimSpeed].Multiplier());
        return Session.Ride?.Ride is not { } ride ? foot : Math.Max(foot, RideSpeed.MaxPerSecond(ride.Metadata.Speed,
            Stats.Values[SpecialAttribute.RidingSpeed].Multiplier(), Stats.Values[SpecialAttribute.RidingRunSpeed].Multiplier()));
    }

    // How often the server moved the player itself, or had it walk a path, on this field (NpcPlace).
    public int ServerMoves { get; private set; }

    // The server has the player walk with an npc of its own (FollowNpc): the client puts the player at the npc in each frame
    // (stateemotionidle.cpp:497) and names the state in its positions.
    public void ServerLeads(FieldNpc npc) {
        ServerMoves++;
        leader = npc;
    }

    private FieldNpc? leader;
    // The player the server had a fallen player of a survival game watch: its client keeps it there (stateobserver.cpp:475).
    public long Watches;

    // The actor the server has the player go with in this state.
    public IActor? Followed(ActorState state) => state switch {
        ActorState.TriggerFollowNpc => Field.LivingNpc(leader?.ObjectId ?? 0),
        ActorState.Observer when Watches != 0 && Field.TryGetPlayerById(Watches, out FieldPlayer? watched) => watched,
        _ => null,
    };

    // The server moves the player itself (PortalPacket.MoveByPortal): the moves it checks start again.
    public void ServerMoved(long now, Vector3? to = null) {
        ServerMoves++;
        Moves.ServerMoved(now, to);
        TrophyMoves.ServerMoved(now);
    }

    public void MoveToPosition(Vector3 position, Vector3 rotation) {
        if (!Field.ValidPosition(position)) {
            return;
        }

        PlaceAt(position, rotation);
    }

    public void MoveToPortal(FieldPortal portal) {
        if (!Field.ValidPosition(portal.Position)) {
            return;
        }

        PlaceAt(portal.Position, portal.Rotation);
    }

    // A server placement the map's navmesh does not cover (the home OX quiz stage has no polygon): no ValidPosition check.
    public void PlaceAt(Vector3 position, Vector3 rotation) {
        Session.Send(PortalPacket.MoveByPortal(this, position, rotation));
        PlacedByServer(position, rotation);
    }

    // The stored position follows what was sent (25 above the point, as the packet writer adds), so the server does
    // not keep the player at the old spot until the next client sync: a trigger box check right after a move (a
    // user_detected or a mini game start in the target box) sees the player where it was sent.
    private void PlacedByServer(Vector3 position, Vector3 rotation) {
        Position = position + new Vector3(0, 0, 25);
        Rotation = rotation;
    }

    public void FallDamage(float distance) {
        double distanceScalingFactor = 0.04813; // base distance scaling factor
        double hpRatioExponent = 1.087; // HP ratio exponent for diminishing returns
        double currentHp = Stats.Values[BasicAttribute.Health].Current;
        double maxHp = Stats.Values[BasicAttribute.Health].Total;
        double distanceFactor = distanceScalingFactor * Math.Exp(0.0046 * distance);
        double hpRatio = currentHp / maxHp;
        double hpScaling = Math.Pow(hpRatio, hpRatioExponent);

        double damageD = currentHp * distanceFactor * hpScaling;
        damageD = Math.Min(currentHp * 0.25, damageD);
        int damage = (int) damageD;
        if (damage > 0) {
            ConsumeHp(damage);
            Field.Broadcast(FallDamagePacket.FallDamage(ObjectId, damage));
            Session.ConditionUpdate(ConditionType.fall_damage, targetLong: damage);
            if (!IsDead) {
                Session.ConditionUpdate(ConditionType.fall_survive);
            } else {
                Session.ConditionUpdate(ConditionType.fall_die);
            }
        }
    }

    // A player's cast is sent to the field once, by the handler, after the rest of the request is read and the
    // cost is paid: KMS2 sends one SkillUse per cast.
    public override SkillRecord? CastSkill(int id, short level, long uid, int castTick, in Vector3 position = default, in Vector3 direction = default, in Vector3 rotation = default, float rotateZ = 0f, byte motionPoint = 0) {
        return NewCast(id, level, uid, castTick, position, direction, rotation, rotateZ, motionPoint);
    }

    public override bool SkillCastConsume(SkillRecord record) {
        if (!base.SkillCastConsume(record)) {
            return false;
        }

        SkillMetadata metadata = record.Metadata;

        // Every cost is checked before any is paid, so a refused cast pays nothing.
        if (metadata.Data.Consume.Meso > 0 && Session.Currency.Meso < metadata.Data.Consume.Meso) {
            Logger.Error("Not enough meso to cast skill: {SkillId},{Level}", metadata.Id, metadata.Level);
            return false;
        }
        if (!CanPayCastStats(metadata, out int spiritCost, out int staminaCost)) {
            return false;
        }
        // HpRate is a negative value in decimal form (e.g., -0.01 for 1%)
        long hp = Stats.Values[BasicAttribute.Health].Current;
        int hpToConsume = SkillCastRules.HpCost(hp, metadata.Data.Consume.HpRate);
        if (SkillCastRules.HpCostRefused(hp, hpToConsume)) {
            Logger.Error("Not enough health to cast skill: {SkillId},{Level}", metadata.Id, metadata.Level);
            return false;
        }

        bool consumesItem = SkillCastRules.ConsumesItem(metadata.Data.Consume.UseItem, metadata.Property.MainType, record.ItemConsumed,
            metadata.Data.Consume.TakesItem);
        Item? castItem = consumesItem ? Session.Item.Inventory.Get(record.ItemUid) ?? Session.Pet?.Get(record.ItemUid) : null;
        if (SkillCastRules.ItemMissing(consumesItem, record.ItemUid, castItem?.Metadata, metadata.Id)) {
            Logger.Error("Invalid item uid for skill: {SkillId},{Level}", metadata.Id, metadata.Level);
            return false;
        }

        // Checked above, taken here in one step before any other cost: the cast runs on the field's thread, and a
        // take on the session's thread in between refuses the cast as the check would have.
        if (metadata.Data.Consume.Meso > 0 && !Session.Currency.TryTakeMeso(metadata.Data.Consume.Meso)) {
            Logger.Error("Not enough meso to cast skill: {SkillId},{Level}", metadata.Id, metadata.Level);
            return false;
        }
        PayCastStats(spiritCost, staminaCost);
        // The way the cast moves its caster: known to the move check.
        Moves.Allow(MoveRules.CastDistance(metadata.Data), Environment.TickCount64);
        if (hpToConsume > 0) {
            ConsumeHp(hpToConsume);
        }

        // One item per cast: a tick sync of the same cast pays the other costs again, not the item.
        if (consumesItem) {
            // The uid may name an item in the summoned pet's bag. The client looks in its own bag first and then the
            // pet's (MyPC, mypc.cpp:1171-1173); a uid names one item, so the order changes nothing.
            if (Session.Pet != null && Session.Pet.Contains(record.ItemUid)) {
                if (!Session.Pet.Consume(record.ItemUid, 1, out Item? taken)) {
                    Logger.Error("Failed to consume pet bag item {ItemUid} for skill: {SkillId},{Level}", record.ItemUid, metadata.Id, metadata.Level);
                    return false;
                }
                record.ItemConsumed = true;
                NotifyPetTrapUsed(taken);
                return true;
            }

            Item? item = Session.Item.Inventory.Get(record.ItemUid);
            if (item == null) {
                Logger.Error("Invalid item uid for skill: {SkillId},{Level}", metadata.Id, metadata.Level);
                return false;
            }

            if (!Session.Item.Inventory.Consume(item.Uid, 1)) {
                Logger.Error("Failed to consume item {itemId} for skill: {SkillId},{Level}", item.Id, metadata.Id, metadata.Level);
                return false;
            }
            record.ItemConsumed = true;
            NotifyPetTrapUsed(item);
        }

        return true;
    }

    // ResponsePet 0x14 (CPetManager::OnPetTrapSkillConsumed) shows s_skill_consume_by_pet_trap with the item name
    // as message type 0x14. Chosen here: no client caller proves when the server sends it, so it goes to the caster
    // once a cast has taken a pet trap item (group 6, type 31), from the inventory or the pet's bag.
    private void NotifyPetTrapUsed(Item item) {
        if (item.Type.IsPetTrap) {
            Session.Send(PetPacket.MasterSnare(item.Id));
        }
    }

    // The spirit and stamina a held skill pays again at a tick sync of its cast (SkillCastRules.SyncPays).
    public bool SkillSyncConsume(SkillRecord record) {
        if (!CanPayCastStats(record.Metadata, out int spiritCost, out int staminaCost)) {
            return false;
        }
        PayCastStats(spiritCost, staminaCost);
        return true;
    }

    private bool CanPayCastStats(SkillMetadata metadata, out int spiritCost, out int staminaCost) {
        spiritCost = 0;
        staminaCost = 0;
        if (metadata.Data.Consume.Stat.TryGetValue(BasicAttribute.Spirit, out long spirit)) {
            (int invokeValue, float invokeRate) = Buffs.GetInvokeValues(InvokeEffectType.ReduceSpiritCost, metadata.Id, metadata.Property.SkillGroup);
            spiritCost = SkillCastRules.SpiritCost(spirit, invokeValue, invokeRate, Buffs.ConsumeSpRate);
            if (Stats.Values[BasicAttribute.Spirit].Current < spiritCost) {
                Logger.Error("Not enough spirit to cast skill: {SkillId},{Level}", metadata.Id, metadata.Level);
                return false;
            }
        }
        if (metadata.Data.Consume.Stat.TryGetValue(BasicAttribute.Stamina, out long stamina)) {
            staminaCost = (int) stamina;
            if (Stats.Values[BasicAttribute.Stamina].Current < staminaCost) {
                Logger.Error("Not enough stamina to cast skill: {SkillId},{Level}", metadata.Id, metadata.Level);
                return false;
            }
        }
        return true;
    }

    private void PayCastStats(int spiritCost, int staminaCost) {
        if (spiritCost > 0) {
            ConsumeSp(spiritCost);
        }
        if (staminaCost > 0) {
            ConsumeStamina(staminaCost);
        }
        if (Session.DpsMeterOpen && (spiritCost > 0 || staminaCost > 0)) {
            Session.Send(DpsStatPacket.Spend(spiritCost, staminaCost));
        }
    }

    // The DPS meter's natural spirit and stamina: what a regen tick actually restored. Chosen here: health regen is
    // not sent, the client counts no natural health (CDPSMeterSystem::AddStat).
    private void SendDpsNaturalRecovery(BasicAttribute attribute, int restored) {
        if (Session.DpsMeterOpen && restored > 0) {
            Session.Send(DpsStatPacket.Recover(true, attribute, restored));
        }
    }

    public override string ToString() {
        return $"FieldPlayer: {Value.Character.Name} ({ObjectId}) at {Position} in {Field.Metadata.Name} ({Field.Metadata.Id})" +
               $"\n  State: {State}, SubState: {SubState}, Flag: {Flag}, IsDead: {IsDead}" +
               $"\n  Position: {Position}, Rotation: {Rotation}, LastGroundPosition: {LastGroundPosition}" +
               $"\n  AdminPermissions: {AdminPermissions}, TagId: {TagId}" +
               $"\n  DebugAi: {DebugAi}, DebugSkills: {DebugSkills}";
    }
}

// A portal use the server got ahead of the state sync that puts the player in the portal's box (FieldPlayer.HeldPortalUse).
public sealed record PortalUseHold(FieldManager Field, int PortalId, string Code, long Tick) {
    // A sync record goes out within about 1.1 s of the move it carries (one record a second while the move keeps its
    // direction, sent after the traffic limit); this leaves room for the network.
    public const long WindowMs = 3000;
}
