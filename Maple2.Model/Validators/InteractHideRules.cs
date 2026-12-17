using System;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// When a used interact object hides. KMS2 hides an object its hideTime after each use, also one with no reactCount
// (uses without limit): Tria Battlefield's three objects 10001074-10001076 (hideTime 10, resetTime 60000000) go to
// state 0 at the use and to state 2 0.1-0.3 s later, and tria_seige waits on their state 2 before the siege goes on;
// the ladders of 02000290 (10000429, hideTime 1000) hide 1.2 s after the use. An object with no hide time stays in
// state 0 until its reset time, as before.
public static class InteractHideRules {
    // The wait from the use to the hide, 0 for none. At least one trigger tick: a trigger tests its conditions every
    // NextStateTriggerDefaultTick, and 52010038's scoredummy counts each use of its heal objects 10001258-10001265
    // (hideTime 1) by their state 0, which KMS2 shows for 0.1-0.2 s before the hide.
    public static long HideWait(int hideTime) {
        return hideTime > 0 ? Math.Max(hideTime, Constant.NextStateTriggerDefaultTick) : 0;
    }
}
