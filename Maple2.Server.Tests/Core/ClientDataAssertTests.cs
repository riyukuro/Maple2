using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Core;

// No value a client sends may end a server process. A failed Debug.Assert does that in a Debug build, and in a Release
// build it checks nothing, so a server checks what it reads with a refusal.
public class ClientDataAssertTests {
    // The text of a client's error report (LogSend): one that names no known read, or a number that does not fit, does
    // not parse, and the handler logs it as plain text.
    [TestCase("[type=25][offset=14][hint=zz]")]
    [TestCase("[type=25][offset=14][hint=77]")]
    [TestCase("[type=70000][offset=14][hint=4]")]
    [TestCase("[type=25][offset=99999999999][hint=4]")]
    public void ErrorReport_ThatDoesNotParse_IsAnArgumentException(string report) {
        Assert.Throws<ArgumentException>(() => ErrorParserHelper.Parse("exception " + report));
    }

    [TestCase("1", ExpectedResult = SockHint.Decode1)]
    [TestCase("sa", ExpectedResult = SockHint.DecodeStrA)]
    [TestCase("Decodef", ExpectedResult = SockHint.Decodef)]
    public SockHint ErrorReport_KnownHint(string hint) => ErrorParserHelper.Parse($"[type=25][offset=14][hint={hint}]").Hint;

    // ItemSocket 2: a long 0, a byte 0xFF and the item. Other constants are no fault: the item decides the answer.
    [TestCase(0L, byte.MaxValue)]
    [TestCase(1L, (byte) 0)]
    public void StageUnlockSocket_AnswersWhateverTheConstants(long first, byte second) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.TakeSent();

        new ItemSocketHandler { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteLong(first);
            writer.WriteByte(second);
            writer.WriteLong(5);
        }));

        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
    }

    // The whole list: no assert in the code the servers run (the ingest is a tool that reads the operator's own files).
    [Test]
    public void ServerSources_HoldNoAssert() {
        DirectoryInfo? root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !System.IO.File.Exists(Path.Combine(root.FullName, "Maple2.sln"))) {
            root = root.Parent;
        }
        if (root == null) {
            Assert.Ignore("The tests do not run in the source tree.");
        }

        string[] projects = ["Maple2.Database", "Maple2.Model", "Maple2.Tools", "Maple2.Server.Core", "Maple2.Server.Game",
            "Maple2.Server.Login", "Maple2.Server.Web", "Maple2.Server.World"];
        var assert = new Regex(@"\b(Debug|Trace)\.(Assert|Fail)\(|\bEnvironment\.FailFast\(");
        List<string> found = projects
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root!.FullName, project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(file => System.IO.File.ReadLines(file)
                .Select((line, index) => (line, index))
                .Where(entry => assert.IsMatch(entry.line) && !entry.line.TrimStart().StartsWith("//"))
                .Select(entry => $"{Path.GetRelativePath(root!.FullName, file)}:{entry.index + 1}"))
            .ToList();

        Assert.That(found, Is.Empty);
    }
}
