using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model.ServerWindows;
using Serilog;

namespace Maple2.Server.Game.Util;

// A text of a board's file: one string, one string per language ("en", "kr", ...) or a text object the client resolves
// from its own tables ({ "key" }, { "item" }, { "npc" }, { "map" }, ...).
public sealed class BoardText {
    private static readonly string[] ObjectNames = ["key", "item", "npc", "map", "number", "pack"];

    private readonly string? plain;
    private readonly JsonObject? given;
    private readonly ImmutableSortedDictionary<string, string>? languages;

    private BoardText(string? plain, JsonObject? given, ImmutableSortedDictionary<string, string>? languages) {
        this.plain = plain;
        this.given = given;
        this.languages = languages;
    }

    public static implicit operator BoardText(string text) => new(text, null, null);

    // The languages it is written in; none for a text that is the same in all.
    public IEnumerable<string> Languages => languages?.Keys ?? [];

    // The text for a language: its own, the one before the first '-' or '_', English, else the first in the file.
    public JsonNode In(string language) {
        if (plain != null) {
            return plain;
        }
        if (given != null) {
            return given.DeepClone();
        }
        string name = language.ToLowerInvariant();
        return languages!.GetValueOrDefault(name) ?? languages.GetValueOrDefault(name.Split('-', '_')[0])
            ?? languages.GetValueOrDefault("en") ?? languages.Values.First();
    }

    // Throws FormatException with the reason when the client would not take the text.
    public static BoardText Read(JsonNode? node, int most) {
        switch (node) {
            case JsonValue value when value.TryGetValue(out string? text):
                return new BoardText(Checked(text, most), null, null);
            case JsonObject given when given.Any(field => ObjectNames.Contains(field.Key)):
                CheckObject(given, most, 0);
                return new BoardText(null, (JsonObject) given.DeepClone(), null);
            case JsonObject { Count: > 0 } languages:
                return new BoardText(null, null, languages.ToImmutableSortedDictionary(field => field.Key.ToLowerInvariant(),
                    field => field.Value is JsonValue one && one.TryGetValue(out string? text) ? Checked(text, most)
                        : throw new FormatException($"the text for \"{field.Key}\" is not a string"), StringComparer.Ordinal));
            default:
                throw new FormatException("a text is missing");
        }
    }

    private static void CheckObject(JsonObject given, int most, int deep) {
        string[] kinds = given.Select(field => field.Key).Where(ObjectNames.Contains).ToArray();
        if (kinds.Length != 1 || deep > 3) {
            throw new FormatException("a text object names one of key, item, npc, map, number or pack");
        }
        JsonNode? value = given[kinds[0]];
        if (kinds[0] is not ("key" or "pack")) {
            EventBoards.Whole(value, kinds[0], kinds[0] == "number" ? 0 : 1, kinds[0] == "number" ? ServerWindowText.Most : int.MaxValue);
            return;
        }
        if (value is not JsonValue one || !one.TryGetValue(out string? name) || !ServerWindowText.IsKey(name)) {
            throw new FormatException($"\"{kinds[0]}\" is not a name");
        }
        if (kinds[0] == "pack") {
            // The plain text shows while the client has no pack with the name.
            if (given["plain"] is not JsonValue plain || !plain.TryGetValue(out string? text)) {
                throw new FormatException("a text of a pack needs \"plain\"");
            }
            Checked(text, most);
            return;
        }
        if (given["args"] is not { } args) {
            return;
        }
        if (args is not JsonArray { Count: <= 8 } list) {
            throw new FormatException("\"args\" is a list of up to 8 texts");
        }
        foreach (JsonNode? arg in list) {
            if (arg is JsonObject inner) {
                CheckObject(inner, ServerWindowText.Long, deep + 1);
            } else if (arg is JsonValue text && text.TryGetValue(out string? words)) {
                Checked(words, ServerWindowText.Long);
            } else {
                throw new FormatException("\"args\" is a list of up to 8 texts");
            }
        }
    }

    private static string Checked(string text, int most) {
        if (ServerWindowText.IsBlank(text)) {
            throw new FormatException("a text has nothing to see");
        }
        if (ServerWindowText.Length(text) > most) {
            throw new FormatException($"\"{text[..20]}...\" is longer than {most} characters");
        }
        return ServerWindowText.IsValid(text) ? text : throw new FormatException("a text has characters a window does not show");
    }
}

public sealed record BoardReward(int ItemId, int Count, int Rank);

// What a player does for a reward: Condition is counted as for quests, up to its Value.
public sealed record BoardGoal(string Id, BoardText Title, BoardText? Text, JsonObject? Picture, ConditionMetadata Condition, IReadOnlyList<BoardReward> Reward);

// One file of the SERVER_WINDOWS folder: goals of the day, each claimed once.
public sealed record EventBoard(string Id, BoardText Title, IReadOnlyList<BoardGoal> Goals, IReadOnlyDictionary<string, BoardText> Texts) {
    public BoardText Text(string name) => Texts.GetValueOrDefault(name) ?? EventBoards.Texts[name].Text;
}

public static class EventBoards {
    // The menu shows eight entries (ServerWindowPacket.Offer).
    public const int MaxBoards = 8;
    public const int MaxGoals = 20;
    public const int MaxRewards = 8;

    // The client's own small pictures.
    private static readonly string[] Signs = ["quest", "done", "gift", "mesos", "merets", "star", "lock", "clock"];

    // The texts a file may replace under "texts", and their most characters.
    public static readonly ImmutableDictionary<string, (BoardText Text, int Most)> Texts = new Dictionary<string, (BoardText, int)> {
        ["claim"] = ("Claim", ServerWindowText.Short),
        ["notDone"] = ("Not done yet", ServerWindowText.Long),
        ["claimed"] = ("The reward was taken", ServerWindowText.Long),
        ["toBag"] = ("The reward is in your bag.", ServerWindowText.Long),
        ["toMail"] = ("Your bag is full. The reward was sent by mail.", ServerWindowText.Long),
        ["newGoals"] = ("New goals in", ServerWindowText.Long),
        ["empty"] = ("No goals today.", ServerWindowText.Long),
    }.ToImmutableDictionary();

    // Not counted for a goal: no events of their own, or a check that changes what the character has collected
    // (ConditionUtil.CheckCode), or a counter that is not a number of times (InteriorPointRules).
    private static readonly HashSet<ConditionType> NotCounted = [
        ConditionType.unknown, ConditionType.empty, ConditionType.interior_point, ConditionType.item_collect, ConditionType.item_collect_revise,
    ];

    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(EventBoards));
    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 16 };

    // The boards of a folder, by file name. A file that cannot be read, or a goal in it, is logged and left out.
    public static ImmutableArray<EventBoard> Load(string folder, Func<int, bool> itemExists) {
        if (folder.Length == 0) {
            return [];
        }
        string[] files;
        try {
            files = Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal).ToArray();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
            Logger.Error("Event boards: the folder {Folder} cannot be read: {Reason}", folder, ex.Message);
            return [];
        }
        var boards = ImmutableArray.CreateBuilder<EventBoard>();
        foreach (string file in files) {
            if (boards.Count == MaxBoards) {
                Logger.Warning("Event boards: {File} and the files after it are left out, a server has up to {Most}", Path.GetFileName(file), MaxBoards);
                break;
            }
            try {
                boards.Add(Read(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file), itemExists));
            } catch (Exception ex) when (ex is FormatException or JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) {
                Logger.Error("Event boards: {File} is left out: {Reason}", Path.GetFileName(file), ex.Message);
            }
        }
        Logger.Information("Event boards: {Count} read from {Folder}", boards.Count, folder);
        return boards.ToImmutable();
    }

    public static EventBoard Read(string id, string json, Func<int, bool> itemExists) {
        if (!ServerWindowRequest.IsName(id)) {
            throw new FormatException("the file name is the board's id: a-z, 0-9, '_', '-' and '.', up to 40 characters");
        }
        if (JsonNode.Parse(json, documentOptions: Options) is not JsonObject root) {
            throw new FormatException("the file is not an object");
        }
        var texts = new Dictionary<string, BoardText>();
        if (root["texts"] is { } changed) {
            foreach ((string name, JsonNode? text) in changed as JsonObject ?? throw new FormatException("\"texts\" is not an object")) {
                if (!Texts.TryGetValue(name, out (BoardText, int Most) known)) {
                    throw new FormatException($"\"texts\" has no \"{name}\"; it takes {string.Join(", ", Texts.Keys.Order())}");
                }
                texts[name] = BoardText.Read(text, known.Most);
            }
        }
        BoardText title = BoardText.Read(root["title"], ServerWindowText.Short);
        if (root["goals"] is not JsonArray list) {
            throw new FormatException("\"goals\" is not a list");
        }
        var goals = new List<BoardGoal>();
        foreach (JsonNode? node in list) {
            try {
                BoardGoal goal = ReadGoal(node as JsonObject ?? throw new FormatException("it is not an object"), itemExists);
                if (goals.Count == MaxGoals) {
                    throw new FormatException($"a board has up to {MaxGoals} goals");
                }
                if (goals.Exists(other => other.Id == goal.Id)) {
                    throw new FormatException($"\"{goal.Id}\" is there twice");
                }
                goals.Add(goal);
            } catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException) {
                Logger.Error("Event boards: goal {Number} of {Board} is left out: {Reason}", list.IndexOf(node) + 1, id, ex.Message);
            }
        }
        var board = new EventBoard(id, title, goals, texts);
        IEnumerable<BoardText> all = goals.SelectMany(goal => new[] { goal.Title, goal.Text }).OfType<BoardText>().Concat(texts.Values).Append(title);
        foreach (string language in all.SelectMany(text => text.Languages).Append("").Distinct()) {
            // The client drops a longer window. Some room stays for the digits of the counts.
            int size = EventBoardWindow.Longest(board, language);
            if (size > ServerWindowPacket.MaxBody - 1024) {
                throw new FormatException($"its window would have {size} bytes{(language.Length > 0 ? $" in \"{language}\"" : "")}, a window has up to {ServerWindowPacket.MaxBody}; use fewer goals or shorter texts");
            }
        }
        return board;
    }

    private static BoardGoal ReadGoal(JsonObject goal, Func<int, bool> itemExists) {
        string id = String(goal, "id") ?? "";
        if (!ServerWindowRequest.IsName(id)) {
            throw new FormatException("\"id\" is a-z, 0-9, '_', '-' and '.', up to 40 characters");
        }
        string condition = String(goal, "condition") ?? "";
        if (!Enum.TryParse(condition, out ConditionType type) || type.ToString() != condition || NotCounted.Contains(type)) {
            throw new FormatException($"the condition \"{condition}\" is not one a goal can count");
        }
        var reward = new List<BoardReward>();
        if (goal["reward"] is not JsonArray { Count: > 0 and <= MaxRewards } items) {
            throw new FormatException($"\"reward\" is a list of 1 to {MaxRewards} items");
        }
        foreach (JsonNode? node in items) {
            JsonObject item = node as JsonObject ?? throw new FormatException("a reward is an object");
            int itemId = (int) Whole(item["item"], "item", 1, int.MaxValue);
            if (!itemExists(itemId)) {
                throw new FormatException($"there is no item {itemId}");
            }
            reward.Add(new BoardReward(itemId, item["count"] == null ? 1 : (int) Whole(item["count"], "count", 1, 1_000_000_000),
                item["rank"] == null ? -1 : (int) Whole(item["rank"], "rank", 1, 6)));
        }
        return new BoardGoal(id, BoardText.Read(goal["title"], ServerWindowText.Long), goal["text"] == null ? null : BoardText.Read(goal["text"], ServerWindowText.Long),
            ReadPicture(goal["picture"]),
            new ConditionMetadata(type, Whole(goal["times"], "times", 1, int.MaxValue), Parameters(String(goal, "code")), Parameters(String(goal, "target"))), reward);
    }

    private static JsonObject? ReadPicture(JsonNode? node) {
        if (node == null) {
            return null;
        }
        if (node is not JsonObject { Count: 1 } picture) {
            throw new FormatException("\"picture\" names one of item, npc, sign or pack");
        }
        (string kind, JsonNode? value) = picture.First();
        if (kind is "item" or "npc") {
            Whole(value, kind, 1, int.MaxValue);
        } else if (kind == "sign") {
            if (value is not JsonValue sign || !sign.TryGetValue(out string? of) || !Signs.Contains(of)) {
                throw new FormatException($"\"sign\" is one of {string.Join(", ", Signs)}");
            }
        } else if (kind != "pack" || value is not JsonValue one || !one.TryGetValue(out string? name) || !ServerWindowText.IsPath(name)) {
            throw new FormatException("\"picture\" names one of item, npc, sign or pack");
        }
        return (JsonObject) picture.DeepClone();
    }

    // A condition's code or target as the game's tables write it: ids and words with commas between, and "a-b" ranges.
    public static ConditionMetadata.Parameters? Parameters(string? written) {
        string[] parts = written?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (parts.Length == 0) {
            return null;
        }
        var integers = new List<int>();
        var ranges = new List<ConditionMetadata.Range<int>>();
        var strings = new List<string>();
        foreach (string part in parts) {
            string[] ends = part.Split('-');
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int id)) {
                integers.Add(id);
            } else if (ends.Length == 2 && int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out int min)
                       && int.TryParse(ends[1], NumberStyles.None, CultureInfo.InvariantCulture, out int max)) {
                if (min > max) {
                    throw new FormatException($"the range {part} ends before it starts");
                }
                ranges.Add(new ConditionMetadata.Range<int>(min, max));
            } else {
                strings.Add(part);
            }
        }
        return new ConditionMetadata.Parameters(
            Strings: strings.Count > 0 ? strings.ToArray() : null,
            Range: ranges.Count == 1 ? ranges[0] : null,
            Integers: integers.Count > 0 ? integers.ToArray() : null,
            Ranges: ranges.Count > 1 ? ranges.ToArray() : null);
    }

    internal static long Whole(JsonNode? node, string name, long min, long max) =>
        node is JsonValue value && value.TryGetValue(out long number) && number >= min && number <= max ? number
            : throw new FormatException($"\"{name}\" is not a whole number from {min} to {max}");

    private static string? String(JsonObject of, string name) => of[name] switch {
        null => null,
        JsonValue value when value.TryGetValue(out string? text) => text,
        // A code or target that is a single id may be written as a number.
        JsonValue value when value.TryGetValue(out long number) => number.ToString(CultureInfo.InvariantCulture),
        _ => throw new FormatException($"\"{name}\" is not a text"),
    };
}
