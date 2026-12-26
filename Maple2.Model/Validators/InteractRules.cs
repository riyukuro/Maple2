using System.Numerics;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Validators;

// InteractObject 0x0031 modes 11 (start) and 12 (end): i32 count, then that many object names.
// Gathered objects (category 6): the start and the end list come from the same list of objects in reach
// (stateinteractdata.cpp:278-289). Other objects: the start names the nearest enabled object whose range
// covers the character (stateinteractdata.cpp:268, worldservice_1.cpp:4557), the end names the object the
// player chose (mouseinteract.cpp:451), so the two can differ and an end can come with no start.
public static class InteractRules {
    // Server rule: the names kept from one start packet.
    public const int MaxStarted = 64;

    public static List<string> ReadNames(IByteReader packet) {
        if (ClientVersion.IsGms2) return [packet.ReadString()]; // that client sends one name and no count
        int count = packet.ReadInt();
        var names = new List<string>();
        for (int i = 0; i < count; i++) {
            names.Add(packet.ReadString());
        }
        return names;
    }

    // Server rule: room for the lag between the client's position and the one the server holds (one block).
    public const float ReachSlack = 150f;
    // Server rule: the reach of an object that is not gathered when its row's interactionDistance is not loaded
    // (data from before the ingest read it, or a row of 0).
    public const float OtherReach = 1500f;
    // Server rule: the reach of a cube used by a skill hit (FunctionCube 5 with flag 2). The client sends it for a
    // cube of a skill's area (CFunctionCubeService::FUN_141231730, functioncubeobject.cpp:2786-2844), so a skill's
    // range and area away; the server keeps no skill area for that check and allows twice OtherReach.
    public const float SkillHitReach = 2 * OtherReach;

    // Liftable 1: the client lifts only an object within its ActionDistance (LiftCubeAction::FUN_140957890,
    // actionkeyobject.cpp:1320; CLiftableObject::BindEntity, liftableobject.cpp:191). The flat default is 150 and the
    // KR xblocks set 120 (100 objects) or 150 (6); the server keeps no per-object value, so it allows the largest.
    public const float LiftReach = 150f;

    // RequestCube 10 with a liftable in hand: the client aims at the cell one block ahead of the character
    // (Unk_PCCubeCraft::Update, cubecraft_2.cpp:1512, GetCellInFrontOfActor), rounded to the cell (at most 75 along x and
    // along y: 256 on the ground), and takes a cell up to one block higher or lower (FUN_1410aeec0), up to 300 in height
    // with the rounding. Together 394. In KMS2 and GMS2 play the cell was at most 211 from the character.
    public const float PutDownReach = 394f;

    // NpcTalk 1: the client talks only to an npc FindNearestNpc finds (MyPC::FindTalkableNpc, mypc.cpp:2827): one whose
    // 3D distance is within the TalkableDistance constant (default 400) plus the npc's capsule radius
    // (worldservice_1.cpp:6438). The action key and the mouse pick of an npc both go through it.
    public const int DefaultTalkableDistance = 400;
    public static float TalkReach(int talkableDistance, float capsuleRadius) =>
        (talkableDistance > 0 ? talkableDistance : DefaultTalkableDistance) + Math.Max(0f, capsuleRadius);

    // The reach of an object that is not gathered: the client picks it and keeps the interaction only within the
    // row's interactionDistance (WorldService::FUN_141bc6090, worldservice_1.cpp:4567; stateinteractdata.cpp:382;
    // KR rows 70 to 900, most 155).
    public static float ObjectReach(float rowDistance) => rowDistance > 0 ? rowDistance : OtherReach;

    // The client lists a gathered object or a farming cube only within the MasteryObjectInteractionDistance
    // constant of the character. A reach of 0 or less (constant not loaded) tests nothing.
    public static bool InReach(Vector3 player, Vector3 target, float reach) {
        if (reach <= 0) {
            return true;
        }
        return Vector3.Distance(player, target) <= reach + ReachSlack;
    }

    // FunctionCube 0x002E: the client's farming state sends mode 4 (begin) for the cubes in reach and mode 5
    // (use) for the same cubes when the cast completes. Furniture and nurturing uses send mode 5 alone.
    // KMS2 sends no state update (4) for the end of a telescope or a UI object: it stays usable.
    public static bool KeepsState(InteractType type) => type is InteractType.Telescope or InteractType.Ui;

    // The maview pages our web server answers (Maple2.Server.Web: RankController, GameController), by path; the
    // match ignores case and the query, as the web server's routes do.
    public static readonly IReadOnlySet<string> ServedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "/Rank/Guild", "/Rank/Character", "/Rank/GuildPVP", "/Rank/PVP", "/Rank/DarkStream", "/Rank/Architect", "/Game/Banner",
    };

    // The page an object opens when used: its <webOpen> when the url is a maview page our web server answers.
    // Chosen here: any other url opens nothing, as before the server sent WebOpen: a maview page we do not serve (the
    // boss boards, the news and estate pages) would open an error page, or with the in-game ranking on the ranking
    // dialog, and a url to another site (a few KR rows with kind 0, the CN rows with kind 2) is not ours.
    public static (byte Kind, string Url)? WebOpen(byte kind, string? url) {
        const string prefix = "maview:";
        if (url == null || !url.StartsWith(prefix, StringComparison.Ordinal)) {
            return null;
        }
        string path = url[prefix.Length..];
        int query = path.IndexOf('?');
        if (query >= 0) {
            path = path[..query];
        }
        return ServedPages.Contains(path.TrimEnd('/')) ? (kind, url) : null;
    }

    // What KMS2 answers the end of an interaction with, after the object's state update if its state changes:
    // InteractObject 5 (the interaction) and 13 (the result). A mesh object gets the result alone; a telescope,
    // a UI object and a gathered object get both; the other kinds get neither.
    public static (bool Interact, bool Result) Answer(InteractType type) {
        return type switch {
            InteractType.Mesh => (false, true),
            InteractType.Telescope or InteractType.Ui or InteractType.Gathering => (true, true),
            _ => (false, false),
        };
    }

    public static bool NeedsBegin(InteractCubeControlType type) {
        return type is InteractCubeControlType.Farming or InteractCubeControlType.Breeding;
    }

    // The names one start packet leaves in the session's set: the old names go, each named object the
    // field has within reach is kept, MaxStarted at most. lookup gives null for a name the field does
    // not have, else whether the object is in reach.
    public static void TakeStarts(ISet<string> started, IEnumerable<string> names, Func<string, bool?> lookup) {
        started.Clear();
        foreach (string name in names) {
            if (started.Count >= MaxStarted) {
                break;
            }
            if (lookup(name) == true) {
                started.Add(name);
            }
        }
    }

    // The ends to take from one end packet, each name once. A gathered object needs its name in the last
    // start packet and is taken off it; any other object needs only to be in reach. lookup gives null for
    // a name the field does not have.
    public static List<string> TakeEnds(ISet<string> started, IEnumerable<string> names, Func<string, (bool Gathered, bool InReach)?> lookup) {
        var ends = new List<string>();
        var seen = new HashSet<string>();
        foreach (string name in names) {
            if (seen.Count >= MaxStarted) {
                break;
            }
            if (!seen.Add(name) || lookup(name) is not { } found) {
                continue;
            }
            if (found.Gathered ? started.Remove(name) : found.InReach) {
                ends.Add(name);
            }
        }
        return ends;
    }

    // The client sends the end only once its cast bar has run out: it sends the start (11) as the interact state
    // begins, casts for the object's reactTime in ms (CInteractObject::vfunc_6, interactobject.cpp:447;
    // stateinteractdata.cpp:283-293) and sends the end (12) when the cast finishes (stateinteractdata.cpp:378,
    // 470-483). A gathered object's cast is divided by a running MasteryReduce event's rate / 10000
    // (CInteractGatheringObject::vfunc_6, interactobject.cpp:1495; CGameEventValueMasteryReduce::Apply,
    // gameeventvalue.cpp:644): the highest running rate is taken, the shortest cast the client can have.
    public static int CastTime(int reactTime, bool gathered, int masteryReduceRate) {
        if (reactTime <= 0) {
            return 0;
        }
        if (!gathered || masteryReduceRate <= 0) {
            return reactTime;
        }
        return (int) (uint) ((float) (uint) reactTime / ((float) (uint) masteryReduceRate / 10000.0f));
    }

    // Server rule: room for the start packet's lag. The end follows the start on the same connection, so the gap the
    // server sees is the cast less what the start was held up more than the end.
    public const int CastSlackMs = 500;

    // Why an end came too soon: no start since the player came into the field, or less time since the last start than
    // the cast less the slack. A cast within the slack is not tested.
    public enum EarlyEnd { None, NoStart, Soon }

    // The ms an end is too early by go beside the reason (0 for none and for no start). startSilence: how long the client
    // was silent just before the start. A start the link held up arrives right after such a silence, and no later than
    // it lasted, so that time counts as cast, once (HeldUp). A client that keeps silent to use this gains nothing: it
    // waited as long.
    public static (EarlyEnd Early, long ByMs) EndTiming(long? startTick, long now, int castTime, long startSilence = 0) {
        if (castTime <= CastSlackMs) {
            return (EarlyEnd.None, 0);
        }
        if (startTick is not { } start) {
            return (EarlyEnd.NoStart, 0);
        }
        long byMs = castTime - CastSlackMs - Math.Max(0, startSilence) - (now - start);
        return byMs > 0 ? (EarlyEnd.Soon, byMs) : (EarlyEnd.None, 0);
    }

    // The part of a silence before a packet that can still be its wait: none of the time before castTick, the soonest
    // the cast before it can have been over, so several casts cannot count the same silence.
    public static long HeldUp(long silence, long arrival, long? castTick) {
        return Math.Max(0, castTick is { } tick ? Math.Min(silence, arrival - tick) : silence);
    }

    // Server rule: an object's npc spawn list (interactobject spawn, which the client reads and never uses, so the
    // spawn is the server's). One roll in [0, 10000) takes the first entry whose running sum of probabilities is
    // above it; a list summing under 10000 spawns nothing for the rest (a single 3000 entry spawns 30% of uses).
    // -1: nothing spawns.
    public const int SpawnRollRange = 10000;

    public static int PickSpawn(IReadOnlyList<int> probabilities, int roll) {
        int sum = 0;
        for (int i = 0; i < probabilities.Count; i++) {
            sum += Math.Max(probabilities[i], 0);
            if (roll < sum) {
                return i;
            }
        }
        return -1;
    }
    // <drop objectLevel> as the client reads it (iodata.cpp:222-240): "mapLevel" is -1, anything else the number it
    // starts with (atoi), 0 for none. "DungeonLevel" (13000009 and 13000012 in KR and NA; atoi gives 0, and the client
    // never uses the level) is the field's level too, chosen here: those dungeon chests roll their boxes at the
    // dungeon's level, not at the character's.
    public static int ObjectLevel(string? text) {
        if (string.IsNullOrEmpty(text)) {
            return 0;
        }
        if (text is "mapLevel" or "DungeonLevel") {
            return -1;
        }
        int end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || (end == 0 && text[end] is '-' or '+'))) {
            end++;
        }
        return int.TryParse(text.AsSpan(0, end), out int level) ? level : 0;
    }

    // The object's level (<drop objectLevel>): the field's level for mapLevel (-1), the row's own level, the
    // character's when the row names none or names mapLevel in a field with no level (many KR and NA maps have an
    // empty maplevel, and level 0 rolls no group with a minimum level). Its global drop boxes roll their groups at it, as
    // a monster's at the monster's level: a golden chest (objectLevel 50) rolls its level 50 groups for any character.
    public static int SourceLevel(int objectLevel, int fieldLevel, int characterLevel) {
        return objectLevel switch {
            -1 when fieldLevel > 0 => fieldLevel,
            > 0 => objectLevel,
            _ => characterLevel,
        };
    }

    // The level an object's exp is taken at: its level, never above the character's (as CommonExpRules.FieldLevel).
    // Chosen here: a level 30 character opening a level 48 boss chest takes the level 30 exp.
    public static int RewardLevel(int objectLevel, int fieldLevel, int characterLevel) {
        return Math.Min(SourceLevel(objectLevel, fieldLevel, characterLevel), characterLevel);
    }

    // ExpInfo::IsValid (iodata.cpp:96-117): an exp type counts when it is set and its rate is above 0.
    public static bool ExpValid(ExpType type, float rate) => type != ExpType.none && rate > 0;
}
