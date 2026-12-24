using System.Numerics;
using Maple2.PacketLib.Tools;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Trigger;

public partial class TriggerContext {
    public void EnableSpawnPointPc(int spawnPointId, bool enabled) {
        DebugLog("[EnableSpawnPointPc] spawnPointId:{Type}, enabled:{Enabled}", spawnPointId, enabled);
        if (!Field.TryGetPlayerSpawn(spawnPointId, out FieldPlayerSpawnPoint? fieldPlayerSpawn)) {
            logger.Error("[EnableSpawnPointPc] Invalid Player Spawn Point ID: {spawnPointId} in Map ID: {mapId}", spawnPointId, Field.MapId);
            return;
        }

        fieldPlayerSpawn.Enable = enabled;
    }

    // Every player in the box (the whole field for box 0) gets the mini game exp row times expRate, as
    // mini_game_give_exp pays it but without a game record: the massive game scripts replaced their give_exp lines
    // with mini_game_give_exp at the same step, and the one live use is a test map. arg3 is not read: no live
    // script sets it.
    public void GiveExp(int boxId, float expRate, bool arg3) {
        DebugLog("[GiveExp] boxId:{BoxId}, expRate:{ExpRate}", boxId, expRate);
        if (!float.IsFinite(expRate) || expRate <= 0) {
            return;
        }
        foreach (FieldPlayer player in PlayersInBox(boxId).ToList()) {
            // A tombstoned player gets none (the box triggers that act on players skip them, as add_additional_effect
            // does), nor one who has left this field since the box was read.
            if (player.IsDead || player.Session.Field != Field) {
                continue;
            }
            player.Session.Exp.AddExp(ExpType.miniGame, expRate);
        }
    }

    // Every player in the field gets the reward content (rewardcontent.xml): its exp, meso and item tables, the
    // same reward the mini games give. The field war maps give it to the whole field after each phase.
    public void GiveRewardContent(int rewardId) {
        DebugLog("[GiveRewardContent] rewardId:{RewardId}", rewardId);
        foreach (FieldPlayer player in Field.Players.Values) {
            player.Session.GetRewardContent(rewardId);
        }
    }

    public void KickMusicAudience(int targetBoxId, int targetPortalId) {
        DebugLog("[KickMusicAudience] targetBoxId:{BoxId}, targetPortalId:{PortalId}", targetBoxId, targetPortalId);
        if (Field.PerformanceStage is null) {
            return;
        }
        if (!Field.TryGetPortal(targetPortalId, out FieldPortal? portal)) {
            return;
        }

        foreach (FieldPlayer player in PlayersInBox(targetBoxId)) {
            // Don't kick the current performer
            if (Field.PerformanceStage.IsCurrentPerformer(player.Session)) {
                continue;
            }
            player.MoveToPortal(portal);
        }
    }

    public void MoveRandomUser(int mapId, int portalId, int boxId, int count) {
        DebugLog("[MoveRandomUser] mapId:{MapId}, portalId:{PortalId}, boxId:{BoxId}, count:{Count}", mapId, portalId, boxId, count);
        FieldPlayer[] players = PlayersInBox(boxId).ToArray();
        Random.Shared.Shuffle(players);
        if (count > players.Length) {
            count = players.Length;
        }
        if (count > 0 && SkipsMoveToNoMap("move_random_user", mapId, players[0])) {
            return;
        }

        // KR scripts name their own map in 50 of 53 moves (14 of 16 scripts: the warp rooms of 02000471, the error
        // boxes of 02000389/02000390). Chosen here: those go to the portal in this field, as move_user does; before, they
        // re-entered the map through PrepareField, a field change. Each of the count players moves; before, a map 0 move
        // stopped after the first.
        for (int i = 0; i < count; i++) {
            FieldPlayer player = players[i];
            if (mapId == 0 && portalId == 0) {
                player.Session.SendBack();
                continue;
            }
            if (mapId == 0 || mapId == Field.MapId) {
                if (Field.TryGetPortal(portalId, out FieldPortal? portal)) {
                    player.MoveToPortal(portal);
                }
                continue;
            }

            player.Session.SendOut(() => player.Session.ChangeField(mapId, portalId));
        }
    }

    public void MoveToPortal(int userTagId, int portalId, int boxId) {
        DebugLog("[MoveToPortal] userTagId:{TagId}, portalId:{PortalId}, boxId:{BoxId}", userTagId, portalId, boxId);
        if (!Field.TryGetPortal(portalId, out FieldPortal? portal)) {
            return;
        }

        foreach (FieldPlayer player in PlayersInBox(boxId)) {
            if (userTagId <= 0 || player.TagId == userTagId) {
                player.MoveToPortal(portal);
            }
        }
    }

    public void MoveUser(int mapId, int portalId, int boxId) {
        DebugLog("[MoveUser] mapId:{MapId}, portalId:{PortalId}, boxId:{BoxId}", mapId, portalId, boxId);
        // The OX quiz stadium's script names the other OX maps; there they mean the stadium itself.
        mapId = UgcOxRules.MoveUserMap(Field.MapId, mapId);
        if (mapId == 0) {
            foreach (FieldPlayer player in PlayersInBox(boxId)) {
                player.Session.SendBack();
            }
            return;
        }

        if (mapId == Field.MapId) {
            // Portal 0 is no portal (FieldManager.TryGetPortal).
            if (!Field.TryGetPortal(portalId, out FieldPortal? portal)) {
                return;
            }

            foreach (FieldPlayer player in PlayersInBox(boxId)) {
                player.MoveToPortal(portal);
            }
            return;
        }

        FieldPlayer[] players = PlayersInBox(boxId).ToArray();
        if (players.Length == 0 || SkipsMoveToNoMap("move_user", mapId, players[0])) {
            return;
        }
        foreach (FieldPlayer player in players) {
            player.Session.SendOut(() => player.Session.ChangeField(mapId, portalId));
        }
    }

    // A move to a map with no metadata: nobody moves and no packet goes out, with one log line for the action. Such an id
    // is a slip in the script, not a refused move: 52000181's names 520001781 a second after the player arrived at portal
    // 1, and the original server sends nothing there; the error answer put "An unknown error has
    // occurred while moving the server. Code=255" over the scene. Every other refusal is still answered by the session.
    private bool SkipsMoveToNoMap(string action, int mapId, FieldPlayer player) {
        if (mapId == 0 || mapId == Field.MapId || player.Session.MapMetadata.TryGet(mapId, out _)) {
            return false;
        }
        logger.Warning("Trigger {Trigger} of map {FieldMapId}, state {State}: {Action} to map {MapId} skipped, the map has no metadata",
            owner.Value.Name, Field.MapId, owner.StateName, action, mapId);
        return true;
    }

    public void MoveUserPath(string path) {
        DebugLog("[MoveUserPath] path:{Path}", path);

        Field.MovePlayerAlongPath(path);
    }

    public void MoveUserToBox(int boxId, int portalId) {
        DebugLog("[MoveUserToBox] boxId:{BoxId}, portalId:{PortalId}", boxId, portalId);
        if (!Field.TryGetPortal(portalId, out FieldPortal? portal)) {
            return;
        }

        foreach (FieldPlayer player in PlayersNotInBox(boxId)) {
            player.MoveToPortal(portal);
        }
    }

    public void MoveUserToPos(Vector3 position, Vector3 rotation) {
        DebugLog("[MoveUserToPos] position:{Position}, rotation:{Rotation}", position, rotation);
        foreach (FieldPlayer player in Field.Players.Values) {
            player.MoveToPosition(position, rotation);
        }
    }

    public void PatrolConditionUser(string patrolName, int patrolIndex, int additionalEffectId) {
        DebugLog("[PatrolConditionUser] patrolName:{Name}, patrolIndex:{Index}, additionalEffectId:{EffectId}", patrolName, patrolIndex, additionalEffectId);
        Field.MovePlayerAlongPath(patrolName, player => ConditionUserPatrol.Moves(additionalEffectId, id => player.Buffs.HasBuff(id)));
    }

    public void SetAchievement(int triggerId, string type, string code) {
        DebugLog("[SetAchievement] type:{Type}, code:{Code}, triggerId:{TriggerId}", type, code, triggerId);

        type = string.IsNullOrWhiteSpace(type) ? "trigger" : type;
        if (!Enum.TryParse<ConditionType>(type, out ConditionType conditionType)) {
            conditionType = ConditionType.unknown;
        }

        // A trigger row's target is the map of the trigger (jordysave, jordysave2, jordysave3: target 52000119).
        long target = conditionType == ConditionType.trigger ? Field.MapId : 0;
        foreach (FieldPlayer player in PlayersInBox(triggerId)) {
            player.Session.ConditionUpdate(conditionType, targetLong: target, codeString: code);
            // A guild row counts the same code with the members of the player's guild in its party as its target
            // (89000021 reads "as a guild party (10 people)", target 10; the count guildPartyCount reads).
            if (conditionType == ConditionType.trigger && player.Session.Player.Value.Character.GuildId != 0) {
                player.Session.ConditionUpdate(ConditionType.guild_trigger, targetLong: player.Session.Party.GuildMemberCount(), codeString: code);
            }
        }
    }

    public void SetPcEmotionLoop(string sequenceName, float duration, bool loop) {
        DebugLog("[SetPcEmotionLoop] sequenceName:{SequenceName}, duration:{Duration}, arg3:{Arg3}", sequenceName, duration, loop);
        Broadcast(TriggerPacket.UiEmotionLoop(sequenceName, (int) duration, loop));
    }

    public void SetPcEmotionSequence(string[] sequenceNames) {
        DebugLog("[SetPcEmotionSequence] sequenceNames:{SequenceNames}", string.Join(", ", sequenceNames));
        Broadcast(TriggerPacket.UiEmotionSequence(sequenceNames));
    }

    public void SetPcRotation(Vector3 rotation) {
        DebugLog("[SetPcRotation] rotation:{Rotation}", rotation);
        Broadcast(TriggerPacket.UiPlayerRotation(rotation));
    }

    // 52000200's comment calls it a forced quest accept, so the quest's requirements are skipped.
    public void SetQuestAccept(int questId) {
        DebugLog("[SetQuestAccept] questId:{QuestId}", questId);
        foreach (FieldPlayer player in Field.Players.Values) {
            // A quest the player already has is left alone; a full bag does not refuse a forced accept (the quest's
            // items go by mail), so what is left is a quest the played client does not have.
            QuestError error = player.Session.Quest.Start(questId, bypassRequirements: true);
            if (error != QuestError.none && !player.Session.Quest.TryGetQuest(questId, out _)) {
                logger.Warning("[SetQuestAccept] quest {QuestId} not started for {CharacterId}: {Error}", questId, player.Value.Character.Id, error);
            }
        }
    }

    // Completes the quest for each player who has it started; the script decides when it is done, so its conditions are skipped.
    public void SetQuestComplete(int questId) {
        DebugLog("[SetQuestComplete] questId:{QuestId}", questId);
        foreach (FieldPlayer player in Field.Players.Values) {
            if (player.Session.Quest.TryGetQuest(questId, out Quest? quest) && CanForceCompleteQuest(quest.State)) {
                player.Session.Quest.Complete(quest, bypassConditions: true);
            }
        }
    }

    public static bool CanForceCompleteQuest(QuestState state) => state == QuestState.Started;

    // The npc of the spawn point starts its talk with each player, as when clicked (the Colosseum's Nagi offers
    // a new game or the continue; the player's choice sets DungeonPlayType through the npc's script function).
    public void TalkNpc(int spawnId) {
        DebugLog("[TalkNpc] spawnId:{SpawnId}", spawnId);
        FieldNpc? npc = Field.EnumerateNpcs().FirstOrDefault(npc => npc.SpawnPointId == spawnId);
        if (npc == null) {
            return;
        }
        foreach (FieldPlayer player in Field.Players.Values) {
            NpcTalkHandler.BeginTalk(player.Session, npc);
        }
    }

    public void AddUserValue(string key, int value) {
        DebugLog("[AddUserValue] key:{Key}, value:{Value}", key, value);
        // An unset key reads 0 (Get), so an add to it starts from 0, as TriggerUserValues.Add does for the AI's
        // TriggerModifyUserValue; it was dropped.
        Field.UserValues.Add(TriggerId, key, value);
    }

    public void SetUserValue(int triggerId, string key, int value) {
        DebugLog("[SetUserValue] key:{Key}, value:{Value}, triggerId:{TriggerId}", key, value, triggerId);
        Field.UserValues.Set(TriggerUserValues.Target(TriggerId, triggerId), key, value);
    }

    public void FaceEmotion(int spawnId, string emotionName) {
        DebugLog("[FaceEmotion] spawnId:{SpawnId}, emotionName:{Emotion}", spawnId, emotionName);
        if (spawnId == 0) {
            FieldPlayer? firstPlayer = Field.Players.Values.FirstOrDefault();
            if (firstPlayer == null) {
                return;
            }
            Field.Broadcast(TriggerPacket.UiFaceEmotion(firstPlayer.ObjectId, emotionName));
            return;
        }

        foreach (var npc in Field.Npcs.Values.Where(npc => npc.SpawnPointId == spawnId)) {
            Field.Broadcast(TriggerPacket.UiFaceEmotion(npc.ObjectId, emotionName));
        }
    }

    public void SetState(int triggerId, string[] states, bool randomize) {
        DebugLog("[SetState] triggerId:{TriggerId}, states:{States}, randomize:{Randomize}", triggerId, string.Join(", ", states), randomize);
        if (randomize) {
            // A copy, not the cached action's list (TriggerContext.SetCube).
            states = states.ToArray();
            Random.Shared.Shuffle(states);
        }

        Field.States[triggerId] = owner.GetStates(states);
    }

    // AddAdditionalEffect arg1 box, arg2 effect, arg3 level (1 when absent), arg6 how many players get it (all when
    // 0), arg7/arg8 skip the players who hold effect arg8. 02200001 swapped its RandomAdditionalEffect
    // target="pc" targetCount="1" for it (one random player in the box); 02200002 gives the two marks to a player
    // without the other one. A player who holds the effect already is not picked.
    public void AddAdditionalEffect(int boxId, int additionalEffectId, int level, int targetCount, bool skipHolders, int skipEffectId) {
        DebugLog("[AddAdditionalEffect] boxId:{BoxId}, additionalEffectId:{EffectId}, level:{Level}, targetCount:{Count}, skip:{Skip} {SkipEffectId}",
            boxId, additionalEffectId, level, targetCount, skipHolders, skipEffectId);
        FieldPlayer[] candidates = PlayersInBox(boxId)
            .Where(player => !player.IsDead && !player.Buffs.HasBuff(additionalEffectId, 0))
            .Where(player => !skipHolders || skipEffectId == 0 || !player.Buffs.HasBuff(skipEffectId, 0))
            .ToArray();
        foreach (FieldPlayer player in TriggerRandomPick.Pick(candidates, targetCount, Random.Shared)) {
            player.Buffs.AddBuff(Field.FieldActor, player, additionalEffectId, (short) (level > 0 ? level : 1), Field.FieldTick);
        }
    }

    // RemoveAdditionalEffect arg1 box, arg2 effect: the players in the box lose the trigger's effect.
    public void RemoveAdditionalEffect(int boxId, int additionalEffectId) {
        DebugLog("[RemoveAdditionalEffect] boxId:{BoxId}, additionalEffectId:{EffectId}", boxId, additionalEffectId);
        foreach (FieldPlayer player in PlayersInBox(boxId)) {
            player.Buffs.Remove(additionalEffectId, Field.FieldActor.ObjectId);
        }
    }

    // The look-centre camera (trigger command 6, OnTargetLookCenterCamera): the setting puts the players in the box
    // (all when 0) on it, looking at center_pos and kept within out_dist of it (0: no limit) and, while the inner
    // check is on, out of in_dist. 02200001 sends it every 200 ms, so a player who died and lost it gets it back.
    public void LookCenterCameraSetting(int boxId, Vector3 centerPos, int outDist, int inDist) {
        DebugLog("[LookCenterCameraSetting] boxId:{BoxId}, centerPos:{Center}, outDist:{Out}, inDist:{In}", boxId, centerPos, outDist, inDist);
        SendInBox(boxId, TriggerPacket.LookCenterCamera(centerPos, outDist, inDist));
    }

    // Sub type 1: the inner ring check on or off.
    public void LookCenterCameraOnOff(int boxId, bool on) {
        DebugLog("[LookCenterCameraOnOff] boxId:{BoxId}, on:{On}", boxId, on);
        SendInBox(boxId, TriggerPacket.LookCenterCameraInnerCheck(on));
    }

    // Sub type 2: on keeps the camera's yaw at radian.
    public void LookCenterCameraRadian(int boxId, bool on, float radian) {
        DebugLog("[LookCenterCameraRadian] boxId:{BoxId}, on:{On}, radian:{Radian}", boxId, on, radian);
        SendInBox(boxId, TriggerPacket.LookCenterCameraYaw(on, radian));
    }

    private void SendInBox(int boxId, ByteWriter packet) {
        foreach (FieldPlayer player in PlayersInBox(boxId)) {
            player.Session.Send(packet);
        }
    }

    #region Conditions
    public bool CheckAnyUserAdditionalEffect(int boxId, int additionalEffectId, int level, bool negate) {
        DebugLog("[CheckAnyUserAdditionalEffect] boxId:{BoxId}, additionalEffectId:{EffectId}, level:{Level}", boxId, additionalEffectId, level);
        foreach (FieldPlayer player in PlayersInBox(boxId)) {
            if (player.Buffs.HasBuff(additionalEffectId, (short) level)) {
                return !negate;
            }
        }

        return negate;
    }

    // 02200002's spotlights: the players in the boxes who hold the effect at the level or above are counted, and
    // the condition passes when they fill the spotlights lit (spot_light_count: 2, 3 or 4), the boss's death.
    public bool CheckUserAdditionalCountInRose(int[] boxIds, int additionalEffectId, int level, int spotLightCount) {
        DebugLog("[CheckUserAdditionalCountInRose] boxIds:{BoxIds}, additionalEffectId:{EffectId}, level:{Level}, spotLightCount:{Count}",
            string.Join(", ", boxIds), additionalEffectId, level, spotLightCount);
        int holders = PlayersInBox(boxIds).Count(player => player.Buffs.HasBuff(additionalEffectId, (short) level));
        return RoseFilled(holders, spotLightCount);
    }

    public static bool RoseFilled(int holders, int spotLightCount) => holders > 0 && holders >= spotLightCount;

    // True when the box holds at least one player and all of them carry the same user tag.
    public bool CheckSameUserTag(int boxId, bool negate) {
        DebugLog("[CheckSameUserTag] boxId:{BoxId}, negate:{Negate}", boxId, negate);
        bool result = SameUserTag(PlayersInBox(boxId).Select(player => player.TagId));
        return negate ? !result : result;
    }

    public static bool SameUserTag(IEnumerable<int> tagIds) {
        int? first = null;
        foreach (int tagId in tagIds) {
            if (first == null) {
                first = tagId;
            } else if (first != tagId) {
                return false;
            }
        }
        return first != null;
    }

    // withoutQuestIds is not in the client's scripts: only the ingest's own exits (TriggerScriptFixes) write it. A player
    // who holds one of these quests, in any state, does not count.
    public bool QuestUserDetected(int[] boxIds, int[] questIds, int[] questStates, int jobCode, bool negate, int[] withoutQuestIds) {
        DebugLog("[QuestUserDetected] boxIds:{BoxIds}, questIds:{QuestIds}, questStates:{QuestStates}, jobCode:{JobCode}",
            string.Join(", ", boxIds), string.Join(", ", questIds), string.Join(", ", questStates), (JobCode) jobCode);

        foreach (FieldPlayer player in PlayersInBox(boxIds)) {
            if (!TriggerJobCode.Matches(player.Value.Character.Job.Code(), jobCode)) {
                continue;
            }
            if (withoutQuestIds.Any(questId => player.Session.Quest.TryGetQuest(questId, out _))) {
                continue;
            }

            foreach (int questId in questIds) {
                if (!player.Session.Quest.TryGetQuest(questId, out Quest? quest)) {
                    continue;
                }

                foreach (int questState in questStates) {
                    switch (questState) {
                        case 1: // Started (but NOT ready to complete)
                            if (quest.State == QuestState.Started && !player.Session.Quest.CanComplete(quest)) {
                                return !negate;
                            }
                            break;
                        case 2: // Started and Can Complete
                            if (quest.State == QuestState.Started && player.Session.Quest.CanComplete(quest)) {
                                return !negate;
                            }
                            break;
                        case 3: // Completed
                            if (quest.State == QuestState.Completed) {
                                return !negate;
                            }
                            break;
                    }
                }
            }
        }

        return negate;
    }

    public bool UserDetected(int[] boxIds, JobCode jobCode, bool negate) {
        DebugLog("[UserDetected] boxIds:{BoxIds}, jobCode:{JobCode}", string.Join(", ", boxIds), (JobCode) jobCode);
        IEnumerable<TriggerBox> boxes = boxIds
            .Select(boxId => Objects.Boxes.GetValueOrDefault(boxId))
            .Where(box => box != null)!;

        bool result = Detected(Field.Players.Values, player => player.IsDead,
            player => (jobCode == 0 || player.Value.Character.Job.Code() == jobCode) && boxes.Any(box => box.Contains(player.Position)));

        return negate ? !result : result;
    }

    // A dead player is not detected: the scripts end a round with !user_detected on the arena box when the player
    // has died (marked "pc death" and "nobody survived" in the shipped scripts), while the body lies in the box.
    public static bool Detected<T>(IEnumerable<T> players, Func<T, bool> isDead, Func<T, bool> matches) =>
        players.Any(player => !isDead(player) && matches(player));

    // Waits as many seconds, since the state was entered, as the user value key holds (the shipped desc: the
    // time event gives the hold time; when it ends the script goes back). An unset key reads 0, as user_value does.
    public bool WaitSecondsUserValue(string key, string desc) {
        DebugLog("[WaitSecondsUserValue] key:{Key}", key);
        return WaitSecondsElapsed(StartTick, Environment.TickCount64, Field.UserValues.Get(TriggerId, key));
    }

    public static bool WaitSecondsElapsed(long startTick, long nowTick, int seconds) {
        return nowTick > startTick + seconds * 1000L;
    }
    #endregion

    private IEnumerable<FieldPlayer> PlayersInBox(params int[] boxIds) {
        if (boxIds.Length == 0 || boxIds[0] == 0) {
            return Field.Players.Values;
        }

        IEnumerable<TriggerBox> boxes = boxIds
            .Select(boxId => Objects.Boxes.GetValueOrDefault(boxId))
            .Where(box => box != null)!;

        return Field.Players.Values.Where(player => boxes.Any(box => box.Contains(player.Position)));
    }

    private IEnumerable<FieldPlayer> PlayersNotInBox(int boxId) {
        if (!Objects.Boxes.TryGetValue(boxId, out TriggerBox? box)) {
            return [];
        }

        return Field.Players.Values.Where(player => !box.Contains(player.Position));
    }
}
