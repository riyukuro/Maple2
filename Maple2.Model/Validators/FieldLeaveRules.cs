using Maple2.Model.Enum;

namespace Maple2.Model.Validators;

// RequestMoveField 1 (leave) and 3 (return to where the player came from). The client sends them from the system
// menu's Leave button, offered only on the map types below (UISystemMenuDialog::OnLoadInit, uisystemmenudialog.cpp:
// 173-187, with CFieldData::FUN_1403751b0, fielddata.cpp:766-773), from a home (its leave and kick boxes,
// uisystemmenudialog.cpp:354-439, scenestategame.cpp:10344), from a revival-limit dungeon's revival box
// (uirevivaldialog.cpp:213-218, 400-407) and from the dark stream result (uidarkstreamresultdialog.cpp:107): never
// from the open world, where a leave would warp a dead player out and revive it for free.
public static class FieldLeaveRules {
    // Home 3, Dungeon 5, PocketRealm 7, Event 8, Pvp 9, Arcade 13, Event2 14, FieldWar 17 and 90.
    public static bool LeaveOffered(MapType type) {
        return (int) type is 3 or 5 or 7 or 8 or 9 or 13 or 14 or 17 or 90;
    }
}
