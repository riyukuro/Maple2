using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A design lab project as the account keeps it (UgdProjectRules, GameStorage.UgdProject): the cube blob's round trip
// and its refusals, the caps (5 projects, 4000 cubes, a 64 KB script, a 30 character name), save/load/rename/delete
// and an account that only finds its own projects.
public class DesignLabProjectTests {
    private const int Cube = 50100001, OtherCube = 50100002;

    private static List<UgdCube> Row(int count, int itemId = Cube) =>
        Enumerable.Range(0, count).Select(i => new UgdCube(itemId, (sbyte) (i % 70 - 45), (sbyte) (i / 70 % 70 - 45), (sbyte) (i / 4900 + 1), (byte) (i % 4))).ToList();

    #region rules
    [Test]
    public void Blob_RoundTrip() {
        List<UgdCube> cubes = [new(Cube, -49, 25, 0, 0), new(OtherCube, 24, -48, 23, 3), new(Cube, 1, 2, 3, 1)];

        byte[] blob = UgdProjectRules.Encode(cubes);

        Assert.Multiple(() => {
            Assert.That(blob, Has.Length.EqualTo(5 + 3 * 8));
            Assert.That(UgdProjectRules.Decode(blob), Is.EqualTo(cubes));
            Assert.That(UgdProjectRules.Decode(UgdProjectRules.Encode(Row(UgdProjectRules.MaxCubes))), Is.EqualTo(Row(UgdProjectRules.MaxCubes)));
            Assert.That(UgdProjectRules.Decode(UgdProjectRules.Encode([])), Is.Empty);
        });
    }

    // A blob Encode did not write: another format byte, a count its length does not hold, a count past the cap.
    [Test]
    public void Blob_NotOurs_IsNull() {
        byte[] blob = UgdProjectRules.Encode([new UgdCube(Cube, 1, 1, 1, 0)]);
        byte[] otherFormat = blob.ToArray();
        otherFormat[0] = 2;
        byte[] overCap = UgdProjectRules.Encode(Row(UgdProjectRules.MaxCubes + 1));

        Assert.Multiple(() => {
            Assert.That(UgdProjectRules.Decode(otherFormat), Is.Null);
            Assert.That(UgdProjectRules.Decode(blob[..^1]), Is.Null);
            Assert.That(UgdProjectRules.Decode(blob.Concat(new byte[8]).ToArray()), Is.Null);
            Assert.That(UgdProjectRules.Decode(overCap), Is.Null);
            Assert.That(UgdProjectRules.Decode(new byte[4]), Is.Null);
        });
    }

    [Test]
    public void Check_Caps() {
        Assert.Multiple(() => {
            Assert.That(UgdProjectRules.Check(new string('a', ushort.MaxValue), Row(UgdProjectRules.MaxCubes)), Is.EqualTo(UgdProjectRules.Error.None));
            Assert.That(UgdProjectRules.Check(new string('a', ushort.MaxValue + 1), []), Is.EqualTo(UgdProjectRules.Error.Script));
            // Bytes, not characters: a two-byte character counts two.
            Assert.That(UgdProjectRules.Check(new string('é', ushort.MaxValue / 2 + 1), []), Is.EqualTo(UgdProjectRules.Error.Script));
            Assert.That(UgdProjectRules.Check("", Row(UgdProjectRules.MaxCubes + 1)), Is.EqualTo(UgdProjectRules.Error.Cubes));
            Assert.That(UgdProjectRules.Check("", [new(Cube, 1, 1, 1, 0), new(OtherCube, 1, 1, 1, 1)]), Is.EqualTo(UgdProjectRules.Error.Cubes));
            Assert.That(UgdProjectRules.Check("", [new(Cube, 1, 1, 1, 4)]), Is.EqualTo(UgdProjectRules.Error.Cubes));
        });
    }

    [TestCase("Slime Hall", "Slime Hall")]
    [TestCase("  padded  ", "padded")]
    [TestCase("123456789012345678901234567890", "123456789012345678901234567890")]
    [TestCase("1234567890123456789012345678901", null)]
    [TestCase("   ", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    [TestCase("tab\there", null)]
    public void Name_Rules(string? name, string? kept) {
        Assert.That(UgdProjectRules.Name(name), Is.EqualTo(kept));
    }
    #endregion

    #region storage
    [Test]
    public void Save_Load_RoundTrip() {
        var test = new TestGameSession();
        List<UgdCube> cubes = [new(Cube, -3, 4, 1, 2), new(OtherCube, 5, 6, 7, 0)];
        const string script = "spawn(21000029, 1, 3, 1) -- é";

        using GameStorage.Request db = test.Storage.Context();
        UgdProject? saved = db.SaveUgdProject(test.AccountId, 0, " Slime Hall ", script, cubes, out UgdProjectRules.Error error);
        UgdProject? loaded = db.GetUgdProject(test.AccountId, saved!.Id);

        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(UgdProjectRules.Error.None));
            Assert.That(saved.Id, Is.Positive);
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.Name, Is.EqualTo("Slime Hall"));
            Assert.That(loaded.Script, Is.EqualTo(script));
            Assert.That(loaded.Cubes, Is.EqualTo(cubes));
            Assert.That(loaded.CubeCount, Is.EqualTo(2));
            Assert.That(loaded.ScriptBytes, Is.EqualTo(System.Text.Encoding.UTF8.GetByteCount(script)));
            Assert.That(loaded.Version, Is.EqualTo(1));
            Assert.That(loaded.AccountId, Is.EqualTo(test.AccountId));
            Assert.That(DateTime.SpecifyKind(loaded.LastModified, DateTimeKind.Utc), Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)), "kept as UTC");
        });
    }

    // The list's modified time is the UTC unix time of the kept time, which the database gives back with no kind.
    [Test]
    public void ProjectList_ModifiedTime_IsUtc() {
        var project = new UgdProject { Id = 1, Name = "hall", LastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified) };

        byte[] packet = Maple2.Server.Game.Packets.UgdPacket.ProjectList(Maple2.Server.Game.Manager.Field.DesignLab.DesignLabProjects.Code.Ok, [project], 0, false).ToArray();

        Assert.That(Convert.ToHexString(packet), Does.Contain(Convert.ToHexString(BitConverter.GetBytes(1767225600L))));
    }

    // A save to the project's id replaces its cubes and script and counts a version; a blank name keeps the name.
    [Test]
    public void Save_Again_ReplacesAndCountsAVersion() {
        var test = new TestGameSession();
        using GameStorage.Request db = test.Storage.Context();
        long id = db.SaveUgdProject(test.AccountId, 0, "first", "a()", Row(10), out _)!.Id;

        UgdProject? again = db.SaveUgdProject(test.AccountId, id, "", "b()", Row(3, OtherCube), out UgdProjectRules.Error error);
        UgdProject? renamed = db.SaveUgdProject(test.AccountId, id, "second", "b()", Row(3, OtherCube), out _);

        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(UgdProjectRules.Error.None));
            Assert.That(again!.Id, Is.EqualTo(id));
            Assert.That(again.Name, Is.EqualTo("first"));
            Assert.That(again.Version, Is.EqualTo(2));
            Assert.That(db.GetUgdProject(test.AccountId, id)!.Cubes, Is.EqualTo(Row(3, OtherCube)));
            Assert.That(renamed!.Name, Is.EqualTo("second"));
            Assert.That(renamed.Version, Is.EqualTo(3));
            Assert.That(db.ListUgdProjects(test.AccountId), Has.Count.EqualTo(1));
        });
    }

    // Five projects an account; a sixth is refused until one is deleted. A save over the caps writes nothing.
    [Test]
    public void Caps() {
        var test = new TestGameSession();
        using GameStorage.Request db = test.Storage.Context();
        for (int i = 1; i <= UgdProjectRules.MaxProjects; i++) {
            Assert.That(db.SaveUgdProject(test.AccountId, 0, $"p{i}", "", Row(1), out _), Is.Not.Null);
        }
        long first = db.ListUgdProjects(test.AccountId)[0].Id;

        UgdProject? sixth = db.SaveUgdProject(test.AccountId, 0, "p6", "", Row(1), out UgdProjectRules.Error full);
        UgdProject? cubes = db.SaveUgdProject(test.AccountId, first, "", "", Row(UgdProjectRules.MaxCubes + 1), out UgdProjectRules.Error tooMany);
        UgdProject? script = db.SaveUgdProject(test.AccountId, first, "", new string('a', UgdProjectRules.MaxScriptBytes + 1), Row(1), out UgdProjectRules.Error tooLong);
        UgdProject? noName = db.SaveUgdProject(test.AccountId, 0, " ", "", Row(1), out UgdProjectRules.Error name);
        UgdProject? atCap = db.SaveUgdProject(test.AccountId, first, "", new string('a', UgdProjectRules.MaxScriptBytes), Row(UgdProjectRules.MaxCubes), out _);
        UgdProjectRules.Error deleted = db.DeleteUgdProject(test.AccountId, first);
        UgdProject? afterDelete = db.SaveUgdProject(test.AccountId, 0, "p6", "", Row(1), out _);

        Assert.Multiple(() => {
            Assert.That(sixth, Is.Null);
            Assert.That(full, Is.EqualTo(UgdProjectRules.Error.Full));
            Assert.That(cubes, Is.Null);
            Assert.That(tooMany, Is.EqualTo(UgdProjectRules.Error.Cubes));
            Assert.That(script, Is.Null);
            Assert.That(tooLong, Is.EqualTo(UgdProjectRules.Error.Script));
            Assert.That(noName, Is.Null);
            Assert.That(name, Is.EqualTo(UgdProjectRules.Error.Name));
            Assert.That(atCap, Is.Not.Null);
            Assert.That(atCap!.CubeCount, Is.EqualTo(UgdProjectRules.MaxCubes));
            Assert.That(deleted, Is.EqualTo(UgdProjectRules.Error.None));
            Assert.That(afterDelete, Is.Not.Null);
            Assert.That(db.ListUgdProjects(test.AccountId), Has.Count.EqualTo(UgdProjectRules.MaxProjects));
        });
    }

    // Another account's project is not found: no load, no save over it, no rename, no delete, and not in its list.
    // Nor does another account's count fill this one's.
    [Test]
    public void AnotherAccount_CannotUseIt() {
        var test = new TestGameSession();
        long other = test.AccountId + 1;
        using GameStorage.Request db = test.Storage.Context();
        UgdProject mine = db.SaveUgdProject(test.AccountId, 0, "mine", "a()", Row(2), out _)!;
        for (int i = 0; i < UgdProjectRules.MaxProjects; i++) {
            db.SaveUgdProject(other, 0, $"theirs{i}", "", Row(1), out _);
        }

        UgdProject? load = db.GetUgdProject(other, mine.Id);
        UgdProject? save = db.SaveUgdProject(other, mine.Id, "", "b()", [], out UgdProjectRules.Error saveError);
        UgdProjectRules.Error rename = db.RenameUgdProject(other, mine.Id, "taken");
        UgdProjectRules.Error delete = db.DeleteUgdProject(other, mine.Id);

        UgdProject kept = db.GetUgdProject(test.AccountId, mine.Id)!;
        Assert.Multiple(() => {
            Assert.That(load, Is.Null);
            Assert.That(save, Is.Null);
            Assert.That(saveError, Is.EqualTo(UgdProjectRules.Error.NotFound));
            Assert.That(rename, Is.EqualTo(UgdProjectRules.Error.NotFound));
            Assert.That(delete, Is.EqualTo(UgdProjectRules.Error.NotFound));
            Assert.That(db.ListUgdProjects(other).Select(project => project.Id), Does.Not.Contain(mine.Id));
            Assert.That(kept.Name, Is.EqualTo("mine"));
            Assert.That(kept.Script, Is.EqualTo("a()"));
            Assert.That(kept.Version, Is.EqualTo(1));
            Assert.That(db.SaveUgdProject(test.AccountId, 0, "second", "", [], out _), Is.Not.Null);
        });
    }

    // The list carries no blobs: names, counts and versions in id order.
    [Test]
    public void List_RenameDelete() {
        var test = new TestGameSession();
        using GameStorage.Request db = test.Storage.Context();
        long a = db.SaveUgdProject(test.AccountId, 0, "a", "x", Row(4), out _)!.Id;
        long b = db.SaveUgdProject(test.AccountId, 0, "b", "", Row(1), out _)!.Id;

        UgdProjectRules.Error rename = db.RenameUgdProject(test.AccountId, a, " renamed ");
        UgdProjectRules.Error badName = db.RenameUgdProject(test.AccountId, a, "");
        UgdProjectRules.Error delete = db.DeleteUgdProject(test.AccountId, b);
        UgdProjectRules.Error deleteAgain = db.DeleteUgdProject(test.AccountId, b);
        IList<UgdProject> list = db.ListUgdProjects(test.AccountId);

        Assert.Multiple(() => {
            Assert.That(rename, Is.EqualTo(UgdProjectRules.Error.None));
            Assert.That(badName, Is.EqualTo(UgdProjectRules.Error.Name));
            Assert.That(delete, Is.EqualTo(UgdProjectRules.Error.None));
            Assert.That(deleteAgain, Is.EqualTo(UgdProjectRules.Error.NotFound));
            Assert.That(list.Select(project => (project.Id, project.Name, project.CubeCount, project.ScriptBytes)),
                Is.EqualTo(new[] { (a, "renamed", 4, 1) }));
            Assert.That(list[0].Cubes, Is.Empty);
            Assert.That(db.GetUgdProject(test.AccountId, b), Is.Null);
        });
    }
    #endregion
}
