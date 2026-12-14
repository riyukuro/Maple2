using Maple2.Model.Enum;

namespace Maple2.Server.Game.Util;

// An npc's attack on its friends (applyTarget 2: the Shadow Altar junior's heal 50100080 thrown at its boss). The npc's
// cast targets are its battle target, a hostile player; KMS2 aims such an attack at the friend its range takes instead:
// the target record names the boss and its shot lands on the boss (record uid 5 with the boss's id, the damage line at the
// boss), though the attack's arrow has no overlap. A hostile attack's record names its target only with overlap.
public static class NpcFriendlyAim {
    public static bool OnFriends(ApplyTargetType applyTarget) => applyTarget == ApplyTargetType.Friendly;

    public static bool NamesTarget(bool overlap, bool onFriends) => overlap || onFriends;
}
