using Maple2.Model.Enum;

namespace Maple2.Server.Game.Util;

// An npc's attack on its friends (applyTarget 2: the Shadow Altar junior's heal 50100080 thrown at its boss). The npc's
// cast targets are its battle target, a hostile player; KMS2 aims such an attack at the friend its range takes instead:
// the target record names the boss and its shot lands on the boss (record uid 5 with the boss's id, the damage line at the
// boss), though the attack's arrow has no overlap. A hostile attack's record names its target only with overlap.
public static class NpcFriendlyAim {
    public static bool OnFriends(ApplyTargetType applyTarget) => applyTarget == ApplyTargetType.Friendly;

    // A friendly record names its target only for an arrow that needs one: the client's casts give an arrow with
    // nonTarget 1 one record without a target (StateSkill::PickAttackTargets, stateskill.cpp:2571 and 2642, through
    // SkillArrow::IsNonTargetOne), so such a shot (KR 60300006, 35003503: piercing waves) flies its whole path.
    public static bool NamesTarget(bool overlap, bool onFriends, SkillTargetType nonTarget) =>
        overlap || (onFriends && nonTarget != SkillTargetType.Owner);

    // The friends an attack on friends is aimed at: those its range takes, but never the caster itself, which an
    // includeCaster range puts first or last (KR 40199011, 70000137); its own spot gives a shot no aim. The list is
    // copied only when it holds the caster.
    public static List<T> Aims<T>(List<T> taken, T caster) where T : class {
        int index = taken.IndexOf(caster);
        if (index < 0) {
            return taken;
        }
        var aims = new List<T>(taken);
        aims.RemoveAt(index);
        return aims;
    }
}
