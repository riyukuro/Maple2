using Maple2.Model.Enum;

namespace Maple2.Server.Game.Util;

// The world map's time event portal (client: UIWorldMapDialog "OnPortal" and MoveByPortal,
// uiworldmapdialog.cpp:604 and :1510). The client itself refuses a dead player, a player in battle, the field
// the player is in and a field outside the continent group, and then sends the field id.
public static class EventFieldRules {
    public enum Result {
        Ignore, // the client does not send this; nothing is answered
        NoEvent, // answer MoveEventField 0
        OtherContinent, // answer MoveEventField 1
        Move,
    }

    // eventFields: the target fields of the time events that are running now. In battle the client refuses the
    // move itself (UIWorldMapDialog::MoveByPortal, uiworldmapdialog.cpp:1516: its battle flag, notice 0xa2) and sends nothing.
    public static Result Decide(bool hasField, bool isDead, bool inBattle, int currentFieldId, int targetFieldId, IEnumerable<int> eventFields) {
        if (!hasField || isDead || inBattle || targetFieldId <= 0 || targetFieldId == currentFieldId) {
            return Result.Ignore;
        }

        return eventFields.Contains(targetFieldId) ? Result.Move : Result.NoEvent;
    }

    // Client: Constants::AreSameGroup (unit_1402ab440_constantsblocks.cpp:303) on the continent codes of the two
    // fields (UIWorldMapDialog::FUN_141b60b40, uiworldmapdialog.cpp:2348): the same continent, or both in the
    // WarpOpenContinent list of the constants.
    public static bool SameGroup(int fromContinent, int toContinent, IEnumerable<int> openContinents) {
        if (fromContinent == toContinent) {
            return true;
        }

        return openContinents.Contains(fromContinent) && openContinents.Contains(toContinent);
    }

    // How long an answer of the World server about the running events is kept for one session, so that a
    // client that repeats the request does not make one World call each time.
    public static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(5);

    public static bool IsFresh(DateTime askedAt, DateTime now) {
        return now >= askedAt && now - askedAt < CacheTime;
    }

    // After a World call that failed, requests in this time are answered without a new call: each call can wait
    // the whole deadline on the field's thread.
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(3);

    public static bool IsBackedOff(DateTime failedAt, DateTime now) {
        return now >= failedAt && now - failedAt < FailureBackoff;
    }

    // The fields the event field popup shows in (client: UIEnterEventFieldDialog::UpdateVisible @0x140f403d0,
    // uientereventfielddialog.cpp:219-238, hides it on a tutorial field and where CFieldData::FUN_1403752c0
    // @0x1403752c0, fielddata.cpp:783-787, is false: dungeon, pocket realm, event, pvp, event2 and field war maps).
    // The world map's portal is held to the same fields, so a dungeon or match is not left through it.
    public static bool SourceAllows(MapType type, int tutorialType) {
        if (tutorialType != 0) {
            return false;
        }

        return type is not (MapType.Dungeon or MapType.PocketRealm or MapType.Event or MapType.Pvp or MapType.Event2 or MapType.FieldWar);
    }
}
