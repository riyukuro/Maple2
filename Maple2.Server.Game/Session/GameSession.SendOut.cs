using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util.Sync;

namespace Maple2.Server.Game.Session;

// The moves the server makes for a player: out of a room whose time ran out, of a match that is over, of a home that
// closed, by a script. On the instanced Game server each of them goes to another server, which the World server and the
// save before it may refuse (a World that hangs or is down). A player who asked for a move asks again; nobody asks
// again for these, so the player stayed behind in a room that was over, or in a field that had ended.
public partial class GameSession {
    // The wait before a refused one is made again; it doubles up to SendOutMaxDelay: each try saves the character and
    // shows the client's error box. Tests set 0.
    internal TimeSpan SendOutDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SendOutMaxDelay = TimeSpan.FromMinutes(1);
    // How often a move that is not decided yet is looked at.
    private static readonly TimeSpan SendOutLook = TimeSpan.FromSeconds(1);

    // Counts the moves that were refused after they were begun (MigrationRefused).
    private int refusedMoves;
    // The move that is made for the player until it goes; null when there is none.
    private volatile SentOutOf? sentOut;

    private sealed record SentOutOf(FieldManager Field, Action Move);

    // The player is being sent out of the field: the move is not decided yet, or is made again later.
    internal bool SentOut => sentOut is { } sent && sent.Field == Field;

    /// <summary>
    /// Makes a move for the player, and again for as long as it is refused by the World server or its save and the
    /// player still stands in this field. A move that is refused for another reason (no such map) is not made again.
    /// </summary>
    internal void SendOut(Action move) {
        if (Field is not { } field) {
            move();
            return;
        }
        var sent = new SentOutOf(field, move);
        sentOut = sent;
        TrySendOut(sent, SendOutDelay);
    }

    /// <summary>SendOut to the return field.</summary>
    internal void SendBack() => SendOut(() => ReturnField());

    private void TrySendOut(SentOutOf sent, TimeSpan delay) {
        int before = refusedMoves;
        try {
            sent.Move();
        } catch {
            sentOut = null;
            throw;
        }
        FollowSendOut(sent, before, delay);
    }

    private void FollowSendOut(SentOutOf sent, int refusedBefore, TimeSpan delay) {
        if (sentOut != sent) {
            return; // another move took its place
        }
        bool undecided = running?.Dropped != null || WaitsForMap;
        if (Field != sent.Field || CloseBegun || leaving || (!undecided && refusedMoves == refusedBefore)) {
            sentOut = null;
            return;
        }
        if (undecided) {
            sent.Field.Scheduler.Schedule(() => FollowSendOut(sent, refusedBefore, delay), SendOutDelay < SendOutLook ? SendOutDelay : SendOutLook);
            return;
        }
        Logger.Warning("The move that sends character {CharacterId} out of map {MapId} was refused, made again in {Delay}", CharacterId, sent.Field.MapId, delay);
        SendOutAgain(sent, delay);
    }

    private void SendOutAgain(SentOutOf sent, TimeSpan delay) => sent.Field.Scheduler.Schedule(() => {
        if (sentOut != sent) {
            return;
        }
        if (Field != sent.Field || CloseBegun || leaving) {
            sentOut = null;
        } else if (WorldCallDeadline.WorldSlow) {
            SendOutAgain(sent, SendOutDelay); // it would be refused at once: no error box for it
        } else {
            TrySendOut(sent, delay * 2 < SendOutMaxDelay ? delay * 2 : SendOutMaxDelay);
        }
    }, delay);
}
