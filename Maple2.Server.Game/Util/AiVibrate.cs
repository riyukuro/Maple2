using Maple2.Model.Metadata.FieldEntity;

namespace Maple2.Server.Game.Util;

/// <summary>
/// The hidden vibrate groups of one field. A vibrate object with a hideGroupId (the Group3_0 rocks of maps
/// 02000037 and 02000526, groups 1 to 9) starts hidden. An AI's showVibrate shows the group's hidden objects,
/// and hideVibrateAll hides every shown one again.
/// Client: CSceneStateGame::OnHideVibrate starts a CEntityVibrator fall: it fades the object out, takes its
/// collision away and holds it. OnShowVibrate releases the hold, so the object fades in and drops onto its
/// place. A client never hides an object by itself, so a player entering the field is sent HideVibrate for
/// every hidden one.
/// It also keeps when each broken object stands again. A Vibrate whose offence is above the object's brokenDefence,
/// on an object with a brokenTick, breaks it (CEntityVibrator ctor, entityvibrator.cpp:152). The client's Update
/// (entityvibrator.cpp:229-300) holds the broken object for its brokenTick (at least 3000 ms on the client), then for
/// its resetTimer fades it out and restores it. The official server sends nothing to a broken object until its
/// brokenTick + resetTimer has passed: in the KMS 2525 and GMS2 official server packet logs no object with a
/// resetTimer of 1.2M ms or more is sent a second Vibrate, and the others are sent one again only after it
/// (GMS2 brokenTick 500 and resetTimer 10500: 1221 sends again, the earliest at 10829 ms, 294 of them before
/// 13500 ms, so the server has no 3000 ms floor).
/// Hiding or showing an object ends its broken state: the client's HideVibrate (WorldService::FUN_141bc92e0,
/// worldservice_1.cpp:5067-5078) restores the rest pose of the object's vibrator and replaces it with a held fall,
/// and ShowVibrate (FUN_141bc9480, then FUN_1411cdd90) releases the hold, so the object drops onto its place standing.
/// </summary>
public class AiVibrate {
    private readonly Dictionary<string, int> groups = new();
    private readonly HashSet<string> shown = [];
    // Object id -> the field tick it stands again at.
    private readonly Dictionary<string, long> brokenUntil = new();

    public AiVibrate(IEnumerable<FieldVibrateEntity> entities) {
        foreach (FieldVibrateEntity entity in entities) {
            if (entity.HideGroupId != 0 && !string.IsNullOrEmpty(entity.Id.Id)) {
                groups[entity.Id.Id] = entity.HideGroupId;
            }
        }
    }

    /// <summary>The objects a player entering the field must be sent HideVibrate for.</summary>
    public IEnumerable<string> Hidden => groups.Keys.Where(id => !shown.Contains(id));

    /// <summary>Whether the object is hidden now: the client has taken its collision away.</summary>
    public bool IsHidden(string id) => groups.ContainsKey(id) && !shown.Contains(id);

    /// <summary>Whether the offence breaks the object: it has a broken time and the offence is above its defence.</summary>
    public static bool Breaks(FieldVibrateEntity entity, int offence) => entity.BreakTick > 0 && offence > entity.BreakDefense;

    /// <summary>How long the server keeps a broken object down: its brokenTick, then its resetTimer.</summary>
    public static long BrokenMs(FieldVibrateEntity entity) => (long) entity.BreakTick + Math.Max(entity.ResetTimer, 0);

    /// <summary>Whether the object is broken at the tick: it takes no Vibrate until it stands again.</summary>
    public bool IsBroken(string id, long tick) => brokenUntil.TryGetValue(id, out long until) && tick < until;

    /// <summary>Records a Vibrate sent for the object at the tick: an offence that breaks it keeps it broken.</summary>
    public void Hit(FieldVibrateEntity entity, int offence, long tick) {
        if (Breaks(entity, offence) && !string.IsNullOrEmpty(entity.Id.Id)) {
            brokenUntil[entity.Id.Id] = tick + BrokenMs(entity);
        }
    }

    /// <summary>Shows the group's hidden objects, standing; returns the ones to send ShowVibrate for.</summary>
    public List<string> Show(int groupId) {
        List<string> ids = groups.Where(entry => entry.Value == groupId && !shown.Contains(entry.Key))
            .Select(entry => entry.Key).ToList();
        shown.UnionWith(ids);
        foreach (string id in ids) {
            brokenUntil.Remove(id);
        }
        return ids;
    }

    /// <summary>Hides every shown object, no longer broken; returns the ones to send HideVibrate for.</summary>
    public List<string> HideAll() {
        List<string> ids = shown.ToList();
        shown.Clear();
        foreach (string id in ids) {
            brokenUntil.Remove(id);
        }
        return ids;
    }
}
