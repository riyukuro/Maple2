using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;

namespace Maple2.Server.Game.Util;

public static class FieldEntryRules {
    // Fields to try, in order, when the field a character logs into cannot be made: the return field, then
    // the default return field. The failed field and repeats are left out.
    public static IEnumerable<int> Fallbacks(int failedMapId, int returnMapId, int defaultMapId) {
        if (returnMapId != 0 && returnMapId != failedMapId) {
            yield return returnMapId;
        }
        if (defaultMapId != failedMapId && defaultMapId != returnMapId) {
            yield return defaultMapId;
        }
    }

    // The field a character goes back to (leaving a dungeon, a home, a mini-game): its saved return field, or
    // the default return field when the saved one is unknown, is a GM-only field for a plain account
    // (an account that lost its GM rights while its return field was one of those), or is a map the played
    // client does not have.
    public static int ReturnMap(int returnMapId, bool known, int enterAdminLevel, bool gm, int defaultMapId, bool notInPlayedClient = false) {
        if (!known || notInPlayedClient || !AdminFieldAllowed(enterAdminLevel, gm)) {
            return defaultMapId;
        }
        return returnMapId;
    }

    // Entering a home field of another account counts for the enter_otherhouse condition, unless the player
    // comes from that same home (the session left it for the same field). A new session (a move from another
    // channel or game server) comes from no field (map 0): a channel change or relog never lands in a home,
    // as both go to the saved field and a home is not saved.
    public static bool VisitsOtherHome(long homeOwnerId, int homeMapId, long accountId, int fromMapId, long fromOwnerId) {
        if (homeOwnerId == 0 || homeOwnerId == accountId) {
            return false;
        }
        return fromMapId != homeMapId || fromOwnerId != homeOwnerId;
    }

    // The answer to "Enter Dungeon" for a room that is gone (closed after everyone left it): error 0x1D, which
    // the client shows as its "dungeon does not exist" box (GetFieldMoveErrorMessage) from OnGameToGame without
    // leaving the field. A running room is ok.
    public static MigrationError DungeonRoomError(bool roomRuns) {
        return roomRuns ? MigrationError.ok : MigrationError.s_move_err_dungeon_not_exist_2;
    }

    public enum DungeonFieldProblem { None, NoMap, NoNavmesh, NoEntities }

    // The first field of a dungeon room (its lobby, then its fields) that the server cannot make: a field with no
    // map data, no navmesh file or no map entities. KR rooms taken from the client's rows alone can name such
    // fields (room 23080003's field 02000529 has no map row). The room is then not made at all, and the player
    // gets error 0x1E, which the client's GetFieldMoveErrorMessage shows as s_move_err_FailCreateDungeon from
    // OnGameToGame: a lobby made without one of its fields would leave the player in a room whose next field never loads.
    public static (int MapId, DungeonFieldProblem Problem) UnmadeDungeonField(int lobbyFieldId, IEnumerable<int> fieldIds,
            Func<int, string?> xblockOf, Func<string, bool> hasNavmesh, Func<string, bool> hasEntities) {
        foreach (int fieldId in fieldIds.Prepend(lobbyFieldId)) {
            string? xblock = xblockOf(fieldId);
            if (xblock == null) {
                return (fieldId, DungeonFieldProblem.NoMap);
            }
            if (!hasNavmesh(xblock)) {
                return (fieldId, DungeonFieldProblem.NoNavmesh);
            }
            if (!hasEntities(xblock)) {
                return (fieldId, DungeonFieldProblem.NoEntities);
            }
        }
        return (0, DungeonFieldProblem.None);
    }

    // "Enter Dungeon" failed for a room that is gone. The party's dungeon is cleared only when the party still
    // names that room: a member whose session holds an older room id must not wipe a dungeon the leader made since.
    public static bool ClearsPartyDungeon(int failedRoomId, int partyRoomId) {
        return failedRoomId != 0 && failedRoomId == partyRoomId;
    }

    // Whether entering a field saves its enterReturnId as the return field: an open field (instance type none) or
    // a saveField instance does, a dungeon lobby or room never does. A room may sit on an open map (Zakum's room
    // 23040003 is field 02000426): its field carries the map's own enterReturnId, and saving that made leaving the
    // room (or Exit on its result box) land in that map as an open field instead of the field the player came from.
    // A random room portal's room (portalRoom) saves none either: the hat realms (80000001-80000020) name themselves,
    // so saving it made the pause menu's leave, the expired clock and the leave portal all land in the realm again.
    public static bool SavesReturnMap(InstanceType type, bool saveField, bool dungeonField, int enterReturnId, bool portalRoom) {
        return !dungeonField && !portalRoom && enterReturnId != 0 && (type == InstanceType.none || saveField);
    }

    // Where a contents guide portal (PortalType.ContentsGuide) with no target map leads. The client sends its use like
    // any other portal's, target 0 (PortalAction::UsePortal has no case for the type). Such portals stand in the fields
    // a quest's directAccept/directComplete or the guide window sends the player to; several of those fields name
    // themselves as their return field (52100404, 02000394, 63000044), so the return field alone led back into the
    // same field. Back to where the dispatch came from when it led into this field; else the return field when it is
    // another field; else the default return field; never into the field the player stands in.
    public enum GuideExit { None, Origin, ReturnField, Default }

    public static GuideExit GuidePortalExit(int fieldMapId, DispatchOrigin? origin, int returnMapId, int defaultMapId) {
        if (origin != null && origin.ToMapId == fieldMapId && origin.FromMapId != 0 && origin.FromMapId != fieldMapId) {
            return GuideExit.Origin;
        }
        if (returnMapId != 0 && returnMapId != fieldMapId) {
            return GuideExit.ReturnField;
        }
        return defaultMapId != 0 && defaultMapId != fieldMapId ? GuideExit.Default : GuideExit.None;
    }

    // A dispatch move keeps the field it left as the way back only when that is an open field (not a dungeon, a home or
    // an instance, which a move by map id would not enter again as it was) and another field than the one it goes to.
    public static bool KeepsDispatchOrigin(int fromMapId, int toMapId, bool openField) =>
        openField && fromMapId != 0 && fromMapId != toMapId;

    // The way back after a dispatch or guide move from fromMapId to toMapId. A move that starts in the field the kept
    // way back was made for carries that way back on to the new field when that field is no way back itself: a guide
    // field (it has a contents guide portal; the guide window's next row into the same field, or into another guide
    // field) or a field that is not open (a home). Its portal then still leads to the open field the player first came
    // from; a move back into that open field needs none. Any other field left (an open field a guide or dispatch move
    // reached) is kept itself when KeepsDispatchOrigin allows it, as the field the player actually came from.
    public static DispatchOrigin? DispatchAfterMove(DispatchOrigin? before, int fromMapId, bool fromGuideField, int toMapId, bool openField,
                                                    Vector3 position) {
        if (before != null && fromMapId != 0 && before.ToMapId == fromMapId && (fromGuideField || !openField)) {
            return before.FromMapId == toMapId ? null : before with { ToMapId = toMapId };
        }
        return KeepsDispatchOrigin(fromMapId, toMapId, openField) ? new DispatchOrigin(toMapId, fromMapId, position) : null;
    }

    // The way back lasts while the player is in the field the dispatch led to (a logout and login there included);
    // an arrival in any other field ends it.
    public static bool KeepsDispatch(DispatchOrigin? origin, int arrivalMapId) => origin != null && origin.ToMapId == arrivalMapId;

    // The saved return spot (Character.ReturnPosition) is a spot on the return field: a field entry that saves another
    // return field ends it, so it is never used on that other field. It is stored with the character now, so it
    // outlives the session it was taken in.
    public static bool KeepsReturnSpot(int returnMapBefore, int returnMapSaved) => returnMapBefore == returnMapSaved;

    // A portal out of the return field takes the spot it was used at, as a dungeon hall's room entry does
    // (DungeonHallRules.KeepsReturnPosition): a field entered that way that saves no return field of its own (a solo
    // quest instance such as 52000037, which 02000043's hidden portal 4 leads into) goes back there, and a logout in
    // it comes back there (LoginUsesReturnSpot) instead of at the return field's spawn, far from a hidden portal with
    // no minimap mark. A move within the field keeps the spot it has. Not a touch portal's spot: an arrival there
    // would be taken through the portal again at once. Not in a dungeon field: some room maps return to themselves
    // (Zakum's 2000426), and the spot there is the dungeon hall's (DungeonRoomHandler), not one inside the room.
    public static bool KeepsSpotLeaving(int fieldMapId, int returnMapId, int targetMapId, PortalActionType actionType, bool inDungeon) {
        return !inDungeon && fieldMapId != 0 && fieldMapId == returnMapId && targetMapId != fieldMapId && actionType != PortalActionType.Touch;
    }

    // An arrival in the return field ends its spot: it is a spot to go back to only while the player is away, and one
    // left from an earlier trip would else place a login after a logout in the field itself. Not an arrival in a
    // dungeon room field of the return field's map: the hall's spot is the way out of the room.
    public static bool EndsReturnSpot(int arrivalMapId, int returnMapId, bool inDungeon) =>
        !inDungeon && arrivalMapId != 0 && arrivalMapId == returnMapId;

    // A login (the character list's move names no map: the character's saved one is entered) on the return field
    // arrives at its spot: the quit put the saved map back to the return field (QuitHandler), so a logout in a field
    // left to from there comes back where the player left it. With no spot (0 0 0) it is the field's spawn as before.
    public static bool LoginUsesReturnSpot(int migrateMapId, MigrationType type, long ownerId, int roomId, int fieldId, int returnMapId) {
        return migrateMapId == 0 && type == MigrationType.Normal && ownerId == 0 && roomId == 0 && fieldId != 0 && fieldId == returnMapId;
    }

    // The spot a login enters at: the one the move names, else the return field's spot when LoginUsesReturnSpot.
    public static Vector3 LoginPosition(Vector3 position, int migrateMapId, MigrationType type, long ownerId, int roomId, int fieldId, Character character) {
        if (position == default && LoginUsesReturnSpot(migrateMapId, type, ownerId, roomId, fieldId,
                character.ReturnMaps.IsEmpty ? 0 : character.ReturnMaps.Peek())) {
            return character.ReturnPosition;
        }
        return position;
    }

    // A running dungeon room on this channel: its lobby room id, whether the character has a record in it (it entered
    // the room's lobby), the lobby's map and the room's fields by map.
    public readonly record struct RunningRoom<T>(int RoomId, bool Member, int LobbyMapId, T Lobby, IReadOnlyDictionary<int, T> Fields);

    // The field a character logging in on its saved map goes back into: the lobby or room field of that map in a
    // running room the character entered, the newest room first. null when none: the map is entered as before.
    // Without this a relog in a room (the client closed in Zakum's field 02000426) made a new open field of the map,
    // with no room clock (RoomTimer), no RoomStageDungeon and no mission list.
    public static T? RejoinedField<T>(IEnumerable<RunningRoom<T>> rooms, int mapId) where T : class {
        foreach (RunningRoom<T> room in rooms.Where(room => room.Member).OrderByDescending(room => room.RoomId)) {
            if (room.LobbyMapId == mapId) {
                return room.Lobby;
            }
            if (room.Fields.TryGetValue(mapId, out T? field)) {
                return field;
            }
        }
        return null;
    }

    // A dungeon arrival whose room is gone when the character gets there is entered as a plain arrival in the
    // return field: the client is already on its loading screen and an error there locks it out.
    // Whether an arrival whose field cannot be made goes to the return field, then the default one: a plain entry,
    // and a rank duel arrival (its match field can be gone by then).
    public static bool TakesFallback(MigrationType type) {
        return type is MigrationType.Normal or MigrationType.PvpMatch;
    }

    public static bool ArrivesInReturnField(MigrationType type, bool roomRuns) {
        return type is MigrationType.Dungeon or MigrationType.PvpMatch && !roomRuns;
    }

    // Whether a room asked for by id that does not run is made new: not on a rank duel map, whose rooms are made
    // only for a match, nor on the OX quiz stadium, whose rooms are made only for a home's event.
    public static bool MakesMissingRoom(int mapId, IReadOnlyCollection<int> rankDuelMaps) {
        return !rankDuelMaps.Contains(mapId) && mapId != UgcOxRules.StadiumMapId;
    }

    // A login on the OX quiz stadium (the character logged out in an event): its room is gone or not its own, so
    // the character goes to its return field, as on a rank duel map.
    public static bool UgcOxStadiumWithoutEvent(int mapId) {
        return mapId == UgcOxRules.StadiumMapId;
    }

    // A login (or a channel change) on the design lab's map: a lab room is entered only by its owner's /designlab
    // (GameSession.EnterDesignLab), so the character goes to its return field, the field it opened the lab from.
    public static bool DesignLabLogin(int mapId) {
        return mapId == DesignLabRules.MapId;
    }

    // A rank duel map entered without a match room (a login on the map saved when the character logged out in
    // its match): the character goes to its return field.
    public static bool RankDuelMapWithoutMatch(int mapId, IReadOnlyCollection<int> rankDuelMaps) {
        return rankDuelMaps.Contains(mapId);
    }

    // A login on a map of a dungeon room (one of its fields or its lobby) whose room no longer runs: after a Game or
    // World restart no room runs, and a character that logged out in Demon Tree's field 02000207 came back into a
    // plain field of it, where the room's portal does nothing and Leave the Dungeon (the client's system menu shows
    // it by the map type, s_room_exit_dungeon, and sends RequestMoveFieldMode3: the server's return field) reloaded
    // the same map, as that plain entry had saved the map's own enterReturnId (02000207) as the return field. The
    // client enters such a map through its room: the hall portals that lead to one (63000054's to 02000207) are
    // type 8, whose action is s_action_portal_DungeonLobby and whose id is the room (portal.cpp:336, 366-379); the
    // server still moves a type 8 portal as a plain one (FORK.md). So a plain arrival there (a login, a channel
    // change, a GM warp) goes to the return field.
    public static bool DungeonRoomMapWithoutRoom(int mapId, IReadOnlySet<int> roomMaps) {
        return roomMaps.Contains(mapId);
    }

    // The field of that login: the saved return field when the client can enter it as a plain field (a known map
    // the played client has and the player may enter, not itself a room map: the plain entry above could have saved
    // one), else the default.
    public static int DungeonLoginReturnField(int returnMapId, IReadOnlySet<int> roomMaps, int defaultMapId, Func<int, bool> usable) {
        return returnMapId != 0 && !roomMaps.Contains(returnMapId) && usable(returnMapId) ? returnMapId : defaultMapId;
    }

    // The field a character arrives in when the one it was saved on (or sent to from another channel) is a
    // map the played client does not have: the first of the return field and the default return field that
    // the client has. The client is on its loading screen and hangs on a map it cannot load, so it must not
    // be sent there. 0 when neither can be used; the arrival then fails.
    public static int ArrivalMap(int mapId, bool notInPlayedClient, int returnMapId, int defaultMapId, Func<int, bool> usable) {
        if (!notInPlayedClient) {
            return mapId;
        }
        foreach (int fallbackId in Fallbacks(mapId, returnMapId, defaultMapId)) {
            if (usable(fallbackId)) {
                return fallbackId;
            }
        }
        return 0;
    }

    // The chat line for a refused entry to a map the played client does not have.
    public static string NotInPlayedClientNotice(int mapId, string? name) {
        return string.IsNullOrEmpty(name)
            ? $"Map {mapId} is not in this client version. Entry refused."
            : $"Map {name} ({mapId}) is not in this client version. Entry refused.";
    }

    // The exp a field pays on entry: only on the first visit, and only when the map has an explore type
    // (1 pays the common map exp, any other positive type the hidden map exp). Null when it pays none.
    public static ExpType? ExploreExp(bool firstVisit, int exploreType) {
        if (!firstVisit || exploreType <= 0) {
            return null;
        }
        return exploreType == 1 ? ExpType.mapCommon : ExpType.mapHidden;
    }

    // The name for log lines of a session; empty before the character is loaded (an arrival with a bad token).
    // A map entered with an owner id that has one room per owner instead of one room for everyone: the
    // map of a guild event, which each guild plays in its own room, and a guild house map, which is the
    // house of one guild, and a wedding hall map, where the owner is the marriage whose ceremony it holds. Homes
    // have their own path and a given room id names the room itself.
    public static bool HasOwnerRoom(InstanceType type, long ownerId, int roomId) {
        return ownerId != 0 && roomId == 0 && type is InstanceType.GuildEvent or InstanceType.GuildHouse or InstanceType.WeddingHall;
    }

    // An instance field entered without an owner or a room is a new field for each entry: a solo field (such as
    // the arcade fields 51000001-51000006, instancefield Type 1) and every other type except homes (ugcMap), the
    // dungeon lobby and the channel-scaled fields, which have their own paths.
    public static bool NewFieldPerEntry(InstanceType type, long ownerId, int roomId) {
        return ownerId == 0 && roomId == 0 && type is not (InstanceType.ugcMap or InstanceType.DungeonLobby or InstanceType.channelScale)
               && !HasOwnerRoom(type, ownerId, roomId);
    }

    public static string LogName(string? characterName) {
        return characterName ?? string.Empty;
    }

    // A portal into a map with a requireQuest (02000424 and 02000425) takes only a player whose quest is rewarded
    // (state completed). The client checks this in PortalAction before it sends the move and shows
    // s_quest_error_field_enter_limit instead (actionkeyobject.cpp:1117-1121, IsQuestRewarded), for every portal type
    // its UsePortal sends that way: not the dungeon room portals 8, 9, 12 and 14, the leave portal 13 (no target),
    // the OX stadium portal 16 or type 17 (actionkeyobject.cpp:1044-1071), and not a portal with no target map.
    public static bool PortalQuestAllowed(PortalType type, int targetMapId, int requireQuest, Func<int, bool> rewarded) {
        if (targetMapId == 0 || requireQuest == 0 || (byte) type is 8 or 9 or 12 or 13 or 14 or 16 or 17) {
            return true;
        }
        return rewarded(requireQuest);
    }

    // A field with enterAdminLevel above 0 can be entered, or picked as a taxi destination, by a GM account only.
    public static bool AdminFieldAllowed(int enterAdminLevel, bool gm) {
        return enterAdminLevel <= 0 || gm;
    }
}
