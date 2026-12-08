using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Model;

// The agree boxes the hall trigger asks the couple (trigger attribute agreeType). The number is the byte of
// Wedding mode 0x1e in both directions: the client shows the start box for 1 and the end box for 2
// (WeddingManager::ShowStepResult) and the type-the-partner's-name steps for 3 (WeddingManager::OnMode1e), and
// answers with the same byte.
public enum WeddingAgreeType : byte {
    None = 0,
    StartActing = 1,
    EndActing = 2,
    PartnerName = 3,
}

// The state of one ceremony: the room of a wedding hall map that belongs to one marriage. The hall trigger
// drives it (TriggerContext.Wedding) and the couple's answers arrive from their sessions, so every member is
// taken under one lock.
public sealed class WeddingCeremony {
    // The client offers the way in for a ticket whose time is at most this far from now, before or after
    // (WeddingManager::CollectTickets).
    public const int EnterWindowSeconds = 1800;
    // A reserved hall is kept this long after its ceremony time, past the end of the window above.
    public const int HallKeepSeconds = 3600;
    // Trigger and npc script attribute values.
    public const string EntryGroomBride = "GroomBride";
    public const string StateComplete = "weddingComplete";
    // The client's hall states (commonenum Parse_14021b9d0): ready 0, openingComplete 1, weddingBroken 2,
    // weddingComplete 3.
    public const string StateBroken = "weddingBroken";

    public readonly long MarriageId;
    private readonly long[] couple;
    private readonly Dictionary<WeddingAgreeType, Dictionary<long, bool>> asked = new();
    private bool complete;
    private bool broken;

    // groomId: the one of the couple who reserved the hall, the groom of the invitation mail and the hall link;
    // the other is the bride. 0 when unknown: then neither role names anyone.
    public WeddingCeremony(long marriageId, long partner1Id, long partner2Id, long groomId = 0) {
        MarriageId = marriageId;
        couple = [partner1Id, partner2Id];
        GroomId = Array.IndexOf(couple, groomId) >= 0 && groomId != 0 ? groomId : 0;
    }

    public IReadOnlyList<long> Couple => couple;
    public readonly long GroomId;

    // Trigger attribute entryType values that name one of the couple.
    public const string RoleGroom = "Groom";
    public const string RoleBride = "Bride";

    // The character of a role (Groom or Bride), or 0 for any other type or an unknown groom.
    public long RoleId(string type) {
        if (GroomId == 0) {
            return 0;
        }
        return type switch {
            RoleGroom => GroomId,
            RoleBride => couple[0] == GroomId ? couple[1] : couple[0],
            _ => 0,
        };
    }

    // The hall's completion gifts for this ceremony (CompleteGifts), set when the room is made.
    public IReadOnlyList<WeddingPackage.HallData.Item> Gifts { get; set; } = [];

    public bool IsCouple(long characterId) => characterId != 0 && Array.IndexOf(couple, characterId) >= 0;

    // What the completed vow counts for a player in the room: the couple completed a wedding, anyone else attended
    // one as a guest.
    public ConditionType VowCondition(long characterId) =>
        IsCouple(characterId) ? ConditionType.wedding_complete : ConditionType.wedding_guest;

    // The hall state weddingComplete: the vow was completed and the couple is married.
    public bool Complete {
        get {
            lock (asked) {
                return complete;
            }
        }
    }

    public static WeddingAgreeType ParseAgreeType(string type) {
        return type switch {
            "startActing" => WeddingAgreeType.StartActing,
            "endActing" => WeddingAgreeType.EndActing,
            "partnerName" => WeddingAgreeType.PartnerName,
            _ => WeddingAgreeType.None,
        };
    }

    // The trigger condition WeddingEntryInField for entry type GroomBride, the only one the hall triggers use:
    // with isInField both of the couple are in the room, without it at least one of them is not.
    public bool CoupleInField(bool isInField, Func<long, bool> inField) {
        bool both = inField(couple[0]) && inField(couple[1]);
        return isInField ? both : !both;
    }

    // WeddingMutualAgree: a new question; answers to an earlier one of the same type are dropped.
    public bool Ask(WeddingAgreeType type) {
        if (type == WeddingAgreeType.None) {
            return false;
        }

        lock (asked) {
            asked[type] = new Dictionary<long, bool>();
            return true;
        }
    }

    // WeddingMutualCancel: the question is withdrawn, so neither result holds any more.
    public bool Cancel(WeddingAgreeType type) {
        lock (asked) {
            return asked.Remove(type);
        }
    }

    // An answer of one of the couple (Wedding 0x1e from the client). Refused when nothing of that type is asked
    // or the sender is not one of the couple.
    public bool Answer(long characterId, WeddingAgreeType type, bool accept) {
        if (!IsCouple(characterId)) {
            return false;
        }

        lock (asked) {
            if (!asked.TryGetValue(type, out Dictionary<long, bool>? answers)) {
                return false;
            }

            answers[characterId] = accept;
            return true;
        }
    }

    // WeddingMutualAgreeResult. With success: both of the couple accepted. Without: one of them refused. While
    // an answer is missing and nobody refused, neither holds; the triggers leave that state by their own timer
    // or by the couple leaving.
    public bool AgreeResult(WeddingAgreeType type, bool success) {
        lock (asked) {
            if (!asked.TryGetValue(type, out Dictionary<long, bool>? answers)) {
                return false;
            }

            if (!success) {
                return answers.Values.Any(accept => !accept);
            }

            return couple.All(id => answers.TryGetValue(id, out bool accept) && accept);
        }
    }

    // The hall state weddingBroken: the hall trigger declared that the wedding fell through.
    public bool Broken {
        get {
            lock (asked) {
                return broken;
            }
        }
    }

    // WeddingBroken: once per ceremony, and never after the vow. Returns false when nothing changed. The questions
    // still open are dropped with it and returned, so the boxes they opened on the clients can be closed.
    public bool TryBreak(out WeddingAgreeType[] cancelled) {
        lock (asked) {
            if (complete || broken) {
                cancelled = [];
                return false;
            }

            broken = true;
            cancelled = asked.Keys.ToArray();
            asked.Clear();
            return true;
        }
    }

    // WeddingVowComplete: once per ceremony. Returns false when the ceremony was already complete or broken.
    public bool TryComplete() {
        lock (asked) {
            if (complete || broken) {
                return false;
            }

            complete = true;
            return true;
        }
    }

    // The marriage could not be stored: the vow can be completed again.
    public void Uncomplete() {
        lock (asked) {
            complete = false;
        }
    }

    // The way in is open while the ceremony time is at most EnterWindowSeconds from now, the window in which
    // the client shows the ticket.
    public static bool InEnterWindow(long ceremonyTime, long now) {
        return Math.Abs(now - ceremonyTime) <= EnterWindowSeconds;
    }

    // A session's reserved hall is over: there is one and its ceremony time is HallKeepSeconds or more ago.
    public static bool HallExpired(long hallId, long ceremonyTime, long now) {
        return hallId != 0 && now >= ceremonyTime + HallKeepSeconds;
    }

    // What a session holds once its hall is over: the same marriage and no hall. The end of the hall does not
    // end the engagement or the marriage; the stored marriage is not touched by it either.
    public static (Marriage Marriage, WeddingHall Hall) AfterHallExpiry(Marriage marriage) {
        return (marriage, WeddingHall.Default);
    }

    // Why a visit by invitation is refused before the hall is looked up, or null. A tombstoned player gets the
    // dead notice (0x3a). A dungeon room is left by moving to another channel process, which carries no room
    // owner, so the way into a hall is closed from there with the dungeon notice (0x3c); the client prints both
    // as chat (WeddingManager::OnResult, weddingmanager.cpp:541/543).
    public static WeddingError? VisitRefusal(bool dead, bool dungeonField) {
        if (dead) {
            return WeddingError.s_wedding_visit_failed_dead;
        }
        return dungeonField ? WeddingError.s_wedding_visit_failed_solo_instance : null;
    }

    // The two wedding hall tests of an npc script condition (weddingHallState, weddingHallEntryType; value false
    // is the ! form). An empty or unknown key is no test. Outside a ceremony nothing is complete and nobody is
    // of the couple.
    public static bool ScriptCondition(WeddingCeremony? ceremony, long characterId, string? hallState, bool hallStateValue, string? entryType, bool entryTypeValue) {
        if (hallState == StateComplete && (ceremony?.Complete ?? false) != hallStateValue) {
            return false;
        }

        if (hallState == StateBroken && (ceremony?.Broken ?? false) != hallStateValue) {
            return false;
        }

        if (entryType == EntryGroomBride && (ceremony?.IsCouple(characterId) ?? false) != entryTypeValue) {
            return false;
        }

        return true;
    }

    // Who the room takes: the couple, anyone when the hall was reserved as public, else the guest list.
    public static bool CanEnter(bool couple, bool publicHall, bool guest) {
        return couple || publicHall || guest;
    }

    // The completion gifts of a hall (weddingpackage weddingCompleteItem): each hall lists a day row and a
    // night row (nightReward 1) as alternatives, so a ceremony in the night map gets the night rows and one in
    // the day map the others. Each of the couple gets the whole list.
    public static IReadOnlyList<WeddingPackage.HallData.Item> CompleteGifts(IReadOnlyList<WeddingPackage.HallData.Item> items, bool night) {
        return items.Where(item => item.NightOnly == night).ToList();
    }

    public static int HallMap(int mapId, int nightMapId, int hour) {
        return IsNight(hour) && nightMapId != 0 ? nightMapId : mapId;
    }

    // Client IsNightTime (weddingproxy.cpp:729): the hours 6 to 17 are day, the rest is night. A hall has one
    // map for each (weddingpackage fieldID and nightFieldID).
    public static bool IsNight(int hour) {
        return hour is < 6 or > 17;
    }
}
