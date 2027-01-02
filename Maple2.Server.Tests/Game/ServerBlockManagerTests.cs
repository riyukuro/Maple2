using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model.ServerBlocks;
using Maple2.Server.Tests.Core;

namespace Maple2.Server.Tests.Game;

// What a feature shows through the blocks: only what this client knows, within the client's limits with nothing lost, and
// only presses a player can have meant.
public class ServerBlockManagerTests {
    private static readonly ServerBlockPlace[] Places = [
        new("bag.tabs", 2, [new ServerBlockHands("slot", false, 0, 47), new ServerBlockHands("note", true, 1, 5)]),
        .. Enumerable.Range(0, 12).Select(i => new ServerBlockPlace($"p{i}", 1, [])),
    ];

    private static readonly (int, string, int)[] All = [
        (0, "text", 1), (0, "bar", 1), (0, "bar", 2), (0, "number", 1), (0, "list", 1), (1, "hud", 1), (1, "bag.tabs", 2), (1, "mark.world", 1), (1, "mark.tag", 1),
        (2, "goal", 1), (3, "boss", 1), (3, "sky", 1), .. Enumerable.Range(0, 12).Select(i => (1, $"p{i}", 1)),
        .. Enumerable.Range(0, 12).Select(i => (3, $"w{i}", 1)),
    ];

    // The client's side: what it was told, and its limits, which the server must never pass.
    private sealed class Client {
        public readonly Dictionary<uint, (uint State, bool ForMap, JsonObject Body)> Panels = [];
        public readonly Dictionary<(uint Panel, ushort Number), object> Values = [];
        public readonly Dictionary<uint, (string Body, (int, int, int)? At)> Marks = [];
        public readonly List<(string Name, string? Body)> Words = [];
        public readonly List<byte> Kinds = [];
        private readonly Queue<long> shows = [];
        private readonly Dictionary<uint, long> valuesAt = [];
        private long marksAt = -1000;
        public long Bytes;

        public void Take(ByteWriter packet, long now) {
            var reader = new ByteReader(packet.ToArray(), 3);
            byte kind = reader.ReadByte();
            Kinds.Add(kind);
            Bytes += packet.Length;
            switch (kind) {
                case 1:
                    (uint number, uint state, bool map) = (reader.Read<uint>(), reader.Read<uint>(), reader.ReadBool());
                    shows.Enqueue(now);
                    while (now - shows.Peek() > 10_000) {
                        shows.Dequeue();
                    }
                    Assert.That(shows, Has.Count.LessThanOrEqualTo(ServerBlockLimits.Shows));
                    Panels[number] = (state, map, reader.Peek<byte>() == 2 ? new JsonObject { ["pack"] = Name(reader, 1) } : (JsonObject) Body(reader));
                    foreach ((uint Panel, ushort) value in Values.Keys.Where(value => value.Panel == number).ToList()) {
                        Values.Remove(value);
                    }
                    break;
                case 2:
                    uint of = reader.Read<uint>();
                    Assert.That(reader.Read<uint>(), Is.EqualTo(Panels[of].State));
                    Assert.That(packet.Length - 3, Is.LessThanOrEqualTo(ServerBlockLimits.ValuesPacket));
                    Assert.That(now - valuesAt.GetValueOrDefault(of, -1000), Is.GreaterThanOrEqualTo(ServerBlockLimits.ValuesEveryMs));
                    valuesAt[of] = now;
                    for (int left = reader.Read<ushort>(); left > 0; left--) {
                        Values[(of, reader.Read<ushort>())] = reader.ReadByte() switch {
                            0 => (long) reader.ReadInt(),
                            1 => reader.ReadLong(),
                            _ => Encoding.UTF8.GetString(reader.ReadBytes(reader.Read<ushort>())),
                        };
                    }
                    break;
                case 3:
                    Assert.That(Panels.Remove(reader.Read<uint>()), Is.True);
                    break;
                case 4:
                    Assert.That(packet.Length - 3, Is.LessThanOrEqualTo(ServerBlockLimits.MarksPacket));
                    Assert.That(now - marksAt, Is.GreaterThanOrEqualTo(ServerBlockLimits.MarksEveryMs));
                    marksAt = now;
                    for (int left = reader.Read<ushort>(); left > 0; left--) {
                        (byte act, uint id) = (reader.ReadByte(), reader.Read<uint>());
                        switch (act) {
                            case 0:
                                Marks[id] = (Encoding.UTF8.GetString(reader.ReadBytes(reader.Read<ushort>())), null);
                                break;
                            case 1:
                                Marks[id] = (Marks[id].Body, (reader.ReadInt(), reader.ReadInt(), reader.ReadInt()));
                                break;
                            case 2:
                                Marks.Remove(id);
                                break;
                            case 3:
                                Marks.Clear();
                                break;
                        }
                    }
                    break;
                case 5:
                    bool back = reader.ReadBool();
                    Words.Add((Name(reader, 0), back ? null : Body(reader).ToJsonString()));
                    break;
            }
            Assert.That(reader.Available, Is.Zero);
        }

        private static string Name(ByteReader reader, int skip) {
            reader.ReadBytes(skip);
            return Encoding.ASCII.GetString(reader.ReadBytes(reader.ReadByte()));
        }

        private static JsonNode Body(ByteReader reader) {
            byte packing = reader.ReadByte();
            int raw = reader.ReadInt();
            byte[] bytes = reader.ReadBytes(reader.ReadInt());
            if (packing == 1) {
                using var unpacked = new System.IO.MemoryStream();
                using (var from = new System.IO.Compression.DeflateStream(new System.IO.MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress)) {
                    from.CopyTo(unpacked);
                }
                bytes = unpacked.ToArray();
            }
            Assert.That(bytes, Has.Length.EqualTo(raw));
            return JsonNode.Parse(bytes)!;
        }
    }

    private long now;
    private Client client = null!;
    private ServerBlockManager blocks = null!;
    private readonly List<ServerBlockPress> pressed = [];

    [SetUp]
    public void SetUp() {
        now = 1000;
        pressed.Clear();
        client = new Client();
        blocks = Knowing(All);
    }

    private ServerBlockManager Knowing(params (int, string, int)[] knows) => Knowing(false, knows);

    private ServerBlockManager Knowing(bool hasPack, params (int, string, int)[] knows) =>
        new((ServerBlockRequest.Hello) ServerBlockRequest.Read(ServerBlockPacketTests.Hello(knows: knows))!, packet => client.Take(packet, now), () => now, [.. Places], hasPack);

    private void Run(int ms = 50, int turns = 1, bool inField = true) {
        for (; turns > 0; turns--) {
            now += ms;
            blocks.Update(inField);
        }
    }

    private static JsonObject Panel(string where = "hud", string text = "Bag", int values = 1) => new() {
        ["where"] = where,
        ["values"] = new JsonArray(new JsonObject { ["id"] = "left", ["count"] = values }),
        ["parts"] = new JsonArray(
            new JsonObject { ["part"] = "text", ["id"] = "line", ["text"] = text, ["buttons"] = new JsonArray(
                new JsonObject { ["id"] = "use", ["text"] = "Use" }, new JsonObject { ["id"] = "off", ["text"] = "Off", ["on"] = false }) },
            new JsonObject { ["part"] = "number", ["id"] = "amount", ["min"] = 1, ["max"] = 9, ["step"] = 2, ["value"] = 1 }),
    };

    private static JsonObject Mark(string at = "world", string? sign = null) {
        var mark = new JsonObject { ["show"] = new JsonArray(at), ["text"] = "Goal" };
        if (sign != null) {
            mark["picture"] = new JsonObject { ["sign"] = sign };
        }
        return mark;
    }

    private void Press(ServerBlockPanel panel, string button = "use", uint? state = null, string part = "line", params (string, object)[] values) =>
        blocks.Handle(ServerBlockRequest.Read(ServerBlockPacketTests.Press(panel.Number, state ?? panel.State, part, "", button, values))!);

    [Test]
    public void OnlyWhatTheHelloNamed_IsSent() {
        blocks = Knowing((0, "text", 1), (1, "hud", 1), (1, "p1", 2), (1, "mark.world", 1), (3, "boss", 2));
        JsonObject newer = Panel();
        ((JsonArray) newer["parts"]!).RemoveAt(1);
        JsonObject known = (JsonObject) newer.DeepClone();
        newer["parts"]![0]!["v"] = 2;
        JsonObject place = (JsonObject) known.DeepClone();
        place["where"] = "place:p1";

        Assert.Multiple(() => {
            Assert.That(blocks.Show(Panel()), Is.Null, "the part number is not known");
            Assert.That(blocks.Show(newer), Is.Null, "a later version of a part");
            Assert.That(blocks.Show(place), Is.Null, "another version of the place");
            Assert.That(blocks.Put(1, Mark("tag")), Is.False);
            Assert.That(blocks.Put(1, Mark(sign: "goal")), Is.False);
            Assert.That(blocks.Put(1, new JsonObject { ["text"] = "nowhere" }), Is.False);
            Assert.That(blocks.Word("boss", new JsonObject()), Is.False);
            Assert.That(blocks.Word("sky", new JsonObject()), Is.False);
        });
        blocks.WordBack("boss");
        Run(turns: 10);
        Assert.That(client.Kinds, Is.Empty);

        Assert.That(blocks.Show(known), Is.Not.Null);
        Assert.That(blocks.Word("boss", new JsonObject(), 2), Is.True);
        Run();
        Assert.That(client.Kinds, Is.EqualTo(new byte[] { 5, 1 }));
    }

    [Test]
    public void APanel_IsShownChangedAndHidden() {
        ServerBlockPanel panel = blocks.Show(Panel())!;
        Assert.That(panel.Set("left", 5), Is.True);
        Run();
        Assert.That(JsonNode.DeepEquals(client.Panels[panel.Number].Body, Panel()), Is.True);
        Assert.That(client.Values[(panel.Number, 0)], Is.EqualTo(5L));

        Assert.That(panel.Renew(Panel(text: "Other")), Is.True);
        Run(300);
        Assert.Multiple(() => {
            Assert.That(client.Panels[panel.Number].State, Is.EqualTo(2));
            Assert.That(client.Values, Is.Empty, "its values start anew");
            Assert.That(panel.Renew(new JsonObject { ["where"] = "hud", ["parts"] = new JsonArray(new JsonObject { ["part"] = "orb" }) }), Is.False);
            Assert.That(panel.State, Is.EqualTo(2), "what the client does not know changes nothing");
            Assert.That(panel.Set("right", 1) || panel.Set("left", 1, 1) || panel.Set("left", new string('x', 81)), Is.False);
            Assert.That(panel.Set("left", new string('x', 80)), Is.True);
        });
        panel.Hide();
        panel.Hide();
        Run();
        Assert.Multiple(() => {
            Assert.That(client.Panels, Is.Empty);
            Assert.That(client.Kinds, Is.EqualTo(new byte[] { 1, 2, 1, 3 }));
            Assert.That(panel.Set("left", 1) || panel.Renew(Panel()), Is.False);
        });

        blocks.Show(Panel())!.Hide();
        Run();
        Assert.That(client.Kinds, Has.Count.EqualTo(4), "one that was never sent needs no hide");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ABodyFromThePack_IsSentByItsName_ToAClientThatHasThePack(bool hasPack) {
        blocks = Knowing(hasPack, All);
        ServerBlockPanel panel = blocks.ShowFromPack("meter", Panel(), pressed: pressed.Add)!;
        Run();
        Assert.That(client.Panels[panel.Number].Body.ToJsonString(), Is.EqualTo(hasPack ? "{\"pack\":\"meter\"}" : Panel().ToJsonString()));
        Press(panel, values: ("amount", 3L));
        Assert.That(pressed, Has.Count.EqualTo(1));
        Assert.That(blocks.ShowFromPack("../meter", Panel()), Is.Null);
    }

    [Test]
    public void Limits_HoldAtThemAndNotAbove() {
        for (int i = 0; i < ServerBlockLimits.HudPanels; i++) {
            Assert.That(blocks.Show(Panel()), Is.Not.Null);
        }
        Assert.That(blocks.Show(Panel()), Is.Null);
        for (int i = 0; i < ServerBlockLimits.Places; i++) {
            Assert.That(blocks.Show(Panel($"place:p{i}")), Is.Not.Null);
        }
        Assert.That(blocks.Show(Panel("place:p10")), Is.Null);
        Assert.That(blocks.Show(Panel("place:p3", "again")), Is.Not.Null, "a place that is filled takes the next filling");
        Run(turns: 250);
        Assert.That(client.Panels, Has.Count.EqualTo(13));

        SetUp();
        int around = ServerWindowPacket.Bytes(Panel(text: "")).Length;
        Assert.That(blocks.Show(Panel(text: new string('x', ServerBlockLimits.HudBody - around + 1))), Is.Null);
        ServerBlockPanel? big = blocks.Show(Panel(text: new string('x', ServerBlockLimits.HudBody - around)));
        Assert.That(big, Is.Not.Null);
        Assert.That(blocks.Show(Panel(values: ServerBlockLimits.ValueNumbers)), Is.Null, "one value too many, all panels together");
        Assert.That(blocks.Show(Panel(values: ServerBlockLimits.ValueNumbers - 1)), Is.Not.Null);

        SetUp();
        string half = new('x', 60 << 10);
        Assert.That(Enumerable.Range(0, 5).Select(i => blocks.Show(Panel($"place:p{i}", half)) != null), Is.EqualTo(new[] { true, true, true, true, false }));

        for (uint i = 1; i <= ServerBlockLimits.MarksAtPlaces; i++) {
            Assert.That(blocks.Put(i, Mark()) && blocks.Put(1000 + i, Mark("tag")), Is.True);
        }
        Assert.Multiple(() => {
            Assert.That(blocks.Put(999, Mark()) || blocks.Put(2000, Mark("tag")), Is.False);
            Assert.That(blocks.Put(5, Mark(sign: "goal")), Is.True, "one that is there can change");
            Assert.That(blocks.Move(5, ServerBlockLimits.Coordinate, -ServerBlockLimits.Coordinate, 0), Is.True);
            Assert.That(blocks.Move(5, ServerBlockLimits.Coordinate + 1, 0, 0) || blocks.Move(5, int.MinValue, 0, 0) || blocks.Move(999, 0, 0, 0), Is.False);
            Assert.That(blocks.Word("boss", new string('x', ServerBlockLimits.WordBodies - 2)), Is.True);
            Assert.That(blocks.Word("sky", 1), Is.False);
            Assert.That(blocks.Word("boss", new string('x', ServerBlockLimits.WordBodies - 3)), Is.True);
            Assert.That(blocks.Word("sky", 1), Is.True);
        });
    }

    // Everything at once for a minute: the stand-in of the client fails at the first packet over a limit, and at the end
    // it has what the server has.
    [Test]
    public void WhatChangesTooFast_IsFolded_AndNothingIsLost() {
        var panels = Enumerable.Range(0, 3).Select(_ => blocks.Show(Panel(values: 1024))!).ToArray();
        long first = now;
        for (int turn = 0; turn < 1200; turn++) {
            foreach (ServerBlockPanel panel in panels) {
                for (int i = 0; i < 1024; i++) {
                    panel.Set("left", turn * 10_000L + i, i);
                }
            }
            for (uint id = 1; id <= 256; id++) {
                blocks.Put(id, Mark());
                blocks.Move(id, turn, (int) id, 0);
            }
            if (turn % 2 == 0) {
                panels[turn % 3].Renew(Panel(text: $"{turn}", values: 1024));
            }
            blocks.Word("boss", turn);
            Run();
        }
        long perSecond = client.Bytes * 1000 / (now - first);
        Assert.That(perSecond, Is.LessThan(ServerBlockLimits.ValuesPerSecond + ServerBlockLimits.MarksPerSecond + (4 << 10)));

        foreach (ServerBlockPanel panel in panels) {
            for (int i = 0; i < 1024; i++) {
                panel.Set("left", -i, i);
            }
        }
        blocks.Move(7, 1, 2, 3);
        Run(turns: 400);
        Assert.Multiple(() => {
            foreach (ServerBlockPanel panel in panels) {
                Assert.That(client.Panels[panel.Number].State, Is.EqualTo(panel.State));
                Assert.That(Enumerable.Range(0, 1024).All(i => (long) client.Values[(panel.Number, (ushort) i)] == -i), Is.True);
            }
            Assert.That(client.Marks, Has.Count.EqualTo(256));
            Assert.That(client.Marks[7].At, Is.EqualTo((1, 2, 3)));
            Assert.That(client.Words[^1], Is.EqualTo(("boss", "1199")));
        });
        int sent = client.Kinds.Count;
        Run(turns: 100);
        Assert.That(client.Kinds, Has.Count.EqualTo(sent), "nothing changed, nothing is sent");
    }

    [Test]
    public void Words_GoBeforeTheField_TenAtOnce() {
        for (int i = 0; i < 12; i++) {
            blocks.Word($"w{i}", i);
        }
        blocks.Show(Panel(), forMap: true);
        blocks.Put(1, Mark());
        blocks.Update(inField: false);
        Assert.That(client.Words.Select(word => word.Name), Is.EqualTo(Enumerable.Range(0, 10).Select(i => $"w{i}")));
        Assert.That(client.Kinds, Has.None.EqualTo(1).And.None.EqualTo(4), "what belongs to a map waits for it");
        Run(200);
        Run(200);
        blocks.WordBack("w3");
        Run(200);
        Assert.Multiple(() => {
            Assert.That(client.Words, Has.Count.EqualTo(13));
            Assert.That(client.Words[^1], Is.EqualTo(("w3", (string?) null)));
            Assert.That(client.Panels, Has.Count.EqualTo(1));
            Assert.That(client.Marks, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void AMapChange_EndsItsMarksAndPanels_AndTheFeatureSetsTheNext() {
        int entered = 0;
        blocks.Entered += () => {
            entered++;
            blocks.Put((uint) entered, Mark());
        };
        ServerBlockPanel stays = blocks.Show(Panel())!, goes = blocks.Show(Panel("place:p1"), forMap: true)!;
        Run(turns: 5);
        Assert.That((entered, client.Marks.Count, client.Panels.Count), Is.EqualTo((1, 1, 2)));
        Assert.That(client.Panels[goes.Number].ForMap && !client.Panels[stays.Number].ForMap, Is.True);

        int before = client.Kinds.Count;
        blocks.LeaveField();
        stays.Set("left", 1);
        Run(300, inField: false);
        Assert.Multiple(() => {
            Assert.That(goes.Gone && !stays.Gone, Is.True);
            Assert.That(client.Kinds.Skip(before), Is.EqualTo(new byte[] { 2 }), "no hide, and no mark into the loading");
            Assert.That(entered, Is.EqualTo(1));
        });
        client.Marks.Clear(); // as the client does at the field change
        Run(300);
        Assert.That(client.Marks.Keys, Is.EqualTo(new uint[] { 2 }));
    }

    [Test]
    public void AfterAResume_ValuesAndMarksComeAgain() {
        ServerBlockPanel panel = blocks.Show(Panel())!;
        panel.Set("left", 3);
        blocks.Put(1, Mark());
        blocks.Put(2, Mark());
        blocks.Move(2, 1, 2, 3);
        Run(300);
        client.Values.Clear();
        client.Marks[9] = ("a mark whose end was lost", null);

        blocks.SendAgain();
        Run(300);
        Assert.Multiple(() => {
            Assert.That(client.Values[(panel.Number, 0)], Is.EqualTo(3L));
            Assert.That(client.Marks.Keys, Is.EquivalentTo(new uint[] { 1, 2 }));
            Assert.That(client.Marks[2].At, Is.EqualTo((1, 2, 3)));
            Assert.That(client.Kinds.Count(kind => kind == 1), Is.EqualTo(1), "the panel itself was kept");
        });
        blocks.RemoveMarks();
        blocks.Put(3, Mark());
        blocks.Remove(3);
        Run(300);
        Assert.That(client.Marks, Is.Empty);
    }

    [Test]
    public void APanelThatIsNotSeen_GetsNoValues_UntilItIs() {
        int opened = 0;
        ServerBlockPanel panel = blocks.Show(Panel("place:p1"))!;
        panel.Opened = () => opened++;
        Run(300);
        void Asked(byte what, uint number) => blocks.Handle(ServerBlockRequest.Read(ServerBlockPacketTests.Asked(what, number))!);

        Asked(1, panel.Number);
        Asked(1, 77);
        panel.Set("left", 1);
        Run(300, 3);
        Assert.That(client.Values, Is.Empty);
        panel.Set("left", 2);
        Asked(2, panel.Number);
        Run(300);
        Asked(0, panel.Number);
        Assert.That((client.Values[(panel.Number, 0)], opened, client.Kinds.Count(kind => kind == 2)), Is.EqualTo((2L, 1, 1)));
    }

    [Test]
    public void OnlyAPressThePlayerCanHaveMeant_ReachesTheFeature() {
        ServerBlockPanel panel = blocks.Show(Panel(), pressed: pressed.Add)!;
        Press(panel, values: ("amount", 3L));
        Assert.That(pressed, Is.Empty, "it was not sent yet");
        Run();

        Press(panel, state: 2, values: ("amount", 3L));
        Press(panel, "off", values: ("amount", 3L));
        Press(panel, "none", values: ("amount", 3L));
        Press(panel, part: "foot", values: ("amount", 3L));
        Press(panel);
        Press(panel, values: ("amount", 2L));
        Press(panel, values: ("amount", 11L));
        Press(panel, values: ("amount", -1L));
        Press(panel, values: ("amount", long.MinValue));
        Press(panel, values: ("amount", "3"));
        Press(panel, values: [("amount", 3L), ("more", 1L)]);
        Press(panel, values: ("more", 3L));
        Assert.That(pressed, Is.Empty);

        Press(panel, values: ("amount", 3L));
        Assert.That(pressed.Select(press => (press.Panel, press.Part, press.Row, press.Button, press.Numbers["amount"])), Is.EqualTo(new[] { (panel, "line", "", "use", 3L) }));

        panel.Renew(Panel(text: "Other"));
        Press(panel, state: 1, values: ("amount", 3L));
        Press(panel, state: 2, values: ("amount", 3L));
        Run();
        Press(panel, state: 1, values: ("amount", 3L));
        panel.Hide();
        Press(panel, state: 2, values: ("amount", 3L));
        Assert.That(pressed, Has.Count.EqualTo(1), "for the panel as it was, before it was sent, or after it went");
    }

    // Two presses that come before the next update: the feature that renews its panel, or takes it away, gets the first
    // only. One that leaves it as it was gets both, as a player may press the same button twice.
    [TestCase("renew", 1)]
    [TestCase("hide", 1)]
    [TestCase("leave", 2)]
    public void ADoubledPress_FindsThePanelAsTheFirstLeftIt(string does, int reaches) {
        ServerBlockPanel panel = blocks.Show(Panel(), pressed: press => {
            pressed.Add(press);
            if (does == "renew") {
                press.Panel.Renew(Panel(text: "Taken"));
            } else if (does == "hide") {
                press.Panel.Hide();
            }
        })!;
        Run();
        byte[] sent = ServerBlockPacketTests.Press(panel.Number, panel.State, "line", "", "use", ("amount", 3L));
        blocks.Handle(ServerBlockRequest.Read(sent)!);
        blocks.Handle(ServerBlockRequest.Read(sent)!);
        Assert.That(pressed, Has.Count.EqualTo(reaches));
    }

    [Test]
    public void APanelThatMovesIntoAnothersPlace_TakesIt() {
        ServerBlockPanel first = blocks.Show(Panel("place:p1"))!, second = blocks.Show(Panel("place:p2"))!;
        Run();
        Assert.That(second.Renew(Panel("place:p1")), Is.True);
        Run();
        Assert.That((first.Gone, second.Gone), Is.EqualTo((true, false)));
        Assert.That(client.Panels.Keys, Is.EqualTo(new[] { second.Number }));
    }

    // Whatever a changed client sends, a feature hears only of its own panels as they are, with values it asked for.
    [TestCase(1805)]
    [TestCase(20270102)]
    public void ChangedClients_ReachAFeatureOnlyWithWhatItOffered(int seed) {
        var random = new Random(seed);
        var wrong = new List<string>();
        int heard = 0, opened = 0;
        var shown = new List<ServerBlockPanel>();
        void Heard(ServerBlockPress press) {
            heard++;
            ServerBlockPanel panel = press.Panel;
            if (!shown.Contains(panel) || panel.Gone || (press.Part, press.Row, press.Button) != ("line", "", "use")
                || press.Numbers["amount"] is not (1 or 3 or 5 or 7 or 9)
                || panel.Where == "place:bag.tabs/2" != (press.Numbers.Count == 2 && press.Texts.Count == 1)
                || press.Numbers.TryGetValue("slot", out long slot) && slot is < 0 or > 47
                || press.Texts.TryGetValue("note", out string? note) && (note.Length is < 1 or > 5 || note.Any(char.IsControl))) {
                wrong.Add($"{panel.Number} {panel.Where}: {press}");
            }
            if (random.Next(20) == 0) {
                panel.Renew(Panel(panel.Where, $"{heard}"));
            }
        }
        foreach (string where in new[] { "hud", "hud", "place:bag.tabs/2", "place:p1" }) {
            shown.Add(blocks.Show(Panel(where), pressed: Heard)!);
            shown[^1].Opened = () => opened++;
        }
        Run();
        (string, object)[] place = [("amount", 3L), ("slot", 4L), ("note", "ab")];
        for (int round = 0; round < 40; round++) {
            byte[][] real = [
                .. shown.Select(panel => ServerBlockPacketTests.Press(panel.Number, panel.State, "line", "", "use", panel.Where.StartsWith("place:bag") ? place : [("amount", 3L)])),
                ServerBlockPacketTests.Press(shown[0].Number, shown[0].State - 1, "line", "", "use", ("amount", 3L)),
                ServerBlockPacketTests.Press(shown[0].Number, shown[0].State, "line", "", "off", ("amount", 3L)),
                .. Enumerable.Range(0, 3).Select(what => ServerBlockPacketTests.Asked((byte) what, shown[3].Number)),
            ];
            HostileBytes.Cost cost = HostileBytes.Try(real, 5_000, message => {
                if (ServerBlockRequest.Read(message) is { } request) {
                    blocks.Handle(request);
                }
            }, ServerBlockLimits.Press + 100, seed + round);
            Assert.That(cost.MostBytes, Is.LessThan(1 << 20));
            Run(11_000);
        }
        TestContext.Out.WriteLine($"{heard} presses, {opened} openings");
        Assert.That(wrong, Is.Empty);
        Assert.That(heard, Is.GreaterThan(200));
        Assert.That(opened, Is.GreaterThan(50));
        Assert.That(client.Panels, Has.Count.EqualTo(4));
    }

    [Test]
    public void APlace_HandsItsOwnValues() {
        Assert.That(blocks.Show(Panel("place:bag.tabs")), Is.Null, "the place is there in version 2 only");
        ServerBlockPanel panel = blocks.Show(Panel("place:bag.tabs/2"), pressed: pressed.Add)!;
        Run();
        (string, object)[] With(object slot, object note) => [("amount", 3L), ("slot", slot), ("note", note)];
        Press(panel, values: ("amount", 3L));
        Press(panel, values: With(48L, "ab"));
        Press(panel, values: With(-1L, "ab"));
        Press(panel, values: With("4", "ab"));
        Press(panel, values: With(4L, 5L));
        Press(panel, values: With(4L, ""));
        Press(panel, values: With(4L, "abcdef"));
        Assert.That(pressed, Is.Empty);
        Press(panel, values: With(47L, "abcde"));
        Assert.That((pressed.Single().Numbers["slot"], pressed[0].Texts["note"]), Is.EqualTo((47L, "abcde")));
    }

    [Test]
    public void AFeatureThatFails_KeepsNobodyElseBack() {
        blocks.Entered += () => throw new InvalidOperationException("a test");
        ServerBlockPanel panel = blocks.Show(Panel(), pressed: _ => throw new InvalidOperationException("a test"))!;
        Run();
        Assert.DoesNotThrow(() => Press(panel, values: ("amount", 3L)));
        JsonObject twice = Panel();
        ((JsonArray) twice["values"]!).Add(new JsonObject { ["id"] = "left" });
        Assert.That(blocks.Show(twice), Is.Null);
        Assert.That(client.Panels, Has.Count.EqualTo(1));
    }
}
