using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model.ServerWindows;
using Serilog;

namespace Maple2.Server.Game.Manager;

// The windows one connection was sent (the extension ServerWindows): their numbers and revisions, what changed since, and
// which presses count. A window belongs to the connection and to the field it was opened in; both sides forget it when the
// player leaves the field. The windows themselves are ServerWindow classes.
public sealed class ServerWindowManager {
    // One is shown and one waits as a notice.
    public const int MaxOpen = 2;
    // The least time between two looks for changes; the client takes 100 bodies in 10 s.
    public const long LookMs = 500;

    private sealed class Page(ServerWindow window, uint number, ServerWindowForm form) {
        public readonly ServerWindow Window = window;
        public readonly uint Number = number;
        public uint Revision = 1;
        public ServerWindowForm Form = form;
        public Dictionary<(string Part, string Row, string Button), (bool On, string Does, uint Since)> Buttons = [];
        public Dictionary<string, (long Min, long Max, long Step, string? Options, uint Since)> Values = [];

        // What a press may name in the form, and since which revision it means the same.
        public void Note() {
            Buttons = Form.Buttons().ToDictionary(button => (button.Part, button.Row, button.Button), button =>
                (button.On, button.Does, Buttons.TryGetValue((button.Part, button.Row, button.Button), out var was) && was.Does == button.Does ? was.Since : Revision));
            Values = Form.Values().ToDictionary(value => value.Part, value =>
                (value.Min, value.Max, value.Step, value.Options, Values.TryGetValue(value.Part, out var was) && was.Options == value.Options ? was.Since : Revision));
        }
    }

    private readonly Action<ByteWriter> send;
    private readonly Func<string, JsonObject> entries;
    private readonly Func<string, ServerWindow?> make;
    private readonly Func<long> clock;
    private readonly ILogger logger = Log.Logger.ForContext<ServerWindowManager>();

    // Held for the state below only, never while a window acts on a press (that may store to the database).
    private readonly object gate = new();
    private readonly List<Page> pages = [];
    private ServerWindowViewer? viewer;
    private JsonObject? offered;
    private uint lastNumber;
    private uint lastAct;
    private long nextLook;
    private volatile bool touched;

    // entries: the menu's entries in a language, { "entries": [ { "id", "title" } ] }. make: a new window for an entry,
    // null when there is none. clock: milliseconds that never go back.
    public ServerWindowManager(Action<ByteWriter> send, Func<string, JsonObject> entries, Func<string, ServerWindow?> make, Func<long> clock) {
        this.send = send;
        this.entries = entries;
        this.make = make;
        this.clock = clock;
    }

    // The menu's entries, at the end of the entry to a field server. The first one also asks the client to say hello.
    public void SendOffer() {
        lock (gate) {
            offered = entries(viewer?.Language ?? "");
            send(ServerWindowPacket.Offer(offered));
        }
    }

    // Something a window shows may have changed. From any thread; the next Update looks.
    public void Touch() => touched = true;

    // The field's tick.
    public void Update() {
        if (!touched) {
            return;
        }
        lock (gate) {
            if (clock() < nextLook) {
                return;
            }
            touched = false;
            foreach (Page page in pages.ToArray()) {
                Renew(page);
            }
        }
    }

    // The player left the field: the client closed its windows without a word.
    public void Forget() {
        lock (gate) {
            pages.Clear();
        }
    }

    public void Handle(ServerWindowRequest request) {
        switch (request) {
            case ServerWindowRequest.Hello hello:
                Hello(hello);
                break;
            case ServerWindowRequest.Ask ask:
                Ask(ask);
                break;
            case ServerWindowRequest.Press press:
                Press(press);
                break;
            case ServerWindowRequest.Closed closed:
                lock (gate) {
                    pages.RemoveAll(page => page.Number == closed.Window);
                }
                break;
            case ServerWindowRequest.Again again:
                lock (gate) {
                    if (Find(again.Window) is { } page) {
                        SendOpen(page, ServerWindowCause.None, 0, page.Form.Body(clock()));
                    }
                }
                break;
        }
    }

    // Opens a window; false when the client has not said hello or the window cannot be described. act: the ask or press
    // it answers, for ServerWindowCause.Act. Without a cause (None) the client shows a notice first, 3 a minute.
    public bool Open(ServerWindow window, ServerWindowCause cause, uint act = 0) {
        lock (gate) {
            if (viewer == null) {
                return false;
            }
            long now = clock();
            if (Describe(window, null, now) is not var (form, body)) {
                return false;
            }
            foreach (Page same in pages.Where(page => page.Window.Entry == window.Entry).ToArray()) {
                Close(same);
            }
            while (pages.Count >= MaxOpen) {
                Close(pages[0]);
            }
            var page = new Page(window, ++lastNumber, form);
            page.Note();
            pages.Add(page);
            SendOpen(page, cause, act, body);
            return true;
        }
    }

    public void Close(ServerWindow window) {
        lock (gate) {
            foreach (Page page in pages.Where(page => page.Window == window).ToArray()) {
                Close(page);
            }
        }
    }

    // A client says hello once, to the first offer of its connection.
    private void Hello(ServerWindowRequest.Hello hello) {
        lock (gate) {
            if (offered == null || viewer != null) {
                return;
            }
            viewer = new ServerWindowViewer(hello.Language, hello.Parts.ToImmutableHashSet());
            JsonObject own = entries(viewer.Language);
            if (!JsonNode.DeepEquals(own, offered)) {
                offered = own;
                send(ServerWindowPacket.Offer(own));
            }
        }
    }

    private void Ask(ServerWindowRequest.Ask ask) {
        lock (gate) {
            if (viewer == null || ask.Act <= lastAct) {
                return;
            }
            lastAct = ask.Act;
        }
        if (make(ask.Entry) is { } window) {
            Open(window, ServerWindowCause.Act, ask.Act);
        }
    }

    // Every press gets one answer. What the press changed goes out before it, so the button the client frees again
    // already shows the new state.
    private void Press(ServerWindowRequest.Press press) {
        ServerWindow? window;
        ServerWindowViewer? sees;
        ServerWindowPress? meant;
        lock (gate) {
            meant = Meant(press, out window);
            sees = viewer;
        }

        ServerWindowReply reply = ServerWindowReply.Refused;
        if (meant != null && window != null && sees != null) {
            try {
                reply = window.Press(meant, sees);
            } catch (Exception ex) {
                logger.Error(ex, "Server window {Entry}: button {Part}/{Row}/{Button} threw", window.Entry, press.Part, press.Row, press.Button);
            }
        }

        lock (gate) {
            if (Find(press.Window) is { } page) {
                Renew(page);
            }
            send(ServerWindowPacket.Answer(press.Window, press.Act, reply.Done, reply.Text));
        }
    }

    // The press, when it is one the player can have meant: new, on a window that is open, on a button that is on and
    // does what it did in the revision the press names, with a value inside its limits for each number and choice.
    private ServerWindowPress? Meant(ServerWindowRequest.Press press, out ServerWindow? window) {
        window = null;
        if (press.Act <= lastAct) {
            return null;
        }
        lastAct = press.Act;
        if (Find(press.Window) is not { } page || press.Revision > page.Revision
            || !page.Buttons.TryGetValue((press.Part, press.Row, press.Button), out var button) || !button.On || press.Revision < button.Since
            || press.Values.Count != page.Values.Count) {
            return null;
        }
        var values = new Dictionary<string, int>();
        foreach ((string part, int value) in press.Values) {
            if (!page.Values.TryGetValue(part, out var limits) || value < limits.Min || value > limits.Max || (value - limits.Min) % limits.Step != 0
                || press.Revision < limits.Since || !values.TryAdd(part, value)) {
                return null;
            }
        }
        window = page.Window;
        return new ServerWindowPress(press.Part, press.Row, press.Button, values);
    }

    // Sends what changed of a window since it was last described.
    private void Renew(Page page) {
        long now = clock();
        nextLook = now + LookMs;
        if (Describe(page.Window, page.Form, now) is not var (form, body)) {
            Close(page);
            return;
        }
        JsonObject? change;
        bool whole;
        try {
            change = form.Change(page.Form, now, out whole);
        } catch (Exception ex) {
            logger.Error(ex, "Server window {Entry} could not be compared", page.Window.Entry);
            Close(page);
            return;
        }
        if (change == null && !whole) {
            return;
        }
        page.Form = form;
        page.Revision++;
        page.Note();
        // A change names each row's place, so it can be longer than the window itself.
        if (change == null || ServerWindowPacket.Bytes(change) is not { Length: <= ServerWindowPacket.MaxBody } bytes) {
            SendOpen(page, ServerWindowCause.None, 0, body);
        } else {
            send(ServerWindowPacket.Change(page.Number, page.Revision, bytes));
        }
    }

    private (ServerWindowForm Form, byte[] Body)? Describe(ServerWindow window, ServerWindowForm? before, long now) {
        try {
            ServerWindowForm form = ServerWindowForm.Of(window.Describe(viewer!), now, before);
            form.Check();
            byte[] body = form.Body(now);
            if (body.Length <= ServerWindowPacket.MaxBody) {
                return (form, body);
            }
            logger.Error("Server window {Entry} is {Size} bytes, over {Most}", window.Entry, body.Length, ServerWindowPacket.MaxBody);
        } catch (Exception ex) {
            logger.Error(ex, "Server window {Entry} could not be described", window.Entry);
        }
        return null;
    }

    private void SendOpen(Page page, ServerWindowCause cause, uint act, byte[] body) =>
        send(ServerWindowPacket.Open(page.Number, page.Revision, cause, act, body));

    private void Close(Page page) {
        pages.Remove(page);
        send(ServerWindowPacket.Close(page.Number));
    }

    private Page? Find(uint number) => pages.Find(page => page.Number == number);
}
