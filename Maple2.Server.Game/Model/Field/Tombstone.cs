using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Packets;
using Maple2.Tools;

namespace Maple2.Server.Game.Model;

public class Tombstone : IByteSerializable {
    public readonly FieldPlayer Owner;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => Owner.Session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public int ObjectId => Owner.ObjectId;
    private byte hitsRemaining;
    public byte HitsRemaining {
        get => hitsRemaining;
        set {
            if (hitsRemaining == 0) {
                return;
            }
            hitsRemaining = Math.Clamp(value, (byte) 0, TotalHitCount);

            Owner.Field.Broadcast(RevivalPacket.Tombstone(this));
        }
    }
    public byte TotalHitCount { get; }
    // 1 while the packet reports a hit by another player, 0 for the first packet and for a revive. With
    // nothing left and this at 1 the client plays the tombstone hit effect and, for its own player, the
    // event voice (PC::FUN_14165d300); KMS2 sends 0 when the player revives by the dialog.
    public int Hitter { get; private set; }
    // Set when the owner's pet revived the owner (Revival 3): the client then puts the owner's pet in its idle state with
    // sub state 0x11 and plays the pet's revive motion and sound (OnTombstone, scenestategame.cpp:9644).
    public bool ByPet { get; private set; }

    // Each hitter's hit window on this tombstone (window start tick, hits so far). Per tombstone: one area skill meets
    // several tombstones and the client sends a hit for each (worldservice_1.cpp:9322-9377), so they share no budget.
    private readonly Dictionary<int, (long WindowStart, int Hits)> hitterWindows = new();

    public Tombstone(FieldPlayer owner, int deathStreak) {
        Owner = owner;
        TotalHitCount = TombstoneRules.TotalHits(deathStreak, Constants.hitPerDeadCount, Constants.maxDeadCount);
        hitsRemaining = TotalHitCount;
    }

    // Counts a hit from the hitter in its window on this tombstone; false when the hitter is over the pace.
    public bool TakeHit(int hitterObjectId, long tick) {
        hitterWindows.TryGetValue(hitterObjectId, out (long WindowStart, int Hits) state);
        if (!TombstoneRules.TakeHit(tick, ref state.WindowStart, ref state.Hits)) {
            return false;
        }
        hitterWindows[hitterObjectId] = state;
        return true;
    }

    // One hit by another player.
    public void Hit() {
        Hitter = 1;
        ByPet = false;
        HitsRemaining = TombstoneRules.AfterHit(hitsRemaining);
    }

    // The owner's pet revives the owner: nothing left, no packet yet. The owner's revive sends its Revival packet, then
    // SendRevivedByPet the Tombstone packet (GMS2 sends them in this order).
    public void EmptyForPet() {
        hitsRemaining = 0;
    }

    // The Tombstone packet after a pet's revive: no hits left, no hitter, the pet flag.
    public void SendRevivedByPet() {
        Hitter = 0;
        ByPet = true;
        Owner.Field.Broadcast(RevivalPacket.Tombstone(this));
    }

    // The owner revived without the last hit: the packet carries no hitter.
    public void Clear() {
        Hitter = 0;
        ByPet = false;
        HitsRemaining = 0;
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(ObjectId);
        writer.WriteByte(HitsRemaining);
        writer.WriteByte(TotalHitCount);
        writer.WriteInt(Hitter);
        writer.WriteBool(ByPet);
    }
}
