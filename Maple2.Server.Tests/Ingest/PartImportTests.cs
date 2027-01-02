using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Maple2.Database.Context;
using Maple2.Database.Model.Metadata;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// The import of named tables (--only): what each table is made from, and what a part import takes along.
[NonParallelizable]
public class PartImportTests {
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("ms2-part-import-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(root, true);

    private sealed class Packs : IDisposable {
        public readonly M2dReader Reader;
        public readonly PackReads Reads = new();

        public Packs(string root, params (string Path, string Xml)[] files) {
            string path = TestPacks.Create(root, $"pack-{Guid.NewGuid():N}", files);
            Reader = new M2dReader(path);
            Reads.Watch(Reader, "Xml", path);
        }

        public string Read(string name) => Reader.GetString(Reader.Files.Single(file => file.Name == name));

        public void Dispose() {
            Reads.Dispose();
            Reader.Dispose();
        }
    }

    // More files than a folder whose files are told apart has.
    private static (string, string)[] Skills(string last = "<a />", int count = PackReads.SmallFolder + 1) =>
        Enumerable.Range(1, count).Select(id => ($"skill/10/{id}.xml", id == count ? last : "<a />")).ToArray();

    [Test]
    public void AScope_HasTheFilesRead_AndABigFolderAsOne() {
        using var packs = new Packs(root, [("table/shop.xml", "<a />"), ("table/job.xml", "<a />"), .. Skills()]);
        PackReads.Scope one = PackReads.In(() => packs.Read("table/shop.xml"));
        PackReads.Scope two = PackReads.In(() => packs.Read("skill/10/7.xml"));
        Assert.Multiple(() => {
            Assert.That(one.Buckets, Is.EqualTo(new[] { "Xml:table/shop.xml" }));
            Assert.That(two.Buckets, Is.EqualTo(new[] { "Xml:skill" }));
            Assert.That(packs.Reads.Loose.Buckets, Is.Empty);
        });
        packs.Read("table/job.xml");
        Assert.That(packs.Reads.Loose.Buckets, Is.EqualTo(new[] { "Xml:table/job.xml" }));
    }

    [Test]
    public void ADigest_FollowsTheContent_AndTheNamesAloneOnlyTheNames() {
        using var old = new Packs(root, [("table/shop.xml", "<a />"), .. Skills()]);
        using var changed = new Packs(root, [("table/shop.xml", "<b />"), .. Skills("<b />")]);
        using var added = new Packs(root, [("table/shop.xml", "<a />"), .. Skills(count: PackReads.SmallFolder + 2)]);
        string names = PackReads.In(() => PackReads.NoteNames(old.Reader, "skill")).Buckets.Single();
        uint? Of(Packs packs, string bucket) => packs.Reads.Digest(bucket);
        Assert.Multiple(() => {
            Assert.That(Of(changed, "Xml:table/shop.xml"), Is.Not.EqualTo(Of(old, "Xml:table/shop.xml")));
            Assert.That(Of(added, "Xml:table/shop.xml"), Is.EqualTo(Of(old, "Xml:table/shop.xml")));
            Assert.That(Of(changed, "Xml:skill"), Is.Not.EqualTo(Of(old, "Xml:skill")));
            Assert.That(Of(added, "Xml:skill"), Is.Not.EqualTo(Of(old, "Xml:skill")));
            Assert.That(Of(changed, names), Is.EqualTo(Of(old, names)));
            Assert.That(Of(added, names), Is.Not.EqualTo(Of(old, names)));
            Assert.That(Of(old, "Xml:table/none.xml"), Is.Null);
            Assert.That(added.Reads.Packs, Is.EqualTo(old.Reads.Packs), "the names of a big folder are its own digest's");
        });
    }

    [Test]
    public void AValueReadOnce_CountsForEveryTableThatTakesIt() {
        using var packs = new Packs(root, ("table/shop.xml", "<a />"));
        int reads = 0;
        string Take() => PackReads.Once(packs.Reader, "shop", () => {
            reads++;
            return packs.Read("table/shop.xml");
        });
        string[] first = PackReads.In(() => Take()).Buckets.ToArray();
        string[] second = PackReads.In(() => Take()).Buckets.ToArray();
        Assert.That((first.Single(), second.Single(), reads), Is.EqualTo(("Xml:table/shop.xml", "Xml:table/shop.xml", 1)));
    }

    [TestCase("", null, null)]
    [TestCase("--run-navmesh", null, null)]
    [TestCase("--only items,npcs", "item npc", null)]
    [TestCase("--only=Maps", "map map-data map-entity", null)]
    [TestCase("--only item --only shops", "item server-table", null)]
    [TestCase("--only", "", "names no table")]
    [TestCase("--only --run-navmesh", "", "names no table")]
    [TestCase("--only items,cats", "item", "no table \"cats\"")]
    public void TheNamedTables_AreRead(string args, string? tables, string? problem) {
        IReadOnlySet<string>? read = ImportTables.Read(args.Split(' ', StringSplitOptions.RemoveEmptyEntries), out string? told);
        Assert.That(read == null ? null : string.Join(' ', read.Order()), Is.EqualTo(tables));
        Assert.That(told, problem == null ? Is.Null : Does.Contain(problem));
    }

    private static string IngestFolder => Path.Combine(Paths.SOLUTION_DIR, "Maple2.File.Ingest");

    [Test]
    public void TheImportsSteps_AreTheTablesThatCanBeNamed() {
        string program = System.IO.File.ReadAllText(Path.Combine(IngestFolder, "Program.cs"));
        using var context = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(nameof(PartImportTests)).Options);
        string[] tables = context.Model.GetEntityTypes().Where(type => type.ClrType != typeof(TableChecksum) && type.ClrType != typeof(SchemaVersion))
            .Select(type => type.GetTableName()!).Distinct().ToArray();
        Assert.Multiple(() => {
            Assert.That(ImportTables.All, Is.EquivalentTo(tables));
            Assert.That(ImportTables.Names.Values.SelectMany(names => names).Distinct(), Is.SubsetOf(ImportTables.All));
            Assert.That(Regex.Matches(program, @"run\.Step\(").Count, Is.EqualTo(ImportTables.All.Length));
        });
    }

    // An option nobody compares would leave tables as they were under its old value.
    [Test]
    public void EveryOption_IsCompared() {
        string[] options = new[] { "Maple2.File.Ingest", "Maple2.Model" }
            .SelectMany(project => Directory.GetFiles(Path.Combine(Paths.SOLUTION_DIR, project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(file => Regex.Matches(System.IO.File.ReadAllText(file), "\"(MS2_[A-Z_]+)\"").Select(match => match.Groups[1].Value)).Distinct().ToArray();
        Assert.That(ImportSettings.ByValue.Concat(ImportSettings.ByPresence).Concat(ImportSettings.NotCompared), Is.EquivalentTo(options));
    }

    // Dates in the packs become the local time of the machine that imports: a part import in another zone would leave the
    // other tables' dates hours off from its own.
    [Test]
    public void TheTimeZone_IsCompared() {
        TimeZoneInfo summerTime = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        TimeZoneInfo sameOffset = TimeZoneInfo.CreateCustomTimeZone("other", summerTime.BaseUtcOffset, null, null);
        TimeZoneInfo utc = TimeZoneInfo.CreateCustomTimeZone("another name", TimeSpan.Zero, null, null);
        Assert.Multiple(() => {
            Assert.That(System.IO.File.ReadAllText(Path.Combine(IngestFolder, "ImportSettings.cs")), Does.Contain("Offsets(TimeZoneInfo.Local)"));
            Assert.That(ImportSettings.Offsets(utc), Is.EqualTo(ImportSettings.Offsets(TimeZoneInfo.Utc)));
            Assert.That(ImportSettings.Offsets(summerTime), Is.Not.EqualTo(ImportSettings.Offsets(TimeZoneInfo.Utc)));
            Assert.That(ImportSettings.Offsets(summerTime), Is.Not.EqualTo(ImportSettings.Offsets(sameOffset)));
        });
    }

    // A file's name alone is a source too, and no read shows it: who looks for names has to say so (PackReads.NoteNames).
    [Test]
    public void AMapperThatLooksForNames_SaysSo() {
        string[] files = ["MapMapper", "FunctionCubeMapper", "TriggerMapper", "ScriptMapper", "NpcMapper", "ServerTableMapper"];
        foreach (string file in files) {
            Assert.That(System.IO.File.ReadAllText(Path.Combine(IngestFolder, "Mapper", file + ".cs")), Does.Contain("PackReads.NoteNames("), file);
        }
    }

    private sealed class Words(Packs packs, string file) : TypeMapper<BanWordMetadata> {
        protected override IEnumerable<BanWordMetadata> Map() {
            yield return new BanWordMetadata(1, packs.Read(file));
        }
    }

    private sealed class Triggers(Packs packs, string file, Exception? stop = null) : TypeMapper<TriggerMetadata> {
        protected override IEnumerable<TriggerMetadata> Map() {
            yield return new TriggerMetadata("map", "name", packs.Read(file));
            if (stop != null) {
                throw stop;
            }
        }
    }

    private sealed class Timed(DateTime time) : TypeMapper<ScriptMetadata> {
        protected override IEnumerable<ScriptMetadata> Map() {
            PackReads.NoteTime(time);
            yield break;
        }
    }

    private static readonly string? Server = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private static void WithDatabase(Action<MetadataContext> test) {
        if (Server == null) {
            Assert.Ignore("the import writes to MySQL: set MS2_TEST_GAME_DB");
        }
        string connection = new MySqlConnectionStringBuilder(Server) { Database = $"ms2-part-import-{Guid.NewGuid():N}"[..40], Pooling = false }.ConnectionString;
        using var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options);
        context.Database.EnsureCreated();
        try {
            test(context);
        } finally {
            context.Database.EnsureDeleted();
        }
    }

    private static readonly DateTime Noon = new(2030, 5, 6, 12, 0, 0);

    // One import of two tables (and one that follows a time); what it says, or null when it stopped.
    private static string? Import(MetadataContext context, Packs packs, string? only, DateTime? now = null, Exception? stop = null, uint setting = 1, DateTime? time = null, ImportFact? fact = null) {
        context.ChangeTracker.Clear();
        var log = new StringWriter();
        try {
            using var run = new ImportRun(context, packs.Reads, () => [("setting", setting)], only?.Split(',').ToHashSet(), now ?? Noon, log);
            run.Step(() => new Words(packs, "table/words.xml"));
            run.Step(() => new Triggers(packs, "table/triggers.xml", stop), fact == null ? [] : [fact]);
            run.Step(() => new Timed(time ?? Noon.AddYears(-1)));
            run.Finish();
        } catch (Exception thrown) when (thrown == stop) {
            return null;
        }
        return log.ToString();
    }

    // What an import says when it is stopped after its first table, and after its end.
    private static (string? Stopped, string? Ended) Stop(MetadataContext context, Packs packs, string? only) {
        context.ChangeTracker.Clear();
        using var run = new ImportRun(context, packs.Reads, () => [("setting", 1)], only?.Split(',').ToHashSet(), Noon, TextWriter.Null);
        run.Step(() => new Words(packs, "table/words.xml"));
        string? stopped = run.Stopped();
        run.Finish();
        return (stopped, run.Stopped());
    }

    private static string Rows(MetadataContext context) => $"{context.BanWordMetadata.AsNoTracking().SingleOrDefault()?.Value} {context.TriggerMetadata.AsNoTracking().SingleOrDefault()?.Xml}";

    private static string Checksums(MetadataContext context) =>
        string.Join('\n', context.TableChecksum.AsNoTracking().AsEnumerable().Select(row => $"{row.TableName} {row.Crc32C}").Order(StringComparer.Ordinal));

    private Packs Pack(string words, string triggers) => new(root, ("table/words.xml", words), ("table/triggers.xml", triggers));

    [Test]
    public void APartImport_TakesAlongWhatChanged_AndLeavesWhatAFullOneWould() => WithDatabase(context => {
        using Packs old = Pack("<a />", "<a />"), both = Pack("<b />", "<b />"), one = Pack("<c />", "<b />");
        Import(context, old, null);
        Assert.That(Import(context, old, "ban-word"), Does.Contain("Read: ban-word. Written: none").And.Contain("Not read, nothing they are made from is another: trigger, script"));

        string said = Import(context, both, "ban-word")!;
        Assert.That(said, Does.Contain("Taken along: trigger (not the same as at its last import: Xml:table/triggers.xml)"));
        (string rows, string checksums) = (Rows(context), Checksums(context));
        Import(context, both, null);
        Assert.That((Rows(context), Checksums(context)), Is.EqualTo((rows, checksums)));
        Assert.That(rows, Is.EqualTo("<b /> <b />"));

        Assert.That(Import(context, one, "ban-word"), Does.Contain("Read: ban-word. Written: ban-word.").And.Not.Contain("Taken along"));
        Assert.That(Rows(context), Is.EqualTo("<c /> <b />"));
    });

    // A running server reads a row when it first needs it and keeps it: after an import it has old and new ones.
    [Test]
    public void AnImportThatChangedRows_SaysToRestartTheServers() => WithDatabase(context => {
        using Packs old = Pack("<a />", "<a />"), both = Pack("<b />", "<b />"), again = Pack("<c />", "<c />");
        const string restart = "Restart the servers";
        Assert.Multiple(() => {
            Assert.That(Import(context, old, null), Does.Not.Contain(restart), "the first import: no server runs yet");
            Assert.That(Import(context, old, "ban-word"), Does.Not.Contain(restart), "nothing was written");
            Assert.That(Import(context, both, "ban-word"), Does.Contain(restart));
            Assert.That(Import(context, again, null), Does.Contain(restart), "a full import");
        });
    });

    [Test]
    public void AStoppedPartImport_LeavesTheOldState() => WithDatabase(context => {
        using Packs old = Pack("<a />", "<a />"), both = Pack("<b />", "<b />");
        Import(context, old, null);
        (string rows, string checksums) = (Rows(context), Checksums(context));
        Assert.That(Import(context, both, "ban-word,trigger", stop: new IOException("the disk is gone")), Is.Null);
        Assert.That((Rows(context), Checksums(context)), Is.EqualTo((rows, checksums)));
    });

    // The error alone does not say whether the database can still be used.
    [Test]
    public void AStoppedImport_SaysWhatTheDatabaseIs() => WithDatabase(context => {
        using Packs packs = Pack("<a />", "<a />");
        (string? full, string? afterFull) = Stop(context, packs, null);
        (string? part, string? afterPart) = Stop(context, packs, "ban-word");
        Assert.Multiple(() => {
            Assert.That(full, Does.Contain("some tables can be new").And.Contain("Run it again"));
            Assert.That(part, Does.Contain("nothing was changed"));
            Assert.That((afterFull, afterPart), Is.EqualTo(((string?) null, (string?) null)));
        });
    });

    [Test]
    public void AfterAStoppedFullImport_APartImportReadsEverything() => WithDatabase(context => {
        using Packs old = Pack("<a />", "<a />"), both = Pack("<b />", "<b />");
        Import(context, old, null);
        Assert.That(Import(context, both, null, stop: new IOException("the disk is gone")), Is.Null);
        Assert.That(Import(context, both, "script"), Does.Contain("All tables are read, not only the named ones: the last import did not end"));
        Assert.That(Rows(context), Is.EqualTo("<b /> <b />"));
    });

    [Test]
    public void AnotherSetting_ReadsEverything() => WithDatabase(context => {
        using Packs packs = Pack("<a />", "<a />");
        Import(context, packs, null);
        Assert.That(Import(context, packs, "ban-word", setting: 2), Does.Contain("not the same as at the last import: setting").And.Contain("Read: ban-word, trigger, script."));
        Assert.That(Import(context, packs, "ban-word", setting: 2), Does.Contain("Read: ban-word."));
    });

    [Test]
    public void ATableThatFollowsTheDate_IsTakenAlong_OnceItsTimeIsThere() => WithDatabase(context => {
        using Packs packs = Pack("<a />", "<a />");
        DateTime ends = Noon.AddHours(2);
        Import(context, packs, null, time: ends);
        Assert.Multiple(() => {
            Assert.That(Import(context, packs, "ban-word", ends.AddSeconds(-1), time: ends), Does.Not.Contain("Taken along"));
            Assert.That(Import(context, packs, "ban-word", ends, time: ends), Does.Contain("Taken along: script (its rows follow the date)"));
            Assert.That(Import(context, packs, "ban-word", Noon.Date.AddDays(1), time: ends), Does.Contain("Taken along: script"), "the next day");
            Assert.That(Import(context, packs, "ban-word", Noon, time: ends), Does.Contain("Taken along: script"), "a clock set back");
        });
    });

    [Test]
    public void WhatATableTakesFromAnother_CountsOnlyWhenItIsAnother() => WithDatabase(context => {
        using Packs a = Pack("<a />", "<a />"), b = Pack("<b />", "<a />"), c = Pack("<long />", "<a />");
        ImportFact Length() => new("length", ["ban-word"], () => (uint) context.BanWordMetadata.AsNoTracking().Single().Value.Length);
        Import(context, a, null, fact: Length());
        Assert.That(Import(context, b, "ban-word", fact: Length()), Does.Contain("Written: ban-word.").And.Not.Contain("Taken along"));
        Assert.That(Import(context, c, "ban-word", fact: Length()), Does.Contain("Taken along: trigger (what it takes from ban-word is not the same)"));
    });

    // The skills of a server pack are found by a comparison, not by a mapper's reads.
    [Test]
    public void AFactThatIsNoTables_IsAlwaysCompared() => WithDatabase(context => {
        using Packs packs = Pack("<a />", "<a />");
        ImportFact Skills(uint digest) => new("pack-skills", [], () => digest);
        Import(context, packs, null, fact: Skills(1));
        Assert.That(Import(context, packs, "ban-word", fact: Skills(1)), Does.Not.Contain("Taken along"));
        Assert.That(Import(context, packs, "ban-word", fact: Skills(2)), Does.Contain("Taken along: trigger (not the same as at its last import: @pack-skills)"));
        Assert.That(Import(context, packs, "ban-word", fact: Skills(2)), Does.Not.Contain("Taken along"));
    });
}
