using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Tools.Collision;

namespace Maple2.Server.Game.Util;

// An npc's attack on its friends (applyTarget 2: the Shadow Altar junior's heal 50100080 thrown at its boss). The npc's
// cast targets are its battle target, a hostile player; KMS2 aims such an attack at the friend its range takes instead:
// the target record names the boss and its shot lands on the boss (record uid 5 with the boss's id, the damage line at the
// boss), though the attack's arrow has no overlap. Either way the record names its target by the arrow (NamesTarget).
public static class NpcFriendlyAim {
    public static bool OnFriends(ApplyTargetType applyTarget) => applyTarget == ApplyTargetType.Friendly;

    // The area an attack on friends takes them from: placed at the range offset turned to the facing and rotated as a
    // region's is, whatever its method type. The client drops both for its own arrow casts (SkillUtils.GetPrism), but it
    // never searches for an npc's, and KMS2 keeps the offset: the juniors' heal (method type 1, height 100 raised 350)
    // names the boss in all six records of a KMS2 run, in five of them past a junior that stood nearer to the caster.
    // Without the offset its range covers the juniors' feet and takes the nearest junior.
    public static Prism GetPrism(SkillMetadataAttack attack, in Vector3 position, float angle) =>
        attack.Range.GetPrism(position, angle, ApplyTargetType.None, placed: true);

    // The order the friends in that area are taken in, measured from the same placed and rotated frame, so a target
    // count below the friends it holds keeps those nearest to the area, not to the caster.
    public static TargetSort GetTargetSort(SkillMetadataAttack attack, in Vector3 position, float angle) =>
        attack.Range.GetTargetSort(attack.Direction ?? 3, position, angle);

    // A record names its target only for an arrow that needs one, hostile or friendly, with or without overlap: the
    // client's casts give an arrow with nonTarget 1 one record without a target (StateSkill::PickAttackTargets,
    // stateskill.cpp:2571 and 2642, through SkillArrow::IsNonTargetOne), so such a shot (KR 60300006, 35003503:
    // piercing waves) flies its whole path. KMS2 and GMS2 packets of npc casts agree: no record of the 935 nonTarget 1
    // arrow attacks in them names a target, overlap or not, and those of nonTarget 0 name theirs when the range takes
    // it, overlap or not (Pyrros Fard's fireball, KR 50100788, which the client then flies down at the target:
    // riyukuro/MS2Godot#231). The caster tests the range (SkillState.SkillCastAttack).
    public static bool NamesTarget(SkillTargetType nonTarget) => nonTarget != SkillTargetType.Owner;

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
