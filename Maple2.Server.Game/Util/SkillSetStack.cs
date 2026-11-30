namespace Maple2.Server.Game.Util;

// The skill sets a player's client holds, as CSkillSystem keeps them (client/ms2/skillslot.cpp:2582-2626): a set is
// added at the end of the list (AddSkillSet) when the client gets an additional effect whose level has a skillSetID
// (AdditionalCliList::Add, additionalcli_2.cpp:208-215), gets on a ridee with one (MyPC::vfunc_120, mypc.cpp:3299-3306)
// or is given one by Hide and Seek (mode 5, scenestategame.cpp:5303-5311); the first entry of the id is taken out
// again on the effect's removal, the ride-off or mode 6 (RemoveSkillSet). The current set is the last one left in the
// list (m_spSkillSet), and only that one gives skills (JobSystemCli::vfunc_1 and vfunc_2, jobsystemcli.cpp:58-121).
public sealed class SkillSetStack {
    private readonly object mutex = new();
    private readonly List<int> held = [];

    public void Add(int setId) {
        if (setId == 0) {
            return;
        }
        lock (mutex) {
            held.Add(setId);
        }
    }

    public void Remove(int setId) {
        if (setId == 0) {
            return;
        }
        lock (mutex) {
            held.Remove(setId);
        }
    }

    // The current set, 0 for none.
    public int Current {
        get {
            lock (mutex) {
                return held.Count > 0 ? held[^1] : 0;
            }
        }
    }
}
