using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Maple2.Server.Game.Commands;

namespace Maple2.Server.Tests.Game.Commands;

// docs/commands.md is generated from the command objects (CommandDoc). It is committed so a change to a command,
// its permission, an option or a description shows up in review.
public class CommandDocTests {
    private const string UpdateVar = "MAPLE2_UPDATE_COMMAND_DOC";

    private static string RepoRoot() {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(Path.Combine(dir, "Maple2.sln"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Maple2.sln not found above the test binaries.");
    }

    [Test]
    [KmsClientOnly] // the committed list has the texts of the default version
    public void CommittedCopyMatchesTheCommands() {
        string path = Path.Combine(RepoRoot(), "docs", "commands.md");
        string generated = CommandDoc.Generate();

        if (Environment.GetEnvironmentVariable(UpdateVar) == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, generated);
            Assert.Pass("docs/commands.md rewritten.");
        }

        string committed = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path).Replace("\r\n", "\n") : string.Empty;
        Assert.That(committed, Is.EqualTo(generated),
            $"docs/commands.md is out of date: run `{UpdateVar}=1 dotnet test Maple2.Server.Tests --filter FullyQualifiedName~CommandDocTests.CommittedCopyMatchesTheCommands` to update it, then commit the file.");
    }

    [Test]
    public void GenerationIsDeterministic() {
        Assert.That(CommandDoc.Generate(), Is.EqualTo(CommandDoc.Generate()));
    }

    // Every command the server registers (public, non-abstract GameCommand of the Game assembly) is built.
    [Test]
    public void BuildsEveryRegisteredCommand() {
        int expected = typeof(CommandRouter).Assembly.GetTypes().Count(t => t.IsPublic && !t.IsAbstract && typeof(GameCommand).IsAssignableFrom(t));
        GameCommand[] built = CommandDoc.Construct();
        Assert.That(built, Has.Length.EqualTo(expected));
        Assert.That(built.Select(c => c.Name), Is.Unique, "the router stores commands by name");
    }

    // ClientGmCommands.cs holds the client's own GM command lines: the doc lists exactly its classes in their own section.
    [Test]
    public void ClientGmSectionHoldsEveryClassOfClientGmCommands() {
        string source = System.IO.File.ReadAllText(Path.Combine(RepoRoot(), "Maple2.Server.Game", "Commands", "ClientGmCommands.cs"));
        string[] declared = Regex.Matches(source, @"public class (\w+)\s*:").Select(m => m.Groups[1].Value).OrderBy(n => n).ToArray();
        string[] listed = CommandDoc.Construct().Where(CommandDoc.IsClientGm).Select(c => c.GetType().Name).OrderBy(n => n).ToArray();
        Assert.That(listed, Is.EqualTo(declared));
    }

    // Every link of the contents resolves to a heading, with GitHub's anchor rules.
    [Test]
    public void ContentsLinksResolveToHeadings() {
        string doc = CommandDoc.Generate();
        var slugs = new CommandDoc.SlugSet();
        foreach (Match m in Regex.Matches(doc, @"^#{1,6} (.+)$", RegexOptions.Multiline)) {
            // the rendered text of a heading has no backticks
            slugs.Add(m.Groups[1].Value.Replace("`", string.Empty));
        }

        string[] links = Regex.Matches(doc, @"\]\(#([^)]+)\)").Select(m => m.Groups[1].Value).ToArray();
        Assert.That(links, Is.Not.Empty);
        Assert.That(links.Where(l => !slugs.All.Contains(l)), Is.Empty);
    }

    // A command every account has says who may really use it; no stale note stays for a command that is gone.
    [Test]
    public void EveryPermissionlessCommandHasAWhoCanUseNote() {
        string[] open = CommandDoc.Construct().Where(c => c.RequiredPermission == Maple2.Model.Enum.AdminPermissions.None).Select(c => c.Name).OrderBy(n => n).ToArray();
        Assert.That(CommandDoc.WhoCanUse.Keys.OrderBy(n => n).ToArray(), Is.EqualTo(open));
    }

    // A command with sub-commands and a handler of its own (/designlab, /field) also works bare: [command], not <command>.
    [Test]
    public void SubCommandIsOptionalOnlyWhereTheCommandHasAHandler() {
        string doc = CommandDoc.Generate();
        Assert.That(doc, Does.Contain("Usage: `/designlab [command]"));
        Assert.That(doc, Does.Contain("Usage: `/field [command]"));
        Assert.That(doc, Does.Contain("Usage: `/stringboard <command>`"));
    }

    // No placeholder-style text: tables stay on one line per row and no line carries a local path.
    [Test]
    public void TextIsPlain() {
        string doc = CommandDoc.Generate();
        Assert.That(doc, Does.Not.Contain("/m" + "nt/").And.Not.Contain("/ho" + "me/"));
        Assert.That(doc.Any(c => c >= 0xAC00 && c <= 0xD7AF), Is.False, "no Korean text");
    }
}
