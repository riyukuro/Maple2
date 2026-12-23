using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Trigger;

public partial class TriggerContext {
    public void DungeonClear(string uiType) {
        DebugLog("[DungeonClear] uiType:{UiType}", uiType);
        if (Field is not DungeonFieldManager dungeonField) {
            return;
        }

        // uiType None: no clear banner, but the room is cleared (the Colosseum ends a run this way when a round
        // after the first is lost, and the rounds cleared so far count).
        dungeonField.ChangeState(Maple2.Model.Enum.DungeonState.Clear, showResult: ClearShowsResult(uiType));
    }

    public static bool ClearShowsResult(string uiType) => uiType != "None";

    public void DungeonClearRound(int round) {
        DebugLog("[DungeonClearRound] round:{Round}", round);

        foreach (FieldPlayer player in Field.Players.Values) {
            if (player.Session.Dungeon.UserRecord is null) {
                continue;
            }

            player.Session.Dungeon.UserRecord.Round = round;
            // dungeon_round_clear (21230154 "Achieve victory {0} time(s)" in the Colosseum): +1 per round won, code the
            // dungeon room. Round 0 is the Colosseum script's failed round.
            if (round > 0) {
                player.Session.ConditionUpdate(ConditionType.dungeon_round_clear, codeLong: player.Session.Dungeon.UserRecord.DungeonId);
            }
        }
    }

    // The room timer actions follow the shipped scripts' own comments on them: set_end_time ends the
    // time function, close_timer closes the timer window, stop_timer stops the time (for the mission
    // rank time), reset_time runs the timer again for the given seconds, set_lap_time places a mark on
    // the gauge timer (milliseconds from the start), move_lap_time_to_now moves a mark to the present.
    // Without a room timer they do nothing.
    public void DungeonCloseTimer() {
        DebugLog("[DungeonCloseTimer]");
        Field.RoomTimer?.Close();
    }

    // The room's run is left off the Colosseum board.
    public void DungeonDisableRanking() {
        DebugLog("[DungeonDisableRanking]");
        if (Field is DungeonFieldManager dungeonField) {
            dungeonField.DungeonRoomRecord.DisableRanking();
        }
    }

    public void DungeonEnableGiveUp(bool enabled) {
        DebugLog("[DungeonEnableGiveUp] enabled:{Enabled}", enabled);
        if (Field is DungeonFieldManager dungeonField) {
            dungeonField.GiveUpEnabled = enabled;
        }
        Field.Broadcast(DungeonMissionPacket.SetAbandon(enabled));
    }

    // The room's result is Fail: every player gets the result packet, which the client shows as the
    // s_room_dungeon_fail banner (result 2). A room that already has a result keeps it, except the Colosseum, whose
    // later runs in the room end with their own result (DungeonFieldManager.TakesResult).
    public void DungeonFail() {
        DebugLog("[DungeonFail]");
        if (Field is not DungeonFieldManager dungeonField
            || !CanFailDungeon(dungeonField.DungeonRoomRecord.State, dungeonField.DungeonMetadata.GroupType)) {
            return;
        }

        dungeonField.ChangeState(Maple2.Model.Enum.DungeonState.Fail);
    }

    public static bool CanFailDungeon(Maple2.Model.Enum.DungeonState state, Maple2.Model.Enum.DungeonGroupType groupType) =>
        DungeonFieldManager.TakesResult(state, groupType);

    // The feature attr is applied by the ingest: an action whose feature is off is not in the script, so an action that
    // runs has its feature on (02000410: the DungeonRankBalance_01 and _02 copies, only one of them is kept).
    public void DungeonMissionComplete(string feature, int missionId) {
        DebugLog("[DungeonMissionComplete] missionId:{MissionId}, feature:{Feature}", missionId, feature);

        foreach (FieldPlayer player in Field.Players.Values) {
            if (player.Session.Dungeon.UserRecord is null) {
                continue;
            }
            if (!player.Session.Dungeon.UserRecord.Missions.TryGetValue(missionId, out DungeonMission? missionRecord)) {
                continue;
            }

            missionRecord.Complete();
            player.Session.Send(DungeonMissionPacket.Update(missionRecord));
        }
    }

    public void DungeonMoveLapTimeToNow(int id) {
        DebugLog("[DungeonMoveLapTimeToNow] id:{Id}", id);
        Field.RoomTimer?.MoveLapToNow(id);
    }

    public void DungeonResetTime(int seconds) {
        DebugLog("[DungeonResetTime] seconds:{Seconds}", seconds);
        Field.RoomTimer?.Restart(seconds * 1000);
    }

    public void DungeonSetEndTime() {
        DebugLog("[DungeonSetEndTime]");
        Field.RoomTimer?.End();
    }

    public void DungeonSetLapTime(int id, int lapTime) {
        DebugLog("[DungeonSetLapTime] id:{Id}, lapTime:{LapTime}", id, lapTime);
        Field.RoomTimer?.SetLap(id, lapTime);
    }

    public void DungeonStopTimer() {
        DebugLog("[DungeonStopTimer]");
        Field.RoomTimer?.Stop();
    }

    public void RandomAdditionalEffect(
        string target,
        int boxId,
        int spawnId,
        int targetCount,
        int tick,
        int waitTick,
        string targetEffect,
        int additionalEffectId
    ) {
        DebugLog("[RandomAdditionalEffect] target:{Target}, boxId:{BoxId}, spawnId:{SpawnId}, targetCount:{Count}, tick:{Tick}, waitTick:{WaitTick}, targetEffect:{Effect}, additionalEffectId:{Id}",
            target, boxId, spawnId, targetCount, tick, waitTick, targetEffect, additionalEffectId);

        // The client shows the effect over one candidate at a time (command 23), then over the chosen
        // ones together (command 24), and removes it on command 25.
        IActor[] candidates = spawnId != 0
            ? Field.Mobs.Values.Where(mob => mob.SpawnPointId == spawnId).ToArray<IActor>()
            : PlayersInBox(boxId).ToArray<IActor>();
        if (candidates.Length == 0 || targetCount <= 0) {
            return;
        }

        Field.Broadcast(TriggerPacket.Effect1(candidates.Select(actor => actor.ObjectId).ToArray(), targetEffect));
        Events.Schedule(() => {
            IActor[] chosen = candidates.Where(actor => !actor.IsDead && Field.TryGetActor(actor.ObjectId, out _))
                .OrderBy(_ => Random.Shared.Next())
                .Take(targetCount)
                .ToArray();
            Field.Broadcast(TriggerPacket.Effect2(chosen.Select(actor => actor.ObjectId).ToArray(), targetEffect));
            Events.Schedule(() => {
                foreach (IActor actor in chosen) {
                    if (additionalEffectId != 0 && !actor.IsDead && Field.TryGetActor(actor.ObjectId, out _)) {
                        actor.Buffs.AddBuff(Field.FieldActor, actor, additionalEffectId, 1, Field.FieldTick);
                    }
                }
                Field.Broadcast(TriggerPacket.EffectStop());
            }, TimeSpan.FromMilliseconds(Math.Max(waitTick, 0)));
        }, TimeSpan.FromMilliseconds(Math.Max(tick, 0)));
    }

    public void SetDungeonVariable(int varId, int value) {
        DebugLog("[SetDungeonVariable] varId:{VarId}, value:{Value}", varId, value);
        DungeonVariables[varId] = value;
    }

    // The Colosseum's continue-play: ClearRound gets the rounds the player has cleared in the week (the room's
    // record keeps its rounds as its reward count), and the next round starts. The room has one player. The run
    // goes on from those rounds: a loss in the next round ends the room with DungeonClear None, which writes the
    // run's rounds to the record, so the new room's run starts with them (else the loss wrote 0 over them).
    public void SetUserValueFromDungeonRewardCount(string key, int dungeonRewardId) {
        DebugLog("[SetUserValueFromDungeonRewardCount] key:{Key}, dungeonRewardId:{RewardId}", key, dungeonRewardId);
        FieldPlayer? player = Field.Players.Values.FirstOrDefault();
        int cleared = player?.Session.Dungeon.RewardCount(dungeonRewardId) ?? 0;
        Field.UserValues.Set(TriggerId, key, cleared);
        if (player?.Session.Dungeon.UserRecord is { } record) {
            record.Round = DungeonRoomRules.ContinuedRound(record.Round, cleared);
        }
    }

    // Nothing to do on the server: the client has no reader for it. The tutorial on 52000065 is run by the client's
    // own guide (table/guide_tutorial_100.xml): this script only feeds it ServerTriggerEvent 260 (GuideEvent), and
    // guide event 270 sends Tutorial 0x8A (CGuideActionClearTutorial, see TutorialHandler) when the player leaves the
    // map through the portal the same condition opens. The skip dialog (UI 0x4ea5) sends nothing, and
    // RequestSkipTutorial 0x59 has no sender in the client.
    public void StartTutorial() {
        DebugLog("[StartTutorial]");
    }

    #region DarkStream
    // A Dark Stream run (see DarkStreamGame): start_game opens the score dialog, a cleared spawn sends the new
    // score, and clearing the last round gives each player in the field the reward row of the rounds cleared
    // (table/darkstream.xml: the exp, the meso, the habi and the items, an item to the bag or else by mail) and
    // sends it in the result with the player's best score before the run (0 before a first run). In a Dark Stream room
    // the run takes one of the room's reward counts (DungeonManager.CountDarkStreamRun); with none left the result
    // comes with no reward. The run's score
    // is then kept as the player's best when it is higher (DarkStreamBest.Replaces).
    public void DarkStreamSpawnMonster(int[] spawnIds, int score) {
        DebugLog("[DarkStreamSpawnMonster] spawnIds:{SpawnIds}, score:{Score}", string.Join(", ", spawnIds), score);
        foreach (int spawnId in spawnIds) {
            Field.DarkStream?.SetSpawnScore(spawnId, score);
            SpawnNpc(spawnId);
        }
    }

    public void DarkStreamStartGame(int round) {
        DebugLog("[DarkStreamStartGame] round:{Round}", round);
        Field.DarkStream = new DarkStreamGame(round);
        Field.Broadcast(DarkStreamPacket.Open());
    }

    public void DarkStreamStartRound(int round, int uiDuration, int damagePenalty) {
        DebugLog("[DarkStreamStartRound] round:{Round}, uiDuration:{UiDuration}, damagePenalty:{DamagePenalty}", round, uiDuration, damagePenalty);
        Field.DarkStream?.StartRound(round, damagePenalty);
    }

    public void DarkStreamClearRound(int round) {
        DebugLog("[DarkStreamClearRound] round:{Round}", round);
        if (Field.DarkStream is not { } game || !game.ClearRound(round)) {
            return;
        }
        long roomExp = Field is DungeonFieldManager dungeonField ? dungeonField.DungeonMetadata.Reward.Exp : 0;
        DarkStreamGame.Reward reward = DarkStreamGame.RewardOf(Field.TableMetadata.DarkStreamTable.Entries, game.RoundsCleared, roomExp)
            ?? new DarkStreamGame.Reward(0, 0, 0, []);
        long now = DateTime.Now.ToEpochSeconds();
        var none = new DarkStreamGame.Reward(0, 0, 0, []);
        foreach (FieldPlayer player in Field.Players.Values) {
            // The run takes one of the room's reward counts; with none left it gets the result and no reward. A count
            // taken is stored with the exp, the mesos and the habi (TakeDarkStreamRun), before the items are given.
            var pay = new StoredPay(player.Session);
            Action give = PrepareDarkStreamReward(player, reward, pay);
            bool paid = player.Session.Dungeon.TakeDarkStreamRun(Field, now, pay);
            if (paid) {
                give();
            }
            DarkStreamGame.Reward given = paid ? reward : none;
            DarkStreamBest? best;
            using (GameStorage.Request db = Field.GameStorage.Context()) {
                best = db.GetDarkStreamBest(player.Value.Character.Id);
                if (DarkStreamBest.Replaces(best, game.Score)) {
                    db.SaveDarkStreamScore(player.Value.Character.Id, game.Score, now);
                }
            }
            player.Session.Send(DarkStreamPacket.Result(game.Score, best?.Score ?? 0, given.Exp, given.Meso, given.Habi, given.Items));
        }
    }

    // The run's exp brings the server pack's Exp_DarkStream prestige (a run with no reward count left gets no exp, so
    // none); before, the exp named no type and the run added no prestige.
    // The exp, the mesos and the habi go into the pay, which the caller stores; the answer tells them and gives the items.
    private static Action PrepareDarkStreamReward(FieldPlayer player, DarkStreamGame.Reward reward, StoredPay pay) {
        Action tellExp = pay.Exp(reward.Exp, ExpMessageCode.s_msg_take_exp, ExpType.darkStream);
        Action tellMeso = pay.Mesos(reward.Meso);
        Action tellHabi = pay.Tokens(CurrencyType.HaviFruit, reward.Habi);
        return () => {
            tellExp();
            tellMeso();
            tellHabi();
            foreach (RewardItem rewardItem in reward.Items) {
                Item? item = player.Field.ItemDrop.CreateItem(rewardItem.ItemId, rewardItem.Rarity, rewardItem.Amount);
                if (item == null) {
                    continue;
                }
                if (!player.Session.Item.Inventory.Add(item, true)) {
                    player.Session.Item.MailOrKeep(item);
                }
            }
        };
    }

    internal static void GiveDarkStreamReward(FieldPlayer player, DarkStreamGame.Reward reward) {
        var pay = new StoredPay(player.Session);
        Action give = PrepareDarkStreamReward(player, reward, pay);
        pay.AddUnstored();
        give();
    }
    #endregion

    #region ShadowExpedition
    // The boss gauge of the Shadow Expedition fields: the score board 0xE1 opens as the boss gauge with the
    // script's title and most points, at 0 points, and fills with the share of the field's monsters killed
    // (ShadowGauge); close_boss_gauge closes it.
    public void ShadowExpeditionOpenBossGauge(int maxGaugePoint, string title) {
        DebugLog("[ShadowExpeditionOpenBossGauge] maxGaugePoint:{Max}, title:{Title}", maxGaugePoint, title);
        Field.OpenShadowGauge(title, maxGaugePoint);
    }

    public void ShadowExpeditionCloseBossGauge() {
        DebugLog("[ShadowExpeditionCloseBossGauge]");
        Field.CloseScoreBoard();
    }
    #endregion

    #region Conditions
    public bool CheckDungeonLobbyUserCount(bool negate) {
        DebugLog("[CheckDungeonLobbyUserCount]");
        if (Field is not DungeonFieldManager dungeonField) {
            return negate;
        }

        // Asked at every test, not once when the room is made: a member who is offline, logs out or leaves the party
        // meanwhile is not waited for.
        return dungeonField.LobbyComplete() != negate;
    }

    // The room's time ran out and was not ended. Without a room timer it stays false.
    public bool DungeonTimeout() {
        DebugLog("[DungeonTimeout]");
        return Field.RoomTimer?.TimedOut(Field.FieldTick) ?? false;
    }

    public bool IsDungeonRoom(bool negate) {
        DebugLog("[IsDungeonRoom]");
        if (negate) {
            return Field is not DungeonFieldManager;
        }
        return Field is DungeonFieldManager;
    }

    // The server runs no Maple Survival match, so no field is playing one.
    public bool IsPlayingMapleSurvival(bool negate) {
        DebugLog("[IsPlayingMapleSurvival] negate:{Negate}", negate);
        return MapleSurvivalResult(Field.Survival is { Ended: false }, negate);
    }

    // While the field's survival game runs.
    public static bool MapleSurvivalResult(bool playing, bool negate) => playing != negate;
    #endregion
}
