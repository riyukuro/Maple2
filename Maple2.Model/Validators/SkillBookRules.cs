using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Validators;

// RequestSkillBookTree: what the request may ask before any tab is changed.
public static class SkillBookRules {
    // A server limit; the client refuses an empty name and runs its own text check before it sends.
    public const int MaxNameLength = 64;

    // The client refuses only an empty name (uiskillbookautodistributedialog.cpp:1043); its text check
    // (CBanTextChecker::CheckAutoDistributeEntryName, commonstringtable.cpp:935) looks for banned words and has no
    // space rule, so a name of spaces only reaches the server and is taken.

    // Mode 2: i64 tab id, string name (uiskillbookautodistributedialog.cpp:1054).
    public static (long TabId, string Name) ReadRename(IByteReader packet) {
        long tabId = packet.ReadLong();
        string name = packet.ReadUnicodeString();
        return (tabId, name);
    }

    public static bool NameAllowed(string name) {
        return name.Length > 0 && name.Length <= MaxNameLength;
    }

    // The client runs its text check on the name before it sends (uiskillbookautodistributedialog.cpp:1045-1053).
    // A name that passed there and holds a word of the server's list is refused with a notice.
    public static bool NameBanned(string name, System.Func<string, bool> isBanned) {
        return NameAllowed(name) && isBanned(name);
    }

    // Mode 4 names the skill window by its UI id (uiskillbookautodistributedialog.cpp:1112-1114), another number in the
    // global client.
    public static readonly int DialogId = ClientVersion.IsGms2 ? 0x4F30 : 0x4F2D;

    // Mode 4: i32 UI id, bool "pay with a coupon" check box of the price box.
    public static (int DialogId, bool UseCoupon) ReadExpand(IByteReader packet) {
        int dialogId = packet.ReadInt();
        bool useCoupon = packet.ReadBool();
        return (dialogId, useCoupon);
    }

    public enum ExpandPayment {
        None,
        Coupon,
        Meret,
    }

    // The client ticks the coupon box and still sends when it has no coupon but can pay the price
    // (uiskillbookautodistributedialog.cpp:1091-1115): a coupon is used only when asked for and owned,
    // and the meret price is charged otherwise.
    public static ExpandPayment ExpandPaidBy(bool useCoupon, bool hasCoupon, long meret, long price) {
        if (useCoupon && hasCoupon) {
            return ExpandPayment.Coupon;
        }
        return price >= 0 && meret >= price ? ExpandPayment.Meret : ExpandPayment.None;
    }

    // Job 7, a skill book item's learn (JobSystemCli::SendRequest, jobsystemcli.cpp:169): i32 the job (the client's job
    // group, JobSystem::GetJobGroupID), i64 the item uid, i32 the item's skill, u16 its level.
    public static (int Job, long ItemUid, int SkillId, short Level) ReadLearn(IByteReader packet) {
        int job = packet.ReadInt();
        long itemUid = packet.ReadLong();
        int skillId = packet.ReadInt();
        short level = packet.ReadShort();
        return (job, itemUid, skillId, level);
    }

    // A skill book item: type 2, subtype 8, with a skill (the GMS2 client tests the subtype, @0x140343fa0).
    public const int BookType = 2;
    public const int BookSubType = 8;

    public enum LearnError {
        None,
        // No such item, not a skill book, or the request names another job, skill or level than the item and the
        // character (the client sends its own; JobSystem::vfunc_3, guess/jobsystem.cpp:224, drops another job).
        NoItem,
        Job,
        Level,
        Expired,
        // The item's other use requirements (gender, PC bang, premium, wedding, owner bind).
        NotUsable,
        // The skill is learned already: in the own tree at a level, or from a book before.
        Held,
        // A skill of the own tree that is not learned: the client adds a book's skill only when its book does not hold
        // it (vfunc_3), so it would not show it, and the tree's points decide its level.
        InTree,
    }

    // The GMS2 client's job test of a skill book (@0x140350640, the check @0x14057d8b0's job step): no job never, a
    // disabled job no, then a limit entry of 0, 1 or the job yes, else only an empty limit list. Unlike
    // ItemLimit::IsJobAllowed a beginner is not counted as a knight.
    public static bool LearnJobAllowed(JobCode[] jobLimits, JobCode[]? disabled, JobCode job) {
        if (job == JobCode.None || disabled?.Contains(job) == true) {
            return false;
        }
        foreach (JobCode entry in jobLimits) {
            if ((uint) entry <= 1 || entry == job) {
                return true;
            }
        }
        return jobLimits.Length == 0;
    }

    // Mode 1: the counted tab list holds at most the tabs a book can have.
    public static bool TabCountAllowed(int count, int maxTabs) {
        return count >= 0 && count <= maxTabs;
    }

    // The passive buffs held from the last tree that the new tree does not give at the same level: they come off
    // before the new tree's passives go on (AddBuff keeps a held buff of a higher level, so a lowered passive
    // would otherwise stay at its old level).
    public static List<int> StalePassiveBuffs(IReadOnlyDictionary<int, short> held, IReadOnlyDictionary<int, short> wanted) {
        var stale = new List<int>();
        foreach ((int buffId, short level) in held) {
            if (!wanted.TryGetValue(buffId, out short wantedLevel) || wantedLevel != level) {
                stale.Add(buffId);
            }
        }
        return stale;
    }
}
