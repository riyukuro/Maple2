using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autofac;
using Maple2.Database.Storage;
using Maple2.Lab;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The room's projects (DesignLabProjects): a save keeps the owner's cubes and the script, a load puts them back, Start
// goes back to the saved project, rebuilds the navmesh and plays the script, Stop ends it and keeps the owner's cubes;
// owner only; the Ugd project requests and their answers; the /designlab project commands.
public partial class DesignLabRoomTests {
    // A script that puts a cube of its own and spawns.
    private const string ProjectScript = "cube(50100042, -5, -5, 1) spawn(21000029, -2, -2, 1)";

    private static readonly Func<string, bool> NoBans = _ => false;

    private List<UgdCube> Hand() => cubes.HandCubes().OrderBy(cube => (cube.X, cube.Y, cube.Z)).ToList();

    private UgdProject SaveNew(string name = "hall", string? script = ProjectScript) {
        Assert.That(DesignLabProjects.Save(test.Session, NoBans, 0, name, script, out UgdProject? saved), Is.EqualTo(DesignLabProjects.Code.Ok));
        return saved!;
    }

    // A save keeps the owner's cubes (their turns) and not the script's; the room holds the project.
    [Test]
    public void Save_KeepsTheOwnersCubes() {
        Lab();
        Play("cube(50100042, -9, -9, 1)");
        cubes.Place(Cube, -1, -1, 1, 270, 0, out _);
        cubes.Place(OtherCube, -2, -1, 1, 0, 0, out _);

        UgdProject saved = SaveNew(script: null);
        UgdProject loaded;
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            loaded = db.GetUgdProject(test.Session.AccountId, saved.Id)!;
        }

        Assert.Multiple(() => {
            Assert.That(loaded.Cubes.OrderBy(cube => cube.X), Is.EqualTo(new[] { new UgdCube(OtherCube, -2, -1, 1, 0), new UgdCube(Cube, -1, -1, 1, 3) }));
            Assert.That(loaded.Script, Is.EqualTo("cube(50100042, -9, -9, 1)"), "no script given: the room's last played");
            Assert.That(room.Project?.Id, Is.EqualTo(saved.Id));
            Assert.That(Notices(), Does.Contain($"Project {saved.Id} (hall) saved: 2 cubes"));
        });
    }

    // A load puts the project's cubes in place of every cube (the script's too), as the owner's; nothing runs.
    [Test]
    public void Load_PutsTheProjectsCubes() {
        Lab();
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        UgdProject saved = SaveNew();
        cubes.Place(Cube, -3, -3, 3, 0, 0, out _);
        Play("cube(50100042, -9, -9, 1) spawn(21000029, -2, -2, 1)");
        Assert.That(room.NpcCount, Is.EqualTo(1));

        Assert.That(DesignLabProjects.Load(test.Session, NoBans, saved.Id, out UgdProject? loaded), Is.EqualTo(DesignLabProjects.Code.Ok));

        Assert.Multiple(() => {
            Assert.That(loaded!.Id, Is.EqualTo(saved.Id));
            Assert.That(Hand(), Is.EqualTo(new[] { new UgdCube(Cube, -1, -1, 1, 0) }));
            Assert.That(cubes.Count, Is.EqualTo(1));
            Assert.That(room.IsRunning, Is.False);
            Assert.That(room.NpcCount, Is.Zero);
            Assert.That(room.Script, Is.EqualTo(ProjectScript));
        });
    }

    // Start: back to the saved cubes (a cube placed after the save goes, a removed one comes back), the script's cube
    // and npc, then the navmesh rebuilt once from all of them.
    [Test]
    public void Start_ResetsToTheSavedProject() {
        Lab();
        cubes.Place(Cube, -1, -1, 1, 90, 0, out _);
        cubes.Place(Cube, -2, -1, 1, 0, 0, out _);
        SaveNew();
        cubes.Place(OtherCube, -3, -3, 3, 0, 0, out _);
        cubes.RemoveAt(-2, -1, 1, 0);
        var rebuilt = new List<int>();
        room.RebuildNavmesh = layer => rebuilt.Add(layer.Count);
        test.TakeSent();

        Assert.That(DesignLabProjects.Start(test.Session, NoBans), Is.EqualTo(DesignLabProjects.Code.Ok));

        Assert.Multiple(() => {
            Assert.That(Hand(), Is.EqualTo(new[] { new UgdCube(Cube, -2, -1, 1, 0), new UgdCube(Cube, -1, -1, 1, 1) }));
            Assert.That(cubes.Count, Is.EqualTo(3), "the saved two and the script's");
            Assert.That(rebuilt, Is.EqualTo(new[] { 3 }), "rebuilt once, after the script's cube");
            Assert.That(room.IsRunning, Is.True);
            Assert.That(room.NpcCount, Is.EqualTo(1));
        });
    }

    // Stop ends the script and takes its cube and npc; the owner's cubes stay. A Start after plays it again.
    [Test]
    public void Stop_KeepsTheProjectsCubes() {
        Lab();
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        SaveNew();
        DesignLabProjects.Start(test.Session, NoBans);
        Assert.That(cubes.Count, Is.EqualTo(2));

        Assert.That(DesignLabProjects.Stop(test.Session, NoBans), Is.EqualTo(DesignLabProjects.Code.Ok));
        List<UgdCube> afterStop = Hand();
        int countAfterStop = cubes.Count;
        bool runningAfterStop = room.IsRunning;
        int npcsAfterStop = room.NpcCount;
        Tick(DesignLabRoom.PlayGapMs);
        DesignLabProjects.Code again = DesignLabProjects.Start(test.Session, NoBans);

        Assert.Multiple(() => {
            Assert.That(afterStop, Is.EqualTo(new[] { new UgdCube(Cube, -1, -1, 1, 0) }));
            Assert.That(countAfterStop, Is.EqualTo(1));
            Assert.That(runningAfterStop, Is.False);
            Assert.That(npcsAfterStop, Is.Zero);
            Assert.That(again, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(room.NpcCount, Is.EqualTo(1));
        });
    }

    // Start is paced as a Play (fake clock): a second Start inside the gap is refused and changes nothing.
    [Test]
    public void Start_IsPaced() {
        Lab();
        SaveNew();
        Assert.That(DesignLabProjects.Start(test.Session, NoBans), Is.EqualTo(DesignLabProjects.Code.Ok));
        cubes.Place(Cube, -7, -7, 7, 0, 0, out _);

        DesignLabProjects.Code tooSoon = DesignLabProjects.Start(test.Session, NoBans);
        int countTooSoon = cubes.Count;
        string notices = Notices();
        Tick(DesignLabRoom.PlayGapMs);
        DesignLabProjects.Code later = DesignLabProjects.Start(test.Session, NoBans);

        Assert.Multiple(() => {
            Assert.That(tooSoon, Is.EqualTo(DesignLabProjects.Code.ScriptError));
            Assert.That(countTooSoon, Is.EqualTo(2), "the hand cube placed after Start stays");
            Assert.That(notices, Does.Contain("too fast"));
            Assert.That(later, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(cubes.Count, Is.EqualTo(1), "back to the project: only the script's cube");
        });
    }

    // Start before a project is held is refused (by the request and by the room itself); so after the held one is deleted. An empty script starts (no run).
    [Test]
    public void Start_NeedsAProject() {
        Lab();
        DesignLabProjects.Code none = DesignLabProjects.Start(test.Session, NoBans);
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        LabResult direct = room.Start();
        int keptCubes = cubes.Count;
        cubes.Clear(0);
        UgdProject saved = SaveNew(script: "");
        var rebuilt = new List<int>();
        room.RebuildNavmesh = layer => rebuilt.Add(layer.Count);
        DesignLabProjects.Code empty = DesignLabProjects.Start(test.Session, NoBans);
        bool emptyRuns = room.IsRunning;
        DesignLabProjects.Delete(test.Session, NoBans, saved.Id);
        DesignLabProjects.Code deleted = DesignLabProjects.Start(test.Session, NoBans);

        Assert.Multiple(() => {
            Assert.That(none, Is.EqualTo(DesignLabProjects.Code.NoProject));
            Assert.That(direct.Status, Is.EqualTo(LabStatus.Error), "the room refuses Start on its own too");
            Assert.That(keptCubes, Is.EqualTo(1), "a refused Start leaves the room as it is");
            Assert.That(empty, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(emptyRuns, Is.False);
            Assert.That(rebuilt, Is.EqualTo(new[] { 0 }), "an empty script's Start rebuilds once from the project's cubes");
            Assert.That(deleted, Is.EqualTo(DesignLabProjects.Code.NoProject));
            Assert.That(room.Project, Is.Null);
        });
    }

    // Only the owner in its own GameMaker room: a visitor (another owner set) and a room that is no GameMaker get
    // NotYourLab for every request and nothing changes.
    [TestCase(true)]
    [TestCase(false)]
    public void Projects_OwnerOnly(bool visitor) {
        Lab(gameMaker: visitor);
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        UgdProject? saved = null;
        if (visitor) {
            saved = SaveNew();
            Field.SetDesignLabOwner(test.Session.CharacterId + 1);
        }
        long id = saved?.Id ?? 1;

        var codes = new[] {
            DesignLabProjects.List(test.Session, NoBans, out _, out _),
            DesignLabProjects.Save(test.Session, NoBans, 0, "x", null, out _),
            DesignLabProjects.Load(test.Session, NoBans, id, out _),
            DesignLabProjects.Start(test.Session, NoBans),
            DesignLabProjects.Stop(test.Session, NoBans),
            DesignLabProjects.Rename(test.Session, NoBans, id, "y"),
            DesignLabProjects.Delete(test.Session, NoBans, id),
        };

        using GameStorage.Request db = test.Session.GameStorage.Context();
        Assert.Multiple(() => {
            Assert.That(codes, Is.All.EqualTo(DesignLabProjects.Code.NotYourLab));
            Assert.That(db.ListUgdProjects(test.Session.AccountId).Select(project => project.Name), Is.EqualTo(visitor ? new[] { "hall" } : []));
            Assert.That(room.IsRunning, Is.False);
            Assert.That(cubes.Count, Is.EqualTo(1));
        });
    }

    // Another account's project id is not found from the room: no load, no save over it, no rename, no delete.
    [Test]
    public void AnotherAccountsProject_IsNotFound() {
        Lab();
        long theirs;
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            theirs = db.SaveUgdProject(test.Session.AccountId + 1, 0, "theirs", "x()", [new UgdCube(Cube, -4, -4, 4, 0)], out _)!.Id;
        }

        var codes = new[] {
            DesignLabProjects.Load(test.Session, NoBans, theirs, out _),
            DesignLabProjects.Save(test.Session, NoBans, theirs, "", null, out _),
            DesignLabProjects.Rename(test.Session, NoBans, theirs, "mine"),
            DesignLabProjects.Delete(test.Session, NoBans, theirs),
        };

        using GameStorage.Request check = test.Session.GameStorage.Context();
        Assert.Multiple(() => {
            Assert.That(codes, Is.All.EqualTo(DesignLabProjects.Code.NotFound));
            Assert.That(cubes.Count, Is.Zero);
            Assert.That(room.Project, Is.Null);
            Assert.That(check.GetUgdProject(test.Session.AccountId + 1, theirs)!.Name, Is.EqualTo("theirs"));
        });
    }

    // A banned word in a name is refused before the save; so is a name past 30 characters. The name's own rules come
    // first: only a name they pass is scanned for banned words (trimmed), on a save and on a rename.
    [Test]
    public void Save_Name_Refusals() {
        Lab();
        var scanned = new List<string>();
        Func<string, bool> banned = text => {
            scanned.Add(text);
            return text.Contains("darn");
        };

        DesignLabProjects.Code bannedName = DesignLabProjects.Save(test.Session, banned, 0, " darn hall ", "", out _);
        DesignLabProjects.Code longName = DesignLabProjects.Save(test.Session, banned, 0, new string('n', 31), "", out _);
        DesignLabProjects.Code controlName = DesignLabProjects.Save(test.Session, banned, 0, "ha\nll", "", out _);
        DesignLabProjects.Code noName = DesignLabProjects.Save(test.Session, banned, 0, "", "", out _);
        UgdProject saved = SaveNew();
        DesignLabProjects.Code longRename = DesignLabProjects.Rename(test.Session, banned, saved.Id, new string('n', 31));
        DesignLabProjects.Code bannedRename = DesignLabProjects.Rename(test.Session, banned, saved.Id, "darn");

        using GameStorage.Request db = test.Session.GameStorage.Context();
        Assert.Multiple(() => {
            Assert.That(new[] { bannedName, longName, controlName, noName, longRename, bannedRename }, Is.All.EqualTo(DesignLabProjects.Code.Name));
            Assert.That(scanned, Is.EqualTo(new[] { "darn hall", "darn" }), "only names the rules pass are scanned");
            Assert.That(db.ListUgdProjects(test.Session.AccountId).Select(project => project.Name), Is.EqualTo(new[] { "hall" }));
        });
    }

    // The owner leaving (off the field thread here, as a disconnect) stops a running script at the room's next update:
    // its npc and cube go, the project's cubes stay. Another player leaving changes nothing.
    [Test]
    public void OwnerLeaving_StopsTheScript_KeepsTheProjectsCubes() {
        Lab();
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        SaveNew();
        Assert.That(DesignLabProjects.Start(test.Session, NoBans), Is.EqualTo(DesignLabProjects.Code.Ok));
        room.Leave(SecondPlayer().Session.Player);
        Tick(1);
        bool runsAfterOther = room.IsRunning;

        // What the leave reads that the fixture's field does not set.
        typeof(FieldManager).GetField("<GameStorage>k__BackingField", Any)!.SetValue(Field, test.Storage);
        typeof(FieldManager).GetField("fieldReactors", Any)!.SetValue(Field, new System.Collections.Concurrent.ConcurrentDictionary<int, FieldReactor>());
        typeof(FieldManager).GetField("<Rps>k__BackingField", Any)!.SetValue(Field, new RpsMatchTable());
        typeof(FieldManager).GetField("<CoupleDance>k__BackingField", Any)!.SetValue(Field, new CoupleDanceMatchTable());
        test.Session.Ride = new Maple2.Server.Game.Manager.RideManager(test.Session);
        Assert.That(Field.RemovePlayer(test.Session.Player.ObjectId, out _), Is.True);
        Tick(1);

        Assert.Multiple(() => {
            Assert.That(runsAfterOther, Is.True, "another player's leave");
            Assert.That(room.IsRunning, Is.False);
            Assert.That(room.NpcCount, Is.Zero);
            Assert.That(cubes.Count, Is.EqualTo(1));
            Assert.That(Hand(), Is.EqualTo(new[] { new UgdCube(Cube, -1, -1, 1, 0) }));
        });
    }

    // A leave noted before a new Start or Play does not stop that run.
    [TestCase(true)]
    [TestCase(false)]
    public void OwnerLeaving_BeforeARun_DoesNotStopIt(bool start) {
        Lab();
        SaveNew();
        room.Leave(test.Session.Player);
        if (start) {
            Assert.That(DesignLabProjects.Start(test.Session, NoBans), Is.EqualTo(DesignLabProjects.Code.Ok));
        } else {
            Play(ProjectScript);
        }
        Tick(1);

        Assert.That(room.IsRunning, Is.True);
    }

    // A load is paced as a Play before the project is read: a second load inside the gap is refused (too fast, no cube
    // packets, the room as it was); after the gap it loads.
    [Test]
    public void Load_IsPaced() {
        Lab();
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        UgdProject saved = SaveNew();
        Assert.That(DesignLabProjects.Load(test.Session, NoBans, saved.Id, out _), Is.EqualTo(DesignLabProjects.Code.Ok));
        cubes.Place(Cube, -2, -2, 2, 0, 0, out _);
        test.TakeSent();
        cubePackets.Clear();

        DesignLabProjects.Code tooSoon = DesignLabProjects.Load(test.Session, NoBans, saved.Id, out UgdProject? none);
        int cubePacketsTooSoon = cubePackets.Count;
        int countTooSoon = cubes.Count;
        string notices = Notices();
        int fetches = 0;
        bool roomTooSoon = room.TryLoad(() => {
            fetches++;
            return saved;
        }, out _, out _);
        Tick(DesignLabRoom.PlayGapMs);
        DesignLabProjects.Code later = DesignLabProjects.Load(test.Session, NoBans, saved.Id, out _);

        Assert.Multiple(() => {
            Assert.That(roomTooSoon, Is.False);
            Assert.That(fetches, Is.Zero, "the project is not read when too soon");
            Assert.That(tooSoon, Is.EqualTo(DesignLabProjects.Code.TooSoon));
            Assert.That(none, Is.Null);
            Assert.That(cubePacketsTooSoon, Is.Zero);
            Assert.That(countTooSoon, Is.EqualTo(2));
            Assert.That(notices, Does.Contain("too fast"));
            Assert.That(later, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(Hand(), Is.EqualTo(new[] { new UgdCube(Cube, -1, -1, 1, 0) }));
        });
    }

    #region requests
    private void Request(short sub, Action<ByteWriter>? write = null) {
        UgdHandler.HandleProject(test.Session, sub, TestGameSession.Packet(writer => write?.Invoke(writer)), NoBans);
    }

    private List<string> Replies() => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Ugd).Select(Convert.ToHexString).ToList();

    private static string Hex(ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // Each project request answers with its sub and code, its payload on Ok: save with its own script, list, load,
    // start, stop, rename, delete.
    [Test]
    public void Requests_AnswerEachSub() {
        Lab();
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        const string script = "cube(50100042, -5, -5, 1)";
        byte[] scriptBytes = Encoding.UTF8.GetBytes(script);

        Request(UgdSub.Save, writer => {
            writer.WriteLong(0);
            writer.WriteUnicodeString("hall");
            writer.WriteBool(true);
            writer.WriteShort((short) scriptBytes.Length);
            writer.WriteBytes(scriptBytes);
        });
        List<string> save = Replies();
        UgdProject saved = room.Project!;
        Request(UgdSub.List);
        List<string> list = Replies();
        Request(UgdSub.Load, writer => writer.WriteLong(saved.Id));
        List<string> load = Replies();
        Tick(DesignLabRoom.PlayGapMs);
        Request(UgdSub.Start);
        List<string> start = Replies();
        Request(UgdSub.Stop);
        List<string> stop = Replies();
        Request(UgdSub.Rename, writer => {
            writer.WriteLong(saved.Id);
            writer.WriteUnicodeString("renamed");
        });
        List<string> rename = Replies();
        Request(UgdSub.Delete, writer => writer.WriteLong(saved.Id));
        List<string> delete = Replies();
        Tick(DesignLabRoom.PlayGapMs);
        Request(UgdSub.Load, writer => writer.WriteLong(saved.Id));
        List<string> loadDeleted = Replies();

        Assert.Multiple(() => {
            Assert.That(saved.Script, Is.EqualTo(script));
            Assert.That(save, Is.EqualTo(new[] { Hex(UgdPacket.Project(UgdSub.Save, DesignLabProjects.Code.Ok, saved)) }));
            Assert.That(save[0], Does.StartWith("1D01" + "2100" + "00" + Convert.ToHexString(BitConverter.GetBytes(saved.Id)) + "01000000"));
            Assert.That(list, Is.EqualTo(new[] { Hex(UgdPacket.ProjectList(DesignLabProjects.Code.Ok, [saved], saved.Id, false)) }));
            Assert.That(list[0], Does.StartWith("1D01" + "2000" + "00" + "01000000" + Convert.ToHexString(BitConverter.GetBytes(saved.Id))
                + "0400" + Convert.ToHexString(Encoding.Unicode.GetBytes("hall")) + "01000000" + Convert.ToHexString(BitConverter.GetBytes(scriptBytes.Length))));
            Assert.That(list[0], Does.EndWith(Convert.ToHexString(BitConverter.GetBytes(saved.Id)) + "00"));
            Assert.That(load, Is.EqualTo(new[] { Hex(UgdPacket.Project(UgdSub.Load, DesignLabProjects.Code.Ok, saved)) }));
            Assert.That(start, Is.EqualTo(new[] { "1D01" + "2300" + "00" + "01" }));
            Assert.That(stop, Is.EqualTo(new[] { "1D01" + "2400" + "00" + "00" }));
            Assert.That(rename, Is.EqualTo(new[] { "1D01" + "2500" + "00" + Convert.ToHexString(BitConverter.GetBytes(saved.Id)) }));
            Assert.That(delete, Is.EqualTo(new[] { "1D01" + "2600" + "00" + Convert.ToHexString(BitConverter.GetBytes(saved.Id)) }));
            Assert.That(loadDeleted, Is.EqualTo(new[] { "1D01" + "2200" + "05" }));
        });
    }

    private static readonly ExtensionSet ScriptBit = ExtensionSet.Of(ServerExtension.DesignLabScript);

    // The set a connection agreed on; only the version handler sets it in the server.
    private void AgreeOnScripts() => typeof(Session).GetProperty(nameof(Session.Extensions))!.SetValue(test.Session, ScriptBit);

    // The sent Ugd answers and extension packets, in order.
    private List<string> Answers() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) is SendOp.Ugd or SendOp.Extension).Select(Convert.ToHexString).ToList();

    private static string ScriptOf(UgdProject project) => Hex(ExtensionPacket.DesignLabScript(project.Id, project.Version, project.Script)!);

    private static string Answer(short sub, UgdProject project) => Hex(UgdPacket.Project(sub, DesignLabProjects.Code.Ok, project));

    private void Save(long id, string? script) => Request(UgdSub.Save, writer => {
        writer.WriteLong(id);
        writer.WriteUnicodeString(id == 0 ? "hall" : "");
        writer.WriteBool(script != null);
        if (script == null) return;
        byte[] bytes = Encoding.UTF8.GetBytes(script);
        writer.WriteShort((short) (ushort) bytes.Length);
        writer.WriteBytes(bytes);
    });

    private void LoadId(long id) {
        Tick(DesignLabRoom.PlayGapMs);
        Request(UgdSub.Load, writer => writer.WriteLong(id));
    }

    // A connection with DesignLabScript gets the stored script right before a Load's answer, each time; without it the
    // answers are the same as before.
    [Test]
    public void Load_SendsTheOwnerItsScript() {
        Lab();
        UgdProject one = SaveNew("one", "a()\nb('\u00e9')");
        UgdProject two = SaveNew("two", "");
        Answers();

        LoadId(one.Id);
        List<string> without = Answers();
        AgreeOnScripts();
        LoadId(one.Id);
        List<string> first = Answers();
        LoadId(two.Id);
        List<string> empty = Answers();
        LoadId(one.Id);
        List<string> again = Answers();
        LoadId(one.Id + 1000);
        List<string> none = Answers();
        Request(UgdSub.Load, writer => writer.WriteLong(one.Id));
        List<string> tooSoon = Answers();

        Assert.Multiple(() => {
            Assert.That(without, Is.EqualTo(new[] { Answer(UgdSub.Load, one) }));
            Assert.That(first, Is.EqualTo(new[] { ScriptOf(one), Answer(UgdSub.Load, one) }));
            Assert.That(first[0], Is.EqualTo("007E" + "03" + Convert.ToHexString(BitConverter.GetBytes(one.Id)) + "01000000"
                + "0B00" + Convert.ToHexString(Encoding.UTF8.GetBytes("a()\nb('\u00e9')"))));
            Assert.That(empty, Is.EqualTo(new[] { ScriptOf(two), Answer(UgdSub.Load, two) }));
            Assert.That(again, Is.EqualTo(new[] { ScriptOf(one), Answer(UgdSub.Load, one) }));
            Assert.That(none, Is.EqualTo(new[] { "1D01" + "2200" + "05" }));
            Assert.That(tooSoon, Is.EqualTo(new[] { "1D01" + "2200" + "0A" }));
        });
    }

    // A list while the room holds a project sends its script once per version (a player who came back to the lab); a save
    // with the client's own script does not send it back; a save of the room's script does.
    [Test]
    public void ListAndSave_SendAScriptTheClientLacks() {
        Lab();
        UgdProject held = SaveNew("hall", "a()\nb()");
        AgreeOnScripts();
        Answers();

        Request(UgdSub.List);
        List<string> list = Answers();
        Request(UgdSub.List);
        List<string> listAgain = Answers();
        Save(held.Id, "own()");
        List<string> own = Answers();
        UgdProject second = room.Project!;
        Request(UgdSub.List);
        List<string> listOwn = Answers();
        Play("log(1)\nlog(2)");
        Save(held.Id, null);
        List<string> rooms = Answers();
        UgdProject third = room.Project!;
        test.Session.DesignLabScriptKnown = default;
        room.Saved(null);
        Request(UgdSub.List);
        List<string> holdsNone = Answers();

        Assert.Multiple(() => {
            Assert.That(list, Has.Count.EqualTo(2));
            Assert.That(list[0], Is.EqualTo(ScriptOf(held)));
            Assert.That(list[1], Does.StartWith("1D01" + "2000" + "00"));
            Assert.That(listAgain, Has.Count.EqualTo(1));
            Assert.That(own, Is.EqualTo(new[] { Answer(UgdSub.Save, second) }));
            Assert.That(listOwn, Has.Count.EqualTo(1));
            Assert.That(third.Script, Is.EqualTo("log(1)\nlog(2)"));
            Assert.That(rooms, Is.EqualTo(new[] { ScriptOf(third), Answer(UgdSub.Save, third) }));
            Assert.That(holdsNone, Has.Count.EqualTo(1));
        });
    }

    // Only the owner gets a script: not another account by id, not outside the own room, and never a published entry's.
    [Test]
    public void Script_IsTheOwnersOnly() {
        Lab();
        UgdProject own = SaveNew("hall", "a()\nb()");
        long theirs;
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            theirs = db.SaveUgdProject(test.Session.AccountId + 1, 0, "theirs", "secret()", [], out _)!.Id;
        }
        AgreeOnScripts();
        Answers();

        LoadId(theirs);
        List<string> foreign = Answers();
        test.Session.DesignLabScriptKnown = default;
        Request(UgdSub.List);
        List<string> owned = Answers();
        room.HoldPublished(5, 1);
        test.Session.DesignLabScriptKnown = default;
        Request(UgdSub.List);
        List<string> published = Answers();
        long owner = test.Session.Field!.DesignLabOwner;
        room.HoldPublished(0, 0);
        test.Session.Field!.SetDesignLabOwner(owner + 1);
        LoadId(own.Id);
        Request(UgdSub.List);
        List<string> guest = Answers();

        Assert.Multiple(() => {
            Assert.That(foreign, Is.EqualTo(new[] { "1D01" + "2200" + "05" }));
            Assert.That(owned, Has.Count.EqualTo(2));
            Assert.That(owned[0], Is.EqualTo(ScriptOf(own)));
            Assert.That(published, Has.Count.EqualTo(1));
            Assert.That(published[0], Is.EqualTo(owned[^1]), "the list alone");
            Assert.That(guest, Is.EqualTo(new[] { "1D01" + "2200" + "07", "1D01" + "2000" + "07" }));
        });
    }

    // A save of an own project the room does not hold (a client whose held id is old, after a load by command) changes
    // nothing, with or without a script, and the list after the answer names the held one; that one is saved as before.
    [TestCase(null)]
    [TestCase("c()")]
    [TestCase("")]
    public void Save_AnotherProjectThanTheRoomHolds_ChangesNothing(string? script) {
        Lab();
        UgdProject one = SaveNew("one", "a()");
        UgdProject two = SaveNew("two", "b()");
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        Notices();
        Answers();

        Save(one.Id, script);
        List<string> refused = Answers();
        UgdProject held = room.Project!;
        room.Saved(null);
        Save(one.Id, script);
        List<string> holdsNone = Answers();
        room.Saved(two);
        Save(two.Id, null);
        UgdProject saved = room.Project!;
        UgdProject stored;
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            stored = db.GetUgdProject(test.Session.AccountId, one.Id)!;
        }

        Assert.Multiple(() => {
            Assert.That(stored.Script, Is.EqualTo("a()"));
            Assert.That(stored.CubeCount, Is.EqualTo(0));
            Assert.That(stored.Version, Is.EqualTo(one.Version));
            Assert.That(refused, Has.Count.EqualTo(2));
            Assert.That(refused[0], Is.EqualTo("1D01" + "2100" + "06"));
            Assert.That(refused[1], Does.StartWith("1D01" + "2000" + "00"));
            Assert.That(refused[1], Does.Contain(Convert.ToHexString(BitConverter.GetBytes(two.Id))));
            Assert.That(holdsNone, Has.Count.EqualTo(2));
            Assert.That(held.Id, Is.EqualTo(two.Id));
            Assert.That(saved.Id, Is.EqualTo(two.Id));
            Assert.That(saved.Script, Is.EqualTo("b()"));
            Assert.That(saved.CubeCount, Is.EqualTo(1));
        });
    }

    // An empty script over a stored one: kept for a client without DesignLabScript (its box never showed the script), with
    // the cubes saved and a line to the player; an erase for a client with it. A comment clears it without the bit too.
    [Test]
    public void Save_EmptyScript_KeepsTheStoredOneWithoutTheExtension() {
        Lab();
        UgdProject saved = SaveNew("hall", "a()\nb()");
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        Notices();

        Save(saved.Id, "");
        string notices = Notices();
        UgdProject kept = room.Project!;
        string roomScript = room.Script;
        Save(saved.Id, "--");
        string comment = room.Project!.Script;
        Save(0, "");
        string fresh = room.Project!.Script;
        string freshNotices = Notices();
        LoadId(saved.Id);
        Save(saved.Id, "c()");
        AgreeOnScripts();
        Answers();
        Save(saved.Id, "");
        UgdProject erased = room.Project!;
        List<string> erase = Answers();

        Assert.Multiple(() => {
            Assert.That(kept.Script, Is.EqualTo("a()\nb()"));
            Assert.That(kept.Version, Is.EqualTo(2));
            Assert.That(kept.CubeCount, Is.EqualTo(1));
            Assert.That(roomScript, Is.EqualTo("a()\nb()"));
            Assert.That(notices, Does.Contain("keeps its script"));
            Assert.That(comment, Is.EqualTo("--"));
            Assert.That(fresh, Is.Empty);
            Assert.That(freshNotices, Does.Not.Contain("keeps its script"));
            Assert.That(erased.Script, Is.Empty);
            Assert.That(erase, Is.EqualTo(new[] { Answer(UgdSub.Save, erased) }));
        });
    }

    // A request cut short is dropped (no answer, nothing saved); a sub that is no project request is ignored.
    [Test]
    public void Requests_Short_AreDropped() {
        Lab();
        Request(UgdSub.Save, writer => writer.WriteLong(0));
        Request(UgdSub.Save, writer => {
            writer.WriteLong(0);
            writer.WriteShort(10);
            writer.WriteBytes(Encoding.Unicode.GetBytes("abc"));
        });
        Request(UgdSub.Save, writer => {
            writer.WriteLong(0);
            writer.WriteUnicodeString("hall");
            writer.WriteBool(true);
            writer.WriteShort(50);
        });
        Request(UgdSub.Load, writer => writer.WriteInt(1));
        Request(UgdSub.Rename, writer => writer.WriteLong(1));
        Request(UgdSub.Delete);
        Request(0x2E);

        using GameStorage.Request db = test.Session.GameStorage.Context();
        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(db.ListUgdProjects(test.Session.AccountId), Is.Empty);
        });
    }
    #endregion

    // The /designlab project commands: saveas, projects, save (the held one), load, start, stop, rename, delete.
    [Test]
    public void Commands_Projects() {
        Lab();
        var builder = new ContainerBuilder();
        builder.RegisterType<DesignLabCommand>().As<GameCommand>().InstancePerDependency();
        var router = new CommandRouter(test.Session, builder.Build());
        router.RegisterCommands();
        cubes.Place(Cube, -1, -1, 1, 0, 0, out _);
        Play(ProjectScript);
        test.TakeSent();

        router.Invoke("designlab saveas Slime Hall");
        long id = room.Project!.Id;
        cubes.Place(Cube, -2, -1, 1, 0, 0, out _);
        router.Invoke("designlab save");
        int version = room.Project!.Version;
        router.Invoke("designlab projects");
        string listed = Notices();
        cubes.Place(Cube, -3, -1, 1, 0, 0, out _);
        router.Invoke($"designlab load {id}");
        int loaded = cubes.Count;
        Tick(DesignLabRoom.PlayGapMs);
        router.Invoke("designlab start");
        bool started = room.IsRunning;
        router.Invoke("designlab stop");
        bool stopped = !room.IsRunning;
        router.Invoke($"designlab rename {id} Bean Hall");
        string renamed;
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            renamed = db.GetUgdProject(test.Session.AccountId, id)!.Name;
        }
        router.Invoke($"designlab delete {id}");

        using GameStorage.Request check = test.Session.GameStorage.Context();
        Assert.Multiple(() => {
            Assert.That(version, Is.EqualTo(2));
            Assert.That(listed, Does.Contain($"{id} (Slime Hall): 2 cubes, script {ProjectScript.Length} bytes, version 2 (in the room)"));
            Assert.That(loaded, Is.EqualTo(2));
            Assert.That(started, Is.True);
            Assert.That(stopped, Is.True);
            Assert.That(renamed, Is.EqualTo("Bean Hall"));
            Assert.That(check.ListUgdProjects(test.Session.AccountId), Is.Empty);
            Assert.That(cubes.Count, Is.EqualTo(2), "a delete keeps the room's cubes");
        });
    }
}
