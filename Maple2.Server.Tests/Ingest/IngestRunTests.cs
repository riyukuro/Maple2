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
}
