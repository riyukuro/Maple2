namespace Maple2.Model.Game.Pvp;

// The PvP points (Pvp 0x64) of two fighters. A PC with a point takes it as its team (PC::vfunc_116), and the client's
// hit test for skill targets (basecollision.cpp @0x1409ff8d0) never hits a target of team 2 and lets an
// attacker of team 2 hit anyone; a PC without a point is team 1. So 1 and 2 are no points to give: the fighters are
// numbered from 101, as the free-for-all numbers its participants.
public static class PvpPoints {
    public const int First = 101;
    public const int Second = 102;

    // The team byte of Pvp 0x64: the client's own team of a PC (CPvPInfo::m_nTeam, 0 or 1) is the entry it takes
    // for the MODEPVP_DEAD and win/loss poses (statedead.cpp:118, statepvpwinlose.cpp:44), while the point above
    // says who is an enemy. Two sides: the first fighter 0, the second 1.
    public static byte DuelTeam(int point) => (byte) (point == Second ? 1 : 0);
}
