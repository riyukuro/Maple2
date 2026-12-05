using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Server.Game.Util;

/// <summary>
/// The summoned pet's item pick. The owner's client asks for the drop (RequestItemPickup with the pet as picker) in two
/// ways, both through WorldService::FUN_141bd1a50 (the nearest drop the pet's loot flags take, within the drop's range
/// of the pet as the client shows it, CDropItem::FUN_141190120):
/// - CPet::FUN_140b10400, every 100 ms while the pet's NpcControl flags carry the battle bit (2, the pet's emotion);
/// - StateSummonItemPick (state 0x32, statesummon.cpp:894), every frame while the pet's NpcControl state is 0x32.
/// The client never walks a pet to a drop itself: the server does. In KMS2 (an own pet, a mob kill)
/// the pet ran to the drop in state 0x32, stood on it with the flags at 2, the pickup came, and the flags went back to 0
/// (the pet to idle) 0.2 to 2 s later. Each summoned pet's first block has the flags at 0 (KMS2 107 pets, GMS2 72): a
/// bag pet never shows the battle bit but at a drop. A drop the client does not pick is left after <see cref="HoldMs"/>.
/// </summary>
public static class PetPickRules {
    // The client's fallback for PetPickDistance (constantsblocks 1050; KR 1050). The client never reads it: the server
    // looks this far from the pet for a drop to pick.
    public const float DefaultPickDistance = 1050f;
    // Server rule: how long the pet stands on a drop for the client's pickup (retail windows 0.2 to 2 s).
    public const long HoldMs = 2000;
    // Server rule: a drop the walk could not reach, or the client did not pick, is not tried again; the list is cleared
    // once it grows past this.
    public const int TriedCap = 64;

    // The drop kind of an item a player put down (0x3ed).
    private const short PlayerDropKind = 1005;

    /// <summary>
    /// FUN_14072fa70 (petsummonstate.cpp:79): whether the pet's loot flags take the item. <paramref name="type"/> is the
    /// item's property type. The special ids (EP and SP orbs and the like, FUN_14053f900) are always taken.
    /// </summary>
    public static bool Takes(PetLootConfig loot, int itemId, int type, int rarity) {
        if (itemId is 0x55d4a88 or 0x55d4a89 or 0x55d4a8a or 0x55d4a93) {
            return true;
        }
        switch (type) {
            case 0xb:
                return loot.Enabled;
            case 0xd or 0xe:
                return loot.Gemstone;
            case 4:
                if (itemId is 90000001 or 90000002 or 90000003) {
                    return loot.Mesos;
                }
                if (itemId is 0x55d4a84 or 0x55d4a8b or 0x55d4a8f or 0x55d4a90) {
                    return loot.Merets;
                }
                if (IsToken(itemId)) {
                    return loot.Currency;
                }
                return loot.Other;
            case 1:
                return loot.Equipment && loot.Rarity <= rarity;
            case 2:
                return loot.Consumable;
            default:
                return loot.Other;
        }
    }

    // FUN_14053f990: the currency ids the client counts as tokens.
    private static bool IsToken(int itemId) => itemId is 90000004 or 90000006 or 90000011 or 90000013 or 90000014
        or 90000015 or 90000016 or 90000017 or 90000018 or 90000020 or 90000022 or 90000023 or 90000024 or 90000025 or 90000027;

    /// <summary>
    /// Whether the owner's pet may take a drop at all (FUN_141bd1a50 and the server's pickup check): a drop for anyone or
    /// for the owner; an item a player put down (0x3ed) only while the "dropped" flag is on and not the owner's own.
    /// </summary>
    public static bool Eligible(long receiverId, long ownerCharacterId, short dropKind, bool fromOwner, bool otherDrops) {
        if (receiverId != 0 && receiverId != ownerCharacterId) {
            return false;
        }
        return dropKind != PlayerDropKind || otherDrops && !fromOwner;
    }

    /// <summary>
    /// The summoned pet's NpcControl flags: the battle bit while a battle pet fights, or while the pet stands on the drop
    /// it picks. An npc's flags are <see cref="NpcControlRules.Flags"/>.
    /// </summary>
    public static byte Flags(bool fighting, bool atDrop) => fighting || atDrop ? NpcControlRules.BattleFlag : (byte) 0;

    /// <summary>The state sent for a summoned pet: SummonItemPick while it walks to or stands on its drop, if it would
    /// show as idle or walking.</summary>
    public static ActorState WireState(ActorState wire, bool picking) =>
        picking && wire is ActorState.Idle or ActorState.Walk ? ActorState.SummonItemPick : wire;
}
