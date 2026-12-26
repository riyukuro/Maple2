using System.Numerics;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.Collision;
using Maple2.Tools.Extensions;

using Serilog;

namespace Maple2.Server.Game.Util;

// The checks a cast passes before any cost is paid, for a skill use (Skill 0x20, SkillHandler) and a state skill
// (StateSkill 0x21, StateSkillHandler). The client sends both from the same use path (MyPC::vfunc_102, then
// StateSkill::FUN_1417ea570 picks 0x21 for a skill whose main type has a state), after the same checks
// (CSkillSystem::FUN_141769b70 and FUN_14176a8c0), so the server checks both alike. Only the cast timing is left out
// for a state skill: the server keeps no cast time for one.
public static class SkillCastCheck {
    // Read at each line (one a refused cast), so a test that sets the logger gets the reasons.
    private static ILogger Logger => Log.Logger.ForContext(typeof(SkillCastCheck));

    // The home row that stops a first-motion cast of the main type for this player, or null. The client asks it on
    // the base skill (CreateSkillRecord); the server has the cast id, whose main type is the same for every KR combo.
    public static HomePermission? HomeRowStops(GameSession session, int mainType, bool laterMotion) {
        if (laterMotion || HomePermissionRules.SkillRow(mainType) is not { } row
            || !HomePermissionRules.SkillRowApplies(row, AdminLevel.Of(session.Player.Value.Account.AdminPermissions))) {
            return null;
        }
        return HomeRowCheck.Blocks(session, row) ? row : null;
    }

    // The same for a global client, which may ask two rows of one cast (GlobalCastRules.HomeRows).
    private static HomePermission? GlobalHomeRowStops(GameSession session, SkillMetadataProperty property, bool laterMotion) {
        if (laterMotion) {
            return null;
        }
        foreach (HomePermission row in GlobalCastRules.HomeRows(property)) {
            if (HomePermissionRules.SkillRowApplies(row, AdminLevel.Of(session.Player.Value.Account.AdminPermissions)) && HomeRowCheck.Blocks(session, row)) {
                return row;
            }
        }
        return null;
    }

    // What the global client's begin condition asks of the character (GlobalCastRules.NeedsRefusal).
    private static int? GlobalNeedsRefusal(GameSession session, SkillRecord record, bool laterMotion) {
        Character character = session.Player.Value.Character;
        Stats stats = session.Player.Stats.Values;
        return GlobalCastRules.NeedsRefusal(record.SkillId, laterMotion, record.Metadata.Data.Condition, character.Level, character.Gender, character.Job.Code(),
            session.Currency.Meso, session.Field.Metadata.Property.Type is MapType.SurvivalSolo or MapType.SurvivalTeam,
            trophy => session.AchievementMetadata.TryGet(trophy.Id, out AchievementMetadata? metadata) && metadata.Grades.Count > 0
                && session.Achievement.HasAchievement(trophy.Id, trophy.Grade > 0 ? trophy.Grade : metadata.Grades.Keys.Max()),
            item => session.Item.Inventory.Find(item.Id, item.Rarity > 0 ? item.Rarity : -1).Sum(held => (long) held.Amount) >= item.Amount,
            attribute => stats[attribute].Current);
    }

    // Checked before any cost is paid. A dead player casts only a skill that allows it, and no one casts a skill
    // that a buff held disables or that names other fields, or a skill that takes the caster off the ride while on it;
    // no first motion comes without the buffs the condition requires or with a buff of a group it refuses. A skill of a job's tree
    // must be in the caster's own tree at that level or above; a skill of no tree must be one some client path gives a player. An item skill must also
    // be off cooldown, its own and its cooldown group's; a job skill must not come too early after its last cast. Every skill must
    // find its hand weapons held and its spirit threshold met.
    // No cast comes before the motion of the last cast lets the next one in. castTick null (a state skill) leaves
    // the timing checks out.
    public static bool Allowed(GameSession session, SkillRecord record, long tick, int? castTick, out SkillCooldown? blocking) {
        blocking = null;
        BeginCondition condition = record.Metadata.Data.Condition;
        if (SkillCastRules.RefusedDead(session.Player.IsDead, condition.AllowDead)) {
            return false;
        }
        SkillRecord? held = session.Player.ActiveSkills.Get(record.CastUid);
        bool laterMotion = SkillCastRules.LaterMotion(record.MotionPoint, record.SkillId, held?.SkillId, held?.MotionPoint ?? 0);
        int disabledType = ClientVersion.IsGms2 ? GlobalCastRules.DisabledType(record.Metadata.Property) : record.Metadata.Property.MainType;
        if (SkillCastRules.TypeDisabled(session.Player.Buffs.SkillUseDisableMask(), SkillCastRules.FieldTypeMask(session.Field.Metadata.Limit.DisableSkills),
                disabledType, laterMotion)) {
            Logger.Debug("Cast refused, skill {SkillId} of type {Type} is disabled by a buff held or the field", record.SkillId, disabledType);
            return false;
        }
        // A home's row for the skill's main type (potion, glide, climb or a learned skill) stops it there for the
        // player it covers (HomeRowCheck): checked on the first motion only, as the client checks it before the cast.
        if ((ClientVersion.IsGms2 ? GlobalHomeRowStops(session, record.Metadata.Property, laterMotion)
                : HomeRowStops(session, record.Metadata.Property.MainType, laterMotion)) is { } row) {
            Logger.Debug("Cast refused, skill {SkillId}: the home's {Row} row stops it", record.SkillId, row);
            return false;
        }
        if (SkillCastRules.StateFieldRefusal(SkillCastRules.ExpectedState(record.Metadata.Property.MainType, record.Metadata.Property.State), laterMotion,
                session.Field.Metadata.Property.CanFly, session.Field.Metadata.Property.CanClimb,
                AdminLevel.Of(session.Player.Value.Account.AdminPermissions), SkillCastRules.IsGmGlide(record.SkillId, ClientVersion.IsGms2)) is { } fieldAnswer) {
            Logger.Debug("Cast refused, skill {SkillId}: field {MapId} answers {Answer:X} for its state", record.SkillId, session.Field.MapId, fieldAnswer);
            return false;
        }
        // The same holds for a buff that disables the skill itself (answer 0x1f): checked on the first motion only.
        if (!laterMotion && session.Player.Buffs.SkillUseDisabled(record.SkillId)) {
            Logger.Debug("Cast refused, a buff held disables skill {SkillId}", record.SkillId);
            return false;
        }
        if (SkillCastRules.MapRefuses(condition.Maps, session.Field.MapId)) {
            Logger.Debug("Cast refused, skill {SkillId} is not for field {MapId}", record.SkillId, session.Field.MapId);
            return false;
        }
        FieldPlayer player = session.Player;
        if (SkillCastRules.ConditionRefusal(record.SkillId, laterMotion, condition.OnlyShadowWorld, session.Field.Metadata.Property.Continent == Continent.ShadowWorld,
                condition.OnlyFlyableMap, session.Field.Metadata.Property.CanFly, condition.AllowOnBattleMount, condition.OnlyOnBattleMount,
                session.Ride.Ride?.Metadata.Basic.Type == RideOnType.Battle, player.Stats.Values[BasicAttribute.Health].Current) is { } answer) {
            Logger.Debug("Cast refused, skill {SkillId}: the client's begin condition answers {Answer:X}", record.SkillId, answer);
            return false;
        }
        if (SkillCastRules.EffectRefusal(record.SkillId, laterMotion, condition.RequireEffects, id => player.Buffs.HeldOrJustLost(id, tick),
                condition.NotEffectGroups, group => player.Buffs.GroupHeldSettled(group, tick)) is { } effectAnswer) {
            Logger.Debug("Cast refused, skill {SkillId}: the client's begin condition answers {Answer:X} for the buffs held", record.SkillId, effectAnswer);
            return false;
        }
        if (ClientVersion.IsGms2 && GlobalNeedsRefusal(session, record, laterMotion) is { } needsAnswer) {
            Logger.Debug("Cast refused, skill {SkillId}: the global client's begin condition answers {Answer:X}", record.SkillId, needsAnswer);
            return false;
        }
        if (SkillCastRules.LapenshardFieldRefuses(record.SkillId, laterMotion, session.Field.Metadata.Property.Type == MapType.Pvp,
                ContentShutdownConfig.Contents.Contains(SkillCastRules.LapenshardSkillContent),
                session.Config.WornLapenshards().Select(itemId => session.ItemMetadata.TryGet(itemId, out ItemMetadata? item) ? item.Skill : null))) {
            Logger.Debug("Cast refused, skill {SkillId}: a worn shard gives it and field {MapId} is a PvP field", record.SkillId, session.Field.MapId);
            return false;
        }
        if (SkillCastRules.GuildPvpAwakeningRefuses(record.SkillId, laterMotion, session.Field.FieldInstance?.Type == InstanceType.GuildPvp,
                () => session.TableMetadata.JobTable.Entries.TryGetValue(session.Player.Value.Character.Job.Code(), out JobTable.Entry? job)
                    ? job.Skills.GetValueOrDefault(SkillRank.Awakening) : null)) {
            Logger.Debug("Cast refused, skill {SkillId} is an awakening skill and field {MapId} is a guild PvP field", record.SkillId, session.Field.MapId);
            return false;
        }
        if (SkillCastRules.HeldWeaponRefuses(record.SkillId, laterMotion, record.Metadata.Property.MainType, session.HeldLiftup?.SkillId)) {
            Logger.Debug("Cast refused, skill {SkillId} is an object weapon's skill and no weapon of it is held", record.SkillId);
            return false;
        }
        if (SkillCastRules.EpFieldRefuses(session.Field.Metadata.Limit.Dash, record.Metadata.Data.Consume.Stat.GetValueOrDefault(BasicAttribute.Stamina))) {
            Logger.Debug("Cast refused, skill {SkillId} costs EP and field {MapId} allows no EP skill", record.SkillId, session.Field.MapId);
            return false;
        }
        if (SkillCastRules.RideRefuses(record.Metadata.Property.UnrideOnUse, record.Metadata.Property.MainType,
                session.Ride.Ride is { Action: RideOnActionDefault } ride && ride.OwnerId == session.Player.ObjectId)) {
            Logger.Debug("Cast refused, skill {SkillId} is not cast from a ride", record.SkillId);
            return false;
        }
        SkillInfo skillInfo = session.Config.Skill.SkillInfo;
        bool inAnyTree = skillInfo.InAnyTree(record.SkillId);
        int heldSet = session.SkillSets.Current;
        short setLevel = inAnyTree && heldSet != 0 ? session.TableMetadata.SkillSetTable.Level(heldSet, record.SkillId) : (short) 0;
        bool holdAttack = SkillCastRules.IsHoldAttackCast(record.SkillId, record.Level, session.ServerTableMetadata.ConstantsTable.HoldAttackSkillID,
            SkillCastRules.InHold(session.Player.State, session.Player.SubState), session.Player.Value.Character.Job.Code() == JobCode.Thief,
            record.IsHold, record.HoldInt);
        // The client sends a cast's next motion at the level the cast began at (StateSkill::FUN_1417ee120, stateskill.cpp:2971),
        // so a tier or skill set taken off since does not end the cast.
        bool levelTaken = laterMotion && held?.Level == record.Level;
        if (!levelTaken && SkillCastRules.TreeRefuses(inAnyTree, session.Config.Skill.RaisedLevel(record.SkillId, tick), record.Level, setLevel, holdAttack) && !IsNormalAttack(session, record)) {
            Logger.Debug("Cast refused, skill {SkillId} level {Level} is not in the tree of {Job} at that level (held skill set {SkillSet}: level {SetLevel})",
                record.SkillId, record.Level, skillInfo.Job, heldSet, setLevel);
            return false;
        }
        if (SkillCastRules.SourceRefuses(inAnyTree, record.Metadata.Property.NoPlayerSource)) {
            Logger.Debug("Cast refused, no client path gives skill {SkillId} to a player", record.SkillId);
            return false;
        }
        if (ClientVersion.IsGms2 && record.Metadata.Property.State == ActorState.Glide
            && GlobalCastRules.GlideRefuses(laterMotion, inAnyTree, record.Metadata.Property, skillInfo.ExtraSkillLevel(record.SkillId),
                heldSet != 0 ? session.TableMetadata.SkillSetTable.Level(heldSet, record.SkillId) : (short) 0, record.Level)) {
            Logger.Debug("Cast refused, glide {SkillId} level {Level} is not learned", record.SkillId, record.Level);
            return false;
        }
        if (SkillCastRules.RideSetRefuses(laterMotion, inAnyTree, record.Metadata.Property.RideSkillSets, session.Ride.Ride?.Metadata.Basic.SkillSetId)) {
            Logger.Debug("Cast refused, skill {SkillId} is a mount's skill and the caster is not on such a mount", record.SkillId);
            return false;
        }
        if (!laterMotion && !inAnyTree && SkillCastRules.ShardSourceRefuses(record.SkillId, record.Level, laterMotion, inAnyTree,
                ShardSkills(session.TableMetadata.LapenshardUpgradeTable, session.ItemMetadata).Contains(record.SkillId)
                    && !(ClientVersion.IsGms2 ? GlobalSkillKinds.NeedsNoLearning(record.Metadata.Property) : SkillCastRules.NoLearnMainTypes.Contains(record.Metadata.Property.MainType)),
                record.ItemUid > 0 && record.Level <= 1 && session.Item.Inventory.Get(record.ItemUid) is { } bagItem
                    && !bagItem.Type.IsLapenshard && bagItem.Metadata.Skill?.Id == record.SkillId,
                session.ServerTableMetadata.FeatureTable.IsOn(SkillCastRules.LapenshardFeature),
                ContentShutdownConfig.Contents.Contains(SkillCastRules.LapenshardSkillContent),
                session.Config.WornLapenshards().Select(itemId => session.ItemMetadata.TryGet(itemId, out ItemMetadata? item) ? item.Skill : null))) {
            Logger.Debug("Cast refused, skill {SkillId} level {Level} is a shard's skill and no worn shard gives it at that level", record.SkillId, record.Level);
            return false;
        }
        // A running ShutdownSkillItem event stops the skill of an item it lists (SkillCastRules.ItemShutdownRefuses).
        int? inventoryItemId = laterMotion || record.ItemUid <= 0 ? null : session.Item.Inventory.Get(record.ItemUid)?.Id;
        if (SkillCastRules.ItemShutdownRefuses(laterMotion, inventoryItemId, () => session.FindEvent(GameEventType.ShutdownSkillItem))) {
            Logger.Debug("Cast refused, skill {SkillId}: item {ItemId} is shut down by a running event", record.SkillId, inventoryItemId);
            return false;
        }
        // An item skill is one that takes its item as the cost takes it (SkillCastRules.ConsumesItem: useItem, a
        // targetItem's takesItem, the pet taming items), not only useItem: the client checks the item, the full pool
        // and the cooldown for each (CSkillSystem::FUN_14176a530, skillslot.cpp:3109-3146).
        bool consumesItem = SkillCastRules.ConsumesItem(record.Metadata.Data.Consume.UseItem, record.Metadata.Property.MainType,
            itemConsumed: false, record.Metadata.Data.Consume.TakesItem);
        if (castTick is { } sentTick && !TimingAllows(session, record, consumesItem, laterMotion, sentTick, tick)) {
            return false;
        }
        if (!HandsAndSpiritAllow(session, record)) {
            return false;
        }
        if (!consumesItem) {
            return true;
        }
        if (RecoveryFull(session, record) is { } full) {
            Logger.Debug("Cast refused, item skill {SkillId}: the client's check answers {Answer} for a full pool", record.SkillId, full);
            return false;
        }
        // The cast item meets its own use requirements as an item use does (ItemUseHandler.UseAllowed: expiry, PC bang,
        // gender, job, level, premium club, wedding, owner bind): the bag cast asks all of them of the item before it sends
        // (invenslot FUN_14140dea0); the quickslot key asks only PC::CanUseItem (MyPC::vfunc_104, pc.cpp:4683: expiry, PC
        // bang, premium club, wedding, owner bind), and the pet bag casts PC::CanUseItem and the auto-use picker the level;
        // no KR or GMS2 item with an item skill limits the gender or job. STILL-OPEN: a quick slot takes an item with no
        // level test (FUN_14092f690), so a stock client below the item's level sends a quickslot cast this refuses.
        // The item is the inventory's or the pet bag's, as the cost takes it; one that is missing is refused by the cost.
        if (!laterMotion && record.ItemUid > 0
            && (session.Item.Inventory.Get(record.ItemUid) ?? session.Pet?.Get(record.ItemUid)) is { } castItem
            && !ItemUseHandler.UseAllowed(session, castItem)) {
            Logger.Debug("Cast refused, item skill {SkillId}: item {ItemId} is not usable by this player", record.SkillId, castItem.Id);
            return false;
        }
        // The rest of the pack's beginCondition is tested for the global client alone (GlobalNeedsRefusal): the KMS client's
        // cast check reads none of what only it holds (allowMapleSurvival, level, gender, job, stats and the rest;
        // SkillCondition::Load, skilloverlapcompare.cpp:522), and what it does read is checked above (HandsAndSpiritAllow included). KR: 83 of the 94 item skills lack allowMapleSurvival, so every potion
        // was refused in the Maple Survival fields (82000000-82000003, map type 15).
        // A skill whose cooldown is not shown in the UI (useCoolDownShowUI 0) is refused on cooldown as a shown one is: no
        // client path sends an item cast on its cooldown. A running skill state picks the quickslot key's record under
        // SetCastAllowed(1) (MyPC::vfunc_104, stateskill.cpp:639 and 2906), where the cast check passes such a cooldown,
        // but the record is cast through MyPC::vfunc_102 (@0x141521fc0, mypc.cpp:1152-1166, the one caller of the send),
        // which checks the cooldown of the skill or its group again (CSkillSystem::FUN_141765fe0) and queues the record
        // in the skill state (SetChargeRecord) or drops it; StateSkill::FUN_1417f11d0 casts the queued record once that
        // cooldown is 0. The bag, pet bag and pet auto-use casts go through the cast check outside a state, which
        // answers 0x23 (CSkillSystem::FUN_14176a530, skillslot.cpp:3109-3160). KR: 18 item skills (90000121 and the
        // other Maple Survival items with 3 s, 90000040 to 90000043 and others with 0.5 s).
        blocking = session.Config.BlockingCooldown(record.Metadata, tick);
        if (blocking != null && session.Config.ItemCooldownLag.TryDraw(SkillCastRules.CooldownShortfallMs(tick, blocking.EndTick), tick)) {
            Logger.Debug("Item skill {SkillId}: a use {Ms} ms before its cooldown's end is taken on the lag allowance", record.SkillId,
                blocking.EndTick - tick);
            blocking = null;
        }
        return blocking == null;
    }

    // The skills of the shards with an itemLapenshardUpgrade row (SkillCastRules.ShardSourceRefuses), once per table. The
    // server makes the set when it starts (about 1,100 items): the first cast of a skill in no tree does not wait for it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LapenshardUpgradeTable, HashSet<int>> shardSkills = new();

    public static HashSet<int> ShardSkills(LapenshardUpgradeTable upgrades, ItemMetadataStorage items) => shardSkills.GetValue(upgrades, table => {
        items.Load(table.Entries.Keys);
        return table.Entries.Keys.Select(itemId => items.TryGet(itemId, out ItemMetadata? item) ? item.Skill?.Id ?? 0 : 0)
            .Where(skillId => skillId > 0).ToHashSet();
    });

    // The two timing checks (ConfigManager.CastTimingRefusal) refuse only when CastCheckSetting says so, else they log.
    // The cooldown is checked for every skill but an item's (its own check, BlockingCooldown) and a later motion of the
    // cast (it starts no cooldown, stateskill.cpp:2977, mypc.cpp:2541): the client's cast check asks it of every
    // skill (CSkillSystem::FUN_14176a530 calls FUN_141765fe0, skillslot.cpp:3129-3145). Before, only a job skill's.
    private static bool TimingAllows(GameSession session, SkillRecord record, bool consumesItem, bool laterMotion, int castTick, long tick) {
        string? early = session.Config.CastTimingRefusal(record.Metadata, !consumesItem && !laterMotion, castTick, tick, out bool clockTurnedFast);
        if (clockTurnedFast) {
            Logger.Information("Fast clock: the cast ticks of character {CharacterId} run ahead of the server's time or jump back", session.CharacterId);
        }
        if (early == null) {
            return true;
        }
        if (CastCheckSetting.RefusesCast(CastCheckSetting.Mode, early)) {
            if (session.Config.CastRefusedLog.Count(tick) is > 0 and int refused) {
                Logger.Information("Cast refused (timing), skill {SkillId} of character {CharacterId}, {Reason} ({Count} since the last line)", record.SkillId, session.CharacterId, early, refused);
            }
            return false;
        }
        if (session.Config.CastLog.Count(tick) is > 0 and int unlogged) {
            Logger.Information("Cast not refused (log only), skill {SkillId} of character {CharacterId}, {Reason} ({Count} since the last line)", record.SkillId, session.CharacterId, early, unlogged);
        }
        return true;
    }

    // The recovery effects of an item skill's level, tested against the caster's pools (SkillCastRules.RecoveryFullRefusal).
    private static int? RecoveryFull(GameSession session, SkillRecord record) {
        IEnumerable<AdditionalEffectMetadataRecovery?> recoveries = record.Metadata.Data.Skills
            .SelectMany(effect => effect.Skills)
            .Select(skill => session.SkillMetadata.TryGetEffect(skill.Id, skill.Level, out AdditionalEffectMetadata? metadata) ? metadata.Recovery : null);
        Stats stats = session.Player.Stats.Values;
        return SkillCastRules.RecoveryFullRefusal(recoveries, Pool(stats, BasicAttribute.Health), Pool(stats, BasicAttribute.Spirit), Pool(stats, BasicAttribute.Stamina));

        static (long, long) Pool(Stats stats, BasicAttribute attribute) => (stats[attribute].Current, stats[attribute].Total);
    }

    private static (int Right, int Left) HeldHands(GameSession session) {
        Item? right = session.Item.Equips.Get(EquipSlot.RH);
        Item? left = session.Item.Equips.Get(EquipSlot.LH);
        return SkillCastRules.HandTypes(right?.Type.Type ?? 0, right?.Uid ?? 0, right == null || PcItemUse.CanUseItem(session, right),
            left?.Type.Type ?? 0, left?.Uid ?? 0, left == null || PcItemUse.CanUseItem(session, left));
    }

    // The basic attack of the weapon held, or its jump skill (SkillCastRules.IsNormalAttackCast).
    private static bool IsNormalAttack(GameSession session, SkillRecord record) {
        (int right, int left) = HeldHands(session);
        int normalAttack = session.TableMetadata.WeaponActionTable.NormalAttack(right, left);
        int jump = session.SkillMetadata.TryGet(normalAttack, 1, out SkillMetadata? skill) ? skill.Property.JumpSkillId : 0;
        return SkillCastRules.IsNormalAttackCast(record.SkillId, record.Level, normalAttack, jump);
    }

    // A skill's weapon condition and spirit threshold, tested for every skill as the client tests them (FUN_14176a8c0;
    // no KR item skill has either).
    private static bool HandsAndSpiritAllow(GameSession session, SkillRecord record) {
        BeginCondition condition = record.Metadata.Data.Condition;
        if (condition.Weapon is { Length: > 0 } weapons) {
            (int heldRight, int heldLeft) = HeldHands(session);
            WeaponActionTable.Action? held = session.TableMetadata.WeaponActionTable.Held(heldRight, heldLeft);
            int disabledSlot = session.Player.Buffs.ItemSlotDisable();
            if (SkillCastRules.WeaponRefuses(weapons.Select(weapon => ((int) weapon.LeftHand.Type, (int) weapon.RightHand.Type)).ToArray(), held, disabledSlot)) {
                Logger.Debug("Cast refused, skill {SkillId} needs another weapon than {Left}/{Right} (action {Action}, disabled slot {Slot})", record.SkillId,
                    held?.LeftHand ?? heldLeft, held?.RightHand ?? heldRight, held == null ? "none" : "held", disabledSlot);
                return false;
            }
        }
        if (condition.Stat.TryGetValue(BasicAttribute.Spirit, out long threshold)) {
            FieldPlayer player = session.Player;
            (int invokeValue, float invokeRate) = player.Buffs.GetInvokeValues(InvokeEffectType.ReduceSpiritCost, record.SkillId, record.Metadata.Property.SkillGroup);
            int reduced = SkillCastRules.SpiritCost(threshold, invokeValue, invokeRate, player.Buffs.ConsumeSpRate);
            if (SkillCastRules.SpiritThresholdRefuses(reduced, player.Stats.Values[BasicAttribute.Spirit].Current)) {
                Logger.Debug("Cast refused, skill {SkillId} needs {Spirit} spirit", record.SkillId, reduced);
                return false;
            }
        }
        return true;
    }
}
