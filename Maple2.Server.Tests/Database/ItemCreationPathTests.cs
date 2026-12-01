using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Maple2.Server.Tests.Database;

// Every path that makes an item new goes through Item's initializing constructor, which gives the item its expiry
// (Item.MadeExpiry: the fixed date, the calendar, usePeriod and the term of its termTag, ItemMetadataLife.TermEnd).
// Only the copies of an item that already exists skip it, and they keep that item's expiry: Item.Clone, Item.Mutate
// and the load of a stored row (Maple2.Database's Item model). The walk reads the source of every server project.
public class ItemCreationPathTests {
    private static readonly string[] Projects = [
        "Maple2.Server.Game", "Maple2.Server.World", "Maple2.Server.Login", "Maple2.Server.Core", "Maple2.Server.Web",
        "Maple2.Model", "Maple2.Database",
    ];

    // The sites that copy an existing item (initialize false), by file and count.
    private static readonly Dictionary<string, int> Copies = new() {
        [Path.Combine("Maple2.Model", "Game", "Item", "Item.cs")] = 2, // Clone, Mutate
        [Path.Combine("Maple2.Database", "Model", "Item", "Item.cs")] = 1, // a stored row's load
    };

    private static readonly Regex NewItem = new(@"new\s+(?:Maple2\.Model\.Game\.)?Item\(");

    [Test]
    public void EveryNewItem_IsMadeByTheInitializingConstructor() {
        string root = RepositoryRoot();
        var made = new List<string>();
        var copies = new Dictionary<string, int>();
        foreach (string project in Projects.Where(project => Directory.Exists(Path.Combine(root, project)))) {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories)) {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) {
                    continue;
                }
                string text = System.IO.File.ReadAllText(file);
                string relative = Path.GetRelativePath(root, file);
                foreach (Match match in NewItem.Matches(text)) {
                    string args = Arguments(text, match.Index + match.Length);
                    if (Regex.IsMatch(args, @",\s*false\s*$")) {
                        copies[relative] = copies.GetValueOrDefault(relative) + 1;
                    } else {
                        made.Add($"{relative}: new Item({args})");
                    }
                }
            }
        }
        TestContext.Progress.WriteLine($"items made new at {made.Count} sites:\n" + string.Join("\n", made));
        Assert.Multiple(() => {
            Assert.That(made, Has.Count.GreaterThanOrEqualTo(8), "the walk found too few sites");
            Assert.That(copies, Is.EquivalentTo(Copies), "a site skips the constructor's expiry");
        });
    }

    // The argument list after "new Item(", to its closing parenthesis.
    private static string Arguments(string text, int start) {
        int depth = 1;
        for (int i = start; i < text.Length; i++) {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return text[start..i];
        }
        return text[start..];
    }

    private static string RepositoryRoot() {
        DirectoryInfo? directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "Maple2.File.Ingest"))) {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
