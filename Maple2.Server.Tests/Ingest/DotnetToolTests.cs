using System;
using System.Diagnostics;
using System.IO;
using Maple2.File.Ingest.Utils;

namespace Maple2.Server.Tests.Ingest;

// The ingest starts dotnet itself, in the folder it needs: no shell takes a folder with a space or an & apart, and no "cd"
// stays on another drive.
public class DotnetToolTests {
    [Test]
    public void TheFolder_IsTheProcesssOwn_AndEachArgumentStaysWhole() {
        ProcessStartInfo info = DotnetTool.Info("D:/Maple Story & more/Maple2.Server.World", "ef", "a b");
        Assert.Multiple(() => {
            Assert.That(info.FileName, Is.EqualTo("dotnet"));
            Assert.That(info.UseShellExecute, Is.False);
            Assert.That(info.WorkingDirectory, Is.EqualTo("D:/Maple Story & more/Maple2.Server.World"));
            Assert.That(info.ArgumentList, Is.EqualTo(new[] { "ef", "a b" }));
        });
    }

    [Test]
    public void ItRuns_InAFolderWithSpacesAndAnAmpersand() {
        string folder = Directory.CreateTempSubdirectory("dotnet tool & test ").FullName;
        try {
            Assert.That(DotnetTool.Run(folder, "--version"), Is.EqualTo(0));
        } finally {
            Directory.Delete(folder, true);
        }
    }

    [Test]
    public void TheToolsFolder_IsAddedToThePathOnce() {
        string path = string.Join(Path.PathSeparator, "one", "two");
        string with = DotnetTool.WithToolsDir(path, "tools");
        Assert.That(with, Is.EqualTo(path + Path.PathSeparator + "tools"));
        Assert.That(DotnetTool.WithToolsDir(with, "tools"), Is.EqualTo(with));
        Assert.That(DotnetTool.WithToolsDir(null, "tools"), Is.EqualTo("tools"));
    }
}
