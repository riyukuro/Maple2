using System.Numerics;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util.Sync;

namespace Maple2.Server.Game.Trigger;

// The hall triggers (wedding hall maps, instance type WeddingHall). The state they drive is Field.Wedding, set
// when the room is entered through Wedding 0x1a; in a room without one (a GM who warped in) every condition is
// false and every action does nothing.
public partial class TriggerContext {
    // The hall scripts call it when the couple did not come in time (the 12 KR hall wait scripts, between the
    // closing notice and moving everyone out) and note it as the declaration that the wedding fell through. The
    // ceremony takes the client's hall state weddingBroken (2): no vow completes in the room after it. The hall
    // reservation ends as it does at its expiry: the row is deleted, so its tickets open no room any more, and each
    // of the couple drops the hall (Wedding hall update); the couple stays engaged and may reserve again. Once per
    // ceremony; never after the vow; a room without a ceremony does nothing.
    public void WeddingBroken() {
        WeddingCeremony? ceremony = Field.Wedding;
        if (ceremony == null || !ceremony.TryBreak(out WeddingAgreeType[] cancelled)) {
            return;
        }
        logger.Information("[WeddingBroken] marriage:{MarriageId}, couple:{Partner1},{Partner2}, map:{MapId}, room:{RoomId}",
            ceremony.MarriageId, ceremony.Couple[0], ceremony.Couple[1], Field.MapId, Field.RoomId);

        // A question still open (the start-of-ceremony box) is closed on the couple's clients (Wedding 0x1f), as the
        // scripts' own WeddingMutualCancel does; an answer sent after it finds nothing asked.
        foreach (WeddingAgreeType agreeType in cancelled) {
            foreach (long characterId in ceremony.Couple.Distinct()) {
                if (Field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                    player.Session.Send(WeddingPacket.MutualCancel(agreeType));
                }
            }
        }

        // The hall is over: the couple's and the guests' tickets for it go from the clients in the room (Wedding 25),
        // whether or not the reservation row is still stored. Guests outside the room drop theirs on their next ticket
        // check, as do the couple's players who are not in the room.
        foreach (FieldPlayer player in Field.Players.Values.ToList()) {
            player.Session.Marriage.TakeBackTicket(ceremony.MarriageId);
        }

        using (GameStorage.Request db = Field.GameStorage.Context()) {
            WeddingHall? hall = db.GetWeddingHall(marriageId: ceremony.MarriageId);
            if (hall == null) {
                return;
            }
            if (!db.DeleteWeddingHall(hall.Id)) {
                logger.Error("Wedding broken: hall {HallId} of marriage {MarriageId} could not be deleted", hall.Id, ceremony.MarriageId);
                return;
            }
        }

        foreach (long characterId in ceremony.Couple.Distinct()) {
            if (Field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                player.Session.Marriage.RemoveWeddingHall();
                continue;
            }
            try {
                (Field.FieldFactory?.World ?? Field.Players.Values.Select(p => p.Session.World).FirstOrDefault())?.Marriage(new MarriageRequest {
                    ReceiverId = characterId,
                    RemoveWeddingHall = new MarriageRequest.Types.RemoveWeddingHall(),
                });
            } catch { /* not online */ }
        }
    }

    // Moves the players of one role to a random portal of the list, in this hall (the hall scripts' own note on
    // the action; a move to another map is left without effect). Guest: the players in the box who are not the
    // couple. Groom and Bride: that one of the couple, when in the box. The groom is the one who reserved the
    // hall (WeddingCeremony.GroomId), as in the invitation mail.
    public void WeddingMoveUser(string type, int mapId, int[] portalIds, int boxId) {
        DebugLog("[WeddingMoveUser] type:{Type}, mapId:{MapId}, boxId:{BoxId}", type, mapId, boxId);
        WeddingCeremony? ceremony = Field.Wedding;
        if (ceremony == null || portalIds.Length == 0 || (mapId != 0 && mapId != Field.MapId)) {
            return;
        }

        IEnumerable<FieldPlayer> players = type == WeddingGuest
            ? WeddingGuests(PlayersInBox(boxId), ceremony, player => player.Session.CharacterId)
            : WeddingRole(PlayersInBox(boxId), ceremony, type, player => player.Session.CharacterId);
        foreach (FieldPlayer player in players.ToList()) {
            if (Field.TryGetPortal(portalIds[Random.Shared.Next(portalIds.Length)], out FieldPortal? portal)) {
                player.MoveToPortal(portal);
            }
        }
    }

    public const string WeddingGuest = "Guest";

    public static IEnumerable<T> WeddingGuests<T>(IEnumerable<T> players, WeddingCeremony ceremony, Func<T, long> characterId) =>
        players.Where(player => !ceremony.IsCouple(characterId(player)));

    // The player of a role (Groom or Bride) among players: none for another type or an unknown groom.
    public static IEnumerable<T> WeddingRole<T>(IEnumerable<T> players, WeddingCeremony ceremony, string type, Func<T, long> characterId) {
        long roleId = ceremony.RoleId(type);
        return players.Where(player => roleId != 0 && characterId(player) == roleId);
    }

    private FieldPlayer? WeddingRolePlayer(string type) {
        long roleId = Field.Wedding?.RoleId(type) ?? 0;
        return roleId != 0 && Field.TryGetPlayerById(roleId, out FieldPlayer? player) ? player : null;
    }

    // Asks the couple a question: Wedding 0x1e to each of the two in the room. The answers arrive as Wedding
    // 0x1e from the client and WeddingMutualAgreeResult reads them.
    public void WeddingMutualAgree(string type) {
        WeddingCeremony? ceremony = Field.Wedding;
        WeddingAgreeType agreeType = WeddingCeremony.ParseAgreeType(type);
        if (ceremony == null || !ceremony.Ask(agreeType)) {
            return;
        }

        foreach (long characterId in ceremony.Couple) {
            if (Field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                player.Session.Send(WeddingPacket.MutualAgree(agreeType, player.Session.Marriage.Partner.Name));
            }
        }
    }

    // Withdraws a question: Wedding 0x1f closes the client's box.
    public void WeddingMutualCancel(string type) {
        WeddingCeremony? ceremony = Field.Wedding;
        WeddingAgreeType agreeType = WeddingCeremony.ParseAgreeType(type);
        if (ceremony == null || !ceremony.Cancel(agreeType)) {
            return;
        }

        foreach (long characterId in ceremony.Couple) {
            if (Field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                player.Session.Send(WeddingPacket.MutualCancel(agreeType));
            }
        }
    }

    // The groom or the bride plays a weddingemotion row (Wedding 0x27). The client puts its own player in the
    // emotion state and sends that to the others, so only the one of the role gets it.
    public void WeddingSetUserEmotion(string type, int id) {
        DebugLog("[WeddingSetUserEmotion] type:{Type}, id:{Id}", type, id);
        WeddingRolePlayer(type)?.Session.Send(WeddingPacket.Emotion(id));
    }

    // The groom or the bride looks at the other role's player (trigger Ui 0xb on the client's own player).
    public void WeddingSetUserLookAt(string type, string lookAtType, bool immediate) {
        DebugLog("[WeddingSetUserLookAt] type:{Type}, lookAtType:{LookAtType}", type, lookAtType);
        FieldPlayer? player = WeddingRolePlayer(type);
        FieldPlayer? target = WeddingRolePlayer(lookAtType);
        if (player == null || target == null || player == target) {
            return;
        }

        player.Session.Send(TriggerPacket.UiLookAt(target.Position, immediate));
    }

    // The groom or the bride turns to rotation (trigger Ui 10 on the client's own player).
    public void WeddingSetUserRotation(string type, Vector3 rotation, bool immediate) {
        DebugLog("[WeddingSetUserRotation] type:{Type}, rotation:{Rotation}", type, rotation);
        WeddingRolePlayer(type)?.Session.Send(TriggerPacket.UiPlayerRotation(rotation, immediate));
    }

    // The groom or the bride walks the patrol path, the way MoveUserPath moves a player. patrolIndex is the
    // hall scripts' index of the path (1 groom, 2 bride) and names nothing more.
    public void WeddingUserToPatrol(string patrolName, string type, int patrolIndex) {
        DebugLog("[WeddingUserToPatrol] patrol:{Patrol}, type:{Type}", patrolName, type);
        long roleId = Field.Wedding?.RoleId(type) ?? 0;
        if (roleId == 0) {
            return;
        }

        Field.MovePlayerAlongPath(patrolName, player => player.Session.CharacterId == roleId);
    }

    // The vow is done: the engaged couple is married from now. Runs once per ceremony and only with both of the
    // couple in the room, which is the state the trigger reaches it in.
    public void WeddingVowComplete() {
        WeddingCeremony? ceremony = Field.Wedding;
        if (ceremony == null || !ceremony.CoupleInField(true, id => Field.TryGetPlayerById(id, out _)) || !ceremony.TryComplete()) {
            return;
        }

        // The marriage and the couple's gift mails are stored in one transaction. Before, the mails were created after
        // the marriage was stored: a crash in between kept the marriage and lost the gifts, which no vow gives again.
        DateTime now = DateTime.Now;
        var mails = new List<(long CharacterId, long MailId)>();
        using (GameStorage.Request db = Field.GameStorage.Context()) {
            // Any exception before or at the commit ends here too, so the ceremony is never left completed with
            // nothing stored (the vow could not be made again).
            bool stored = false;
            try {
                db.BeginTransaction();
                stored = db.SetMarried(ceremony.MarriageId, now);
                if (!stored) {
                    logger.Error("Wedding vow complete: marriage {MarriageId} could not be stored as married", ceremony.MarriageId);
                }
                // The wedding's line of the exp log (s_wedding_dialog_exp_8, "wedding"), one for the couple: the
                // marriageRegister row's exp (KR 100), stored with the marriage or not at all.
                if (stored && Field.TableMetadata.WeddingTable.Rewards.TryGetValue(MarriageExpType.marriageRegister, out WeddingReward? register)
                    && register.Amount > 0) {
                    stored = db.AddMarriageExp(ceremony.MarriageId, 0, (_, _) => MarriageExpType.Wedding, register.Amount, register.Limit, now);
                    if (!stored) {
                        logger.Error("Wedding vow complete: marriage {MarriageId} wedding exp could not be stored", ceremony.MarriageId);
                    }
                }
                foreach (long characterId in ceremony.Couple) {
                    if (!stored || !Field.TryGetPlayerById(characterId, out _)) {
                        continue;
                    }
                    Mail? mail = StoreCompleteGifts(db, ceremony, characterId);
                    if (mail == null) {
                        stored = false;
                        break;
                    }
                    mails.Add((characterId, mail.Id));
                }
                if (stored) {
                    stored = db.Commit();
                }
            } catch (Exception ex) {
                logger.Error(ex, "Wedding vow complete: marriage {MarriageId} and its gift mails not stored", ceremony.MarriageId);
                stored = false;
            }
            if (!stored) {
                try {
                    db.Rollback();
                } catch (Exception ex) {
                    logger.Error(ex, "Wedding vow complete: marriage {MarriageId} rollback failed", ceremony.MarriageId);
                }
                ceremony.Uncomplete();
                return;
            }
        }

        long marriageTime = now.ToEpochSeconds();
        foreach (long characterId in ceremony.Couple) {
            if (Field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                player.Session.Marriage.SetMarried(marriageTime);
            }
        }

        foreach ((long characterId, long mailId) in mails) {
            if (!Field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                continue;
            }
            try {
                player.Session.World.NotifyMail(characterId, mailId);
            } catch { /* ignored */ }
        }
        // "Complete {0} weddings" (23100428) counts the couple, "Attend {0} weddings as a guest" (23100446) every
        // other player in the room at the vow.
        foreach (FieldPlayer player in Field.Players.Values) {
            player.Session.ConditionUpdate(ceremony.VowCondition(player.Session.CharacterId));
        }
        // The hall was held: its ticket is taken back from the guests in the room (Wedding 25).
        foreach (FieldPlayer player in Field.Players.Values) {
            player.Session.Marriage.TakeBackTicket(ceremony.MarriageId);
        }
    }

    // System mail 40000010 ("Wedding is complete", the gifts of the hall attached), one to each of the couple.
    private const int MailWeddingComplete = 40000010;

    // The mail and its items on db, in the vow's transaction; null when a write failed. The mail is created empty and
    // the items added one by one, since a mail created with items opens a transaction of its own.
    private Mail? StoreCompleteGifts(GameStorage.Request db, WeddingCeremony ceremony, long characterId) {
        Mail? mail = db.CreateMail(new Mail {
            ReceiverId = characterId,
            SenderId = characterId,
            Type = MailType.System,
            Content = MailWeddingComplete.ToString(),
        });
        if (mail == null) {
            logger.Error("Wedding vow complete: gift mail for {CharacterId} could not be stored", characterId);
            return null;
        }

        foreach (WeddingPackage.HallData.Item gift in ceremony.Gifts) {
            Item? item = Field.ItemDrop.CreateItem(gift.ItemId, gift.Rarity, gift.Amount);
            if (item == null) {
                logger.Error("Wedding vow complete: gift {ItemId} for {CharacterId} has no item data", gift.ItemId, characterId);
                continue;
            }
            item = db.CreateItem(mail.Id, item);
            if (item == null) {
                logger.Error("Wedding vow complete: gift {ItemId} for {CharacterId} could not be stored", gift.ItemId, characterId);
                return null;
            }
            mail.Items.Add(item);
        }
        return mail;
    }

    #region Conditions
    // The hall triggers only test entry type GroomBride: with isInField both of the couple are in the room,
    // without it one of them is missing.
    public bool WeddingEntryInField(string entryType, bool isInField) {
        WeddingCeremony? ceremony = Field.Wedding;
        if (ceremony == null || entryType != WeddingCeremony.EntryGroomBride) {
            return false;
        }

        return ceremony.CoupleInField(isInField, id => Field.TryGetPlayerById(id, out _));
    }

    // The hall triggers test weddingComplete (success 0: it has not happened); weddingBroken is answered the same way.
    public bool WeddingHallState(string state, bool success) {
        WeddingCeremony? ceremony = Field.Wedding;
        if (ceremony == null) {
            return false;
        }

        return state switch {
            WeddingCeremony.StateComplete => ceremony.Complete == success,
            WeddingCeremony.StateBroken => ceremony.Broken == success,
            _ => false,
        };
    }

    public bool WeddingMutualAgreeResult(string type, bool success) {
        WeddingCeremony? ceremony = Field.Wedding;
        return ceremony != null && ceremony.AgreeResult(WeddingCeremony.ParseAgreeType(type), success);
    }
    #endregion
}
