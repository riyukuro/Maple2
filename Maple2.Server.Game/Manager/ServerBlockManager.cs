using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model.ServerBlocks;
using Maple2.Server.Game.Model.ServerWindows;
using Serilog;

namespace Maple2.Server.Game.Manager;

// The panels, fillings, marks and words one connection has of this server's own features (the extension ServerBlocks).
// A feature says how things should be; this sends it within the client's limits: what changes faster is sent as it is at
// the next turn, never dropped. Only what this client's hello named is taken: every method then returns false or null, and
// the feature shows a window instead, or nothing. From any thread; presses come on the field thread.
public sealed class ServerBlockManager {
    // A little wider than the client's own count, whose clock is another one.
    private const long ShowsMs = ServerBlockLimits.ShowsMs + 500;
    private const string Hud = "hud";

    private readonly ServerBlockRequest.Hello hello;
    private readonly Action<ByteWriter> send;
    private readonly Func<long> clock;
    private readonly ImmutableArray<ServerBlockPlace> places;
    private readonly ILogger logger = Log.Logger.ForContext<ServerBlockManager>();

    private sealed class Mark(byte[] body, bool tag) {
        public byte[] Body = body;
        public bool Tag = tag;
        public (int X, int Y, int Z)? At;
        public bool PutUnsent = true;
        public bool MoveUnsent;
    }

    // Held for the state below only, never while a feature acts on a press.
    private readonly object gate = new();
    private readonly List<ServerBlockPanel> panels = [];
    private readonly SortedDictionary<uint, Mark> marks = [];
    private readonly HashSet<uint> marksGone = [];
    private readonly Dictionary<string, byte[]?> words = [];
    private readonly Dictionary<string, int> wordSizes = [];
    private readonly List<string> wordsUnsent = [];
    private readonly Queue<long> shows = new();
    private Budget valueBytes = new(ServerBlockLimits.ValuesPerSecond, ServerBlockLimits.ValuesAtOnce);
    private Budget markBytes = new(ServerBlockLimits.MarksPerSecond, ServerBlockLimits.MarksAtOnce);
    private Budget wordOrders = new(ServerBlockLimits.WordsPerSecond, ServerBlockLimits.WordsAtOnce);
    private uint lastNumber;
    private long nextMarks;
    private bool clearMarks;
    private bool entering = true;
    private volatile bool again;

    private readonly bool hasPack;

    public string Language => hello.Language;
    public bool Phone => hello.Phone;
    // The player stands in a map, after each change of it. Marks and the panels of the map before are gone: set them here.
    public event Action? Entered;

    // clock: milliseconds that never go back. places: for tests, else every place this server knows. hasPack: the client
    // said it runs with the pack this server offers.
    public ServerBlockManager(ServerBlockRequest.Hello hello, Action<ByteWriter> send, Func<long> clock, ImmutableArray<ServerBlockPlace>? places = null, bool hasPack = false) {
        this.hasPack = hasPack;
        this.hello = hello;
        this.send = send;
        this.clock = clock;
        this.places = places ?? ServerBlockPlace.All;
    }

    public bool Knows(ServerBlockGroup group, string name, int version = 1) => hello.Has(group, name, version);

    // Shows a panel or fills a place ("where" in the body: "hud", or "place:" with the place's name and, from its second
    // version on, "/" and the version). Null when this client does not know all of it, when there are as many as it can
    // have, or when the body is wrong (then with a line in the log).
    public ServerBlockPanel? Show(JsonObject body, bool forMap = false, Action<ServerBlockPress>? pressed = null) => Add(body, null, forMap, pressed);

    // The same with a body of the server's pack: blocks/panels/<name>.json, which body must be. A client that has the pack
    // gets its name, any other the body.
    public ServerBlockPanel? ShowFromPack(string name, JsonObject body, bool forMap = false, Action<ServerBlockPress>? pressed = null) =>
        ServerWindowRequest.IsName(name) ? Add(body, hasPack ? name : null, forMap, pressed) : null;

    // A mark at a place of the present map or at an object: the mark as the client reads it, without its "id".
    public bool Put(uint id, JsonObject mark) {
        if (id == 0 || !KnowsMark(mark)) {
            return false;
        }
        var named = (JsonObject) mark.DeepClone();
        named["id"] = id;
        byte[] body = ServerWindowPacket.Bytes(named);
        bool tag = (mark["show"] as JsonArray)?.Any(at => (string?) at == "tag") ?? false;
        lock (gate) {
            int others = marks.Count(other => other.Key != id && other.Value.Tag == tag);
            if (body.Length > ServerBlockLimits.MarkBody || others >= (tag ? ServerBlockLimits.MarksOnTags : ServerBlockLimits.MarksAtPlaces)) {
                logger.Warning("Server blocks: mark {Id} is left out, {Size} bytes beside {Others} others", id, body.Length, others);
                return false;
            }
            marks[id] = new Mark(body, tag);
            marksGone.Remove(id);
            return true;
        }
    }

    public bool Move(uint id, int x, int y, int z) {
        lock (gate) {
            if (!marks.TryGetValue(id, out Mark? mark) || Math.Max(Far(x), Math.Max(Far(y), Far(z))) > ServerBlockLimits.Coordinate) {
                return false;
            }
            if (mark.At != (x, y, z)) {
                mark.At = (x, y, z);
                mark.MoveUnsent = true;
            }
            return true;
        }

        static long Far(int at) => Math.Abs((long) at);
    }

    public void Remove(uint id) {
        lock (gate) {
            if (marks.Remove(id, out Mark? mark) && !(mark.PutUnsent && clearMarks)) {
                marksGone.Add(id);
            }
        }
    }

    public void RemoveMarks() {
        lock (gate) {
            marks.Clear();
            marksGone.Clear();
            clearMarks = true;
        }
    }

    // A word with its values; false when the client does not know it or all words together are too long.
    public bool Word(string name, JsonNode values, int version = 1) {
        if (!Knows(ServerBlockGroup.Word, name, version)) {
            return false;
        }
        byte[] body = ServerWindowPacket.Bytes(values);
        lock (gate) {
            if (wordSizes.Sum(word => word.Key == name ? 0 : word.Value) + body.Length > ServerBlockLimits.WordBodies) {
                logger.Warning("Server blocks: the word {Name} is left out, {Size} bytes are too many", name, body.Length);
                return false;
            }
            wordSizes[name] = body.Length;
            Say(name, body);
            return true;
        }
    }

    // Back to how the client has it.
    public void WordBack(string name) {
        lock (gate) {
            if (wordSizes.Remove(name)) {
                Say(name, null);
            }
        }
    }

    // What came due goes out. inField: the client has its map, so what belongs to a map can go as well.
    public void Update(bool inField) {
        if (inField && entering) {
            entering = false;
            Run(Entered);
        }
        lock (gate) {
            long now = clock();
            if (again) {
                again = false;
                Forgotten();
            }
            SendWords(now);
            foreach (ServerBlockPanel panel in panels) {
                if (inField || !panel.ForMap) {
                    SendPanel(panel, now);
                }
            }
            if (inField) {
                SendMarks(now);
            }
        }
    }

    // The player leaves the map: the client drops its marks and panels without a word.
    public void LeaveField() {
        lock (gate) {
            foreach (ServerBlockPanel panel in panels.Where(panel => panel.ForMap)) {
                panel.Gone = true;
            }
            panels.RemoveAll(panel => panel.ForMap);
            marks.Clear();
            marksGone.Clear();
            clearMarks = false;
            entering = true;
        }
    }

    // The client may miss values and marks: all of them go out again at the next Update.
    public void SendAgain() => again = true;

    public void Handle(ServerBlockRequest request) {
        switch (request) {
            case ServerBlockRequest.Press press:
                ServerBlockPress? meant;
                lock (gate) {
                    meant = Meant(press);
                }
                if (meant != null) {
                    Run(() => meant.Panel.Pressed?.Invoke(meant));
                }
                break;
            case ServerBlockRequest.Asked asked:
                ServerBlockPanel? panel;
                lock (gate) {
                    panel = Find(asked.Panel);
                    if (panel != null && asked.What != ServerBlockRequest.Sight.Opened) {
                        panel.Hidden = asked.What == ServerBlockRequest.Sight.Hidden;
                    }
                }
                if (panel is { Place: not null } && asked.What == ServerBlockRequest.Sight.Opened) {
                    Run(panel.Opened);
                }
                break;
        }
    }

    internal bool Set(ServerBlockPanel panel, string id, int index, long whole, string? text) {
        lock (gate) {
            if (panel.Gone || !panel.Numbers.TryGetValue(id, out var numbers) || index < 0 || index >= numbers.Count || text?.Length > ServerBlockLimits.ValueText) {
                return false;
            }
            var value = new ServerBlockValue((ushort) (numbers.First + index), whole, text);
            if (!panel.Values.TryGetValue(value.Number, out ServerBlockValue old) || old != value) {
                panel.Values[value.Number] = value;
                panel.Changed.Add(value.Number);
            }
            return true;
        }
    }

    internal bool Renew(ServerBlockPanel panel, JsonObject body, string? packName) {
        lock (gate) {
            if (panel.Gone || !Describe(panel, body, packName)) {
                return false;
            }
            TakePlace(panel);
            return true;
        }
    }

    internal void Hide(ServerBlockPanel panel) {
        lock (gate) {
            if (panel.Gone) {
                return;
            }
            Drop(panel);
        }
    }

    private ServerBlockPanel? Add(JsonObject body, string? packName, bool forMap, Action<ServerBlockPress>? pressed) {
        lock (gate) {
            var panel = new ServerBlockPanel(this, lastNumber + 1, forMap, pressed);
            if (!Describe(panel, body, packName)) {
                return null;
            }
            lastNumber++;
            TakePlace(panel);
            panels.Add(panel);
            return panel;
        }
    }

    // A place has one filling: what another panel had there goes.
    private void TakePlace(ServerBlockPanel panel) {
        if (panel.Place != null && panels.Find(other => other != panel && other.Where == panel.Where) is { } before) {
            Drop(before);
        }
    }

    // Gives the panel this body; false, and nothing changed, when it cannot have it.
    private bool Describe(ServerBlockPanel panel, JsonObject body, string? packName) {
        try {
            string where = (string?) body["where"] ?? "";
            ServerBlockPlace? place = null;
            if (where != Hud && (place = PlaceOf(where)) == null || !Knows(ServerBlockGroup.Place, place?.Name ?? Hud, place?.Version ?? 1)) {
                return false;
            }
            (ServerWindowForm form, var numbers, int count) = ServerBlockPanel.Read(body);
            if (!form.Kinds().All(part => part.Version is > 0 and <= byte.MaxValue && Knows(ServerBlockGroup.Part, part.Kind, (int) part.Version))) {
                return false;
            }
            byte[] bytes = ServerWindowPacket.Bytes(body);
            List<ServerBlockPanel> others = panels.Where(other => other != panel && (place == null || other.Where != where)).ToList();
            string? wrong = bytes.Length > (place == null ? ServerBlockLimits.HudBody : ServerBlockLimits.PlaceBody) ? "its body is too long"
                : bytes.Length + others.Sum(other => other.Body.Length) > ServerBlockLimits.HeldBodies ? "all bodies together are too long"
                : count + others.Sum(other => other.Numbers.Values.Sum(value => value.Count)) > ServerBlockLimits.ValueNumbers ? "all values together are too many"
                : others.Count(other => other.Place == null == (place == null)) >= (place == null ? ServerBlockLimits.HudPanels : ServerBlockLimits.Places)
                    ? "there are as many as the client takes" : null;
            if (wrong != null) {
                logger.Warning("Server blocks: a panel for {Where} is left out, {Wrong}", where, wrong);
                return false;
            }
            var buttons = form.Buttons().ToDictionary(button => (button.Part, button.Row, button.Button), button => button.On);
            var inputs = form.Values().ToDictionary(value => value.Part, value => (value.Min, value.Max, value.Step));
            foreach (ServerBlockHands hands in place?.Hands ?? []) {
                if (inputs.ContainsKey(hands.Name)) {
                    throw new FormatException($"the place hands over \"{hands.Name}\" itself");
                }
            }
            (panel.Body, panel.PackName, panel.Where, panel.Place) = (bytes, packName, where, place);
            (panel.Buttons, panel.Inputs, panel.Numbers) = (buttons, inputs, numbers);
            panel.Values.Clear();
            panel.Changed.Clear();
            panel.State++;
            panel.Unsent = true;
            return true;
        } catch (Exception ex) {
            logger.Error(ex, "Server blocks: a panel could not be described");
            return false;
        }
    }

    private ServerBlockPlace? PlaceOf(string where) {
        const string prefix = "place:";
        if (!where.StartsWith(prefix, StringComparison.Ordinal)) {
            return null;
        }
        string[] name = where[prefix.Length..].Split('/');
        int version = 1;
        return name.Length > 2 || name.Length == 2 && !int.TryParse(name[1], out version)
            ? null : places.FirstOrDefault(place => place.Name == name[0] && place.Version == version);
    }

    // Each spot it is shown at is a place the client named ("mark.world"), and its sign one it can draw.
    private bool KnowsMark(JsonObject mark) {
        try {
            return mark["show"] is JsonArray { Count: > 0 } show && show.All(at => Knows(ServerBlockGroup.Place, $"mark.{(string?) at}"))
                   && ((string?) mark["picture"]?["sign"] is not { } sign || Knows(ServerBlockGroup.Sign, sign));
        } catch (Exception ex) when (ex is InvalidOperationException or FormatException) {
            return false;
        }
    }

    // The press, when the player can have meant it: of a panel in the state that was sent last, of a button that is there
    // and on, with every value the panel and its place hand over and no other, each in its range.
    private ServerBlockPress? Meant(ServerBlockRequest.Press press) {
        if (Find(press.Panel) is not { } panel || press.State != panel.State
            || !panel.Buttons.TryGetValue((press.Part, press.Row, press.Button), out bool on) || !on) {
            return null;
        }
        ImmutableArray<ServerBlockHands> hands = panel.Place?.Hands ?? [];
        if (press.Values.Count != panel.Inputs.Count + hands.Length) {
            return null;
        }
        var numbers = new Dictionary<string, long>();
        var texts = new Dictionary<string, string>();
        foreach ((string name, (long min, long max, long step)) in panel.Inputs) {
            if (!press.Values.TryGetValue(name, out ServerBlockRequest.Handed value) || value.Text != null || value.Whole < min || value.Whole > max
                || (value.Whole - min) % step != 0) {
                return null;
            }
            numbers[name] = value.Whole;
        }
        foreach (ServerBlockHands hand in hands) {
            if (!press.Values.TryGetValue(hand.Name, out ServerBlockRequest.Handed value) || value.Text == null == hand.Text) {
                return null;
            }
            long measured = value.Text?.Length ?? value.Whole;
            if (measured < hand.Least || measured > hand.Most) {
                return null;
            }
            if (value.Text != null) {
                texts[hand.Name] = value.Text;
            } else {
                numbers[hand.Name] = value.Whole;
            }
        }
        return new ServerBlockPress(panel, press.Part, press.Row, press.Button, numbers, texts);
    }

    // Only one the client has: what was not sent yet takes no press and is not seen.
    private ServerBlockPanel? Find(uint number) => panels.Find(panel => panel.Number == number && !panel.Unsent);

    private void Drop(ServerBlockPanel panel) {
        panels.Remove(panel);
        panel.Gone = true;
        // State 1 that is unsent was never there.
        if (!panel.Unsent || panel.State > 1) {
            send(ServerBlockPacket.Hide(panel.Number));
        }
    }

    private void Say(string name, byte[]? body) {
        words[name] = body;
        if (!wordsUnsent.Contains(name)) {
            wordsUnsent.Add(name);
        }
    }

    private void SendWords(long now) {
        int sent = 0;
        while (sent < wordsUnsent.Count && wordOrders.Take(1, now)) {
            string name = wordsUnsent[sent++];
            words.Remove(name, out byte[]? body);
            send(ServerBlockPacket.Word(name, body));
        }
        wordsUnsent.RemoveRange(0, sent);
    }

    private void SendPanel(ServerBlockPanel panel, long now) {
        if (panel.Unsent) {
            while (shows.TryPeek(out long first) && now - first >= ShowsMs) {
                shows.Dequeue();
            }
            if (shows.Count >= ServerBlockLimits.Shows) {
                return;
            }
            shows.Enqueue(now);
            panel.Unsent = false;
            panel.Hidden = false;
            send(panel.PackName == null
                ? ServerBlockPacket.Show(panel.Number, panel.State, panel.ForMap, panel.Body)
                : ServerBlockPacket.ShowFromPack(panel.Number, panel.State, panel.ForMap, panel.PackName));
        }
        if (panel.Changed.Count == 0 || panel.Hidden || now < panel.NextValues) {
            return;
        }
        var values = new List<ServerBlockValue>();
        int size = 12;
        foreach (ushort number in panel.Changed) {
            ServerBlockValue value = panel.Values[number];
            if (size + value.Size > ServerBlockLimits.ValuesPacket) {
                break;
            }
            size += value.Size;
            values.Add(value);
        }
        if (!valueBytes.Take(size, now)) {
            return;
        }
        panel.NextValues = now + ServerBlockLimits.ValuesEveryMs;
        foreach (ServerBlockValue value in values) {
            panel.Changed.Remove(value.Number);
        }
        send(ServerBlockPacket.Values(panel.Number, panel.State, values));
    }

    private void SendMarks(long now) {
        if (now < nextMarks || !clearMarks && marksGone.Count == 0 && !marks.Values.Any(mark => mark.PutUnsent || mark.MoveUnsent)) {
            return;
        }
        var changes = new List<ServerBlockMark>();
        int size = 4;
        if (clearMarks) {
            Fits(new ServerBlockMark(ServerBlockMark.Act.RemoveAll, 0));
        }
        foreach (uint id in marksGone) {
            if (!Fits(new ServerBlockMark(ServerBlockMark.Act.Remove, id))) {
                break;
            }
        }
        foreach ((uint id, Mark mark) in marks) {
            if (mark.PutUnsent && !Fits(new ServerBlockMark(ServerBlockMark.Act.Put, id, mark.Body))
                || mark is { MoveUnsent: true, At: var (x, y, z) } && !Fits(new ServerBlockMark(ServerBlockMark.Act.Move, id, X: x, Y: y, Z: z))) {
                break;
            }
        }
        if (!markBytes.Take(size, now)) {
            return;
        }
        nextMarks = now + ServerBlockLimits.MarksEveryMs;
        foreach (ServerBlockMark change in changes) {
            switch (change.Does) {
                case ServerBlockMark.Act.RemoveAll:
                    clearMarks = false;
                    break;
                case ServerBlockMark.Act.Remove:
                    marksGone.Remove(change.Id);
                    break;
                case ServerBlockMark.Act.Put:
                    marks[change.Id].PutUnsent = false;
                    break;
                case ServerBlockMark.Act.Move:
                    marks[change.Id].MoveUnsent = false;
                    break;
            }
        }
        send(ServerBlockPacket.Marks(changes));

        bool Fits(ServerBlockMark change) {
            if (size + change.Size > ServerBlockLimits.MarksPacket) {
                return false;
            }
            size += change.Size;
            changes.Add(change);
            return true;
        }
    }

    // Values and marks as if none had been sent.
    private void Forgotten() {
        foreach (ServerBlockPanel panel in panels) {
            panel.Changed.UnionWith(panel.Values.Keys);
            panel.NextValues = 0;
        }
        clearMarks = true;
        marksGone.Clear();
        foreach (Mark mark in marks.Values) {
            mark.PutUnsent = true;
            mark.MoveUnsent = mark.At != null;
        }
    }

    private void Run(Action? feature) {
        try {
            feature?.Invoke();
        } catch (Exception ex) {
            logger.Error(ex, "Server blocks: a feature failed");
        }
    }

    // So many a second, and at most atOnce after a pause.
    private struct Budget(int perSecond, int atOnce) {
        private double left = atOnce;
        private long last = long.MinValue;

        public bool Take(int count, long now) {
            if (last != long.MinValue) {
                left = Math.Min(atOnce, left + Math.Max(0, now - last) * perSecond / 1000.0);
            }
            last = now;
            if (left < count) {
                return false;
            }
            left -= count;
            return true;
        }
    }
}
