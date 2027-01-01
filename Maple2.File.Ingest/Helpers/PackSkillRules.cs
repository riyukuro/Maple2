using System.Globalization;
using System.Xml;

namespace Maple2.File.Ingest.Helpers;

// What a changed skill of a server pack may say. The measure are the game's own skills: an attribute they never have is
// refused, a number has to lie between the lowest and the highest one they have there (0 always may), a list is as long
// as theirs. A skill may not move its caster another way than the game's does: the server has no rule yet for the
// longest way of a whole cast, so it would pull its own players back or let them go anywhere.
public sealed class PackSkillRules {
    // The client's own limits for a changed level (1 .. 333, the longest list of levels of the game's skills).
    private const int MaxLevel = 333;
    private const int MaxList = 32, MaxText = 200, MaxSame = 32;
    // Higher than this nothing may throw a target (the height a player may rise within a second, MoveRules.ClimbHeight),
    // but for the throws the game's own skill has.
    private const double MaxThrow = 900;

    private static readonly HashSet<string> Free = ["comment", "name", "feature", "locale"];
    private static readonly HashSet<string> Closed = ["rangeType", "doesPlayIdleOnSkillEnd", "selfInputCombo"];
    private static readonly HashSet<string> Codes = ["id", "code", "jump", "inputSkill", "outputSkill"];
    private static readonly string[] MoveValues = ["movedistance", "keyMove", "moveHeight", "moveMid", "movetype"];
    private static readonly string[] MoveShape = ["moveangle", "movevangle", "moveEaseType", "loopCount"];

    // An element of the game's skill files with every value its attributes have there.
    private sealed class Node {
        public readonly Dictionary<string, Node> Children = new(StringComparer.Ordinal);
        public readonly Dictionary<string, HashSet<string>> Values = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Span> Spans = new(StringComparer.Ordinal);
        public int Same = 1; // the most of them in one parent
    }

    private sealed record Span(bool Numbers, double Min, double Max, int FewestTokens, int MostTokens);

    private readonly Node root = new();

    // The skill files of the game itself.
    public void Learn(XmlElement file) => Learn(root, file);

    private static void Learn(Node node, XmlElement element) {
        foreach (XmlAttribute attribute in element.Attributes) {
            if (!node.Values.TryGetValue(attribute.Name, out HashSet<string>? values)) {
                node.Values.Add(attribute.Name, values = new HashSet<string>(StringComparer.Ordinal));
            }
            values.Add(attribute.Value);
        }
        foreach (IGrouping<string, XmlElement> same in Elements(element).GroupBy(child => child.Name)) {
            if (!node.Children.TryGetValue(same.Key, out Node? child)) {
                node.Children.Add(same.Key, child = new Node());
            }
            int count = 0;
            foreach (XmlElement row in same) {
                Learn(child, row);
                count++;
            }
            child.Same = Math.Max(child.Same, count);
        }
    }

    // The reasons against a changed or new skill. path: the elements from the file's root to the skill's own ("skill", or
    // none where the file is the skill). stock: the game's skill of that id.
    public IEnumerable<string> Problems(XmlElement skill, string[] path, XmlElement? stock) {
        Node? node = root;
        foreach (string name in path) {
            node = node?.Children.GetValueOrDefault(name);
        }
        if (node == null) {
            return ["the game's own data has no skills to measure it with"];
        }
        HashSet<string> throws = stock?.SelectNodes(".//@pushUpDistance")!.OfType<XmlAttribute>().Select(attribute => attribute.Value).ToHashSet() ?? [];
        var problems = new List<string>();
        Check(node, skill, string.Empty, string.Empty, throws, problems);
        problems.AddRange(MoveProblems(skill, stock));
        return problems;
    }

    private static void Check(Node node, XmlElement element, string where, string path, HashSet<string> throws, List<string> problems) {
        foreach (XmlAttribute attribute in element.Attributes) {
            if (Free.Contains(attribute.Name) && attribute.Value.Length <= MaxText) {
                continue;
            }
            if (!node.Values.TryGetValue(attribute.Name, out HashSet<string>? values)) {
                problems.Add($"{where}{path}@{attribute.Name}: the game's skills have no such attribute there");
            } else if (!values.Contains(attribute.Value) && Problem(node, element.Name, attribute, values) is { } problem) {
                problems.Add($"{where}{path}@{attribute.Name} '{Short(attribute.Value)}': {problem}");
            } else if (attribute.Name == "pushUpDistance" && !throws.Contains(attribute.Value) && Parse(attribute.Value) > MaxThrow) {
                problems.Add($"{where}{path}@{attribute.Name} '{Short(attribute.Value)}': throws its target higher than {MaxThrow}");
            }
        }
        foreach (IGrouping<string, XmlElement> same in Elements(element).GroupBy(child => child.Name)) {
            string childPath = path.Length == 0 ? same.Key : $"{path}/{same.Key}";
            if (!node.Children.TryGetValue(same.Key, out Node? child)) {
                problems.Add($"{where}<{childPath}>: the game's skills have no such element there");
                continue;
            }
            bool levels = path.Length == 0 && same.Key == "level";
            if (!levels && same.Count() > Math.Max(child.Same, MaxSame)) {
                problems.Add($"{where}<{childPath}>: {same.Count()} of them, at most {Math.Max(child.Same, MaxSame)}");
                continue;
            }
            foreach (XmlElement row in same) {
                Check(child, row, levels ? LevelName(row) : where, levels ? string.Empty : childPath, throws, problems);
            }
        }
    }

    private static string? Problem(Node node, string element, XmlAttribute attribute, HashSet<string> values) {
        string name = attribute.Name, text = attribute.Value;
        if (Closed.Contains(name)) {
            return $"not one of {string.Join(", ", values.Where(value => value.Length > 0).Order(StringComparer.Ordinal).Take(10))}";
        }
        if (!node.Spans.TryGetValue(name, out Span? span)) {
            node.Spans.Add(name, span = Measure(values));
        }
        if (!span.Numbers) {
            return text.Length > MaxText ? $"longer than {MaxText} characters" : null;
        }
        string[] tokens = Tokens(text);
        if (tokens.Length == 0) {
            return null; // as left out
        }
        if (span.MostTokens == 1 && tokens.Length != 1) {
            return "one number belongs there";
        }
        if (span is { FewestTokens: 3, MostTokens: 3 } && tokens.Length != 3) {
            return "three numbers belong there";
        }
        if (tokens.Length > Math.Max(span.MostTokens, MaxList)) {
            return $"{tokens.Length} numbers, at most {Math.Max(span.MostTokens, MaxList)}";
        }
        bool code = Codes.Contains(name) || name.EndsWith("ID", StringComparison.Ordinal) || name.EndsWith("IDs", StringComparison.Ordinal) || name.EndsWith("Id", StringComparison.Ordinal);
        bool level = name.EndsWith("level", StringComparison.OrdinalIgnoreCase) || (element == "level" && name == "value");
        foreach (string token in tokens) {
            double number = Parse(token);
            if (!double.IsFinite(number)) {
                return $"'{Short(token)}' is no number";
            }
            if (code) {
                if (number != Math.Floor(number) || number > int.MaxValue || number < Math.Min(0, span.Min)) {
                    return $"'{Short(token)}' is no id";
                }
            } else if (level && number != Math.Floor(number)) {
                return $"'{Short(token)}' is no level";
            } else if (number < span.Min || number > Math.Max(span.Max, level ? MaxLevel : 0)) {
                return string.Create(CultureInfo.InvariantCulture, $"the game's skills have {span.Min} to {Math.Max(span.Max, level ? MaxLevel : 0)} there");
            }
        }
        return null;
    }

    private static Span Measure(HashSet<string> values) {
        double min = 0, max = 0;
        int fewest = int.MaxValue, most = 0;
        foreach (string value in values) {
            string[] tokens = Tokens(value);
            if (tokens.Length == 0) {
                continue;
            }
            fewest = Math.Min(fewest, tokens.Length);
            most = Math.Max(most, tokens.Length);
            foreach (string token in tokens) {
                double number = Parse(token);
                if (!double.IsFinite(number)) {
                    return new Span(false, 0, 0, 0, 0);
                }
                min = Math.Min(min, number);
                max = Math.Max(max, number);
            }
        }
        return new Span(most > 0, min, max, fewest, most);
    }

    private static IEnumerable<string> MoveProblems(XmlElement skill, XmlElement? stock) {
        const string why = "a server pack may not change how a skill moves its caster (this server has no rule yet for the longest way of a whole cast)";
        string basic = BasicWay(skill);
        if (basic != (stock == null ? string.Empty : BasicWay(stock))) {
            yield return stock == null ? $"a new skill that moves its caster: {why}" : why;
            yield break;
        }
        // A level with the value of one of the game's goes the way that one goes; a new one goes none, or one of the skill's own.
        Dictionary<string, string> ways = [];
        foreach (XmlElement level in stock == null ? [] : Elements(stock).Where(child => child.Name == "level")) {
            ways[LevelKey(level)] = Way(level, TargetMoves(stock));
        }
        foreach (XmlElement level in Elements(skill).Where(child => child.Name == "level")) {
            string way = Way(level, TargetMoves(skill));
            if (ways.TryGetValue(LevelKey(level), out string? own) ? way != own : way.Length > 0 && !ways.ContainsValue(way)) {
                yield return $"{LevelName(level)}{(stock == null ? "a new skill that moves its caster: " : string.Empty)}{why}";
            }
        }
    }

    private static string LevelKey(XmlElement level) => $"{level.GetAttribute("value")}|{level.GetAttribute("feature")}|{level.GetAttribute("locale")}";

    private static string LevelName(XmlElement level) => $"level {Short(level.GetAttribute("value"))}: ";

    private static bool TargetMoves(XmlElement? skill) => Aims(Child(skill, "basic"));

    private static bool Aims(XmlElement? parent) => Value(Child(parent, "autoTargeting"), "autoTargetUseMove") is not ("" or "false");

    // What moves the caster in the skill's <basic>: the client's skill data has the whole skill's there.
    private static string BasicWay(XmlElement skill) => Common(Child(skill, "basic"));

    private static string Common(XmlElement? parent) {
        var way = new List<string>();
        if (Aims(parent)) {
            way.Add($"target {Value(Child(parent, "autoTargeting"), "autoTargetingMaxDistance")}");
        }
        if (Child(parent, "push") is { } push) {
            way.AddRange(Values(push, _ => true));
        }
        if (Child(parent, "glideProperty") is { } glide) {
            way.AddRange(Values(glide, name => !name.StartsWith("ani", StringComparison.Ordinal) && !name.Contains("ffect", StringComparison.Ordinal)));
        }
        return string.Join(';', way);
    }

    private static string Way(XmlElement level, bool targetMoves) {
        var way = new List<string>();
        if (Common(level) is { Length: > 0 } common) {
            way.Add(common);
        }
        XmlElement[] motions = Elements(level).Where(child => child.Name == "motion").ToArray();
        if (targetMoves || Aims(level)) {
            way.Add($"motions {motions.Length}"); // each of them goes to the target
        }
        foreach (XmlElement motion in motions) {
            XmlElement values = Child(motion, "motionProperty") ?? motion;
            if (MoveValues.All(name => Value(values, name).Length == 0)) {
                continue;
            }
            // A move by key goes on as long as the motion is played.
            IEnumerable<string> names = MoveValues.Concat(MoveShape);
            if (Value(values, "keyMove").Length > 0) {
                names = names.Concat(["sequenceName", "sequenceSpeed"]);
            }
            way.Add(string.Join(',', names.Select(name => $"{name}={Value(values, name)}")));
        }
        return string.Join(';', way);
    }

    private static IEnumerable<string> Values(XmlElement element, Func<string, bool> taken) => element.Attributes.OfType<XmlAttribute>()
        .Where(attribute => taken(attribute.Name) && Value(element, attribute.Name).Length > 0)
        .OrderBy(attribute => attribute.Name, StringComparer.Ordinal).Select(attribute => $"{attribute.Name}={Value(element, attribute.Name)}");

    // Alike for 0, 0.0 and a value left out; any text that is no number stays as it is.
    private static string Value(XmlElement? element, string name) {
        string text = element?.GetAttribute(name).Trim() ?? string.Empty;
        double number = Parse(text);
        return !double.IsFinite(number) ? text : number == 0 ? string.Empty : number.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string[] Tokens(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static double Parse(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : double.NaN;

    private static string Short(string text) => text.Length > 40 ? text[..40] + "..." : text;

    private static IEnumerable<XmlElement> Elements(XmlElement element) => element.ChildNodes.OfType<XmlElement>();

    private static XmlElement? Child(XmlElement? element, string name) => element == null ? null : Elements(element).FirstOrDefault(child => child.Name == name);
}
