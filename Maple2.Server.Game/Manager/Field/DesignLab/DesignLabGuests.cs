using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Field.DesignLab;

// Who besides its owner may be in a design lab room (our design, not retail; DesignLabRules.Guest): a member of the
// owner's party while the owner is inside, and not one kicked from the room this run. A member comes in with
// /designlab join (GameSession.JoinDesignLab; the map forbids a party recall, and the client has no lab entry of its
// own). Each room tick sends out every guest the rule no longer admits: one who left the party or was kicked from it,
// all of them when the owner leaves the party, disbands it or leaves the room. A kick (the owner's /designlab kick, or
// the owner's kick from the party window while in the room: PartyHandler.ApplyDesignLabKick) lasts until the room's
// next Start. A guest whose way out keeps failing is sent MaxResends times, then disconnected (a login on the lab's
// map lands on the return map).
// Admission is read from any thread (the joiner's move); the tick runs on the room's field thread.
public sealed class DesignLabGuests {
    // A guest sent out who is still inside this long after (its move did not go) is sent again.
    public const long ResendMs = 5000;
    // The most times a guest is sent out; one still inside after the last is disconnected.
    public const int MaxResends = 3;

    private readonly FieldManager field;
    private readonly ConcurrentDictionary<long, byte> kicked = new();
    // Field thread: the object ids of guests sent out, when last, and how many times.
    private readonly Dictionary<int, (long SentAt, int Attempts)> sentAway = new();

    public DesignLabGuests(FieldManager field) {
        this.field = field;
        SendAway = Away;
    }

    // How a guest leaves (tests replace it): a line saying why, then back to the field and spot it joined from.
    public Action<FieldPlayer, DesignLabRules.GuestRefusal> SendAway { get; set; }

    public DesignLabRules.GuestRefusal Admission(long characterId) {
        long ownerId = field.DesignLabOwner;
        if (ownerId == 0 || characterId == ownerId) {
            return DesignLabRules.GuestRefusal.None;
        }
        FieldPlayer? owner = field.Players.Values.FirstOrDefault(player => player.Session.CharacterId == ownerId);
        bool inParty = owner?.Session.Party?.Party?.Members.ContainsKey(characterId) ?? false;
        return DesignLabRules.Guest(kicked.ContainsKey(characterId), owner != null, inParty);
    }

    public bool IsKicked(long characterId) => kicked.ContainsKey(characterId);

    // The owner removes a guest (or a party member who is not inside yet): false for the owner or one kicked already.
    // The next tick sends the guest out.
    public bool Kick(long characterId) => characterId != field.DesignLabOwner && kicked.TryAdd(characterId, 0);

    // A new run (Start): the kicked may come back.
    public void NewRun() => kicked.Clear();

    public void Update() {
        long now = field.FieldTick;
        foreach (FieldPlayer player in field.Players.Values) {
            // One already on its way elsewhere (a move or a channel change not yet left) is not this room's to send.
            if (player.Session.Field != field) {
                sentAway.Remove(player.ObjectId);
                continue;
            }
            // Sent away, the map it goes to is being made.
            if (player.Session.WaitsForMap) {
                continue;
            }
            DesignLabRules.GuestRefusal refusal = Admission(player.Session.CharacterId);
            if (refusal == DesignLabRules.GuestRefusal.None) {
                sentAway.Remove(player.ObjectId);
                continue;
            }
            sentAway.TryGetValue(player.ObjectId, out (long SentAt, int Attempts) entry);
            if (entry.Attempts >= MaxResends || (entry.Attempts > 0 && now - entry.SentAt < ResendMs)) {
                continue;
            }
            int attempts = entry.Attempts + 1;
            sentAway[player.ObjectId] = (now, attempts);
            SendAway(player, refusal);
            if (attempts >= MaxResends && player.Session.Field == field && player.Session.State == SessionState.Connected) {
                player.Session.Disconnect();
            }
        }
        foreach (int objectId in sentAway.Keys.Where(objectId => !field.Players.ContainsKey(objectId)).ToList()) {
            sentAway.Remove(objectId);
        }
    }

    // Only a guest in the room and in the game (not mid channel change or disconnect). When the way back fails (its
    // field could not be made), the default return map instead.
    private void Away(FieldPlayer player, DesignLabRules.GuestRefusal refusal) {
        GameSession session = player.Session;
        if (session.Field != field || session.State != SessionState.Connected) {
            return;
        }
        session.Send(NoticePacket.Message(DesignLabRules.GuestMessage(refusal, inside: true)));
        session.ReturnField(refused: () => session.ChangeField(Constant.DefaultReturnMapId));
    }
}
