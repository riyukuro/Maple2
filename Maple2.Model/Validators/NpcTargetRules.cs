namespace Maple2.Model.Validators;

// A monster's target. A monster fights the living: when its target dies it lets go of it (it stops casting at it
// and, with nobody else to fight, goes back to its patrol), and it does not pick a dead actor as a new target. The
// player is a target again after the revive.
public static class NpcTargetRules {
    public static bool CanTarget(bool targetIsDead, bool invisibleFromNpc) => !targetIsDead && !invisibleFromNpc;

    // Whether an npc fights another npc of the other side (a monster, friendly 0, against a friendly npc, or the
    // other way round). Npcs carry an attack group and a defense group (npcdata npcAttackGroup, npcDefenseGroup;
    // the client only reads them, the fight is the server's). Chosen here: the groups are bit sets and an npc hits
    // one whose defense group shares a bit with its attack group. The data fits this: monsters are 1/2 and battle
    // npcs 2/1, so they fight each other, while the npcs of 2/4 (a cannon, a guarded object) are not hit by
    // monsters and the monsters of 4/2 or 4/1 only hit those. A talk npc (friendly 2) is never a monster's target.
    public static bool FightsNpc(int attackerFriendly, int attackGroup, int targetFriendly, int defenseGroup) {
        bool otherSide = attackerFriendly == 0 ? targetFriendly == 1 : targetFriendly == 0;
        return otherSide && (attackGroup & defenseGroup) != 0;
    }

    // A script marker: an npc of the Dummy model (nothing is drawn) whose bar the client does not show either
    // (npc propertyTags big_hp_bar, always_display_hp_bar). Scripts spawn it to wait on (a wave runs until a
    // marker of 22 health is destroyed), so a monster that hit it would end the script early; a monster does not
    // fight it. A Dummy with a bar is an object to guard, which monsters do hit. Chosen here, the fight between
    // npcs being the server's.
    public static bool IsScriptMarker(string model, bool showsHpBar) => model == "Dummy" && !showsHpBar;

    // The health change an npc takes: an npc tagged no_die (npc propertyTags) is not brought below 1 health by damage,
    // so a story ally a script waits on stays on the field however long monsters hit it. The client has no rule
    // of its own for the tag (the fight between npcs is the server's); chosen here: its health is held at 1.
    // The same holds for any holder of an enabled buff with deathResistanceHP (BuffManager.DeathResistance).
    public static long HealthChange(long current, long change, bool noDie) {
        if (!noDie || change >= 0) {
            return change;
        }
        return Math.Max(change, Math.Min(0, 1 - current));
    }

    // A mob whose battle ended and that starts its walk home is healed to full (FieldNpc.RestoreHealthForReturn): not a
    // dead one, not a linked member (its health is the link's), not one already at full health or with none left, and
    // not one with a dealer of its damage still near it (dealerNear: the fight goes on, only the target was lost).
    public static bool HealsOnReturn(bool dead, bool linked, long current, long total, bool dealerNear) =>
        !dead && !linked && !dealerNear && current > 0 && current < total;

    // The health a leash heal brings a mob back to: its full health, or for a summon that took over its summoner's
    // health (summonedHealth) that health, never above the full health.
    public static long ReturnHealth(long total, long? summonedHealth) => summonedHealth is { } summoned ? Math.Min(summoned, total) : total;

    // The floor health of a MinimumHp node: percent of the full health, rounded down (no float rounding of a large
    // total); none for a bare node.
    public static long MinimumHealth(float percent, long total) {
        if (percent <= 0 || total <= 0) {
            return 0;
        }
        return (long) Math.Floor(percent * (double) total / 100);
    }

    // The health change an npc takes under an AI MinimumHp floor (minimumHealth, 0 for none): damage stops at the
    // floor and does not go past it, however strong the hit. KR AI_Archeon.xml comments its <MinimumHp hpPercent="84" />
    // as health that does not fall below 84% whatever the attack; a phase's own hpLess condition then runs with the
    // health on the floor, and a bare <MinimumHp /> (hpPercent 0) lifts it for the next phase. Health already at or
    // under the floor takes no damage.
    public static long FloorChange(long current, long change, long minimumHealth) {
        if (minimumHealth <= 0 || change >= 0) {
            return change;
        }
        return Math.Max(change, Math.Min(0, minimumHealth - current));
    }

    // An AI node with isKeepBattle keeps the npc in battle, and its target, when the target is only out of sight
    // or the npc may not battle. A target that is gone (dead or off the field) is let go of always.
    public static bool LosesTarget(bool targetGone, bool outOfSightOrNoBattle, bool keepBattle) {
        return targetGone || (outOfSightOrNoBattle && !keepBattle);
    }

    // A friendly npc (friendly 1 or 2) that a script walks along a path (trigger MoveNpc) keeps to the path until
    // it ends: it takes no monster as a new target and lets go of one it has. Scripts wait on its arrival (a box's
    // npc_detected: in the KR data 29 maps move a friendly npc where monsters spawn, 13 of them wait on its arrival), which a fight off the path would hold back or, for an ally that
    // dies, never let come. The client walks the npc where the server's control packets put it; the fight between
    // npcs is the server's, so this is chosen here. A monster on a script's path still fights, and a path the npc
    // spawns with (its own patrol) does not hold it.
    public static bool HoldsScriptPath(int ownFriendly, bool onScriptPath) => ownFriendly != 0 && onScriptPath;

    // A target node of type rankAssociate picks the dealer at its rank by the damage dealt to the npc. KR
    // AI_ZakumBrown.xml (CurseZakumArms, run by the body itself) comments rank="1" as the player who dealt the body
    // the most damage and rank="2" as the second; AI_Primadonna.xml uses rank 1 six times. The server keeps the
    // total each caster dealt (no rate over time), so the rank is by that total. dealers: the ones that can still be
    // targeted. Equal totals go to the lower object id, so the pick is stable. 0: nobody holds that rank.
    public static int RankedDealer(IEnumerable<(int ObjectId, long Damage)> dealers, int rank) {
        return dealers.Where(dealer => dealer.Damage > 0)
            .OrderByDescending(dealer => dealer.Damage)
            .ThenBy(dealer => dealer.ObjectId)
            .Skip(Math.Max(rank, 1) - 1)
            .Select(dealer => dealer.ObjectId)
            .FirstOrDefault();
    }

    // A walk to or from an actor is over once that actor is no longer the npc's battle target.
    public static bool ChaseEnds(int chasedObjectId, int targetObjectId) => chasedObjectId != targetObjectId;
}
