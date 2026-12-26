using System.Numerics;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.Collision;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.PacketHandlers;

public class SkillHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Skill;

    private enum Command : byte {
        Use = 0,
        Attack = 1,
        Sync = 2,
        TickSync = 3,
        Cancel = 4,
    }

    private enum SubCommand : byte {
        Point = 0,
        Target = 1,
        CubeMagicPath = 2,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required SkillMetadataStorage SkillMetadata { private get; init; }
    public required TableMetadataStorage TableMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Use:
                HandleUse(session, packet);
                return;
            case Command.Attack:
                var subcommand = packet.Read<SubCommand>();
                switch (subcommand) {
                    case SubCommand.Point:
                        HandlePoint(session, packet);
                        return;
                    case SubCommand.Target:
                        HandleTarget(session, packet);
                        return;
                    case SubCommand.CubeMagicPath:
                        HandleCubeMagicPath(session, packet);
                        return;
                }
                return;
            case Command.Sync:
                HandleSync(session, packet);
                return;
            case Command.TickSync:
                HandleTickSync(session, packet);
                return;
            case Command.Cancel:
                HandleCancel(session, packet);
                return;
        }
    }

    private void HandleUse(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        long skillUid = packet.ReadLong();
        int serverTick = packet.ReadInt();
        int skillId = packet.ReadInt();
        short level = packet.ReadShort();

        byte motionPoint = packet.ReadByte();
        var position = packet.Read<Vector3>();
        var direction = packet.Read<Vector3>();
        var rotation = packet.Read<Vector3>();
        float rotate2Z = packet.ReadFloat(); // Rotation2Z

        // The client writes finite vectors only (stateskill.cpp:2110); a NaN or infinity is dropped before anything is cast
        // or relayed (SkillHitRules.Finite).
        if (!SkillHitRules.Finite(position) || !SkillHitRules.Finite(direction) || !SkillHitRules.Finite(rotation) || !float.IsFinite(rotate2Z)) {
            Logger.Debug("Skill.Use dropped, a vector is not finite: skill {SkillId} cast {SkillUid}", skillId, skillUid);
            return;
        }

        SkillRecord? record = session.Player.CastSkill(skillId, level, skillUid, serverTick, position, direction, rotation, rotate2Z, motionPoint);
        if (record == null) {
            // A level the server has no data for, or a motion the skill does not have. The client is in the cast already.
            session.Field.SkillMetadata.TryGet(skillId, level, out SkillMetadata? known);
            SendRefused(session, skillUid, skillId, known?.Data.Condition.CooldownTime ?? 0f, session.Config.GetSkillCooldown(skillId), session.Field.FieldTick);
            return;
        }

        SkillMetadataMotionProperty motion = record.Metadata.Data.Motions.First().MotionProperty;
        session.Animation.TryPlaySequence(motion.SequenceName, motion.SequenceSpeed, AnimationType.Skill, record.Metadata);

        SkillUseTail tail = SkillUseTail.Read(packet);
        record.Unknown = tail.Unknown; // UnkBool
        record.ItemUid = tail.ItemUid;
        record.IsHold = tail.IsHold;
        if (record.IsHold) {
            record.HoldInt = tail.HoldInt;
            record.HoldString = tail.HoldString;

            if (session.Player.DebugSkills) {
                session.Send(NoticePacket.Message($"Skill.Use: {skillId}, {skillUid}; IsHold: true; HoldInt: {record.HoldInt}; HoldString: {record.HoldString}; UnkBool: {record.Unknown}"));
            }
        } else if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.Use: {skillId}, {skillUid}; IsHold: false; UnkBool: {record.Unknown}"));
        }

        long startTick = session.Field.FieldTick;
        record.SentPosition = record.Position;
        // A cast position away from the player's own is not taken: the cast stands where the server has the player.
        if (SkillHitRules.CastTooFar(record.Position, session.Player.Position, session.Player.SinceStateSync)) {
            Logger.Debug("Cast position {Cast} away from the player at {Player}: {Record}", record.Position, session.Player.Position, record);
            record.Position = session.Player.Position;
        }
        record.CastPosition = record.Position;
        record.Hits.Open(startTick);
        SkillCooldown? blocking = null;
        // A cast while stunned is logged and refused (PlayerControlRules).
        if (PlayerControlRules.CastRefused(session.Player, record, serverTick)
            || !SkillCastCheck.Allowed(session, record, startTick, serverTick, out blocking) || !session.Player.SkillCastConsume(record)) {
            // Nothing was paid. The client ends the cast and takes the cooldown from this answer
            // (CSceneStateGame::OnSkillUseFailed, mode 5).
            SendRefused(session, record.CastUid, record.SkillId, record.Metadata.Data.Condition.CooldownTime,
                blocking ?? session.Config.GetSkillCooldown(record.SkillId), startTick);
            return;
        }
        // A cast the client's own check would have refused is taken; with SKILL_GATE_LOG on it is logged.
        SkillGateWatch.Watch(session.Player, record);

        // A held object weapon is let go when a skill that releases it starts, once the cast is taken (StateSkill::vfunc_4, stateskill.cpp:481;
        // releaseObjectWeapon is true unless the skill's data says 0), whichever skill it is. The holder's client lets go without a send, so
        // the drop (sub-type 18) goes to the field from here, as KMS2 and GMS2 send it right after such a cast; the other players let go on it.
        if (session.HeldLiftup != null && record.Metadata.Property.ReleaseObjectWeapon) {
            session.HeldLiftup = null;
            session.Field.Broadcast(CubePacket.LiftupDrop(session.Player));
        }
        session.Player.InBattle = record.Metadata.State.InBattle;
        if (record.Metadata.State.InBattle) {
            session.Player.BattleCastShowsStance();
        }
        // A new cast ends the steering of the guide of the one before (its client stops it when that cast's state ends,
        // StateSkill, stateskill.cpp:556); the other clients are told.
        session.ReleaseMagicGuide();
        IReadOnlyDictionary<long, IReadOnlyList<MagicPath>> paths = session.Field.TableMetadata.MagicPathTable.Entries;
        record.Hits.FlightMs = SkillHitRules.CastFlightMs(record.Metadata, paths);
        SkillRecord? before = session.Player.ActiveSkills.Get(record.CastUid);
        bool laterMotion = SkillCastRules.LaterMotion(record.MotionPoint, record.SkillId, before?.SkillId, before?.MotionPoint ?? 0);
        session.Player.ActiveSkills.Add(record, startTick, SkillHitRules.CastKeepMs(record.Metadata, paths));
        session.Player.CastTaken(record.CastUid, session.Config.MotionMs(record.Motion.MotionProperty));
        session.Field.Broadcast(SkillPacket.Use(record));
        session.Send(StatsPacket.Init(session.Player));
        session.Field.Broadcast(StatsPacket.Update(session.Player), session);

        CastStartEffects(session.Player, record.Metadata, record.SkillId);

        session.ConditionUpdate(ConditionType.skill, codeLong: skillId, targetLong: session.Field.MapId);
        // The client starts the cooldown (and takes a recharge use) with a cast's first motion alone (MyPC::FUN_141525ff0
        // returns for a later one), so the next cast is measured from there.
        if (!laterMotion) {
            session.Config.SaveSkillCooldown(record.Metadata, startTick, serverTick);
            session.Config.SaveCastTime(record.Metadata, record.Motion.MotionProperty, serverTick, startTick);
            session.Config.ResendCooldownAfterReset(record.SkillId, serverTick, startTick);
        }
        session.Config.SaveCastMotion(record.Motion.MotionProperty, record.SkillId, serverTick, startTick);
    }

    // The answer to a cast that is not taken: SkillUseFailed ends the cast (mode 5), and UserBattle right behind it gives
    // the client the server's own battle state, as the original server sent the two (54 of 55 recorded refusals). The
    // client puts itself in the battle stance when a battle skill's cast starts (stateskill.cpp:432) and only UserBattle
    // ends it (CSceneStateGame::OnUserBattle). Before, it was not sent here, and a refused cast never turned InBattle on,
    // so the player stayed in the stance (no house, no closet, no skill tree) until a later fight ended or a new login.
    private static void SendRefused(GameSession session, long castUid, int skillId, float cooldownSeconds, SkillCooldown? cooldown, long tick) {
        session.Send(SkillUseFailedPacket.Fail(castUid, skillId, cooldownSeconds, cooldown, tick));
        session.Send(SkillPacket.InBattle(session.Player));
        if (session.Player.InBattle) {
            session.Player.BattleCastShowsStance();
        }
    }

    // A cast tells the buffs held before it (ownerEvent 7) and then puts on its own: a buff the cast gives does not see
    // that cast. The client loads eventCondition (additionalactionadditional.cpp) and acts on none of it, so the server
    // orders them (chosen here). Dark Cloak 10800051 gives 10800055, which on any cast casts 10800057 (cancels the cloak
    // 10800052, 10800054 and 10800055 after 500 ms); told after its own add it would end the cloak on the cast, and the
    // cloak's ambush stun 10800053 could never land.
    internal static void CastStartEffects(FieldPlayer player, SkillMetadata metadata, int skillId) {
        player.Buffs.TriggerEvent(player, player, player, EventConditionType.OnSkillCasted, skillId: skillId);
        player.ApplyEffects(metadata.Data.Skills, player, player, EventConditionType.Activate, skillId: skillId, targets: [player]);
    }

    private void HandlePoint(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        long skillUid = packet.ReadLong();
        SkillRecord? record = session.Player.ActiveSkills.Get(skillUid);
        if (record == null) {
            Logger.Warning("Invalid Attack-Point Skill {SkillUid}", skillUid);
            return;
        }
        if (SkillCastRules.CancelledRefuses(record.CancelTick, session.Field.FieldTick)) {
            Logger.Debug("Attack point dropped, cast {SkillUid} of skill {SkillId} was cancelled {Ms} ms ago", skillUid, record.SkillId, session.Field.FieldTick - record.CancelTick);
            return;
        }

        byte attackPoint = packet.ReadByte();
        if (!record.TrySetAttackPoint(attackPoint)) {
            Logger.Error("Invalid AttackPoint({AttackPoint}) for {Record}", attackPoint, record);
            return;
        }

        var position = packet.Read<Vector3>();
        var direction = packet.Read<Vector3>();

        if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.Attack.Point: {skillUid}; AttackPoint: {attackPoint}"));
        }

        byte count = packet.ReadByte();
        // Note: counts up for skills that are held down (reused skillUid)
        int iterations = packet.ReadInt();

        // An attack point packet outside what a cast sends (SkillHitRules) is dropped: nothing is declared or relayed. The
        // client's point carries its own cast position (stateskill.cpp:1376), the one it sent with the use, so the point is
        // held to that, not to where the server stood a cast too far from the player.
        bool taken = !SkillHitRules.PointElsewhere(position, record.SentPosition, session.Player.Position, record.Metadata.Property.ContinueSkill, record.Hits.Loops) && SkillHitRules.Finite(direction)
            && record.Hits.TakePoint(attackPoint, iterations, record.Metadata.Property.ContinueSkill, count, session.Field.FieldTick,
                SkillHitRules.MaxAttacks(record.Attack.TargetCount, record.Attack.Arrow.NonTarget == SkillTargetType.Owner),
                session.Config.HeldInterval(record.Motion.MotionProperty, record.CastUid), session.Config.Lag, CastCheckSetting.Enforce);
        if (!taken) {
            if (session.Config.PointDroppedLog.Count(session.Field.FieldTick) is > 0 and int dropped) {
                Logger.Information("Attack point dropped, skill {SkillId} of character {CharacterId}: AttackPoint={AttackPoint} iteration={Iteration} count={Count} ({Dropped} since the last line)",
                    record.SkillId, session.CharacterId, attackPoint, iterations, count, dropped);
            }
            Logger.Debug("Attack point dropped: AttackPoint={AttackPoint} iteration={Iteration} count={Count} at {Position}: {Record}",
                attackPoint, iterations, count, position, record);
            return;
        }
        if (record.Hits.Unenforced is { } unenforced && session.Config.PointLog.Count(session.Field.FieldTick) is > 0 and int unlogged) {
            Logger.Information("Attack point not dropped (log only), {Reason}: AttackPoint={AttackPoint} iteration={Iteration} count={Count} of character {CharacterId} ({Unlogged} since the last line): {Record}",
                unenforced, attackPoint, iterations, count, session.CharacterId, unlogged, record);
        }

        List<List<TargetRecord>>? tags = ReadPointTags(packet, count, record.Attack.Arrow.BounceCount);
        if (tags == null) {
            Logger.Debug("Attack point dropped: more linked tags than the arrow bounces ({Bounce}): {Record}", record.Attack.Arrow.BounceCount, record);
            return;
        }
        // Only a point that is taken moves the cast (a dropped one leaves its position and direction), by what it moved
        // from the sent cast position, so a cast stood at the player's position stays there. A held skill's point taken
        // because it is where the player is by now stands there itself: moved like the others, a cast sent from far off
        // would stand as far on the other side of the player.
        record.Position = SkillHitRules.PointMoved(position, record.SentPosition)
            ? position
            : record.CastPosition + (position - record.SentPosition);
        record.Direction = direction;
        (long arrived, long since) = packet.Times(session.Field.FieldTick);
        // An arrow's flight is measured from here (SkillHitBudget.TakeStep).
        DeclarePointTags(record.Hits, attackPoint, iterations, tags, arrived, new SkillHitBudget.ArrowShot(since, record.Position, session.Player.Position), session.Field);
        SpawnMagicGuide(session, record, attackPoint, tags);
        foreach (List<TargetRecord> targets in tags) {
            session.Player.InBattle = true;

            // When the client reports no valid target (TargetId=0), the NPC may have died since the last
            // SubCommand.Target. Do server-side detection to find hittable corpses in attack range.
            if (targets.All(t => t.TargetId == 0) && session.Field != null) {
                // The facing of the cast's direction (0 faces -y, as Angle2D).
                float angle = Vector3.Zero.Angle2D(record.Direction);
                float reach = SkillUtils.KeyMoveReach(record.Motion.MotionProperty, record.Attack.Arrow, record.Rotate2Z, record.CastDirection);
                Prism attackPrism = record.Attack.GetPrism(record.Position, angle, reach: reach);
                foreach (FieldNpc npc in attackPrism.Filter(session.Field.Mobs.Values.Where(n => n.IsCorpse), record.Attack.TargetCount)) {
                    record.Targets.TryAdd(npc.ObjectId, npc);
                }

                // Fallback: if no corpse found in prism, pick the nearest corpse within range (non-directional).
                if (record.Targets.IsEmpty) {
                    float maxDist = record.Attack.Range.Distance + record.Attack.Range.RangeAdd.Y;
                    float maxHeight = record.Attack.Range.Height + record.Attack.Range.RangeAdd.Z;
                    FieldNpc? nearestCorpse = null;
                    float nearestDist = float.MaxValue;
                    foreach (FieldNpc npc in session.Field.Mobs.Values) {
                        if (!npc.IsCorpse) continue;
                        float dist = Vector2.Distance(new Vector2(record.Position.X, record.Position.Y),
                            new Vector2(npc.Position.X, npc.Position.Y));
                        float heightDelta = MathF.Abs(npc.Position.Z - record.Position.Z);
                        if (dist <= maxDist && heightDelta <= maxHeight && dist < nearestDist) {
                            nearestDist = dist;
                            nearestCorpse = npc;
                        }
                    }

                    if (nearestCorpse != null) {
                        record.Targets.TryAdd(nearestCorpse.ObjectId, nearestCorpse);
                    }
                }
                if (!record.Targets.IsEmpty) {
                    session.Player.TargetAttack(record);
                    record.Targets.Clear();
                    session.Buffs.TriggerEvent(session.Player, session.Player, session.Player, EventConditionType.OnSkillCastEnd, skillId: record.SkillId);
                    continue;
                }
            }

            session.Field?.Broadcast(SkillDamagePacket.Target(record, targets, fromServer: false), session);

            // Unsure if this is correct.
            session.Buffs.TriggerEvent(session.Player, session.Player, session.Player, EventConditionType.OnSkillCastEnd, skillId: record.SkillId);
        }
    }

    // A magicControl cast's first taken attack point makes its guide (GuideObject type 2) and sends it to the whole
    // field, its owner too: the owner's client steers it and every client's magics of the cast stand at it
    // (CSkillMagicControlGuide::vfunc_127, cubecraft_1.cpp:1328; CMagic::FUN_1414607e0, magicdata.cpp:1565). It is
    // tagged with the cast and lists each of the point's magics (tag uid, its index m_n84). The owner's guide of an
    // earlier cast is taken off first: the server holds one guide per owner (a new create only releases the client's
    // old one, CSkillMagicControlGuide::vfunc_127, but its duration ends before the skill's cooldown). One guide per
    // cast: a later point of a cast that made one (also after it ended) or of a cancelled cast makes none, or the guide
    // would outlive the cancel or its duration. Before, no guide was sent: the cast's magics had none to follow.
    private static void SpawnMagicGuide(GameSession session, SkillRecord record, byte attackPoint, List<List<TargetRecord>> tags) {
        if (session.Field == null || record.Metadata.Property.MagicControl is not { Enable: not 0 } control
            || record.MagicGuide != null || record.CancelTick != 0) {
            return;
        }
        // A guide this one replaces ends as on its duration's end (GameSession.EndMagicGuide).
        session.EndMagicGuide();

        Vector3 fireOffset = default;
        if (session.Field.TableMetadata.MagicPathTable.Entries.TryGetValue(record.Attack.MagicPathId, out IReadOnlyList<MagicPath>? paths)
            && paths.Count > 0) {
            fireOffset = paths[0].FireOffset;
        }
        Vector3 position = MagicControlRules.GuidePosition(record.Position, record.Direction, fireOffset);
        var guide = new SkillMagicControlGuide {
            TagId = record.CastUid,
            SkillId = record.SkillId,
            Level = record.Level,
            MotionPoint = record.MotionPoint,
            AttackPoint = attackPoint,
            StartTick = (int) session.Field.FieldTick,
            Records = tags.Select(tag => (tag[0].Uid, tag[0].Unknown)).ToList(),
            Origin = position,
            MaxDistance = control.MaxDistance,
            EndTick = session.Field.FieldTick + (long) MathF.Ceiling(MathF.Max(0, control.Duration) * 1000),
        };
        FieldGuideObject fieldGuide = session.Field.SpawnGuideObject(session.Player, guide, position);
        // A type 2 guide's create carries a direction vector (SkillTargetRecord::Init takes it as one).
        fieldGuide.Heading = MagicControlRules.Forward(record.Direction);
        session.HoldMagicGuide(fieldGuide, record);
        record.MagicGuide = fieldGuide;
        session.Field.Broadcast(GuideObjectPacket.Create(fieldGuide));
    }

    // The attack point packet's tags after its count: each a first tag (uid, target id, its index m_n84,
    // stateskill.cpp:1381) and while a bool is set a linked one (uid, target id, m_n80, m_n84, :1390-1391).
    // A tag's links are its arrow's bounces: the client adds at most one per call, from the attack's bounceCount down
    // to 1, and none when it is 0 (StateSkill::FUN_1417f3e80, stateskill.cpp:2615-2622, 2690-2784). More than maxLinks on one tag gives null and
    // the point is dropped; before, any number was read, declared and relayed to the whole field.
    public static List<List<TargetRecord>>? ReadPointTags(IByteReader packet, byte count, int maxLinks) {
        var tags = new List<List<TargetRecord>>(count);
        for (byte i = 0; i < count; i++) {
            var targets = new List<TargetRecord>();
            var targetRecord = new TargetRecord {
                Uid = packet.ReadLong(),
                TargetId = packet.ReadInt(),
                Unknown = packet.ReadByte(),
            };
            targets.Add(targetRecord);

            // While more targets in packet.
            while (packet.ReadBool()) {
                if (targets.Count > maxLinks) {
                    return null;
                }
                targetRecord = new TargetRecord {
                    PrevUid = targetRecord.Uid,
                    Uid = packet.ReadLong(),
                    TargetId = packet.ReadInt(),
                    Unknown = packet.ReadByte(),
                    Index = packet.ReadByte(),
                };
                targets.Add(targetRecord);
            }
            tags.Add(targets);
        }
        return tags;
    }

    // How the attack's arrow flies (SkillHitBudget.TakeStep). A curve is drawn to where its target stands now, so a target
    // that moves takes the arrow with it at any speed (magicdata.cpp:971).
    internal static SkillHitBudget.ArrowFlight Flight(GameSession session, SkillRecord record, IReadOnlyList<MagicPath>? paths, long attackUid) {
        float slack = SkillHitRules.ArrowSlack(paths, record.Attack.Arrow.BounceType == BounceType.Boomerang);
        if (SkillHitRules.Curved(paths) && record.Hits.TargetAt(attackUid) is { } target && session.Field.TryGetActor(target.ObjectId, out IActor? actor)) {
            slack += Vector3.Distance(target.Position, actor.Position);
        }
        return SkillHitRules.FiresFixed(paths)
            ? new SkillHitBudget.ArrowFlight(SkillHitRules.ArrowSpeed(paths), slack)
            : new SkillHitBudget.ArrowFlight(SkillHitRules.ArrowSpeed(paths), slack, record.CastPosition, session.Player.Position);
    }

    // since: the earliest time the packet can have been made at, when a trigger's wall may not have stood yet.
    private static List<FieldBoxColliderEntity> StepWalls(GameSession session, Vector3 from, Vector3 to, long since) =>
        SkillHitRules.StepBoxes(session.Field.AccelerationStructure, from, to).Standing(session.Field, since);

    // Declares each tag's attack and arrow: the arrow index is m_n84, the first tag's Unknown and a linked tag's
    // Index (a linked bounce carries 0, stateskill.cpp:2777-2781), so a region path finds its arrow's key.
    // shot: what is known of the arrows' start; each tag's target and its place among the linked ones are filled in.
    public static void DeclarePointTags(SkillHitBudget hits, byte attackPoint, int iterations, IEnumerable<List<TargetRecord>> tags, long tick = 0,
                                        SkillHitBudget.ArrowShot? shot = null, FieldManager? field = null) {
        foreach (List<TargetRecord> targets in tags) {
            for (int i = 0; i < targets.Count; i++) {
                TargetRecord target = targets[i];
                SkillHitBudget.ArrowShot? own = shot is { } known
                    ? known with { Link = i, Target = target.TargetId != 0 && field != null && field.TryGetActor(target.TargetId, out IActor? aimed) ? aimed.Position : null }
                    : null;
                hits.Declare(target.Uid, attackPoint, target.TargetId, tick, own);
                hits.DeclareArrow(attackPoint, iterations, i == 0 ? target.Unknown : target.Index, target.Uid);
            }
        }
    }

    private void HandleTarget(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        long skillUid = packet.ReadLong();
        SkillRecord? record = session.Player.ActiveSkills.Find(skillUid, session.Field.FieldTick);
        if (record == null) {
            Logger.Warning("Invalid Attack-Target Skill {SkillUid}", skillUid);
            return;
        }
        if (SkillCastRules.CancelledRefuses(record.CancelTick, session.Field.FieldTick, record.Hits.FlightMs + SkillHitRules.MagicLagAllowanceMs)) {
            Logger.Debug("Attack target dropped, cast {SkillUid} of skill {SkillId} was cancelled {Ms} ms ago", skillUid, record.SkillId, session.Field.FieldTick - record.CancelTick);
            return;
        }

        long targetUid = packet.ReadLong();
        var impactPosition = packet.Read<Vector3>();
        var impactPosition2 = packet.Read<Vector3>();
        var direction = packet.Read<Vector3>();
        byte attackPoint = packet.ReadByte();
        if (!record.TrySetAttackPoint(attackPoint)) {
            Logger.Error("Invalid AttackPoint({AttackPoint}) for {Record}", attackPoint, record);
            return;
        }
        byte count = packet.ReadByte();
        packet.ReadInt(); // the cast's TickSync count so far (CSkillRecord::m_nSendCount), not used here

        // A target packet pays damage only for an attack its cast declared for this attack point, once (a bouncing
        // arrow once per target it can reach, again on a boomerang's way back and after each piercing interval), in
        // time and with the impact near the cast (SkillHitRules). Anything else is dropped without damage.
        // A magicControl cast's magics stand at its guide (SpawnMagicGuide): their impacts are held to the guide, and an
        // arrow's piercing rounds run for as long as the guide lives (MagicControlRules).
        session.Field.TableMetadata.MagicPathTable.Entries.TryGetValue(record.Attack.MagicPathId, out IReadOnlyList<MagicPath>? paths);
        FieldGuideObject? magicGuide = record.MagicGuide;
        float holdMs = record.Metadata.Property.MagicControl is { } magicControl ? MagicControlRules.HoldMs(magicControl) : 0;
        bool impactRefused = magicGuide != null
            ? MagicControlRules.HitTooFar(impactPosition, magicGuide.Position, record.Attack.Arrow)
            : SkillHitRules.ImpactRefused(impactPosition, record.CastPosition, session.Player.Position, record.Attack, paths);
        int rounds = SkillHitRules.TargetRounds(record.Attack, paths, holdMs);
        if (record.Hits.MagicTooLate(session.Field.FieldTick)
            || impactRefused || !SkillHitRules.Finite(impactPosition2) || !SkillHitRules.Finite(direction)
            || !record.Hits.TakeTarget(targetUid, attackPoint, record.Attack.Arrow.BounceCount, rounds, count)) {
            Logger.Debug("Target packet dropped: attack {AttackUid} AttackPoint={AttackPoint} impact {Impact}: {Record}",
                targetUid, attackPoint, impactPosition, record);
            return;
        }

        record.TargetUid = targetUid;
        record.ImpactPosition = impactPosition;
        record.Direction = direction;

        if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.Attack.Damage: {skillUid}; AttackPoint: {attackPoint}"));
        }

        // The objects the client hit, each with the number its arrow hit before (CMagic, magicdata.cpp). Each one
        // pays only inside what the client's writer sends for the attack (SkillHitBudget.TakeHit) and when the field
        // has it as an actor the range takes; any other is skipped, the rest of the packet still pays.
        Span<int> ids = stackalloc int[count];
        Span<byte> ordinals = stackalloc byte[count];
        for (int i = 0; i < count; i++) {
            ids[i] = packet.ReadInt();
            ordinals[i] = packet.ReadByte();
        }
        IActor?[] found = new IActor?[count];
        session.Field.FindTargets(record, ids, found);
        SkillHitShape shape = SkillHitRules.Shape(record.Attack, paths);
        if (ClientVersion.IsGms2 && !shape.Arrow) {
            (int less, float lessRate) = session.Player.Buffs.GetInvokeValues(InvokeEffectType.ReduceTargetCount, record.SkillId, record.Metadata.Property.SkillGroup);
            shape = shape with { Max = GlobalCastRules.TargetCount(shape.Max, less, lessRate) };
        }

        // Where the client's writer searched: a region (FUN_141464d00) at the owner's position turned to its facing,
        // which the server checks against its own player position and the cast's or synced facing; an arrow
        // (FUN_141465b30) on its step from the last point to the current one, from a point its paths reach. An object
        // off the area, or any object of a packet whose area is off, is skipped (SkillHitRules.TargetMargin and the
        // others). The step ends where the arrow can have flown to since it was fired (TakeStep) and at a wall.
        HitRefusal packetRefusal = HitRefusal.None;
        (long arrived, long since) = packet.Times(session.Field.FieldTick);
        Prism area;
        // What the arrow checks leave of the step, with their refusal (Step, Wall; None: all of it) and whether it holds or
        // is only logged, and how far the step went past it.
        HitRefusal arrowCheck = HitRefusal.None;
        bool arrowLost = false, arrowHolds = false;
        float arrowOver = 0;
        Prism arrowArea = default!;
        Vector3? sightOwner = null;
        if (shape.Arrow) {
            packetRefusal = magicGuide != null
                ? MagicControlRules.HitTooFar(impactPosition2, magicGuide.Position, record.Attack.Arrow) ? HitRefusal.Reach : HitRefusal.None
                : SkillHitRules.ArrowRefusal(impactPosition2, record.CastPosition, session.Player.Position, record.Attack.Arrow, paths);
            area = SkillHitRules.ArrowArea(record.Attack.Arrow, impactPosition, impactPosition2, direction);
            // An arrow refused for its reach does not move the point its next step is measured from.
            if (packetRefusal == HitRefusal.None) {
                // The magics of a magicControl cast fly around a guide the player moves: logged only, no retail run has one.
                bool refuseStep = ArrowCheckSetting.Refuse && magicGuide == null;
                SkillHitBudget.ArrowStep step = record.Hits.TakeStep(targetUid, impactPosition, impactPosition2, arrived,
                    Flight(session, record, paths, targetUid), magicGuide == null ? session.Config.ArrowLag : null, refuseStep);
                Vector3 end = step.End;
                if (step.Over > 0) {
                    (arrowCheck, arrowLost, arrowHolds, arrowOver) = (HitRefusal.Step, step.Lost, refuseStep, step.Over);
                }
                // The client stops an arrow with rayPhysxTest short of a wall (SkillHitRules.StepBlocker), where it ends: the
                // step ends there too, and a later one that starts past that wall hits nothing.
                // The ray runs along the arrow's direction, which on a curved path is not the step's: logged only there.
                if (!step.Lost && record.Attack.Arrow.RayPhysXTest) {
                    FieldBoxColliderEntity? wall = null;
                    Vector3 stop = end;
                    bool past = false;
                    if (record.Hits.StoppedAt(targetUid) is { } stood) {
                        wall = SkillHitRules.StepBlocker(stood, impactPosition, StepWalls(session, stood, impactPosition, since));
                        past = wall != null;
                    }
                    wall ??= SkillHitRules.StepBlocker(impactPosition, end, StepWalls(session, impactPosition, end, since), out stop);
                    bool refuseWall = refuseStep && !SkillHitRules.Curved(paths);
                    // A wall that is only logged does not hide a step that is cut.
                    if (wall != null && (refuseWall || !arrowHolds)) {
                        float beyond = past ? Vector3.Distance(impactPosition, impactPosition2) : Vector3.Distance(stop, impactPosition2);
                        (arrowCheck, arrowLost, arrowHolds, arrowOver) = (HitRefusal.Wall, past, refuseWall, beyond);
                        end = past ? impactPosition : stop;
                        if (refuseWall) {
                            record.Hits.StopArrow(targetUid, past ? record.Hits.StoppedAt(targetUid)!.Value : stop);
                        }
                    }
                }
                if (arrowCheck != HitRefusal.None) {
                    arrowArea = SkillHitRules.ArrowArea(record.Attack.Arrow, impactPosition, end, direction);
                }
            }
        } else {
            if (!SkillHitRules.AnyFacing(record.Attack.Range) && !SkillHitRules.FacingNear(direction.Z, record.Rotation.Z, session.Player.Rotation.Z)) {
                packetRefusal = HitRefusal.Facing;
            }
            if (!SkillHitRules.RegionOwnerTrusted(impactPosition2, session.Player.Position)
                && session.Config.RegionLog.Count(session.Field.FieldTick) is > 0 and int unloggedRegions) {
                Logger.Information("Region owner position {Owner} is {Distance} from the server's {Position}, the area stands at the server's: {Unlogged} since the last line, attack {AttackUid} of character {CharacterId}: {Record}",
                    impactPosition2, Vector3.Distance(impactPosition2, session.Player.Position), session.Player.Position, unloggedRegions, targetUid, session.CharacterId, record);
            }
            float reach = SkillUtils.KeyMoveReach(record.Motion.MotionProperty, record.Attack.Arrow, record.Rotate2Z, record.CastDirection);
            Vector3 centre = SkillHitRules.RegionCentre(impactPosition2, session.Player.Position);
            area = SkillHitRules.RegionArea(record.Attack, centre, direction.Z, reach);
            // The client's ray starts where the region stands, the owner's position (SkillHitRules.SightTest).
            if (record.Attack.Arrow.RayPhysXTest) {
                sightOwner = centre;
            }
        }

        int refused = 0, arrowHits = 0;
        HitRefusal reason = HitRefusal.None;
        List<FieldBoxColliderEntity>? sightBoxes = sightOwner is { } rayOwner
            ? SkillHitRules.SightBoxes(session.Field.AccelerationStructure, rayOwner,
                found.Where(actor => actor != null && actor != record.Caster).SelectMany(actor => SkillHitRules.HitPlaces(actor!, session.Field.FieldTick)))
                .Standing(session.Field, since)
            : null;
        for (int i = 0; i < count; i++) {
            // TakeHit first, so the attack counts each hit as the client did.
            HitRefusal refusal = record.Hits.TakeHit(targetUid, ids[i], ordinals[i], shape, rounds, session.Field.FieldTick, session.Config.Lag);
            if (refusal == HitRefusal.None) {
                if (found[i] is not { } actor) {
                    refusal = HitRefusal.NoActor;
                } else if (actor == record.Caster) {
                    // The caster the range includes is hit wherever the packet says it searched.
                } else if (packetRefusal != HitRefusal.None) {
                    refusal = packetRefusal;
                } else if (!SkillHitRules.Reaches(area, actor, session.Field.FieldTick)) {
                    refusal = HitRefusal.Outside;
                } else if (arrowCheck != HitRefusal.None && (arrowLost || !SkillHitRules.Reaches(arrowArea, actor, session.Field.FieldTick))) {
                    // Counted in the arrow checks' own line below.
                    arrowHits++;
                    if (arrowHolds) {
                        continue;
                    }
                } else if (sightBoxes != null) {
                    refusal = SightRefusal(session, sightOwner!.Value, actor, area, sightBoxes, record);
                }
            }
            if (refusal != HitRefusal.None) {
                refused++;
                reason = refusal;
                continue;
            }
            record.Targets.TryAdd(ids[i], found[i]!);
        }
        if (arrowHits > 0) {
            // A line per check. The lines of the checks name the character's id, not its name.
            LogGate gate = arrowCheck == HitRefusal.Wall ? session.Config.WallLog : session.Config.StepLog;
            if (gate.Count(session.Field.FieldTick, arrowHits) is > 0 and int unloggedArrows) {
                Logger.Information("Arrow check {Check} ({Action:l}): {Hits} hits since the last line, skill {SkillId} level {Level} of character {CharacterId} on map {MapId}, {Distance:0} too far, from {Last} to {Current}",
                    arrowCheck, arrowHolds ? "refused" : "logged only", unloggedArrows, record.SkillId, record.Level, session.CharacterId, session.Field.MapId, arrowOver, impactPosition, impactPosition2);
            }
        }
        if (refused > 0 && session.Config.HitLog.Count(session.Field.FieldTick, refused) is > 0 and int unlogged) {
            Logger.Information("Target packet hits skipped: {Refused} of {Count} ({Reason} last), {Unlogged} since the last line, attack {AttackUid} of character {CharacterId} on map {MapId}: {Record}",
                refused, count, reason, unlogged, targetUid, session.CharacterId, session.Field.MapId, record);
        }

        if (session.Field.RankDuel != null) {
            LogRankDuelTarget(session, record, record.Targets.Values.ToList());
        }
        session.Player.TargetAttack(record);
    }

    // A rank duelist's hit (Attack.Target) that the server finds no player for: where the impact, the caster and the
    // other players were, and whether the field holds them hostile (the duel's fight).
    private void LogRankDuelTarget(GameSession session, SkillRecord record, IReadOnlyCollection<IActor> targets) {
        if (session.Field == null || targets.Any(target => target is FieldPlayer)) {
            return;
        }
        string others = string.Join("; ", session.Field.Players.Values.Where(player => player != session.Player)
            .Select(player => $"character {player.Value.Character.Id} at {player.Position} hostile {session.Field.PlayerHostile(session.Player, player)}"));
        Logger.Information("Rank duel hit by character {CharacterId}, skill {SkillId}, attack point {AttackPoint}, apply target {ApplyTarget}: no player in range; impact {Impact}, caster at {Position}; {Others}",
            session.CharacterId, record.SkillId, record.AttackPoint, record.Attack.Range.ApplyTarget, record.ImpactPosition, session.Player.Position, others);
    }

    // The rest of Skill 1 2, which the client sends when an arrow of the cast ends where it places a region
    // (CMagic::FUN_14145f570 and FUN_141466da0, magicdata.cpp): the cast's TickSync count so far
    // (CSkillRecord::m_nSendCount, counted by SendSkill), the arrow's index among those its attack fired
    // (StateSkill::PickAttackTargets numbers them from 0; a cast of several arrows sends one per arrow), the end
    // position and the direction.
    public readonly record struct RegionPath(int SendCount, int Arrow, Vector3 Position, Vector3 Rotation);

    public static RegionPath ReadRegionPath(IByteReader packet) {
        int sendCount = packet.ReadInt();
        int arrow = packet.ReadInt();
        var position = packet.Read<Vector3>();
        var rotation = packet.Read<Vector3>();
        return new RegionPath(sendCount, arrow, position, rotation);
    }

    private void HandleCubeMagicPath(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        long skillUid = packet.ReadLong();
        SkillRecord? record = session.Player.ActiveSkills.Find(skillUid, session.Field.FieldTick);
        if (record == null) {
            Logger.Warning("Invalid Attack-Splash Skill {SkillUid}", skillUid);
            return;
        }
        if (SkillCastRules.CancelledRefuses(record.CancelTick, session.Field.FieldTick, record.Hits.FlightMs + SkillHitRules.MagicLagAllowanceMs)) {
            Logger.Debug("Region path dropped, cast {SkillUid} of skill {SkillId} was cancelled {Ms} ms ago", skillUid, record.SkillId, session.Field.FieldTick - record.CancelTick);
            return;
        }

        byte attackPoint = packet.ReadByte();
        if (!record.TrySetAttackPoint(attackPoint)) {
            Logger.Error("Invalid AttackPoint({AttackPoint}) for {Record}", attackPoint, record);
            return;
        }

        RegionPath path = ReadRegionPath(packet);
        if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.Attack.Region: {skillUid}; AttackPoint: {attackPoint}; SendCount: {path.SendCount}; Arrow: {path.Arrow}"));
        }

        // Only an arrow an attack point packet of the cast declared sends one, once at its end and once per piercing
        // interval, in the hit window and its magic's flight, from a point its paths reach (SkillHitBudget.TakeRegionPath and
        // SkillHitRules.ReachTooFar, as a target packet's). Anything else places nothing.
        session.Field.TableMetadata.MagicPathTable.Entries.TryGetValue(record.Attack.MagicPathId, out IReadOnlyList<MagicPath>? paths);
        bool far = SkillHitRules.ReachTooFar(path.Position, record.CastPosition, record.Attack.Arrow, paths, session.Player.Position)
            || !SkillHitRules.Finite(path.Rotation);
        if (far || !record.Hits.TakeRegionPath(attackPoint, path.SendCount, path.Arrow, SkillHitRules.RegionPathRounds(record.Attack, paths), session.Field.FieldTick,
                SkillHitRules.RegionPathHitCap(record.Attack))) {
            if (session.Config.HitLog.Count(session.Field.FieldTick) is > 0 and int unlogged) {
                Logger.Information("Region path dropped: AttackPoint={AttackPoint} send count {SendCount} arrow {Arrow} at {Position}, past the paths' reach {Far}, {Unlogged} since the last line, character {CharacterId}: {Record}",
                    attackPoint, path.SendCount, path.Arrow, path.Position, far, unlogged, session.CharacterId, record);
            }
            return;
        }

        record.Position = path.Position;
        record.Rotation = path.Rotation;

        // Hide and Seek: where a seek shot lands decides whether it missed (HideAndSeekField.Landed).
        if (record.SkillId == Manager.Field.HideAndSeekField.SeekSkillId) {
            session.Field.HideAndSeek?.Landed(session.Player, record.Position);
        }
        session.Field.AddSkill(record);
    }

    private void HandleSync(GameSession session, IByteReader packet) {
        long skillUid = packet.ReadLong();
        SkillRecord? record = session.Player.ActiveSkills.Get(skillUid);
        if (record == null) {
            Logger.Warning("Invalid Sync Skill {SkillUid}", skillUid);
            return;
        }
        int skillId = packet.ReadInt();
        short skillLevel = packet.ReadShort();
        byte motionPoint = packet.ReadByte();

        if (record.Metadata.Data.Motions.Length <= motionPoint) {
            Logger.Warning("Invalid motion point {MotionPoint} for {SkillRecord}", motionPoint, record);
            SendRefused(session, record.CastUid, record.SkillId, record.Metadata.Data.Condition.CooldownTime,
                session.Config.GetSkillCooldown(record.SkillId), session.Field?.FieldTick ?? 0);
            return;
        }

        if (session.Player.Animation.PlayingSequence is null) {
            Logger.Warning("Last motion already expired on skill {SkillUid}", skillUid);
        }

        var position = packet.Read<Vector3>();
        var direction = packet.Read<Vector3>(); // either velocity or direction
        var rotation = packet.Read<Vector3>();
        var input = packet.Read<Vector3>(); // x and y match with wasd/arrow input, not normalized
        bool isCharge = packet.ReadBool();
        bool isRelease = packet.ReadBool();
        int unk3 = packet.ReadInt();

        if (!SkillHitRules.Finite(position) || !SkillHitRules.Finite(direction) || !SkillHitRules.Finite(rotation) || !SkillHitRules.Finite(input)) {
            return;
        }
        // Only a packet that passed: a dropped one leaves the cast's motion where it was.
        record.TrySetMotionPoint(motionPoint);

        session.Field?.Broadcast(SkillPacket.Sync(record, position, direction, rotation, input, isCharge, isRelease, unk3), session);

        if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.Sync: {skillId},{skillUid}; AttackPoint: {motionPoint}; IsCharge: {isCharge}; IsReleased: {isRelease}; UnkInt: {unk3}; Direction: {direction}"));
        }

        SkillMetadataMotionProperty motion = record.Metadata.Data.Motions[motionPoint].MotionProperty;

        session.Animation.TryPlaySequence(motion.SequenceName, motion.SequenceSpeed, AnimationType.Skill, record.Metadata);
    }

    // The client keeps a region hit of an attack with rayPhysxTest only when its line of sight from the owner reaches it
    // (SkillHitRules.SightTest, magicdata.cpp:1781-1799), so it never sends one past a wall or straight above or below
    // the owner: such a hit is refused. The server's test leans toward keeping, so an honest hit is not refused where
    // the server lacks the client's collision parts.
    private HitRefusal SightRefusal(GameSession session, Vector3 owner, IActor hit, Prism area, List<FieldBoxColliderEntity> boxes, SkillRecord record) {
        // In sight at any place the area reaches it at.
        var drop = SkillHitRules.SightDrop.None;
        FieldBoxColliderEntity? box = null;
        foreach ((Vector3 place, IPrism shape) in SkillHitRules.HitPlaces(hit, session.Field!.FieldTick)) {
            if (!area.Intersects(shape)) {
                continue;
            }
            drop = SkillHitRules.SightTest(owner, place, shape.Polygon, boxes, out box);
            if (drop == SkillHitRules.SightDrop.None) {
                return HitRefusal.None;
            }
        }
        switch (drop) {
            case SkillHitRules.SightDrop.Blocked:
                if (session.Config.SightLog.Count(session.Field.FieldTick) is > 0 and int unlogged) {
                    Logger.Information("Region hit past a box collider refused: {Hits} hits since the last line, skill {SkillId} level {Level} of character {CharacterId} on map {MapId}, {Distance:0} away, from {Owner} to {Target}, {Kind:l} {Box}",
                        unlogged, record.SkillId, record.Level, session.CharacterId, session.Field.MapId, Vector3.Distance(owner, hit.Position), owner, hit.Position, box!.IsWhiteBox ? "whitebox" : "cube", SkillHitRules.ClientBox(box));
                }
                return HitRefusal.Behind;
            case SkillHitRules.SightDrop.Overhead:
                return HitRefusal.Overhead;
            default:
                return HitRefusal.None;
        }
    }

    private void HandleTickSync(GameSession session, IByteReader packet) {
        long skillUid = packet.ReadLong();
        SkillRecord? record = session.Player.ActiveSkills.Get(skillUid);
        if (record == null) {
            Logger.Warning("Invalid TickSync Skill {SkillUid}", skillUid);
            return;
        }

        record.ServerTick = packet.ReadInt();
        // A sync forgets what the cast's point groups hit only as often as the client sends one: at each loop end of
        // a looping motion (SkillHitBudget.Sync). A sync is refused only when the motion's sequence is known to have
        // no loop and the skill does not continue while held. A sync refused here is still taken for the rest.
        // When the loop is not known (a prefixed sequence the client may play instead loops for its own length), the
        // syncs are not spaced.
        long intervalMs = session.Config.HeldInterval(record.Motion.MotionProperty, record.CastUid);
        bool loopUnknown = session.Config.LoopUnknown(record.Motion.MotionProperty);
        if (loopUnknown) {
            intervalMs = 0;
        }
        long tick = session.Field?.FieldTick ?? 0;
        record.Hits.CountLoop(tick, intervalMs, record.Motion.MotionProperty.LoopCount);
        // The repeat also waits for the skill's cooldown or a recharge use (ConfigManager.SyncTimingRefusal, which
        // draws once on the lag budget for that and the loop's time together); one sent before keeps the hits too,
        // and an accepted one of a recharge skill takes a use.
        bool loops = SkillCastRules.SyncLoops(intervalMs, record.Metadata.Property.ContinueSkill, loopUnknown);
        string? early = loops ? session.Config.SyncTimingRefusal(record.Metadata,
            !record.Metadata.Data.Consume.UseItem && SkillCastRules.IsJobSkill(record.SkillId, session.Config.Skill.SkillInfo.InAnyTree(record.SkillId)),
            record.ServerTick, tick, record.Hits.SyncEarlyBy(tick, intervalMs)) : null;
        if (early != null) {
            Logger.Debug("Tick sync keeps the point group hits, the repeat comes before the client sends it, on the cooldown, a recharge use or the loop's end ({Reason}): {Record}", early, record);
        } else if (!record.Hits.Sync(tick, loops, intervalMs, earlyDrawn: true)) {
            Logger.Debug("Tick sync keeps the point group hits (no loop): interval {Interval} ms: {Record}", intervalMs, record);
        } else {
            session.Config.TakeSyncRechargeUse(record.Metadata, record.ServerTick, tick);
        }

        if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.SyncTick: {skillUid}"));
        }

        // Only a skill that continues while held pays again at a sync, and only its spirit and stamina.
        if (SkillCastRules.SyncPays(record.Metadata.Property.ContinueSkill) && !session.Player.SkillSyncConsume(record)) {
            SendRefused(session, record.CastUid, record.SkillId, record.Metadata.Data.Condition.CooldownTime,
                session.Config.GetSkillCooldown(record.SkillId), session.Field?.FieldTick ?? 0);
            return;
        }

        string skillSequence = record.Motion.MotionProperty.SequenceName;
        string playingSequence = session.Player.Animation.PlayingSequence?.Name ?? "";

        if (skillSequence != playingSequence) {
            Logger.Warning($"Motion point on skill cast {skillUid} '{skillSequence}' doesn't match playing sequence '{playingSequence}'", skillUid);
            return;
        }

        session.Player.Animation.SetLoopSequence(true, true);
    }

    private void HandleCancel(GameSession session, IByteReader packet) {
        long skillUid = packet.ReadLong();
        SkillRecord? record = session.Player.ActiveSkills.Get(skillUid);
        if (record == null) {
            Logger.Warning("Invalid Cancel Skill {SkillUid}", skillUid);
            return;
        }

        session.Player.InBattle = true;
        if (record.CancelTick == 0 && session.Field != null) {
            record.CancelTick = session.Field.FieldTick;
        }
        session.Field?.Broadcast(SkillPacket.Cancel(record), SkillCastRules.CancelGoesToCaster(endedByServer: false) ? null : session);
        // A cancelled cast's guide is taken off with it.
        if (session.MagicGuide is { } magicGuide && magicGuide == record.MagicGuide) {
            session.RemoveMagicGuide();
        }

        if (session.Player.DebugSkills) {
            session.Send(NoticePacket.Message($"Skill.Cancel: {skillUid}"));
        }
        // The client cancels a cast after an attack point only past its motion's combo or end key (stateskill.cpp:952,
        // :1004, :1025, :1064, :1541-1561), so a cast that took one keeps its motion for the next cast: cleared, a cancel
        // let the next cast in with no motion time at all.
        if (!record.Hits.HasPoint) {
            session.Config.ClearCastMotion(record.SkillId);
        }

        session.Animation.CancelSequence();
    }
}
