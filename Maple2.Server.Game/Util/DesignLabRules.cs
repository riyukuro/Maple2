using Maple2.Model.Enum;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

// The design lab: a GameMaker room (instancefield type GameMaker, map 62900000) that one character owns. The /designlab
// command opens it (or the owner's room still open), from a plain field the character can come back to; leaving goes
// back to that field and spot. Nothing in the room rewards (NoRewards).
public static class DesignLabRules {
    public const int MapId = 62900000;
    // DESIGN_LAB=all opens the lab to characters from this level.
    public const short MinLevel = 10;
    // An empty lab closes this long after its owner left (the dispose loop checks once a minute); an entry before that
    // finds the same room.
    public static readonly TimeSpan CloseTime = TimeSpan.FromMinutes(5);
    // The owner's build tool: off a plot the client asks for the build mode only on a field of a massive construction
    // event for its channel and its account, so the owner's client gets one for the lab map (LoadUgcMapHandler). A fixed
    // id: a later entry's update replaces it.
    public const int ConstructionEventId = 2_062_900_000;

    public static GameEvent ConstructionEvent(int channel, long accountId) => new(new GameEventMetadata(ConstructionEventId,
        GameEventType.MassiveConstructionEvent, DateTime.UnixEpoch, new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        TimeSpan.Zero, TimeSpan.Zero, [], new MassiveConstructionEvent([MapId], channel, [accountId]), "", "", "", ""));

    public enum Refusal {
        None,
        Off,
        NotGm,
        Level,
        Dead,
        Place,
        Full,
        Unavailable,
    }

    // Why a character may not open (or go back into) its lab, None when it may. place: whether the field it stands in
    // is one it can come back to (Place).
    public static Refusal EntryRefusal(DesignLabAccess access, bool gm, short level, bool dead, bool place) {
        if (access == DesignLabAccess.Off) {
            return Refusal.Off;
        }
        if (access == DesignLabAccess.Gm && !gm) {
            return Refusal.NotGm;
        }
        if (access == DesignLabAccess.All && !gm && level < MinLevel) {
            return Refusal.Level;
        }
        if (dead) {
            return Refusal.Dead;
        }
        return place ? Refusal.None : Refusal.Place;
    }

    // The fields a lab is opened from: one the arena's join would leave (RankDuelField.CanLeaveFor: no dungeon, no
    // room left only by its own way out, no PvP match), on the channel, that is the character's return field, so the
    // way back (GameSession.ReturnField, a logout's QuitHandler) lands there. Not a home, guild house or wedding hall.
    public static bool Place(bool dungeon, InstanceType? instance, bool match, bool instancedServer, int fieldMapId, int returnMapId) {
        bool refused = instance != null && RankDuelField.RefusesInstance(instance.Value);
        return RankDuelField.CanLeaveFor(dead: false, dungeon, refused, match) && !instancedServer
               && instance is (null or InstanceType.none) && fieldMapId != 0 && fieldMapId == returnMapId;
    }

    // A new lab past the channel's cap is refused; the owner's own open lab is not a new one.
    public static bool Full(int openLabs, int cap, bool ownLabOpen) => !ownLabOpen && openLabs >= cap;

    // Who may enter a lab field: its owner, and a guest the room admits (DesignLabGuests: a member of the owner's party
    // while the owner is inside). labOwner 0: the field is no lab.
    public static bool MayEnter(long labOwner, long characterId, bool guestAdmitted = false) =>
        labOwner == 0 || labOwner == characterId || guestAdmitted;

    // Why a character other than the owner may not be in (or come into) the owner's lab room, None when it may: the
    // owner must be inside, and the character in the owner's party and not kicked from the room this run.
    public enum GuestRefusal {
        None,
        Kicked,
        OwnerAway,
        NotInParty,
    }

    public static GuestRefusal Guest(bool kicked, bool ownerInside, bool inOwnersParty) {
        if (kicked) {
            return GuestRefusal.Kicked;
        }
        if (!ownerInside) {
            return GuestRefusal.OwnerAway;
        }
        return inOwnersParty ? GuestRefusal.None : GuestRefusal.NotInParty;
    }

    // The line a guest gets: inside, when it is sent out of the room; otherwise when its join is refused.
    public static string GuestMessage(GuestRefusal refusal, bool inside) {
        return (refusal, inside) switch {
            (GuestRefusal.Kicked, true) => "The owner removed you from this design lab run.",
            (GuestRefusal.Kicked, false) => "The owner removed you from this design lab run. You may come back after its next start.",
            (GuestRefusal.OwnerAway, true) => "The design lab's owner left the room.",
            (GuestRefusal.OwnerAway, false) => "The design lab's owner is not in the room.",
            (GuestRefusal.NotInParty, true) => "You are no longer in the design lab owner's party.",
            (GuestRefusal.NotInParty, false) => "Only the design lab owner's party members may enter.",
            _ => string.Empty,
        };
    }

    // How long an empty field stays before the dispose loop closes it.
    public static TimeSpan EmptyTime(bool designLab) => designLab ? CloseTime : Constant.FieldDisposeEmptyTime;

    public static bool EmptyTimeOver(DateTime? emptySince, DateTime now, bool designLab) =>
        emptySince is { } since && now - since > EmptyTime(designLab);

    // The rooms that reward nothing earned in them: no exp, drops, mesos, pickups, quest/trophy progress, mastery,
    // reward contents or nest gifts, no death penalty. Every GameMaker room. (The seam for a fixed clear reward the room
    // may give.)
    public static bool NoRewards(InstanceType type) => type == InstanceType.GameMaker;

    // Nothing enters or leaves a room without rewards: no shop is bought from or sold to there, no mail is sent or
    // collected from there, nothing is listed, bought or collected on the black market, the meso market or the meret
    // market, the account storage is not opened or used, and no item of RefusedItemUse is used (trades and drops have
    // their own answers: TradeHandler, ItemInventoryHandler). A request whose window waits for an answer gets its own
    // error answer as well (InLab); the others get the client's "cannot use here" notice. True when it is refused.
    public static bool RefusesTransfer(GameSession session) {
        if (!InLab(session)) {
            return false;
        }
        session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_cannot_use_here));
        return true;
    }

    // The session is in a room without rewards (no answer sent).
    public static bool InLab(GameSession session) => session.Field?.NoRewards == true;

    // The item functions that give items out of a box: the item boxes, a gacha capsule, the pet and buddy badge boxes,
    // a dungeon reward pouch (its clear drop boxes) and a treasure map's drop box roll.
    public static bool IsBox(ItemFunction? function) => function is ItemFunction.OpenItemBox or ItemFunction.OpenItemBoxWithKey
        or ItemFunction.SelectItemBox or ItemFunction.OpenGachaBox or ItemFunction.OpenItemBoxLullu or ItemFunction.OpenItemBoxLulluSimple
        or ItemFunction.OpenItemBoxLimitedQuantity or ItemFunction.OpenPetBox or ItemFunction.OpenCoupleEffectBox
        or ItemFunction.OpenDungeonItemBox or ItemFunction.TreasureMap;

    // The item uses refused in the room: a box (IsBox), a bank pass (it opens the account storage, shared by the
    // account's characters) and a red envelope (HongBao: it puts items and mesos on the field for others to take).
    public static bool RefusedItemUse(ItemFunction? function) => IsBox(function) || function is ItemFunction.OpenBank or ItemFunction.HongBao;

    // The exp types earned outside the room, paid in it as anywhere: a guild check-in or donation. (Quest completion,
    // an item's effect and an npc's trade pay in it as well: ExperienceManager's paysInLab.)
    public static bool PaysInLab(ExpType type) => type == ExpType.guildUserExp;

    public const string NotOwnerMessage = "This design lab room is its owner's and the owner's party's only.";

    public static string Message(Refusal refusal) {
        return refusal switch {
            Refusal.Off => "The design lab is closed on this server.",
            Refusal.NotGm => "The design lab is open to GM accounts only.",
            Refusal.Level => $"The design lab opens at level {MinLevel}.",
            Refusal.Dead => "The design lab cannot be opened while dead.",
            Refusal.Place => "The design lab cannot be opened from here. Go to an open field first.",
            Refusal.Full => "All design lab rooms of this channel are in use. Try again later.",
            Refusal.Unavailable => "The design lab room cannot be opened on this server.",
            _ => string.Empty,
        };
    }
}
