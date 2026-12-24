using System;
using System.IO;
using Maple2.Tools;

namespace Maple2.Server.Tests.Tools;

// A value of .env: the spaces around it and one pair of quotes go, everything between stays.
public class DotEnvTests {
    [TestCase("plain", "plain")]
    [TestCase("  spaces around  ", "spaces around")]
    [TestCase("' lead and trail '", " lead and trail ")]
    [TestCase("\"C:/Maple Story/Data\"", "C:/Maple Story/Data")]
    [TestCase("'it's $1#'", "it's $1#")]
    [TestCase("''quoted''", "'quoted'")]
    [TestCase("'one", "'one")]
    [TestCase("'mixed\"", "'mixed\"")]
    [TestCase("'", "'")]
    [TestCase("a=b#c", "a=b#c")]
    public void Value(string written, string read) {
        string name = $"DOTENV_TEST_{Guid.NewGuid():N}";
        string file = Path.Combine(Path.GetTempPath(), $"{name}.env");
        try {
            System.IO.File.WriteAllLines(file, ["# comment", "", $"{name}={written}"]);
            DotEnv.Load(file);
            Assert.That(Environment.GetEnvironmentVariable(name), Is.EqualTo(read));
        } finally {
            System.IO.File.Delete(file);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    // A password that got onto a line of its own must not be in the log.
    [Test]
    public void ALineWithoutAnEquals_IsNamedByItsNumber() {
        string file = Path.Combine(Path.GetTempPath(), $"DOTENV_TEST_{Guid.NewGuid():N}.env");
        TextWriter before = Console.Out;
        var said = new StringWriter();
        try {
            System.IO.File.WriteAllLines(file, ["# comment", "", "s3cret"]);
            Console.SetOut(said);
            DotEnv.Load(file);
        } finally {
            Console.SetOut(before);
            System.IO.File.Delete(file);
        }
        Assert.That(said.ToString(), Does.Contain("Line 3").And.Not.Contain("s3cret"));
    }
}
