using System.Collections.Concurrent;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Field.DesignLab;

// Who besides its owner may be in a design lab room (our design, not retail; DesignLabRules.Guest): a member of the
// owner's party while the owner is inside, and not one kicked from the room this run. A member comes in with
// /designlab join (GameSession.JoinDesignLab; the map forbids a party recall, and the client has no lab entry of its
// own). Each room tick sends out every guest the rule no longer admits: one who left the party or was kicked from it,
// all of them when the owner leaves the party, disbands it or leaves the room. A kick (the owner's /designlab kick, or
// the party's kick while the owner is in the room) lasts until the room's next Start.
// Admission is read from any thread (the joiner's move); the tick runs on the room's field thread.
public sealed class DesignLabGuests {
    // A guest sent out who is still inside this long after (its move did not go) is sent again.
    public const long ResendMs = 5000;

    private readonly FieldManager field;
    private readonly ConcurrentDictionary<long, byte> kicked = new();
    // Field thread: the object ids of guests sent out, and when.
    private readonly Dictionary<int, long> sentAway = new();

    public DesignLabGuests(FieldManager field) {
        this.field = field;
    }

    // How a guest leaves (tests replace it): a line saying why, then back to the field and spot it joined from.
    public Action<FieldPlayer, DesignLabRules.GuestRefusal> SendAway { get; set; } = Away;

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
            DesignLabRules.GuestRefusal refusal = Admission(player.Session.CharacterId);
            if (refusal == DesignLabRules.GuestRefusal.None) {
                sentAway.Remove(player.ObjectId);
                continue;
            }
            if (sentAway.TryGetValue(player.ObjectId, out long sent) && now - sent < ResendMs) {
                continue;
            }
            sentAway[player.ObjectId] = now;
            SendAway(player, refusal);
        }
        foreach (int objectId in sentAway.Keys.Where(objectId => !field.Players.ContainsKey(objectId)).ToList()) {
            sentAway.Remove(objectId);
        }
    }

    private static void Away(FieldPlayer player, DesignLabRules.GuestRefusal refusal) {
        player.Session.Send(NoticePacket.Message(DesignLabRules.GuestMessage(refusal, inside: true)));
        player.Session.ReturnField();
    }
}
