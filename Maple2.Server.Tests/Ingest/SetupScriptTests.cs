using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Maple2.File.Ingest.Helpers;
using Maple2.Tools;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// setup.ps1 has its own list of the files the ingest reads and the data pack's hashes; they must be the ingest's and
// FORK.md's. Also what Windows PowerShell 5.1 needs of the file.
public class SetupScriptTests {
    private static readonly string Script = System.IO.File.ReadAllText(Path.Combine(Paths.SOLUTION_DIR, "setup.ps1"));

    [Test]
    public void TheScript_CopiesAndDownloadsWhatTheIngestReads() {
        IEnumerable<string> packs = Regex.Matches(Script, "'(Resource/[A-Za-z/]+)'").SelectMany(match => new[] { match.Groups[1].Value + ".m2d", match.Groups[1].Value + ".m2h" });
        IEnumerable<string> files = Regex.Matches(Script, "Name = '([^']+)'; Sha256 = '[0-9a-f]{64}'").Select(match => match.Groups[1].Value);
        Assert.That(packs.Concat(files), Is.EquivalentTo(DataPack.AllFiles()));
    }

    [Test]
    public void TheHashes_AreTheDocumentedOnes() {
        string fork = System.IO.File.ReadAllText(Path.Combine(Paths.SOLUTION_DIR, "FORK.md"));
        foreach (Match match in Regex.Matches(Script, "Name = '([^']+)'; Sha256 = '([0-9a-f]{64})'")) {
            Assert.That(fork, Does.Contain($"`{match.Groups[1].Value}` {match.Groups[2].Value}"));
        }
        Assert.That(Script, Does.Contain(DataPack.Url.Replace("/tag/", "/download/")));
    }

    [TestCase("setup.ps1")]
    [TestCase("tools/windows/wait-world.ps1")]
    [TestCase("Maple2.Server.Tests/Ingest/setup-tests.ps1")]
    public void TheScripts_AreAscii(string file) {
        // Windows PowerShell 5.1 reads a file without a byte order mark in the system's old code page.
        Assert.That(System.IO.File.ReadAllBytes(Path.Combine(Paths.SOLUTION_DIR, file)), Has.All.LessThan((byte) 0x80));
    }

    // setup-tests.ps1, in the PowerShell of the PATH (or of MS2_TEST_PWSH); on Windows in the 5.1 that setup.bat starts.
    [Test]
    public void TheFunctions_OfTheScript() {
        string shell = Environment.GetEnvironmentVariable("MS2_TEST_PWSH") ?? (OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh");
        string scratch = Directory.CreateTempSubdirectory("setup tests ").FullName;
        try {
            var start = new ProcessStartInfo(shell) { RedirectStandardOutput = true };
            string tests = Path.Combine(Paths.SOLUTION_DIR, "Maple2.Server.Tests", "Ingest", "setup-tests.ps1");
            foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", tests, "-Script", Path.Combine(Paths.SOLUTION_DIR, "setup.ps1"), "-Scratch", scratch }) {
                start.ArgumentList.Add(argument);
            }
            using Process process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.That(process.ExitCode, Is.Zero, output);
        } catch (System.ComponentModel.Win32Exception) {
            Assert.Ignore($"{shell} is not installed");
        } finally {
            Directory.Delete(scratch, true);
        }
    }

    [TestCase("8.0.46", true)]
    [TestCase("8.4.3", true)]
    [TestCase("9.1.0", true)]
    [TestCase("5.7.44-log", false)]
    [TestCase("5.5.5-10.11.6-MariaDB", false)]
    [TestCase("11.4.2-MariaDB", false)]
    public void MySqlVersions(string version, bool good) {
        Assert.That(SetupCheck.VersionProblem(version), good ? Is.Null : Is.Not.Null);
    }

    [Test]
    public void ARefusedLogin_AndNoServer_AreToldApart() {
        Assert.Multiple(() => {
            Assert.That(SetupCheck.Reason(MySqlErrorCode.UnableToConnectToHost, "").Code, Is.EqualTo(SetupCheck.NoAnswer));
            Assert.That(SetupCheck.Reason(MySqlErrorCode.AccessDenied, "").Code, Is.EqualTo(SetupCheck.LoginRefused));
            Assert.That(SetupCheck.Reason(MySqlErrorCode.UnknownError, "").Code, Is.EqualTo(SetupCheck.Wrong));
        });
    }
}
