using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model.ServerWindows;

namespace Maple2.Server.Tests.Game;

// The windows the server describes: which presses count, and that the changes sent lead a client to the same window the
// server has.
public class ServerWindowManagerTests {
    private sealed class Shop : ServerWindow {
        public JsonObject Now = Rows(("sword", 100, true), ("bow", 200, false));
        public readonly List<ServerWindowPress> Pressed = [];
        public Func<ServerWindowPress, ServerWindowReply> OnPress = _ => new ServerWindowReply(true);

        public override string Entry => "shop";
        public override JsonObject Describe(ServerWindowViewer viewer) => (JsonObject) Now.DeepClone();
        public override ServerWindowReply Press(ServerWindowPress press, ServerWindowViewer viewer) {
            Pressed.Add(press);
            return OnPress(press);
        }
    }

    private static JsonObject Rows(params (string Id, int Price, bool On)[] rows) => new() {
        ["title"] = "Shop",
        ["parts"] = new JsonArray(
            new JsonObject { ["part"] = "number", ["id"] = "amount", ["min"] = 1, ["max"] = 9, ["step"] = 2, ["value"] = 1 },
            new JsonObject { ["part"] = "choice", ["id"] = "side", ["options"] = new JsonArray("left", "right") },
            new JsonObject {
                ["part"] = "list", ["id"] = "wares", ["rows"] = new JsonArray(rows.Select(row => (JsonNode) new JsonObject {
                    ["id"] = row.Id, ["title"] = row.Id, ["button"] = new JsonObject { ["id"] = "buy", ["text"] = $"{row.Price}", ["on"] = row.On },
                }).ToArray()),
            }),
        ["foot"] = new JsonArray(new JsonObject { ["id"] = "again", ["text"] = "Again" }),
    };

    // The client's side of the messages: keeps each window as the bodies made it.
    private sealed class Client {
        public readonly Dictionary<uint, (uint Revision, JsonObject Body)> Windows = [];
        public readonly List<(uint Window, uint Act, bool Done, string? Text)> Answers = [];
        public readonly List<byte> Kinds = [];
        public JsonObject? Entries;
        public byte Cause;

        public void Take(byte[] packet) {
            byte kind = packet[3];
            Kinds.Add(kind);
            uint At(int at) => BitConverter.ToUInt32(packet, at);
            switch (kind) {
                case 0:
                    Entries = Body(packet, 5);
                    break;
                case 1:
                    Cause = packet[12];
                    Windows[At(4)] = (At(8), Body(packet, 17));
                    break;
                case 2:
                    (uint revision, JsonObject window) = Windows[At(4)];
                    Assert.That(At(8), Is.EqualTo(revision + 1));
                    Apply(window, Body(packet, 12));
                    Windows[At(4)] = (At(8), window);
                    break;
                case 3:
                    Windows.Remove(At(4));
                    break;
                case 4:
                    Answers.Add((At(4), At(8), packet[12] == 0, Body(packet, 13)["text"]?.GetValue<string>()));
                    break;
            }
        }

        private static JsonObject Body(byte[] packet, int at) {
            Assert.That(BitConverter.ToInt32(packet, at + 1), Is.LessThanOrEqualTo(ServerWindowPacket.MaxBody), "the client drops a longer body");
            var sent = new MemoryStream(packet, at + 9, packet.Length - at - 9);
            return (JsonObject) JsonNode.Parse(packet[at] == 0 ? sent : new DeflateStream(sent, CompressionMode.Decompress))!;
        }
    }

    private static IEnumerable<JsonObject> Parts(JsonObject window) =>
        (window["tabs"] as JsonArray ?? []).Select(tab => tab!["parts"]).Prepend(window["parts"]).OfType<JsonArray>().SelectMany(parts => parts).OfType<JsonObject>();

    // docs/server-windows.md of the client, "Changes": remove, then set, then add.
    private static void Apply(JsonObject window, JsonObject change) {
        JsonArray RowsOf(string part) => (JsonArray) Parts(window).Single(one => (string?) one["id"] == part)["rows"]!;
        foreach (JsonNode? gone in change["remove"] as JsonArray ?? []) {
            string[] at = ((string) gone!).Split('/');
            RowsOf(at[0]).Remove(RowsOf(at[0]).Single(row => (string?) row!["id"] == at[1]));
        }
        foreach (JsonObject set in (change["set"] as JsonArray ?? []).OfType<JsonObject>()) {
            string id = (string) set["id"]!;
            if (id == "foot") {
                window["foot"] = set["buttons"]!.DeepClone();
                continue;
            }
            string[] at = id.Split('/');
            JsonObject target = id == "window" ? window
                : at.Length == 2 ? (JsonObject) RowsOf(at[0]).Single(row => (string?) row!["id"] == at[1])!
                : Parts(window).Concat((window["tabs"] as JsonArray ?? []).OfType<JsonObject>()).Single(one => (string?) one["id"] == id);
            foreach ((string name, JsonNode? value) in set.Where(field => field.Key != "id")) {
                if (value == null) {
                    target.Remove(name);
                } else {
                    target[name] = value.DeepClone();
                }
            }
        }
        foreach (JsonObject add in (change["add"] as JsonArray ?? []).OfType<JsonObject>()) {
            RowsOf((string) add["to"]!).Insert((int) add["at"]!, add["row"]!.DeepClone());
        }
    }

    private readonly Shop shop = new();
    private Client client = null!;
    private ServerWindowManager windows = null!;
    private long now;
    private uint act;

    [SetUp]
    public void SetUp() {
        (now, act) = (10_000, 0);
        client = new Client();
        windows = new ServerWindowManager(writer => client.Take(writer.ToArray()),
            language => new JsonObject { ["entries"] = new JsonArray(new JsonObject { ["id"] = "shop", ["title"] = language == "kr" ? "K" : "E" }) },
            entry => entry == "shop" ? shop : null, () => now);
        shop.Now = Rows(("sword", 100, true), ("bow", 200, false));
        shop.Pressed.Clear();
        shop.OnPress = _ => new ServerWindowReply(true);
    }

    private void Hello(string language = "en") {
        windows.SendOffer();
        windows.Handle(new ServerWindowRequest.Hello(1, language, ["list", "number", "choice"]));
    }

    private uint OpenShop() {
        Hello();
        windows.Handle(new ServerWindowRequest.Ask(++act, "shop"));
        return client.Windows.Keys.Max();
    }

    private static KeyValuePair<string, int>[] Values(int amount = 3, int side = 1) => [new("amount", amount), new("side", side)];

    private bool Press(uint window, uint revision, string row = "sword", KeyValuePair<string, int>[]? values = null, uint? number = null, string part = "wares", string button = "buy") {
        int answers = client.Answers.Count, pressed = shop.Pressed.Count;
        uint sent = number ?? ++act;
        windows.Handle(new ServerWindowRequest.Press(sent, window, revision, part, row, button, values ?? Values()));
        Assert.That(client.Answers, Has.Count.EqualTo(answers + 1), "every press gets one answer");
        Assert.That(client.Answers[^1].Act, Is.EqualTo(sent));
        Assert.That(client.Answers[^1].Done, Is.EqualTo(shop.Pressed.Count == pressed + 1));
        return client.Answers[^1].Done;
    }

    private void Look() {
        now += ServerWindowManager.LookMs;
        windows.Touch();
        windows.Update();
    }

    private void SameAsTheClients(uint window) => Assert.That(JsonNode.DeepEquals(client.Windows[window].Body, JsonNode.Parse(shop.Now.ToJsonString())), Is.True,
        client.Windows[window].Body.ToJsonString());

    [Test]
    public void NothingComes_BeforeTheHello() {
        windows.Handle(new ServerWindowRequest.Hello(1, "en", []));
        windows.SendOffer();
        windows.Handle(new ServerWindowRequest.Ask(1, "shop"));

        Assert.Multiple(() => {
            Assert.That(client.Kinds, Is.EqualTo(new byte[] { 0 }));
            Assert.That(windows.Open(shop, ServerWindowCause.None), Is.False);
        });
    }

    [Test]
    public void TheMenu_ComesAgainInTheClientsLanguage_WhenItDiffers() {
        Hello();
        Assert.That(client.Kinds, Is.EqualTo(new byte[] { 0 }));
        client.Kinds.Clear();
        windows.Handle(new ServerWindowRequest.Hello(1, "kr", []));
        Assert.That(client.Kinds, Is.Empty, "one hello a connection");

        SetUp();
        Hello("kr");
        Assert.That(client.Entries!["entries"]![0]!["title"]!.GetValue<string>(), Is.EqualTo("K"));
    }

    [Test]
    public void APress_ReachesTheWindowOnce_WithItsValues() {
        uint window = OpenShop();
        Assert.That(client.Cause, Is.EqualTo((byte) ServerWindowCause.Act));
        bool first = Press(window, 1);
        bool again = Press(window, 1, number: act);

        Assert.Multiple(() => {
            Assert.That(first, Is.True);
            Assert.That(again, Is.False, "the same press twice");
            Assert.That(shop.Pressed[0].Row, Is.EqualTo("sword"));
            Assert.That(shop.Pressed[0].Values, Is.EqualTo(new Dictionary<string, int> { ["amount"] = 3, ["side"] = 1 }));
        });
    }

    [Test]
    public void APressThatIsNotOnTheWindow_IsRefused() {
        uint window = OpenShop();

        Assert.Multiple(() => {
            Assert.That(Press(window, 1, "bow"), Is.False, "off");
            Assert.That(Press(window, 1, "axe"), Is.False, "no such row");
            Assert.That(Press(window, 1, button: "sell"), Is.False);
            Assert.That(Press(window, 2), Is.False, "a revision that never was");
            Assert.That(Press(window + 1, 1), Is.False);
            Assert.That(Press(window, 1, values: []), Is.False);
            Assert.That(Press(window, 1, values: Values(2)), Is.False, "not a step");
            Assert.That(Press(window, 1, values: Values(11)), Is.False);
            Assert.That(Press(window, 1, values: Values(-1)), Is.False);
            Assert.That(Press(window, 1, values: Values(side: 2)), Is.False);
            Assert.That(Press(window, 1, values: [new("amount", 3), new("amount", 3)]), Is.False);
            Assert.That(Press(window, 1, values: Values(int.MinValue)), Is.False);
            Assert.That(shop.Pressed, Is.Empty);
            Assert.That(Press(window, 1, "", part: "foot", button: "again"), Is.True);
        });
    }

    // The player saw 100 and pressed; the price is 150 by the time the press arrives.
    [Test]
    public void APressOfWhatTheButtonWas_IsRefused_OthersStillCount() {
        shop.Now = Rows(("sword", 100, true), ("bow", 200, true));
        uint window = OpenShop();
        shop.Now = Rows(("sword", 150, true), ("bow", 200, true));
        Look();

        Assert.Multiple(() => {
            Assert.That(client.Windows[window].Revision, Is.EqualTo(2));
            Assert.That(Press(window, 1), Is.False);
            Assert.That(Press(window, 1, "bow"), Is.True);
            Assert.That(Press(window, 2), Is.True);
        });
    }

    [Test]
    public void APressWithTheOldPlacesOfAChoice_IsRefused() {
        uint window = OpenShop();
        shop.Now["parts"]![1]!["options"] = new JsonArray("right", "left");
        Look();

        Assert.Multiple(() => {
            Assert.That(Press(window, 1), Is.False);
            Assert.That(Press(window, 2), Is.True);
        });
    }

    [Test]
    public void ThePresssOwnChange_ComesBeforeItsAnswer() {
        uint window = OpenShop();
        shop.OnPress = _ => {
            shop.Now = Rows(("sword", 100, false), ("bow", 200, false));
            return new ServerWindowReply(true, "Bought");
        };
        client.Kinds.Clear();
        Press(window, 1);

        Assert.Multiple(() => {
            Assert.That(client.Kinds, Is.EqualTo(new byte[] { 2, 4 }));
            Assert.That(client.Answers[^1].Text, Is.EqualTo("Bought"));
        });
        SameAsTheClients(window);
    }

    [Test]
    public void AWindowThatThrows_RefusesThePress_AndTheServerGoesOn() {
        uint window = OpenShop();
        shop.OnPress = _ => throw new InvalidOperationException("test");
        windows.Handle(new ServerWindowRequest.Press(++act, window, 1, "wares", "sword", "buy", Values()));
        Assert.That(client.Answers[^1].Done, Is.False);
    }

    [Test]
    public void LeavingTheField_ForgetsTheWindows_WithoutAWord() {
        uint window = OpenShop();
        client.Kinds.Clear();
        windows.Forget();
        Look();

        Assert.That(client.Kinds, Is.Empty);
        Assert.That(Press(window, 1), Is.False);
    }

    [Test]
    public void AWindowOfTheSameEntry_TakesThePlaceOfTheFirst() {
        uint first = OpenShop();
        windows.Handle(new ServerWindowRequest.Ask(++act, "shop"));
        windows.Handle(new ServerWindowRequest.Ask(act, "shop"));
        windows.Handle(new ServerWindowRequest.Ask(++act, "nothing"));

        Assert.That(client.Windows.Keys, Is.EqualTo(new[] { first + 1 }));
    }

    [Test]
    public void AWindowTheClientLost_ComesWhole_AndAClosedOneNoMore() {
        uint window = OpenShop();
        client.Kinds.Clear();
        windows.Handle(new ServerWindowRequest.Again(window));
        windows.Handle(new ServerWindowRequest.Closed(window));
        windows.Handle(new ServerWindowRequest.Again(window));
        shop.Now["title"] = "Other";
        Look();

        Assert.That(client.Kinds, Is.EqualTo(new byte[] { 1 }));
    }

    [Test]
    public void ChangesAreLookedFor_TwiceASecondAtMost_AndOnlyWhenTouched() {
        uint window = OpenShop();
        Look();
        client.Kinds.Clear();
        for (int i = 0; i < 100; i++) {
            shop.Now["title"] = $"Shop {i}";
            windows.Touch();
            now += 10;
            windows.Update();
        }
        int sent = client.Kinds.Count;
        now += 1000;
        windows.Update();
        shop.Now["title"] = "Not told";
        windows.Update();

        Assert.Multiple(() => {
            Assert.That(sent, Is.InRange(1, 2));
            Assert.That((string?) client.Windows[window].Body["title"], Is.EqualTo("Shop 99"));
        });
    }

    // A countdown that only went on is no change; one that was set anew is.
    [Test]
    public void ACountdown_IsSentOnlyWhenItsEndMoved() {
        JsonObject Counting(long seconds) => new() {
            ["title"] = "Shop", ["parts"] = new JsonArray(new JsonObject { ["part"] = "countdown", ["id"] = "end", ["seconds"] = seconds }),
        };
        shop.Now = Counting(100);
        uint window = OpenShop();
        client.Kinds.Clear();
        now += 29_500;
        shop.Now = Counting(70);
        Look();
        Assert.That(client.Kinds, Is.Empty);

        windows.Handle(new ServerWindowRequest.Again(window));
        Assert.That((long) client.Windows[window].Body["parts"]![0]!["seconds"]!, Is.EqualTo(70));

        shop.Now = Counting(500);
        Look();
        Assert.That((long) client.Windows[window].Body["parts"]![0]!["seconds"]!, Is.EqualTo(500));
    }

    [Test]
    public void AWindowOverTheLimit_IsNotOpened() {
        shop.Now["title"] = new string('a', ServerWindowPacket.MaxBody);
        Hello();
        windows.Handle(new ServerWindowRequest.Ask(1, "shop"));
        Assert.That(client.Windows, Is.Empty);
    }

    // Every row is another one: the change names each row's place too, and is longer than the window itself.
    [Test]
    public void AChangeOverTheLimit_IsSentAsTheWholeWindow() {
        JsonObject Many(char id) => new() {
            ["title"] = "Shop", ["parts"] = new JsonArray(new JsonObject {
                ["part"] = "list", ["id"] = "wares", ["rows"] = new JsonArray(Enumerable.Range(0, 1700).Select(i =>
                    (JsonNode) new JsonObject { ["id"] = $"{id}{i}", ["title"] = "0123456789" }).ToArray()),
            }),
        };
        shop.Now = Many('a');
        uint window = OpenShop();
        shop.Now = Many('b');
        client.Kinds.Clear();
        Look();

        Assert.That(client.Kinds, Is.EqualTo(new byte[] { 1 }));
        Assert.That(client.Windows[window].Revision, Is.EqualTo(2));
        SameAsTheClients(window);
    }

    private static readonly Action<JsonObject>[] Doubled = [
        shown => Wares(shown).Add(new JsonObject { ["id"] = "sword", ["title"] = "sword" }),
        shown => ((JsonArray) shown["parts"]!).Add(new JsonObject { ["part"] = "number", ["id"] = "amount", ["min"] = 1, ["max"] = 9, ["value"] = 1 }),
        shown => ((JsonArray) shown["parts"]!).Add(new JsonObject { ["part"] = "text", ["id"] = "wares", ["text"] = "x" }),
        shown => ((JsonArray) shown["foot"]!).Add(new JsonObject { ["id"] = "again", ["text"] = "Again" }),
        shown => shown["parts"]![0]!["id"] = "foot",
    ];

    private static JsonArray Wares(JsonObject shown) => (JsonArray) shown["parts"]![2]!["rows"]!;

    // An id that is there twice names nothing: the client does not take such a window, and no press could be told apart.
    [Test]
    public void AWindowWithAnIdTwice_IsNotOpened_AndAnOpenOneCloses([Range(0, 4)] int which) {
        Doubled[which](shop.Now);
        Hello();
        windows.Handle(new ServerWindowRequest.Ask(++act, "shop"));
        Assert.That(client.Windows, Is.Empty);

        shop.Now = Rows(("sword", 100, true), ("bow", 200, false));
        windows.Handle(new ServerWindowRequest.Ask(++act, "shop"));
        uint window = client.Windows.Keys.Single();
        shop.OnPress = _ => {
            Doubled[which](shop.Now);
            return new ServerWindowReply(true);
        };
        Assert.That(Press(window, 1), Is.True, "the press was done, and is answered");
        Assert.That(client.Windows, Is.Empty);
    }

    // Any window to any other: the client has the server's window after each, whether it came as a change or whole.
    [Test]
    public void AfterAnyChange_TheClientHasTheServersWindow() {
        var random = new Random(1796);
        JsonObject Part(string id) {
            var part = new JsonObject { ["part"] = "list", ["id"] = id };
            string[] rows = Enumerable.Range(0, 6).Where(_ => random.Next(3) > 0).Select(i => $"r{i}").ToArray();
            if (random.Next(8) == 0) {
                random.Shuffle(rows);
            }
            part["rows"] = new JsonArray(rows.Select(row => {
                var made = new JsonObject { ["id"] = row, ["title"] = $"t{random.Next(3)}" };
                if (random.Next(2) == 0) {
                    made["text"] = "x";
                }
                if (random.Next(2) == 0) {
                    made["button"] = new JsonObject { ["id"] = "b", ["on"] = random.Next(2) == 0 };
                }
                return (JsonNode) made;
            }).ToArray());
            if (random.Next(2) == 0) {
                part["empty"] = "none";
            }
            return part;
        }
        JsonObject Any() {
            var made = new JsonObject { ["title"] = $"w{random.Next(3)}" };
            if (random.Next(6) == 0) {
                made["parts"] = new JsonArray(Part("a"));
            } else {
                made["tabs"] = new JsonArray(new JsonObject { ["id"] = "t1", ["title"] = $"{random.Next(2)}", ["parts"] = new JsonArray(Part("a"), Part("b")) },
                    new JsonObject { ["id"] = "t2", ["title"] = "2", ["parts"] = new JsonArray(Part("c")) });
            }
            if (random.Next(2) == 0) {
                made["foot"] = new JsonArray(new JsonObject { ["id"] = "f", ["text"] = $"{random.Next(2)}" });
            }
            return made;
        }

        shop.Now = Any();
        uint window = OpenShop();
        client.Kinds.Clear();
        for (int i = 0; i < 3000; i++) {
            shop.Now = Any();
            Look();
            if (shop.Now["foot"] == null) {
                // No foot and an empty one are the same to the client.
                if (client.Windows[window].Body["foot"] is JsonArray { Count: 0 }) {
                    client.Windows[window].Body.Remove("foot");
                }
            }
            SameAsTheClients(window);
        }
        Assert.That(client.Kinds.Count(kind => kind == 2), Is.GreaterThan(1000));
        Assert.That(client.Kinds.Count(kind => kind == 1), Is.GreaterThan(100));
    }
}
