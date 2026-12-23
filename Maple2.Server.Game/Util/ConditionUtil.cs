using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

public static class ConditionUtil {
    // A survival_kill target from here up is a map id, not a count of kills (the counts are 3 and 10).
    private const int SurvivalMapTarget = 1_000_000;

    public static bool Check(this ConditionMetadata condition, GameSession session, string targetString = "", long targetLong = 0, string codeString = "", long codeLong = 0) {
        if (condition.PartyCount > 0) {
            if (session.Party.Party == null || session.Party.Party.Members.Count < condition.PartyCount) {
                return false;
            }
        }

        if (condition.GuildPartyCount > 0) {
            if (session.Party.Party == null || session.Party.GuildMemberCount() < condition.GuildPartyCount) {
                return false;
            }
        }
        bool code = condition.Codes == null || condition.Codes.CheckCode(session, condition.Type, codeString, codeLong);
        bool target;
        if ((condition.Type is ConditionType.talk_in or ConditionType.dialogue) && condition.Target?.Integers == null && condition.Target?.Range == null && condition.Target?.Ranges == null) {
            // talk_in and dialogue without a script target (none, or target=""): the talk's start (target 0) counts,
            // not each npc script the talk reaches.
            target = targetLong == 0;
        } else if (condition.Type is ConditionType.survival_rank_with_kill && condition.Target == null) {
            // Every survival_rank_with_kill row writes target="0" (21300058 "Keeping a Low Profile", the top five; 21300059
            // "Outsmart the Competition", first place), which the client's reader drops (conditionutil.cpp:336-339): no
            // target is no kills.
            target = targetLong == 0;
        } else {
            target = condition.Target == null || condition.Target.CheckTarget(session, condition.Type, targetString, targetLong);
        }
        return target && code;
    }

    private static bool CheckCode(this ConditionMetadata.Parameters code, GameSession session, ConditionType conditionType, string stringValue = "", long longValue = 0) {
        switch (conditionType) {
            case ConditionType.emotiontime:
            case ConditionType.emotion:
            case ConditionType.trigger:
            case ConditionType.guild_trigger:
            case ConditionType.npc_race:
            case ConditionType.vibrate_object:
            case ConditionType.quest_alliance_by_grade: // code: the mission's rank letter (S, A, B, C or D)
                if (code.Strings != null && code.Strings.Contains(stringValue)) {
                    return true;
                }
                break;
            case ConditionType.npc_field_elite:
            case ConditionType.npc_field_boss:
                // code: the least level of the npc ("elite monsters in level 10+ maps" lists code 10); the client
                // sets no rule for it (CConditionParam::Matches only finds an id), so a listed level counts from there up.
                if (InRange(code, (int) longValue) || (code.Integers != null && code.Integers.Any(least => longValue >= least))) {
                    return true;
                }
                break;
            case ConditionType.trophy_point:
                if (InRange(code, (int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.interact_object:
            case ConditionType.interact_object_rep:
            case ConditionType.donation_type: // code: the donated item's property type
            case ConditionType.fame_grade: // code: the alliance
            case ConditionType.limited_bundle_buy: // code: the meret market product bought
            case ConditionType.item_collect_script_function: // code: the item handed in (NpcScriptManager)
                if (InRange(code, (int) longValue) ||
                    (code.Integers != null && code.Integers.Contains((int) longValue))) {
                    return true;
                }
                break;
            case ConditionType.item_collect:
            case ConditionType.item_collect_revise:
                if (InRange(code, (int) longValue) ||
                    (code.Integers != null && code.Integers.Contains((int) longValue))) {
                    if (session.Player.Value.Unlock.CollectedItems.ContainsKey((int) longValue)) {
                        session.Player.Value.Unlock.CollectedItems[(int) longValue]++;
                        return false;
                    }

                    session.Player.Value.Unlock.CollectedItems.Add((int) longValue, 1);
                    return true;
                }
                break;
            case ConditionType.map:
            case ConditionType.useropen_minigame_clear:
            // minigame_clear: the mini-game field (23400007, 23400008, 23400039).
            case ConditionType.minigame_clear:
            // play_rps and its results: the event's play ticket (92000139 and others name item 20302424).
            case ConditionType.play_rps:
            case ConditionType.play_rps_win:
            case ConditionType.play_rps_lose:
            case ConditionType.play_rps_draw:
            case ConditionType.fish:
            case ConditionType.fisher_grade:
            case ConditionType.mastery_grade:
            case ConditionType.set_mastery_grade:
            case ConditionType.item_add:
            case ConditionType.item_destroy:
            case ConditionType.beauty_add:
            case ConditionType.beauty_change_color:
            case ConditionType.beauty_random:
            case ConditionType.beauty_style_add:
            case ConditionType.beauty_style_apply:
            case ConditionType.level:
            case ConditionType.level_up:
            case ConditionType.item_exist:
            case ConditionType.item_pickup:
            case ConditionType.quest:
            case ConditionType.mastery_gathering:
            case ConditionType.mastery_gathering_try:
            case ConditionType.mastery_harvest:
            case ConditionType.mastery_harvest_try:
            case ConditionType.mastery_farming_try:
            case ConditionType.mastery_farming:
            case ConditionType.mastery_harvest_otherhouse:
            case ConditionType.mastery_manufacturing:
            case ConditionType.openStoryBook:
            case ConditionType.quest_accept:
            case ConditionType.quest_clear_by_chapter:
            case ConditionType.quest_clear:
            case ConditionType.repeat_quest_clear:
            case ConditionType.quest_revise_achieve:
            case ConditionType.quest_daily:
            case ConditionType.field_mission:
            case ConditionType.quest_alliance:
            case ConditionType.quest_field:
            case ConditionType.pet_catch_id:
            case ConditionType.pet_catch_grade:
            case ConditionType.pet_catch_category:
            case ConditionType.pet_enchant:
            case ConditionType.pet_first_collect: // code: the pet item added to the album
            case ConditionType.maid_get_item: // code: the maid craft's product item (23500009: code 12030049)
            // nurturing_*: the cube pet's stage-1 npc (92000095 "Play with ... in someone's home": code 50400282).
            case ConditionType.nurturing_play:
            case ConditionType.nurturing_eat:
            case ConditionType.nurturing_growth:
            // pet_evolution_by_rank: the rarity the pet evolved to (23100383 "Evolve normal pets to rare": code 2).
            // pet_evolution_point_by_rank: the rarity of the pet that gained the points (23100387 "with a normal pet": code 1).
            case ConditionType.pet_evolution_by_rank:
            case ConditionType.pet_evolution_point_by_rank:
            case ConditionType.pet_taming:
            case ConditionType.openItemBox:
            case ConditionType.dungeon_clear:
            case ConditionType.dungeon_first_clear:
            case ConditionType.dungeon_clear_group:
            case ConditionType.dungeon_reward_group:
            // dungeon_random_bonus: the room the matchmaker made (the live rows name no room; the CN rows name rooms).
            case ConditionType.dungeon_random_bonus:
            case ConditionType.dungeon_rank_clear:
            case ConditionType.dungeon_rank:
            case ConditionType.item_design:
            case ConditionType.skill_damage_npc:
            // skill_die: the skill of the hit that took the last health (21233011 names 50100394, 50100405, 50100406).
            case ConditionType.skill_die:
            // npc_assist_bonus: the field boss whose assist bonus was given (21230013 names 23000001).
            case ConditionType.npc_assist_bonus:
            case ConditionType.buff:
            case ConditionType.enchant_result:
            case ConditionType.dialogue:
            // interact_npc: the npc the interact was used on (21230149 "Fire $npc:21803500$": codes 21803500-21803503,
            // 21803510). dungeon_round_clear: the dungeon room (21230154 the Colosseum, 24096001).
            case ConditionType.interact_npc:
            case ConditionType.dungeon_round_clear:
            case ConditionType.talk_in:
            case ConditionType.npc:
            case ConditionType.npc_lasthit:
            // The killing blow's variants: the NPC id as the code (22200343 any monster, 21000001-99999999;
            // 21230022 Alpha Turtle; 21250001-3 a dungeon's boss).
            case ConditionType.npc_lasthit_buff:
            case ConditionType.npc_lasthit_time:
            case ConditionType.npc_timeattack:
            case ConditionType.controller:
            case ConditionType.skill:
            case ConditionType.job:
            case ConditionType.job_change:
            case ConditionType.subjob_change: // code: the advanced job (101 Knight II to 1101)
            case ConditionType.item_move:
            case ConditionType.install_item:
            case ConditionType.rotate_cube:
            case ConditionType.uninstall_item:
            case ConditionType.fall:
            case ConditionType.swim:
            case ConditionType.swimtime:
            case ConditionType.run:
            case ConditionType.crawl:
            case ConditionType.glide:
            case ConditionType.climb:
            case ConditionType.ropetime:
            case ConditionType.laddertime:
            case ConditionType.holdtime:
            case ConditionType.riding:
            case ConditionType.fish_big:
            case ConditionType.music_play_instrument_mastery:
            case ConditionType.music_play_instrument_time:
            case ConditionType.music_play_ensemble_in:
            case ConditionType.play_ensenble_time:
            case ConditionType.music_play_score:
            case ConditionType.explore_continent:
            case ConditionType.continent:
            case ConditionType.explore:
            case ConditionType.revise_achieve_multi_grade:
            case ConditionType.revise_achieve_single_grade:
            case ConditionType.hero_achieve:
            case ConditionType.hero_achieve_grade:
            case ConditionType.stay_map:
            case ConditionType.stay_cube:
            case ConditionType.survive_cube:
            // jump: the map of the jump (quests 70400081 and 70400103 name one map each).
            case ConditionType.jump:
            // splash_plant: the water pot of the tree watering event (92000091 20301391, 92000149 30001431).
            case ConditionType.splash_plant:
            case ConditionType.spawner:
            // worldchampion_damage: the world champion season the damage was dealt in (KR code 1 to 12).
            case ConditionType.worldchampion_damage:
                if (InRange(code, (int) longValue)) {
                    return true;
                }

                if (code.Integers != null && code.Integers.Contains((int) longValue)) {
                    return true;
                }
                break;
            // dungeon_reward: the raise passes the dungeon room, the rows name the dungeon (21230122-21230129, the
            // Lapenta dungeons: codes 27000-27003, rooms 27000001-27003001). The client's dungeon of a room is the room
            // id / 1000 (GetDungeonIdOfRoom, commonfiles/dungeonroom.cpp:258).
            case ConditionType.dungeon_reward:
                if (Holds(code, (int) (longValue / 1000))) {
                    return true;
                }
                break;
            // The Maple Survival conditions with a code: the killing hit's skill (21300043 Jab 90000772; 21300057 the six
            // levels of one weapon's skill), the item (21300062 20000733) or the map (21300073 82000012, 82000001).
            case ConditionType.survival_kill_use_skill:
            case ConditionType.survival_total_kill_use_skill:
            case ConditionType.survival_total_kill_use_single_skill:
            case ConditionType.survival_win_use_one_skill:
            case ConditionType.survival_item_get:
            case ConditionType.survive_map:
                if (InRange(code, (int) longValue)) {
                    return true;
                }

                if (code.Integers != null && code.Integers.Contains((int) longValue)) {
                    return true;
                }
                break;
            // survival_rank_with_kill: the code is the rank, at most (21300058 "Place 5th ... without defeating anyone"
            // code 5, 21300059 "Win" code 1). Chosen here: a better rank holds it too.
            case ConditionType.survival_rank_with_kill:
                if (code.Integers != null && code.Integers.Any(value => longValue >= 1 && longValue <= value)) {
                    return true;
                }
                break;
            // The PvP conditions: the code is the map of the fight (65000001 Red Arena, 65000002 Crimson Tear Mine,
            // 65000003 Treasure Island, 65010001-65010010 the rank duel maps, 64000001 the guild championship's arena
            // for the guildpvp_* rows 21300009-21300011; the trophies 21300003-21300041 name them so). A row without a
            // code (21300014, any arena) counts on every map.
            case ConditionType.guildpvp_win:
            case ConditionType.guildpvp_kill:
            case ConditionType.guildpvp_die:
            case ConditionType.pvp_win:
            case ConditionType.pvp_kill:
            case ConditionType.pvp_die:
            case ConditionType.pvp_participation:
            case ConditionType.pvp_win_score:
            case ConditionType.pvp_win_time:
            case ConditionType.pvp_win_with_buff:
            case ConditionType.pvp_win_with_grade:
            case ConditionType.pvp_win_perfect:
                if (InRange(code, (int) longValue)) {
                    return true;
                }

                if (code.Integers != null && code.Integers.Contains((int) longValue)) {
                    return true;
                }
                break;
            // The catch raises these once per species (its first catch, its first gold medal), after the album
            // holds the fish: the code is the fish only.
            case ConditionType.fish_collect:
            case ConditionType.fish_goldmedal:
                if (InRange(code, (int) longValue) ||
                    (code.Integers != null && code.Integers.Contains((int) longValue))) {
                    return true;
                }
                break;
            case ConditionType.meso:
            case ConditionType.taxifind:
            case ConditionType.fall_damage:
            case ConditionType.gemstone_upgrade:
            case ConditionType.gemstone_upgrade_success:
            case ConditionType.gemstone_upgrade_fail:
            case ConditionType.gemstone_upgrade_try:
            case ConditionType.socket_unlock_success:
            case ConditionType.socket_unlock_try:
            case ConditionType.socket_unlock:
            case ConditionType.gemstone_puton:
            case ConditionType.gemstone_putoff:
            case ConditionType.fish_fail:
            case ConditionType.music_play_grade:
            case ConditionType.music_play_ensemble:
            case ConditionType.breakable_object:
            case ConditionType.change_profile:
            case ConditionType.install_billboard:
            case ConditionType.buddy_request:
            case ConditionType.fall_survive:
            case ConditionType.fall_die:
            case ConditionType.buy_house:
            case ConditionType.extend_house:
            case ConditionType.exp:
            case ConditionType.item_merge_success:
            case ConditionType.wedding_propose:
            case ConditionType.wedding_propose_decline:
            case ConditionType.wedding_propose_declined:
            case ConditionType.wedding_hall_cancel:
            case ConditionType.item_gear_score:
            case ConditionType.killcount:
            case ConditionType.use_merat:
            case ConditionType.home_goto:
            case ConditionType.revival:
            case ConditionType.home_doctor:
            case ConditionType.resolve_panelty:
            case ConditionType.hit_tombstone:
            case ConditionType.taxiuse:
            case ConditionType.taxifee:
            case ConditionType.chat:
            case ConditionType.send_mail:
            case ConditionType.change_ugc_equip:
            case ConditionType.unlimited_enchant:
            case ConditionType.quest_guide:
            case ConditionType.enter_otherhouse:
            case ConditionType.playtime:
            case ConditionType.shop_buy:
            case ConditionType.shop_buy_karma_token:
            case ConditionType.shop_buy_honor_token:
                return true;
        }
        return false;
    }

    internal static bool CheckTarget(this ConditionMetadata.Parameters target, GameSession session, ConditionType conditionType, string stringValue = "", long longValue = 0) {
        switch (conditionType) {
            case ConditionType.talk_in: // target: the npc script the talk reaches (NpcScriptManager.TalkReached)
            // dialogue: the same (the client files both under one kind, 0x27 in conditionutil.cpp; 40001290's one
            // row, code 11001008 target 10, names that npc's random-talk script 10).
            case ConditionType.dialogue:
                if (InRange(target, (int) longValue) ||
                    (target.Integers != null && target.Integers.Contains((int) longValue))) {
                    return true;
                }
                break;
            case ConditionType.stay_cube:
            case ConditionType.survive_cube:
                if (target.Strings != null && target.Strings.Contains(stringValue)) {
                    return true;
                }
                break;
            case ConditionType.emotiontime:
            case ConditionType.emotion:
                if (InRange(target, session.Player.Value.Character.MapId)) {
                    return true;
                }

                if (target.Integers != null && target.Integers.Any(i => i == session.Player.Value.Character.MapId)) {
                    return true;
                }

                break;
            case ConditionType.interact_object:
            case ConditionType.interact_object_rep:
                // The interact type of the object (2 telescope: the binocular event quest 89050108; 1 mesh: 23100007,
                // the investigations of the objects 10000001-18999999).
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.quest_alliance_by_grade:
                // The mission's alliance (1 to 5, 6 to 8 for Kritias, 9 for Georg).
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            // The Maple Survival conditions of one match: the target is the match's count, at least (21300042 "Defeat 10
            // players in one Mushking Royale match" target 10, 21300062 "Obtain 50 ..." target 50).
            case ConditionType.survival_kill:
                // A target that is a map (NA 60110105: 82000012, 82000001, 82000003) asks for a kill in a match there.
                if (target.Integers != null && target.Integers.Any(value => value >= SurvivalMapTarget
                        ? longValue > 0 && value == session.Player.Value.Character.MapId
                        : longValue >= value)) {
                    return true;
                }
                break;
            case ConditionType.survival_kill_use_skill:
            case ConditionType.survival_npc_kill:
            case ConditionType.survival_breakable_object:
            case ConditionType.survival_item_get:
                if (target.Integers != null && target.Integers.Any(value => longValue >= value)) {
                    return true;
                }
                break;
            // survival_rank_with_kill: the target is the match's kills, at most (21300058 "without defeating anyone",
            // target 0).
            case ConditionType.survival_rank_with_kill:
                if (target.Integers != null && target.Integers.Any(value => longValue <= value)) {
                    return true;
                }
                break;
            case ConditionType.lapenshard_upgrade_result:
                // The tier the lapenshard was fused to (21100060-21100064 "Fuse lapenshards to tier 6" to 10).
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.fame_grade:
                // The alliance grade reached (2 to 5 in the fame grade trophies).
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.item_exist:
            case ConditionType.spawner:
                // item_exist: the map the item is collected on (quest drops of one map, 20001480 and others).
                // spawner: the map of the spawn, as a region spawn id names a spawn of one map only.
                if (InRange(target, (int) longValue)) {
                    return true;
                }

                if (target.Integers != null && target.Integers.Contains((int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.fall_damage:
                if (InRange(target, (int) longValue)) {
                    return true;
                }

                if (target.Integers != null && target.Integers.Any(value => longValue >= value)) {
                    return true;
                }
                break;
            case ConditionType.gemstone_upgrade:
            case ConditionType.pet_collect: // target: the least grade of the pet added (23100276: target 1)
            case ConditionType.socket_unlock:
            case ConditionType.level_up:
            case ConditionType.level:
            case ConditionType.enchant_result:
            case ConditionType.install_billboard:
            case ConditionType.dungeon_rank:
            case ConditionType.exp: // the level the exp is gained at (22400002: from level 50 on, target 50)
                if (target.Integers != null && target.Integers.Any(value => longValue >= value)) {
                    return true;
                }
                break;
            // pvp_win_score: the winning team's lead in points, at most the target (21300018: a win on Treasure Island by a lead
            // of 50 points at most, target 50). pvp_win_time: the fight's seconds, at most the target (21300019:
            // a win there inside 5 minutes, target 300).
            case ConditionType.pvp_win_score:
            case ConditionType.pvp_win_time:
                if (target.Integers != null && target.Integers.Any(value => longValue <= value)) {
                    return true;
                }
                break;
            // npc_timeattack: the seconds since the dungeon began, at most the target (21250001-3: the boss of an
            // adventure dungeon inside 8 minutes, target 480).
            case ConditionType.npc_timeattack:
                if (target.Integers != null && target.Integers.Any(value => longValue <= value)) {
                    return true;
                }
                break;
            // npc_lasthit_time: the killing blow's local time, HH:mm (21230022: Alpha Turtle at 11:59 PM, target "23:59").
            case ConditionType.npc_lasthit_time:
                if (target.Strings != null && target.Strings.Contains(stringValue)) {
                    return true;
                }
                break;
            // npc_lasthit_buff: a buff the killer holds at the killing blow (22200343: while poisoned by Havi, 49116002).
            case ConditionType.npc_lasthit_buff:
                if (target.Integers != null && target.Integers.Any(buffId => session.Buffs.EnumerateBuffs(buffId).Count > 0)) {
                    return true;
                }
                break;
            // pvp_win_with_grade: the rank duel grade after the win, the target or higher (21300037-21300041 ask for
            // the grades 3 to 7, gold to grand champion, the grade ids of
            // the grade name strings and of the pvprankingduelmode table). Chosen here: a higher grade holds it too.
            case ConditionType.pvp_win_with_grade:
                if (target.Integers != null && target.Integers.Any(value => longValue >= value)) {
                    return true;
                }
                break;
            // pvp_win_with_buff: an effect the winner holds (21300035: a win in rage mode, target 90001010, the PvP
            // rage effect); the caller raises the win once per effect held.
            case ConditionType.pvp_win_with_buff:
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            // guild_championship: the target is the guild championship season of the match (90000006 "Season 1
            // Participant", target 1, 20 times); 21300012 has none and counts every season.
            case ConditionType.guild_championship:
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.item_move:
                // The target is the id of the box the item goes on (902, 905, 906 in one region), not a minimum:
                // the client's CConditionParam::Matches finds the value in the id list or its ranges.
                if (Holds(target, (int) longValue)) {
                    return true;
                }
                break;
            case ConditionType.npc:
                // The target is the map of the kill; quest 71000065 lists the maps 3000001-3999999 as a range.
                if (InRange(target, (int) longValue)) {
                    return true;
                }

                // A listed map must be the map of the kill: the client's CConditionParam::Matches
                // (conditionutil.cpp, 0x14029e600) finds the value in the id list, and a target of "0" is no target.
                if (target.Integers != null && target.Integers.Any(value => value == 0 || value == longValue)) {
                    return true;
                }
                break;
            case ConditionType.swim:
            case ConditionType.swimtime:
            case ConditionType.run:
            case ConditionType.crawl:
            case ConditionType.glide:
            case ConditionType.climb:
            case ConditionType.fall:
            case ConditionType.ropetime:
            case ConditionType.laddertime:
            case ConditionType.holdtime:
            case ConditionType.riding:
            case ConditionType.skill:
            // fish, fish_big: the map of the catch; every quest and trophy target of the two is a map id.
            case ConditionType.fish:
            case ConditionType.fish_big:
            case ConditionType.music_play_instrument_time:
            case ConditionType.music_play_score:
            case ConditionType.music_play_ensemble_in:
            case ConditionType.revise_achieve_multi_grade:
            case ConditionType.revise_achieve_single_grade:
            case ConditionType.hero_achieve:
            case ConditionType.chat:
            case ConditionType.character_ability_learn:
            // trigger: the map the trigger runs in (TriggerContext.SetAchievement).
            case ConditionType.trigger:
                if (InRange(target, (int) longValue)) {
                    return true;
                }

                if (target.Integers != null && target.Integers.Contains((int) longValue)) {
                    return true;
                }
                break;
            // guild_trigger: at least that many members of the player's guild in the field.
            case ConditionType.guild_trigger:
                if (target.Integers != null && target.Integers.Any(least => longValue >= least)) {
                    return true;
                }
                break;
            case ConditionType.map:
            case ConditionType.jump:
            case ConditionType.meso:
            case ConditionType.taxifind:
            case ConditionType.trophy_point:
            case ConditionType.gemstone_upgrade_success:
            case ConditionType.gemstone_upgrade_fail:
            case ConditionType.gemstone_upgrade_try:
            case ConditionType.socket_unlock_success:
            case ConditionType.socket_unlock_try:
            case ConditionType.gemstone_puton:
            case ConditionType.gemstone_putoff:
            case ConditionType.fish_fail:
            case ConditionType.fish_collect:
            case ConditionType.fish_goldmedal:
            case ConditionType.fisher_grade:
            case ConditionType.mastery_grade:
            case ConditionType.set_mastery_grade:
            case ConditionType.music_play_grade:
            case ConditionType.music_play_ensemble:
            case ConditionType.music_play_instrument_mastery:
            case ConditionType.item_add:
            case ConditionType.item_pickup:
            case ConditionType.item_destroy:
            case ConditionType.beauty_add:
            case ConditionType.beauty_change_color:
            case ConditionType.beauty_random:
            case ConditionType.beauty_style_add:
            case ConditionType.beauty_style_apply:
            case ConditionType.mastery_gathering:
            case ConditionType.mastery_gathering_try:
            case ConditionType.mastery_harvest:
            case ConditionType.mastery_harvest_try:
            case ConditionType.mastery_farming_try:
            case ConditionType.mastery_farming:
            case ConditionType.mastery_harvest_otherhouse:
            case ConditionType.mastery_manufacturing:
            case ConditionType.quest_accept:
            case ConditionType.quest_clear_by_chapter:
            case ConditionType.quest_clear:
            case ConditionType.buff:
            case ConditionType.change_profile:
            case ConditionType.buddy_request:
            case ConditionType.job:
            case ConditionType.job_change:
            case ConditionType.fall_survive:
            case ConditionType.fall_die:
            case ConditionType.install_item:
            case ConditionType.rotate_cube:
            case ConditionType.uninstall_item:
            case ConditionType.buy_house:
            case ConditionType.extend_house:
            case ConditionType.item_merge_success:
            case ConditionType.wedding_propose:
            case ConditionType.wedding_propose_decline:
            case ConditionType.wedding_propose_declined:
            case ConditionType.wedding_hall_cancel:
            case ConditionType.explore_continent:
            case ConditionType.continent:
            case ConditionType.explore:
            case ConditionType.item_gear_score:
            case ConditionType.killcount:
            case ConditionType.use_merat:
            case ConditionType.home_goto:
            case ConditionType.revival:
            case ConditionType.home_doctor:
            case ConditionType.resolve_panelty:
            case ConditionType.hit_tombstone:
            case ConditionType.hero_achieve_grade:
            case ConditionType.taxiuse:
            case ConditionType.taxifee:
            case ConditionType.send_mail:
            case ConditionType.change_ugc_equip:
            case ConditionType.unlimited_enchant:
            case ConditionType.openItemBox:
            case ConditionType.quest_daily:
            case ConditionType.quest_guide:
            case ConditionType.enter_otherhouse:
            case ConditionType.playtime:
            case ConditionType.shop_buy:
            case ConditionType.shop_buy_karma_token:
            case ConditionType.shop_buy_honor_token:
                return true;
        }
        return false;
    }

    // An id list with its ranges: CConditionParam::Matches (conditionutil.cpp) holds when any range of the list or
    // any of its ids is the value.
    private static bool Holds(ConditionMetadata.Parameters parameters, int value) {
        return InRange(parameters, value) || parameters.Integers != null && parameters.Integers.Contains(value);
    }

    // A code or target's ranges: the one range of a lone "a-b", or each range of a list that mixes ranges with ids
    // (CConditionParam::Matches, conditionutil.cpp: any range of the list holds the value).
    private static bool InRange(ConditionMetadata.Parameters parameters, int value) {
        if (parameters.Range is { } range && InRange(range, value)) {
            return true;
        }
        return parameters.Ranges != null && parameters.Ranges.Any(each => InRange(each, value));
    }

    private static bool InRange(ConditionMetadata.Range<int> range, int value) {
        return value >= range.Min && value <= range.Max;
    }
}
