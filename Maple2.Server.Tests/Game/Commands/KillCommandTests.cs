using System.CommandLine;
using System.CommandLine.Parsing;
using System.Linq;
using Maple2.Server.Game.Commands;

namespace Maple2.Server.Tests.Game.Commands;

// "/kill all --mob" was an unknown option: the two options had no spelling with dashes, so the command stopped with an
// error and every monster lived.
public class KillCommandTests {
    [TestCase("all --mob")]
    [TestCase("all mob")]
    [TestCase("all --npc")]
    [TestCase("all npc")]
    [TestCase("all")]
    public void KillAll_TakesItsOptionsWithAndWithoutDashes(string line) {
        ParseResult result = new KillCommand(null!).Parse(line);

        Assert.That(result.Errors.Select(error => error.Message), Is.Empty);
        Assert.That(result.CommandResult.Command.Name, Is.EqualTo("all"));
        string[] given = result.CommandResult.Command.Options.OfType<Option<bool>>()
            .Where(option => result.GetValueForOption(option)).Select(option => option.Name).ToArray();
        Assert.That(given, Is.EqualTo(line.Split(' ').Skip(1).Select(name => name.TrimStart('-')).ToArray()));
    }
}
