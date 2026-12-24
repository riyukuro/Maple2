using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// What an ingest leaves behind, asks of MySQL and does without.
[NonParallelizable]
public class IngestRunTests {
    private sealed class Reader : IDisposable {
        public bool Closed;
        public void Dispose() => Closed = true;
    }

    // Windows refuses to delete a file that is open; Linux does not, so the delete is played here.
    [Test]
    public void AScratchFolder_ClosesItsReaders_WhenItCannotBeDeletedWithout() {
        var reader = new Reader();
        var folder = new ScratchFolder("ms2-scratch-test-", path => {
            if (!reader.Closed) {
                throw new IOException("used by another process");
            }
            Directory.Delete(path, true);
        });
        System.IO.File.WriteAllText(Path.Combine(folder.Path, "Xml.m2d"), "pack");
        folder.ReadBy(reader);
        folder.Remove();
        Assert.That(Directory.Exists(folder.Path), Is.False);
        Assert.That(folder.Remove, Throws.Nothing, "removed at the stop and again at the exit");
    }

    [Test]
    public void AScratchFolder_LeavesOpenReaders_WhenItCanBeDeleted() {
        var reader = new Reader();
        var folder = new ScratchFolder("ms2-scratch-test-", path => Directory.Delete(path, true));
        folder.ReadBy(reader);
        folder.Remove();
        Assert.That((Directory.Exists(folder.Path), reader.Closed), Is.EqualTo((false, false)));
    }

    // The real parser on a damaged map file, as the ingest calls it: over all cores. The types come from the data folder.
    [Test]
    public void ADamagedMap_StopsTheIngest_UnlessItIsNamed() {
        string exported = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? string.Empty, "Resource", "Exported.m2d");
        if (!System.IO.File.Exists(exported)) {
            Assert.Ignore("the parser needs the flat types: set MS2_DATA_FOLDER");
        }
        string root = Directory.CreateTempSubdirectory("ms2-xblock-test-").FullName;
        try {
            string xblock = Path.Combine(root, "pack", "xblock", "02100005_bf.xblock");
            Directory.CreateDirectory(Path.GetDirectoryName(xblock)!);
            System.IO.File.WriteAllText(xblock, "<game><entitySet>");
            string m2d = Path.Combine(root, "Exported.m2d");
            PlayedClientOverlay.Create(PlayedClientOverlay.Files([Path.Combine(root, "pack")]), m2d);
            using var types = new M2dReader(exported);
            using var maps = new M2dReader(m2d);
            var skipped = new HashSet<string>();
            XBlockParser parser = new XBlockParser(maps, new FlatTypeIndex(types)).StopWhenUnreadable(skipped);
            int Entities() => parser.Parallel().SelectMany(map => map.entities).Count();

            Exception stop = Assert.Catch(() => Entities())!;
            Assert.That(stop.ToString(), Does.Contain($"{XBlockErrors.Option}=02100005_bf "));
            skipped.Add("02100005_bf");
            Assert.That(Entities(), Is.Zero);
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void ASmallPacketSize_IsRaisedByRoot_AndNamedToAnotherUser() {
        string? setting = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (setting == null) {
            Assert.Ignore("the check reads MySQL: set MS2_TEST_GAME_DB");
        }
        var builder = new MySqlConnectionStringBuilder(setting) { Database = "", Pooling = false };
        using var root = new MySqlConnection(builder.ConnectionString);
        root.Open();
        void Run(string sql) {
            using var command = new MySqlCommand(sql, root);
            command.ExecuteNonQuery();
        }
        long before = PacketSize.Read(root);
        string user = $"ms2_{Guid.NewGuid():N}"[..20];
        try {
            Run("SET GLOBAL max_allowed_packet=67108864");
            Run($"CREATE USER '{user}'@'%' IDENTIFIED BY '{user}-Pw1!'");
            builder.UserID = user;
            builder.Password = $"{user}-Pw1!";
            using (var other = new MySqlConnection(builder.ConnectionString)) {
                other.Open();
                Assert.That(PacketSize.Raise(other), Does.Contain("64 MB").And.Contain("max_allowed_packet=256M"));
                Assert.That(PacketSize.Read(root), Is.EqualTo(67108864));

                Assert.That(PacketSize.Raise(root), Is.Null);
                Assert.That(PacketSize.Read(root), Is.EqualTo(PacketSize.Wanted));
                Assert.That(PacketSize.Raise(other), Is.Null, "nothing to raise");
            }
        } finally {
            Run($"SET GLOBAL max_allowed_packet={before}");
            Run($"DROP USER IF EXISTS '{user}'@'%'");
        }
    }
}
