using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Widget;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Trigger.Helpers;

namespace Maple2.Server.Game.Trigger;

public partial class TriggerContext {
    public void AddCinematicTalk(int npcId, string illustId, string msg, int duration, Align align, int delayTick) {
        DebugLog("[AddCinematicTalk] npcId:{NpcId}, illustId:{IllustrationId}, msg:{Message}, duration:{Duration}, align:{Align}, delayTick:{Delay}",
            npcId, illustId, msg, duration, align, delayTick);
        // The client's talk reader has no delay (UICutSceneCinematic FUN_141909880): talks queue and play one after
        // another, so delayTick (3 KR uses) is not sent.
        Broadcast(CinematicPacket.Talk(npcId, illustId, msg, duration, align));
    }

    public void RemoveCinematicTalk() {
        DebugLog("[RemoveCinematicTalk]");
        Broadcast(CinematicPacket.RemoveTalk());
    }

    public void CloseCinematic() {
        DebugLog("[CloseCinematic]");
        // Every KR close_cinematic (02100000_bf, 02100001_bf, 02100002_bf, 02100004_bf, 02100009_bf) ends a run of
        // set_cinematic_intro with no set_cinematic_ui 0 before it. The client turns the key mode on for an Intro
        // packet (UICutSceneCinematic::OnPacketSetIntro @0x14190aee0) and only a KeyMode packet with false turns it
        // off again (OnPacketKeyMode @0x141909700); the Close packet only hides the pane (OnPacketClose
        // @0x141909750). So close_cinematic sends both, key mode off first, the order the KMS server uses (202 of
        // its 206 Close packets come right after a KeyMode off). With the Close packet alone the players stayed
        // locked for the rest of the room.
        Held(hold => {
            TriggerHold.Set(hold.KeyMode, this, false);
            TriggerHold.Set(hold.Shown, this, false);
        });
        Broadcast(CinematicPacket.ToggleUi(false));
        Broadcast(CinematicPacket.HideUi());
    }

    private bool releaseLogged;
    private bool deadEndLogged;

    // Safety net, server-only: a script that moves to a state it does not have stops there (TriggerState), and
    // when it had a cinematic open or the players locked, nothing would give them back (KR: 52000092 after quest
    // 50100520, 52100105 when its scene movie stops first). The trigger turns the key mode off, closes the
    // cinematic and unlocks the players, as the scripts end a cutscene.
    internal void ReleasePlayers(string state, string missing) {
        if (!HoldsPlayers) {
            return;
        }
        if (!releaseLogged) {
            releaseLogged = true;
            logger.Information("{Trigger} state '{State}' moves to '{Missing}', which the script does not have: its cinematic is closed and the players are given back",
                owner.Value.Name, state, missing);
        }
        GiveBack();
    }

    // The same net for a state that can never exit: no transition after its onEnter and none in its conditions (KR
    // 52000150, 52020006, 52020022 and 63000070 end in one with the key mode or the cutscene still on; 52000092 and
    // 52020033 in one whose only condition names no state). FieldTrigger calls this once the state has run for
    // DeadEndReleaseTick with no skip state set; a state with a condition that has a transition is left alone,
    // however long it waits.
    public const long DeadEndReleaseTick = 10_000;

    // enteredTick: when the state was entered. A change any trigger of the field made after that (another
    // trigger opening its own cutscene, or closing this one) leaves the players to that trigger.
    internal void ReleaseDeadEnd(string state, long enteredTick) {
        if (!HoldsPlayers || Field.CinematicHold.ChangeTick > enteredTick) {
            return;
        }
        if (!deadEndLogged) {
            deadEndLogged = true;
            logger.Information("{Trigger} state '{State}' has no way out: its cinematic is closed and the players are given back",
                owner.Value.Name, state);
        }
        GiveBack();
    }

    // What this trigger turned on and no trigger has turned off yet.
    private bool HoldsPlayers {
        get {
            TriggerHold hold = Field.CinematicHold;
            return hold.KeyMode.Contains(this) || hold.Shown.Contains(this) || hold.Locked.Contains(this);
        }
    }

    private void Held(Action<TriggerHold> change) {
        TriggerHold hold = Field.CinematicHold;
        change(hold);
        hold.ChangeTick = Field.FieldTick;
    }

    // Ends only what this trigger holds, and only where no other trigger of the field holds it too (its cutscene
    // or lock goes on).
    private void GiveBack() {
        TriggerHold hold = Field.CinematicHold;
        if (TriggerHold.Drop(hold.KeyMode, this)) {
            SetCinematicUi(0, string.Empty, false);
        }
        if (TriggerHold.Drop(hold.Shown, this)) {
            // Only the Close packet: close_cinematic would also end a key mode another trigger still holds.
            SetCinematicUi(2, string.Empty, false);
        }
        if (TriggerHold.Drop(hold.Locked, this)) {
            LockMyPc(false);
        }
    }

    public void PlaySceneMovie(string fileName, int movieId, string skipType) {
        DebugLog("[PlaySceneMovie] fileName:{FileName}, movieId:{MovieId}, skipType:{SkipType}", fileName, movieId, skipType);
        // The SceneMovie widget counts the players' stops (the client's UICutSceneMovie::Exit @0x141910220 sends
        // Trigger UpdateWidget SceneMovie with the movie id); needAll waits for every player in the field.
        if (Field.Widgets.TryGetValue(nameof(WidgetType.SceneMovie), out Widget? widget) && widget is SceneMovieWidget movie) {
            movie.Play(skipType == "needAll");
        }
        Field.MovieStarts.Start(movieId);
        Broadcast(TriggerPacket.UiStartMovie(fileName, movieId));
    }

    public void SetCinematicIntro(string text) {
        DebugLog("[SetCinematicIntro] text:{Text}", text);
        // The client turns the key mode on with the intro (OnPacketSetIntro @0x14190aee0), as set_cinematic_ui 1 does.
        Held(hold => TriggerHold.Set(hold.KeyMode, this, true));
        Broadcast(CinematicPacket.Intro(text));
    }

    public void SetOnetimeEffect(int id, bool enabled, string path) {
        DebugLog("[SetOnetimeEffect] id:{Id}, enabled:{Enabled}, path:{Path}", id, enabled, path);
        Broadcast(CinematicPacket.OneTimeEffect(id, enabled, path));
    }

    public void SetCinematicUi(int type, string script, bool arg3) {
        DebugLog("[SetCinematicUI] type:{Type}, script:{Script}, arg3:{Arg3}", type, script, arg3);
        switch (type) {
            case 0 or 1:
                Held(hold => TriggerHold.Set(hold.KeyMode, this, type == 1));
                break;
            case 9:
                // The Opening packet turns the key mode on too (OnPacketSetOpening @0x14190ac70).
                Held(hold => TriggerHold.Set(hold.KeyMode, this, true));
                break;
            case 2:
                Held(hold => TriggerHold.Set(hold.Shown, this, false));
                break;
            case 3:
                Held(hold => TriggerHold.Set(hold.Shown, this, true));
                break;
        }
        switch (type) {
            case 0:
                Broadcast(CinematicPacket.ToggleUi(false));
                return;
            case 1:
                Broadcast(CinematicPacket.ToggleUi(true));
                return;
            case 2:
                Broadcast(CinematicPacket.HideUi());
                return;
            case 3:
                Broadcast(CinematicPacket.LetterboxTransition(script));
                return;
            case 4:
                Broadcast(CinematicPacket.FadeTransition(script));
                return;
            case 5:
                Broadcast(CinematicPacket.HorizontalTransition(script));
                return;
            case 6:
                Broadcast(CinematicPacket.VerticalTransition(script));
                return;
            case 7:
                // Sends nothing. Every use in the KR and NA scripts is a bare type 7 right after types 0 and 2, as a
                // cutscene closes. The client's pane has no packet that means "7": a View packet (command 3) carries the
                // movie id, and id 7 is the pane's opening-scenario background (CUT_TYPE_OPENING_SCENARIO); its
                // setBackground swaps the letterbox background, which the Hide packet (command 2, FUN_1419080b0) just
                // set playing out, for a new opening background. An Opening packet with no text (command 11,
                // OnPacketSetOpening) would do the same and also turn the cutscene key mode back on that type 0 turned
                // off. The opening text has its own packet (type 9).
                return;
            case 9:
                Broadcast(CinematicPacket.Opening(script, arg3));
                return;
        }
    }

    public void SetSceneSkip(string state, string nextState) {
        DebugLog("[SetSceneSkip] state:{State}, nextState:{NextState}", state, nextState);
        skipState = owner.GetState(state);
        Broadcast(skipState == null ? CinematicPacket.ClearSkip() : CinematicPacket.SetSkipScene(nextState));
    }

    public void SetSkip(string state) {
        DebugLog("[SetSkip] state:{State}", state);
        // KR scripts end a skippable part with an empty state (1002 of 2258 set_skip rows, 359 of 736 set_scene_skip
        // rows): with no state to skip to, the skip key goes away.
        skipState = owner.GetState(state);
        Broadcast(skipState == null ? CinematicPacket.ClearSkip() : CinematicPacket.SetSkipState(""));
    }

    public void AddBalloonTalk(int spawnId, string msg, int duration, int delayTick, int npcId) {
        DebugLog("[AddBalloonTalk] spawnId:{SpawnId}, msg:{Message}, duration:{Duration}, delayTick:{Delay}, npcId:{NpcId}", spawnId, msg, duration, delayTick, npcId);
        if (spawnId == 0) {
            SendOwnBalloon(msg, duration, delayTick);
            return;
        }

        FieldNpc? fieldNpc = SpawnPointNpcs(Field.Npcs.Values, Field.Mobs.Values, npc => npc.SpawnPointId, spawnId).FirstOrDefault();
        if (fieldNpc == null) {
            DebugLog("[AddBalloonTalk] No NPC with spawnId:{SpawnId} found in field", spawnId);
            return;
        }

        Broadcast(CinematicPacket.BalloonTalk(CinematicPacket.BalloonText.Trigger, fieldNpc.ObjectId, msg, duration, delayTick));
    }

    public void RemoveBalloonTalk(int spawnId) {
        DebugLog("[RemoveBalloonTalk] spawnId:{SpawnId}", spawnId);
        IEnumerable<FieldNpc> talkers = spawnId == 0
            ? Field.Npcs.Values.Concat(Field.Mobs.Values)
            : SpawnPointNpcs(Field.Npcs.Values, Field.Mobs.Values, npc => npc.SpawnPointId, spawnId);
        foreach (FieldNpc npc in talkers) {
            Broadcast(CinematicPacket.RemoveBalloonTalk(npc.ObjectId));
        }
        if (spawnId == 0) {
            // Chosen here: spawn 0 also clears each player's own balloon (see SendOwnBalloon).
            ForEachPlayer(Field.Players.Values, player => player.ObjectId, (player, packet) => player.Session.Send(packet),
                CinematicPacket.RemoveBalloonTalk);
        }
    }

    // Chosen here: a balloon on spawn id 0 is the player's own character. The client keys a balloon by the object
    // id in the packet (UICutSceneCinematic 0x141909eb0) and runs no trigger itself, so each player in the field gets
    // the balloon over its own character, sent to its own session. Before, everyone saw it over the first player.
    private void SendOwnBalloon(string script, int duration, int delay) {
        ForEachPlayer(Field.Players.Values, player => player.ObjectId, (player, packet) => player.Session.Send(packet),
            objectId => CinematicPacket.BalloonTalk(CinematicPacket.BalloonText.Trigger, objectId, script, duration, delay));
    }

    internal static void ForEachPlayer<T>(IEnumerable<T> players, Func<T, int> objectId, Action<T, ByteWriter> send, Func<int, ByteWriter> packet) {
        foreach (T player in players) {
            send(player, packet(objectId(player)));
        }
    }

    // The npcs and then the monsters of a spawn point: a balloon talk goes to either (the Colosseum's round boss
    // is a monster).
    public static IEnumerable<T> SpawnPointNpcs<T>(IEnumerable<T> npcs, IEnumerable<T> mobs, Func<T, int> spawnPointId, int spawnId) =>
        npcs.Concat(mobs).Where(npc => spawnPointId(npc) == spawnId);

    public void ShowCaption(
        string type,
        string title,
        string script,
        Align align,
        float offsetRateX,
        float offsetRateY,
        int duration,
        float scale
    ) {
        DebugLog("[ShowCaption] type:{Type}, title:{Title}, script:{Script} align:{Align}, offsetRateX:{OffsetRateX}, offsetRateY:{OffsetRateY}, duration:{Duration}, scale:{Scale}",
            type, title, script, align, offsetRateX, offsetRateY, duration, scale);
        // Not sure if this is correct, but I only found packets where NameCaption and offsetRateX and offsetRateY are both not 0 or both 0. even though in the trigger only one of them is set to a value.
        if (type == "NameCaption" && (offsetRateX == 0 || offsetRateY == 0)) {
            offsetRateX = offsetRateY = 0;
        }
        Broadcast(CinematicPacket.Caption(type, title, script, align, offsetRateX, offsetRateY, duration, scale));
    }
}
