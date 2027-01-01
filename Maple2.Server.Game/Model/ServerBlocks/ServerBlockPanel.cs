using System.Text.Json.Nodes;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model.ServerWindows;

namespace Maple2.Server.Game.Model.ServerBlocks;

// A panel on the HUD or the filling of a place, as one player has it. Made by ServerBlockManager.Show; every change goes
// through the manager, which sends it in its time.
public sealed class ServerBlockPanel {
    internal readonly ServerBlockManager Owner;
    internal readonly Action<ServerBlockPress>? Pressed;
    internal readonly Dictionary<ushort, ServerBlockValue> Values = [];
    internal readonly SortedSet<ushort> Changed = [];
    internal long NextValues;
    internal bool Unsent = true;
    // The body, or its name in the pack.
    internal byte[] Body = [];
    internal string? PackName;
    internal ServerBlockPlace? Place;
    internal Dictionary<(string Part, string Row, string Button), bool> Buttons = [];
    internal Dictionary<string, (long Min, long Max, long Step)> Inputs = [];
    internal Dictionary<string, (ushort First, int Count)> Numbers = [];

    public readonly uint Number;
    // Until the next map; else until the connection ends or Hide.
    public readonly bool ForMap;
    public string Where { get; internal set; } = "";
    public uint State { get; internal set; }
    // The client said it is not on the screen; changed values wait until it is.
    public bool Hidden { get; internal set; }
    public bool Gone { get; internal set; }
    // The player opened the window of the game this fills.
    public Action? Opened { get; set; }

    internal ServerBlockPanel(ServerBlockManager owner, uint number, bool forMap, Action<ServerBlockPress>? pressed) {
        Owner = owner;
        Number = number;
        ForMap = forMap;
        Pressed = pressed;
    }

    // A value the body declares in "values", at its place in the row when it is one of several. False: there is none.
    public bool Set(string value, long whole, int index = 0) => Owner.Set(this, value, index, whole, null);
    public bool Set(string value, string text, int index = 0) => Owner.Set(this, value, index, 0, text);

    // Another body for the same panel, its values start anew.
    public bool Renew(JsonObject body) => Owner.Renew(this, body, null);

    public void Hide() => Owner.Hide(this);

    // Throws when the body is none the client would take.
    internal static (ServerWindowForm Form, Dictionary<string, (ushort, int)> Numbers, int Count) Read(JsonObject body) {
        ServerWindowForm form = ServerWindowForm.Fixed(body);
        form.Check();
        var numbers = new Dictionary<string, (ushort, int)>();
        int next = 0;
        foreach (JsonNode? declared in body["values"] as JsonArray ?? []) {
            string id = (string?) declared?["id"] ?? "";
            int count = (int?) declared?["count"] ?? 1;
            if (!ServerWindowRequest.IsName(id) || count < 1 || count > ServerBlockLimits.ValueNumbers - next || !numbers.TryAdd(id, ((ushort) next, count))) {
                throw new FormatException($"the value \"{id}\" is there twice, has no name or is one too many");
            }
            next += count;
        }
        return (form, numbers, next);
    }
}
