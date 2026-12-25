using System.Numerics;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Tools.Collision;

namespace Maple2.Server.Game.Util;

public static class SkillUtils {
    // An attack's area at position facing angle, placed as the client places its collision shape (StateSkill
    // FUN_1417e95a0: DetectWithEulerRotation at the position plus the range offset turned to the facing, rotated by
    // the facing plus the range's z rotation). An attack of method type 1 takes neither the offset nor the rotation.
    public static Prism GetPrism(this SkillMetadataAttack attack, in Vector3 position, float angle,
            ApplyTargetType applyTarget = ApplyTargetType.None, float reach = 0) =>
        attack.Range.GetPrism(position, angle, applyTarget, attack.AttackMethodType != 1, reach);

    // How much farther a box or frustum attack reaches when its cast moves by key: the client gives the shape
    // CSkillRecord::FUN_141759ad0 as its z offset (StateSkill::PickAttackTargets, for an arrow other than nonTarget 1)
    // and CSkillCollisionManager::GetCached adds it to the depth. It is the motion's keyMove, but 0 when the motion
    // moves a set distance, when the use overrides the key move, or when the use has no direction.
    public static float KeyMoveReach(SkillMetadataMotionProperty motion, SkillMetadataArrow arrow, float keyMoveOverride, in Vector3 castDirection) =>
        arrow.NonTarget == SkillTargetType.Owner || motion.MoveDistance != 0 || keyMoveOverride != 0 || castDirection == Vector3.Zero
            ? 0 : motion.KeyMove;

    public static Prism GetPrism(this SkillMetadataRange range, in Vector3 position, float angle, ApplyTargetType applyTarget, bool placed = true,
            float reach = 0) {
        Vector3 offset = placed ? TurnOffset(range.RangeOffset, angle) : Vector3.Zero;
        float adjustedAngle = angle + (placed ? range.RotateZDegree : 0) + 180;
        var origin = new Vector2(position.X + offset.X, position.Y + offset.Y);
        float bottom = position.Z + offset.Z;
        // The apply target picks no shape (a region buff's box is the client's box too, CSkillCollisionManager::GetCached).
        if (range.Type == SkillRegion.None) {
            return new Prism(IPolygon.Null, 0, 0);
        }

        // The client's shapes take the range add (CSkillCollisionManager::GetCached sets it as the shape's size,
        // skillcollisionmanager.cpp:208) as reach behind and below, never as width: a box runs from add.y behind the
        // origin to the distance ahead and from add.z below it to the height above (CBoxCollision::vfunc_4,
        // boxcollision.cpp:102-103); a frustum starts add.y behind and add.z below the origin with its near width there
        // and its depth grown by add.y (CFrustumCollision::vfunc_3 and vfunc_4, frustumcollision.cpp:62, 95-96); a
        // cylinder and a hole cylinder reach add.z below the origin and the height above it
        // (unit_141083230_cylindercollision.cpp:29-30, holecylindercollision.cpp:52-59). add.x is never read. A box
        // and a frustum also reach the key move's reach farther (KeyMoveReach, skillcollisionmanager.cpp:141, 148, 177, 183).
        float behind = range.Type is SkillRegion.Box or SkillRegion.Frustum ? range.RangeAdd.Y : 0;
        float turned = adjustedAngle * MathF.PI / 180;
        Vector2 start = origin - behind * new Vector2(-MathF.Sin(turned), MathF.Cos(turned));
        IPolygon polygon = range.Type switch {
            SkillRegion.Box => new Trapezoid(start, range.Width, range.Width, range.Distance + reach + behind, adjustedAngle),
            SkillRegion.Cylinder => new Circle(origin, range.Distance),
            SkillRegion.Frustum => new Trapezoid(start, range.Width, range.EndWidth, range.Distance + reach + behind, adjustedAngle),
            SkillRegion.HoleCylinder => new HoleCircle(origin, range.Width, range.EndWidth),
            _ => throw new ArgumentOutOfRangeException($"Invalid range type: {range.Type}"),
        };

        return new Prism(polygon, bottom - range.RangeAdd.Z, range.Height + range.RangeAdd.Z);
    }

    public static Prism GetPrism(this SkillMetadataRange range, in Vector3 position, float angle) =>
        range.GetPrism(position, angle, ApplyTargetType.None);

    // A region skill's area (FieldSkill): the client never searches for these, so the offset is added as it is, not
    // turned to the facing, and the area is rotated by the angle plus the range's z rotation.
    public static Prism GetRegionPrism(this SkillMetadataAttack attack, in Vector3 position, float angle) =>
        attack.Range.GetPrism(position + attack.Range.RangeOffset, angle + attack.Range.RotateZDegree, attack.Range.ApplyTarget, placed: false);

    // The client's search frame for an attack cast at position facing angle (StateSkill FUN_1417e95a0 setting up the
    // detect context): the origin is the position plus the range offset turned to the facing, the facing is the angle
    // plus the range's z rotation, and the order is the attack's direction. An attack of method type 1 (its arrow
    // hits) takes neither the offset nor the z rotation.
    public static TargetSort GetTargetSort(this SkillMetadataAttack attack, in Vector3 position, float angle) =>
        attack.AttackMethodType == 1
            ? new TargetSort(attack.Direction ?? 3, position, angle)
            : attack.Range.GetTargetSort(attack.Direction ?? 3, position, angle);

    // The client turns the offset by MakeZRotation(pi - r) (r the facing in radians), so its y runs along the facing
    // (sin r, -cos r) and its x along the right axis (-cos r, -sin r).
    public static TargetSort GetTargetSort(this SkillMetadataRange range, int direction, in Vector3 position, float angle) =>
        new(direction, position + TurnOffset(range.RangeOffset, angle), angle + range.RotateZDegree);

    public static Vector3 TurnOffset(in Vector3 offset, float angle) {
        float radians = angle * MathF.PI / 180;
        float sin = MathF.Sin(radians), cos = MathF.Cos(radians);
        return new Vector3(-offset.X * cos + offset.Y * sin, -offset.X * sin - offset.Y * cos, offset.Z);
    }

    // The shape an attack's area is tested against. The client tests each target's own box (CBaseCollision::Detect
    // with the target's bounding box, box against box), and a player's is the default PC box, 70 by 70 and 150 high
    // (PC::SetDefaultBoundingBox), so an area hits a player whose box it touches, not only one whose position is
    // inside it. Before, a player was a circle of radius 10 here and a trap's box missed a player standing on the
    // edge of the trap's cube (GitHub issue #160).
    // A riding player's box is the ride's (NpcProjectileRules.PlayerBox). Every hit test of a player goes through
    // here: attack areas (Filter, SkillHandler), npc areas and npc shots.
    public static IPrism HitShape(IActor entity) {
        if (entity is not FieldPlayer player) {
            return entity is FieldNpc npc ? npc.HitShape : entity.Shape;
        }
        RideMetadataCollision? box = RideBox(player);
        FieldPlayer holder = box == null ? player : RideHolder(player);
        return NpcProjectileRules.PlayerBox(holder.Position, holder.Rotation.Z, box, holder.Rotation.X);
    }

    // The point a shot follows on its target: over its place, at the middle of its hit box (NpcProjectileRules.AimPoint).
    // The server's own box of a large boss can lie well off the boss's place, so there it is the middle of that box.
    public static Vector3 AimPoint(IActor entity) {
        if (entity is FieldNpc { IsCorpse: false } npc && npc.Value.Metadata.Property.Collision?.ServerBox != null) {
            IPrism box = npc.HitShape;
            return new Vector3(box.Polygon.Center(), (box.Height.Min + box.Height.Max) / 2);
        }
        return NpcProjectileRules.AimPoint(entity.Position, HitHeight(entity));
    }

    // The height of an actor's hit box (HitShape); a shot aims at its middle (AimPoint).
    public static float HitHeight(IActor entity) {
        if (entity is FieldPlayer player) {
            return NpcProjectileRules.PlayerBoxHeight(RideBox(player));
        }
        Maple2.Tools.Collision.Range height = HitShape(entity).Height;
        return height.Max - height.Min;
    }

    // The box of the ride a player is on, a passenger's the owner's ride (the client's GetRidee); null when it rides
    // none. Field reads only, so a hit test allocates nothing for it.
    public static RideMetadataCollision? RideBox(FieldPlayer player) => player.Session.Ride?.Ride?.Metadata.Collision;

    // The player where the ride a player is on stands: the ride is posed at its owner, so a passenger's box is the
    // owner's ride where the owner is, turned as the owner faces (the client poses the ridee's box at the ridee,
    // GameObject::vfunc_50). The player itself when it owns the ride or the owner is not on its field.
    public static FieldPlayer RideHolder(FieldPlayer player) {
        Ride? ride = player.Session.Ride?.Ride;
        return ride != null && ride.OwnerId != player.ObjectId && player.Session.Field?.TryGetPlayer(ride.OwnerId, out FieldPlayer? owner) == true
            ? owner : player;
    }

    public static IEnumerable<T> Filter<T>(this Prism prism, IEnumerable<T> entities, int limit = 10) where T : IActor {
        HashSet<int> addedActorObjectIds = [];
        foreach (T entity in entities) {
            if (limit <= 0) {
                yield break;
            }

            if (addedActorObjectIds.Contains(entity.ObjectId)) {
                continue;
            }

            if (entity.IsDead && entity is not FieldNpc { IsCorpse: true }) {
                continue;
            }

            IPrism shape = HitShape(entity);
            if (prism.Intersects(shape)) {
                addedActorObjectIds.Add(entity.ObjectId);
                limit--;
                yield return entity;
            }
        }
    }

    public static IEnumerable<T> Filter<T>(this Prism[] prisms, IEnumerable<T> entities, int limit = 10, ICollection<IActor>? ignore = null) where T : IActor {
        HashSet<int> addedActorObjectIds = [];
        foreach (T entity in entities) {
            if (limit <= 0) {
                yield break;
            }

            if (addedActorObjectIds.Contains(entity.ObjectId)) {
                continue;
            }

            if (entity.IsDead && entity is not FieldNpc { IsCorpse: true }) {
                continue;
            }
            if (ignore != null && ignore.Contains(entity)) {
                continue;
            }

            // An entity is a target once, however many of the prisms (a multi-tile region) it stands in. Before, it came
            // once per prism: hit and given the effects that many times, and counted that many times against the limit.
            IPrism shape = HitShape(entity);
            foreach (Prism prism in prisms) {
                if (prism.Intersects(shape)) {
                    limit--;
                    addedActorObjectIds.Add(entity.ObjectId);
                    yield return entity;
                    break;
                }
            }
        }
    }

    public static bool Check(this BeginCondition condition, IActor caster, IActor owner, IActor target, EventConditionType eventType = EventConditionType.Activate, int eventSkillId = 0, int eventBuffId = 0, IActor? ownedBy = null, float probabilityFactor = 1f) {
        if (condition.PvpZone != PvpZoneApply.Everywhere && !PvpZoneHolds(condition.PvpZone, owner.Field.Metadata.Property.Type)) {
            return false;
        }
        // The chance holds for every caster: 39 npc skills and 25 npc and pet effects give an effect with one below 1.
        // Rolled for players only, an npc gave it on each hit.
        if (!SkillCastRules.ProcHolds(condition.Probability, probabilityFactor, Random.Shared.NextDouble())) {
            return false;
        }
        if (caster is FieldPlayer player) {
            if (!FieldHolds(condition, caster.Field) || !PlayerHolds(condition, player, owner)) {
                return false;
            }
            if (condition.OnlyOnBattleMount && player.Session.Ride.Ride?.Metadata.Basic.Type != RideOnType.Battle) {
                return false;
            }
            if (!condition.AllowOnBattleMount && player.Session.Ride.Ride?.Metadata.Basic.Type == RideOnType.Battle) {
                return false;
            }
        }

        return SubConditionsHold(condition, caster, owner, target, ownedBy ?? caster, eventType, eventSkillId, eventBuffId);
    }

    // Whether a held buff's own condition holds (Buff.Enabled). A buff another actor gave is tested on its holder: its
    // caster's death, stance, mount, map or logout switches nothing off. In the original's packets none of the 36 buffs on
    // monsters whose caster died was switched off before it ran out or its caster revived, while the caster's own buffs
    // were (409 of them), and a buff an npc had put on a player went off with that player's death and on with the revive.
    // The holder's battle mount is left to Buff.Suspended, as in the client (AdditionalCli::Update). A player's
    // buff on an npc is tested on the map; an npc's buff on a player, never tested on its caster, now on the player's
    // death. No effect given to a target tests its caster's level, job, weapon, stats or movement.
    public static bool HoldsFor(this BeginCondition condition, IActor caster, IActor holder) {
        if (caster.ObjectId == holder.ObjectId) {
            return condition.Check(caster, holder, holder);
        }
        if (condition.PvpZone != PvpZoneApply.Everywhere && !PvpZoneHolds(condition.PvpZone, holder.Field.Metadata.Property.Type)) {
            return false;
        }
        var player = holder as FieldPlayer;
        if (caster is FieldPlayer) {
            if (!FieldHolds(condition, holder.Field) || player != null && !PlayerHolds(condition, player, player)) {
                return false;
            }
            if (condition.OnlyOnBattleMount && player != null && player.Session.Ride.Ride?.Metadata.Basic.Type != RideOnType.Battle) {
                return false;
            }
        } else if (player is { IsDead: true } && !condition.AllowDead) {
            return false;
        }
        return SubConditionsHold(condition, caster, holder, holder, caster, EventConditionType.Activate, 0, 0);
    }

    // The tests of the map.
    private static bool FieldHolds(BeginCondition condition, FieldManager field) {
        if (condition.OnlyShadowWorld && field.Metadata.Property.Type != MapType.Shadow) {
            return false;
        }
        if (condition.OnlyFlyableMap && !field.Metadata.Property.CanFly) {
            return false;
        }
        if (!condition.AllowOnSurvival && (field.Metadata.Property.Type is MapType.SurvivalTeam or MapType.SurvivalSolo)) {
            return false;
        }
        if (condition.Maps.Length > 0 && !condition.Maps.Contains(field.MapId)) {
            return false;
        }
        if (condition.MapTypes.Length > 0 && !condition.MapTypes.Contains(field.Metadata.Property.Type)) {
            return false;
        }
        if (condition.Continents.Length > 0 && !condition.Continents.Contains(field.Metadata.Property.Continent)) {
            return false;
        }
        return condition.DungeonGroupType.Length == 0 ||
               field is DungeonFieldManager dungeon && condition.DungeonGroupType.Contains(dungeon.DungeonMetadata.GroupType);
    }

    // The tests of a player's own state; ActiveSkill is looked for on casting.
    private static bool PlayerHolds(BeginCondition condition, FieldPlayer player, IActor casting) {
        if (!condition.AllowDead && player.IsDead) {
            return false;
        }
        if (player.Value.Character.Level < condition.Level) {
            return false;
        }
        if (player.Session.Currency.Meso < condition.Mesos) {
            return false;
        }
        if (condition.Gender != Gender.All && player.Value.Character.Gender != condition.Gender) {
            return false;
        }
        if (condition.JobCode.Length > 0 && !condition.JobCode.Contains(player.Value.Character.Job.Code())) {
            return false;
        }
        if (condition.Weapon?.Length > 0) {
            if (!condition.Weapon.Any(weapon => weapon.Check(player))) {
                return false;
            }
        }
        foreach ((BasicAttribute stat, long value) in condition.Stat) {
            if (player.Stats.Values[stat].Total < value) {
                return false;
            }
        }
        if (condition.DurationWithoutMoving > 0) {
            if (player.PositionTick.Duration < condition.DurationWithoutMoving) {
                return false;
            }
        }
        return condition.ActiveSkill.Length == 0 || !condition.ActiveSkill.All(id => casting.Animation.Current?.Skill?.Id != id);
    }

    private static bool SubConditionsHold(BeginCondition condition, IActor caster, IActor owner, IActor target, IActor ownedBy,
            EventConditionType eventType, int eventSkillId, int eventBuffId) {
        // The event belongs to the sub-condition that names it. A sibling without eventCondition (0) then holds for
        // that event too: 90000296 has eventCondition 6 on owner and only NpcRanks on target. Chosen here; before,
        // such a target required event 0 and the proc never fired.
        bool named = Names(condition.Caster) || Names(condition.Owner) || Names(condition.Target);
        return condition.Caster.Check(caster, ownedBy, eventType, eventSkillId, eventBuffId, named) && condition.Owner.Check(owner, ownedBy, eventType, eventSkillId, eventBuffId, named) && condition.Target.Check(target, ownedBy, eventType, eventSkillId, eventBuffId, named);

        static bool Names(BeginConditionTarget? sub) => sub != null && sub.Event.Type != EventConditionType.Activate;
    }

    // applyPvPZoneType (4,823 effect levels on 1,699 effects; no skill uses it): 1 holds outside PvP zones, 2 only in
    // them. The client loads it into its effect level data (AdditionalLevelData::LoadCondition @0x1401757f0) and
    // reads it nowhere else, so the server checks it. A PvP zone is a map of type Pvp (arenas and battlefields), as
    // for clearEffectFromPVPZone on entering one (BuffManager.EnterField); chosen here: the holder's map, for npcs
    // too. Before, both halves of a PvE/PvP pair (10100151 and 10100152) applied everywhere at once.
    internal static bool PvpZoneHolds(PvpZoneApply apply, MapType mapType) {
        return apply switch {
            PvpZoneApply.OutsidePvp => mapType != MapType.Pvp,
            PvpZoneApply.InsidePvp => mapType == MapType.Pvp,
            _ => true,
        };
    }

    // hasBuffOwner (Owned): the buff must be one ownedBy cast, the condition's caster or, for a buff's event skills, that
    // buff's caster. The client only loads the flag; its one reader of the same field family, the range select's
    // targetHasBuffOwner, takes a buff cast by the searching actor (CBaseCollision, HasEnabledWithIdAndCaster). Before,
    // the test compared the holder's object id with 0 and never failed.
    // checkActivateBuff (OnlyEnabledBuffs): a buff held but switched off (Buff.Enabled) counts only without the flag. In the
    // original's packets 120020213 (no flag) stays on through every switch of the 10900271 it names, and 11000332 (with
    // the flag) goes off within 0.2 s of each time its 11000241 does.
    private static bool Check(this BeginConditionTarget? condition, IActor target, IActor ownedBy, EventConditionType eventType = EventConditionType.Activate, int eventSkillId = 0, int eventBuffId = 0, bool eventNamedElsewhere = false) {
        if (condition == null) {
            return true;
        }

        if (condition.Event.Type != eventType && !(eventNamedElsewhere && condition.Event.Type == EventConditionType.Activate)) {
            return false;
        }

        foreach ((int id, short level, bool owned, int count, CompareType compare) in condition.Buff) {
            List<Buff> buffs = BuffManager.CopyFromHandler(() => target.Buffs.EnumerateBuffs(id));
            bool validBuff = false;
            foreach (Buff buff in buffs) {
                if (buff.Level < level) {
                    continue;
                }
                if (owned && buff.Caster.ObjectId != ownedBy.ObjectId) {
                    continue;
                }
                if (condition.OnlyEnabledBuffs && !buff.Enabled) {
                    continue;
                }

                if (count > 0) {
                    bool compareResult = compare switch {
                        CompareType.Equals => buff.Stacks == count,
                        CompareType.Less => buff.Stacks < count,
                        CompareType.LessEquals => buff.Stacks <= count,
                        CompareType.Greater => buff.Stacks > count,
                        CompareType.GreaterEquals => buff.Stacks >= count,
                        _ => true,
                    };

                    if (!compareResult) {
                        continue;
                    }
                }

                validBuff = true;
                break;
            }
            if (!validBuff) {
                return false;
            }
        }

        foreach ((BasicAttribute attribute, float value, CompareType compare, CompareStatValueType valueType) in condition.Stat) {
            float targetValue = valueType switch {
                CompareStatValueType.CurrentPercentage when target.Stats.Values[attribute].Total == 0 => 0,
                CompareStatValueType.CurrentPercentage => (float) target.Stats.Values[attribute].Current / target.Stats.Values[attribute].Total,
                CompareStatValueType.TotalValue => target.Stats.Values[attribute].Total,
                _ => 0,
            };

            bool compareResult = compare switch {
                CompareType.Equals => targetValue == value,
                CompareType.Less => targetValue < value,
                CompareType.LessEquals => targetValue <= value,
                CompareType.Greater => targetValue > value,
                CompareType.GreaterEquals => targetValue >= value,
                _ => true,
            };
            if (!compareResult) {
                return false;
            }
        }

        // hasNotBuffOwner (HasNotBuffOwned): only a buff ownedBy cast fails the test, as hasBuffOwner counts only one.
        // Only an enabled copy fails it, as the client's buff tests count only enabled records (HasEnabledWithId /
        // HasEnabledWithIdAndCaster, basecollision.cpp:333-336) and as RangeTargetSelect.Excludes does. That holds with and
        // without checkActivateBuff: the original's packets show it only for a test with the flag (11100291 stays on beside
        // a 11100302 that is switched off).
        if (condition.HasNotBuffIds.Length > 0 && condition.HasNotBuffIds.Any(id => BuffManager.CopyFromHandler(() => target.Buffs.EnumerateBuffs(id))
                .Any(buff => buff.Enabled && (!condition.HasNotBuffOwned || buff.Caster.ObjectId == ownedBy.ObjectId)))) {
            return false;
        }

        if (condition.InRange is { } inRange && !InRangeHolds(inRange, target)) {
            return false;
        }

        // NpcRanks (KR: 7 on 90000499's proc): only an npc of a listed class. No client reader; chosen here.
        if (condition.NpcClasses is { Length: > 0 } classes && !(target is FieldNpc ranked && classes.Contains(ranked.Value.Metadata.Basic.Class))) {
            return false;
        }

        // Verify if these conditions are only for player.
        if (target is FieldPlayer player) {
            if (condition.States.Length > 0 && !condition.States.Contains(player.State)) {
                return false;
            }

            if (condition.SubStates.Length > 0 && !condition.SubStates.Contains(player.SubState)) {
                return false;
            }

            if (condition.Masteries.Count > 0 && !condition.Masteries.All(mastery => player.Session.Mastery[mastery.Key] >= mastery.Value)) {
                return false;
            }
        } else if (target is FieldNpc npc) {
            if (condition.NpcIds.Length > 0 && !condition.NpcIds.Contains(npc.Value.Id)) {
                return false;
            }
        }

        if (condition.Event.BuffIds.Length > 0 && !condition.Event.BuffIds.Contains(eventBuffId)) {
            return false;
        }
        // A stack event is raised for each stack of any buff the holder has, and no KR stack row (87 levels) names an
        // eventEffectID: each names the stacking buff in its hasBuffID instead. So the row fires only for a stack of a
        // buff it names; else 10200267's row (10200264 at 4) recast 10200268, restarting it, on each stack of another buff.
        if (eventType == EventConditionType.OnBuffStacksReached && condition.Event.Type == eventType && condition.Event.BuffIds.Length == 0
            && condition.Buff.Length > 0 && !condition.Buff.Any(buff => buff.Id == eventBuffId)) {
            return false;
        }
        if (condition.Event.SkillIds.Length > 0 && !condition.Event.SkillIds.Contains(eventSkillId)) {
            return false;
        }
        // eventIgnoreSkillID: the client reads no such field; its twin ownerEventNoSkillID in AdditionalActionAdditional
        // is loaded and never tested. An event from a listed skill fails here. Chosen here. KR: 50005300 and 50005301
        // skip hits of 10400062. Null in effect rows from an older ingest.
        if (condition.Event.IgnoreSkillIds is { Length: > 0 } ignored && ignored.Contains(eventSkillId)) {
            return false;
        }

        return true;
    }

    // targetCheckRange / targetInRangeCount / targetFriendly / targetCountSign: the count of the checked actor's
    // enemies (friendly 1) or allies (2) within the range, compared with the count. The client loads the check
    // (Unk_SkillOverlapCondition) and never evaluates it, so the server does. Tooltips give the meaning: 90050886
    // (900, 4, enemies, GreaterEquals) is "4 or more hostile targets within 9 m, combat power +520", 90051222 (1000,
    // 1, Equals) "active when one hostile target is within 10 m", 10500111 (400, 0, Equals) spirit regen with no
    // enemy within 4 m. A held buff re-checks it on each update (Buff.UpdateEnabled), so it turns on and off as
    // actors come and go. Chosen here: distance between positions, dead actors and the checked actor not counted.
    internal static bool InRangeHolds(BeginConditionTarget.TargetCheck inRange, IActor target) {
        int count = target.Field.CountAround(target, inRange.MinRangeDistance, inRange.RangeDistance, inRange.Friendly != 2);
        return CountHolds(inRange.Compare, count, inRange.RangeCount);
    }

    internal static bool CountHolds(CompareType compare, int count, int wanted) => compare switch {
        CompareType.Equals => count == wanted,
        CompareType.Less => count < wanted,
        CompareType.LessEquals => count <= wanted,
        CompareType.Greater => count > wanted,
        CompareType.GreaterEquals => count >= wanted,
        _ => false,
    };

    private static bool Check(this BeginConditionWeapon weapon, FieldPlayer player) {
        return IsValid(weapon.LeftHand, EquipSlot.LH) && IsValid(weapon.RightHand, EquipSlot.RH);

        bool IsValid(ItemType itemType, EquipSlot slot) {
            if (itemType.Type == 0) return true;
            Item? handItem = player.Session.Item.Equips.Get(slot);
            return handItem != null && handItem.Type.Type == itemType.Type;
        }
    }
}
