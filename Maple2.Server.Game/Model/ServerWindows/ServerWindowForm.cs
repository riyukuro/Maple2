using System.Text.Json.Nodes;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Game.Model.ServerWindows;

// One description of a window in a form two of them can be compared in, and the change that leads from one to the next.
// "seconds" are kept as the time they run out (ms of the manager's clock), so a countdown that only went on is no change.
public sealed class ServerWindowForm {
    // Two ends this near are the same end: a description is made from whole seconds.
    private const long SameEndMs = 2000;
    private static readonly string[] ButtonFields = ["text", "on", "ask", "cost"];

    private readonly JsonObject root;

    private ServerWindowForm(JsonObject root) {
        this.root = root;
    }

    // before: the form the window had; its ends are kept where they are the same.
    public static ServerWindowForm Of(JsonObject described, long now, ServerWindowForm? before = null) {
        var copy = (JsonObject) described.DeepClone();
        foreach (JsonObject counted in Counted(copy)) {
            counted["seconds"] = now + Whole(counted["seconds"]) * 1000;
        }
        // Read anew, so equal values are written the same way in both forms, whatever type they were made from.
        var form = new ServerWindowForm((JsonObject) JsonNode.Parse(copy.ToJsonString())!);
        if (before != null) {
            form.KeepEnds(before, now);
        }
        return form;
    }

    // A description that is not compared with a later one: "seconds" stay as they are, and may be anything.
    public static ServerWindowForm Fixed(JsonObject described) => new((JsonObject) JsonNode.Parse(described.ToJsonString())!);

    // Throws FormatException when an address names two things, or nothing: the client does not take such a window.
    public void Check() {
        var names = new HashSet<string> { "foot", "window" };
        foreach (JsonObject named in Objects(root["foot"]).Concat(Objects(root["tabs"]))) {
            Fresh(named, names);
        }
        foreach (JsonObject part in AllParts()) {
            // A part of these kinds is named by a press.
            if (part["id"] != null || part["buttons"] != null || Text(part, "part") is "number" or "choice") {
                Fresh(part, names);
            }
            foreach (string list in new[] { "rows", "buttons", "options" }) {
                var inside = new HashSet<string>();
                foreach (JsonObject named in Objects(part[list])) {
                    Fresh(named, inside);
                }
            }
        }
    }

    private static void Fresh(JsonObject named, HashSet<string> seen) {
        string id = Text(named, "id");
        if (id.Length == 0 || !seen.Add(id)) {
            throw new FormatException(id.Length == 0 ? "something in the window needs an \"id\"" : $"the id \"{id}\" is there twice");
        }
    }

    // As it is sent: with the seconds left now.
    public byte[] Body(long now) => ServerWindowPacket.Bytes(Left(root, now));

    // The change from before to this one. null: none. whole: it cannot be said as a change, the window is sent whole.
    public JsonObject? Change(ServerWindowForm before, long now, out bool whole) {
        whole = false;
        if (JsonNode.DeepEquals(before.root, root)) {
            return null;
        }
        var remove = new JsonArray();
        var set = new JsonArray();
        var add = new JsonArray();
        whole = !SameFrame(before, set) || !Parts(before, remove, set, add);
        if (whole) {
            return null;
        }

        var change = new JsonObject();
        foreach ((string name, JsonArray items) in new[] { ("remove", remove), ("set", set), ("add", add) }) {
            if (items.Count > 0) {
                change[name] = items;
            }
        }
        return Left(change, now);
    }

    // Each button by its place, with what a press of it does.
    public IEnumerable<(string Part, string Row, string Button, bool On, string Does)> Buttons() {
        foreach (JsonObject button in Objects(root["foot"])) {
            yield return ButtonOf("foot", "", button, null);
        }
        foreach (JsonObject part in AllParts()) {
            foreach (JsonObject button in Objects(part["buttons"])) {
                yield return ButtonOf(Text(part, "id"), "", button, null);
            }
            foreach (JsonObject row in Objects(part["rows"])) {
                if (row["button"] is JsonObject button) {
                    yield return ButtonOf(Text(part, "id"), Text(row, "id"), button, row["items"]);
                }
            }
        }
    }

    // The kinds of part it is made of.
    public IEnumerable<(string Kind, long Version)> Kinds() => AllParts().Select(part => (Text(part, "part"), part["v"] == null ? 1 : Whole(part["v"])));

    // Each number and choice by its part. Options: the choice's options, null for a number.
    public IEnumerable<(string Part, long Min, long Max, long Step, string? Options)> Values() {
        foreach (JsonObject part in AllParts()) {
            switch (Text(part, "part")) {
                case "number":
                    yield return (Text(part, "id"), Whole(part["min"]), Whole(part["max"]), Math.Max(1, Whole(part["step"])), null);
                    break;
                case "choice":
                    var options = part["options"] as JsonArray;
                    yield return (Text(part, "id"), 0, (options?.Count ?? 0) - 1, 1, options?.ToJsonString() ?? "");
                    break;
            }
        }
    }

    private static (string, string, string, bool, string) ButtonOf(string part, string row, JsonObject button, JsonNode? items) {
        string does = string.Join('\n', ButtonFields.Select(field => button[field]?.ToJsonString() ?? "").Append(items?.ToJsonString() ?? ""));
        return (part, row, Text(button, "id"), button["on"]?.GetValue<bool>() ?? true, does);
    }

    // The title, the foot and the tabs' titles; false when anything else around the parts differs.
    private bool SameFrame(ServerWindowForm before, JsonArray set) {
        string[] changeable = ["title", "foot", "parts", "tabs"];
        if (!SameFields(before.root, root, changeable)) {
            return false;
        }
        SetFields(before.root, root, "window", ["title"], set);
        if (!JsonNode.DeepEquals(before.root["foot"], root["foot"])) {
            set.Add(new JsonObject { ["id"] = "foot", ["buttons"] = root["foot"]?.DeepClone() ?? new JsonArray() });
        }

        List<JsonObject> was = Objects(before.root["tabs"]).ToList(), tabs = Objects(root["tabs"]).ToList();
        if (was.Count != tabs.Count || before.root["parts"] is null != root["parts"] is null) {
            return false;
        }
        for (int i = 0; i < tabs.Count; i++) {
            if (!SameFields(was[i], tabs[i], ["title", "parts"])) {
                return false;
            }
            SetFields(was[i], tabs[i], Text(tabs[i], "id"), ["title"], set);
        }
        return true;
    }

    private bool Parts(ServerWindowForm before, JsonArray remove, JsonArray set, JsonArray add) {
        List<JsonArray?> was = before.PartLists().ToList(), now = PartLists().ToList();
        for (int i = 0; i < now.Count; i++) {
            List<JsonObject> oldParts = Objects(was[i]).ToList(), parts = Objects(now[i]).ToList();
            if (oldParts.Count != parts.Count) {
                return false;
            }
            for (int j = 0; j < parts.Count; j++) {
                (JsonObject old, JsonObject part) = (oldParts[j], parts[j]);
                if (JsonNode.DeepEquals(old, part)) {
                    continue;
                }
                string id = Text(part, "id");
                if (id.Length == 0 || id != Text(old, "id") || Text(part, "part") != Text(old, "part") || !Rows(old, part, id, remove, set, add)) {
                    return false;
                }
                SetFields(old, part, id, Names(old, part).Where(name => name != "rows"), set);
            }
        }
        return true;
    }

    // The rows of a list or table: gone ones are removed, changed ones set, new ones put in their place. False when the
    // rows that stay changed their order, which a change cannot say.
    private static bool Rows(JsonObject old, JsonObject part, string id, JsonArray remove, JsonArray set, JsonArray add) {
        List<JsonObject> rows = Objects(part["rows"]).ToList();
        Dictionary<string, JsonObject> was = Objects(old["rows"]).ToDictionary(row => Text(row, "id"));
        HashSet<string> stay = rows.Select(row => Text(row, "id")).Where(was.ContainsKey).ToHashSet();
        if (!was.Keys.Where(stay.Contains).SequenceEqual(rows.Select(row => Text(row, "id")).Where(stay.Contains))) {
            return false;
        }
        foreach (string gone in was.Keys.Where(row => !stay.Contains(row))) {
            remove.Add($"{id}/{gone}");
        }
        for (int i = 0; i < rows.Count; i++) {
            string row = Text(rows[i], "id");
            if (was.TryGetValue(row, out JsonObject? before)) {
                SetFields(before, rows[i], $"{id}/{row}", Names(before, rows[i]), set);
            } else {
                add.Add(new JsonObject { ["to"] = id, ["at"] = i, ["row"] = rows[i].DeepClone() });
            }
        }
        return true;
    }

    // The fields of names that differ, as one entry of "set"; null takes a field away.
    private static void SetFields(JsonObject before, JsonObject after, string address, IEnumerable<string> names, JsonArray set) {
        JsonObject? entry = null;
        foreach (string name in names) {
            if (name != "id" && !JsonNode.DeepEquals(before[name], after[name])) {
                entry ??= new JsonObject { ["id"] = address };
                entry[name] = after[name]?.DeepClone();
            }
        }
        if (entry != null) {
            set.Add(entry);
        }
    }

    private static bool SameFields(JsonObject before, JsonObject after, string[] except) =>
        Names(before, after).Where(name => !except.Contains(name)).All(name => JsonNode.DeepEquals(before[name], after[name]));

    private static IEnumerable<string> Names(JsonObject a, JsonObject b) => a.Select(field => field.Key).Union(b.Select(field => field.Key));

    private IEnumerable<JsonArray?> PartLists() => Objects(root["tabs"]).Select(tab => tab["parts"] as JsonArray).Prepend(root["parts"] as JsonArray);

    private IEnumerable<JsonObject> AllParts() => PartLists().SelectMany(Objects);

    private static IEnumerable<JsonObject> Objects(JsonNode? list) => (list as JsonArray)?.OfType<JsonObject>() ?? [];

    private static string Text(JsonObject of, string name) => of[name]?.GetValue<string>() ?? "";

    private static long Whole(JsonNode? number) => number == null ? 0 : long.Parse(number.ToJsonString());

    // Every countdown: a part's or a row's.
    private static IEnumerable<JsonObject> Counted(JsonNode? node) {
        if (node is JsonArray array) {
            return array.SelectMany(Counted);
        }
        if (node is not JsonObject of) {
            return [];
        }
        IEnumerable<JsonObject> inside = of.SelectMany(field => Counted(field.Value));
        return of["seconds"] is JsonValue ? inside.Prepend(of).ToList() : inside.ToList();
    }

    private void KeepEnds(ServerWindowForm before, long now) {
        Dictionary<(string, string), JsonObject> was = before.Ends();
        foreach (((string, string) place, JsonObject counted) in Ends()) {
            if (!was.TryGetValue(place, out JsonObject? old)) {
                continue;
            }
            (long end, long oldEnd) = (Whole(counted["seconds"]), Whole(old["seconds"]));
            if (Math.Abs(end - oldEnd) <= SameEndMs || end <= now && oldEnd <= now) {
                counted["seconds"] = old["seconds"]!.DeepClone();
            }
        }
    }

    private Dictionary<(string Part, string Row), JsonObject> Ends() {
        var ends = new Dictionary<(string, string), JsonObject>();
        foreach (JsonObject part in AllParts()) {
            string id = Text(part, "id");
            if (part["seconds"] is JsonValue) {
                ends[(id, "")] = part;
            }
            foreach (JsonObject row in Objects(part["rows"]).Where(row => row["seconds"] is JsonValue)) {
                ends[(id, Text(row, "id"))] = row;
            }
        }
        return ends;
    }

    private static JsonObject Left(JsonObject form, long now) {
        var copy = (JsonObject) form.DeepClone();
        foreach (JsonObject counted in Counted(copy)) {
            counted["seconds"] = Math.Max(0, (Whole(counted["seconds"]) - now + 999) / 1000);
        }
        return copy;
    }
}
