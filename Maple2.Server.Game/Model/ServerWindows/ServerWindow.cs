using System.Text.Json.Nodes;

namespace Maple2.Server.Game.Model.ServerWindows;

// A window the server describes and the client draws (the extension ServerWindows). A kind of window is a class of this:
// it says what the window shows now, and does what a button means. ServerWindowManager keeps its number and revision,
// sends what changed and refuses presses that are late, doubled or not on the window.
public abstract class ServerWindow {
    // The menu entry it belongs to: one window of an entry is open at a time.
    public abstract string Entry { get; }

    // The whole window as it is now, made from the server's own state: { "title", "parts" or "tabs", "foot" }. Called
    // again whenever something may have changed; what differs from the last time is sent. A countdown's "seconds" are
    // those left now. viewer: the client's language and the parts it can draw.
    public abstract JsonObject Describe(ServerWindowViewer viewer);

    // A button that is on the window and on, pressed once. Runs on the field's thread. What it does is decided from the
    // server's state alone; the values are the player's wishes, inside the limits the window gave.
    public abstract ServerWindowReply Press(ServerWindowPress press, ServerWindowViewer viewer);
}

public sealed record ServerWindowViewer(string Language, IReadOnlySet<string> Parts);

// Part "foot" is a button of the foot; the row is empty outside a list. A choice's value is the place of its option.
public sealed record ServerWindowPress(string Part, string Row, string Button, IReadOnlyDictionary<string, int> Values);

// Text: a line the window shows for a while; without one a refusal shows the client's own words.
public readonly record struct ServerWindowReply(bool Done, JsonNode? Text = null) {
    public static ServerWindowReply Refused => new(false);
}
