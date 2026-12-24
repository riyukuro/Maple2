using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Maple2.Server.Tests.Game;

// Inventory.Consume uses items up in memory only; the row follows with the next session save. That is right only
// where what the item gives is in memory too (a buff, a revival, a summoned npc). Anything stored needs the item's row
// in the same store: StoredGift, ItemChange, or Inventory.PlanConsume with SaveTaken.
public class UnstoredConsumeTests {
    private static readonly Dictionary<string, int> Known = new() {
        ["ChangeAttributesScrollHandler.cs"] = 1, // The lock used with a scroll; stored with the choice.
        ["FieldPlayer.cs"] = 1,                   // The cost of a cast.
        ["ItemUseHandler.cs"] = 9,                // Billboard, npc, survival scan, buffs, and calls to a party, medic, guild or wedding.
        ["MicrogameHandler.cs"] = 1,              // The invited player's ticket; put back when the game does not start.
        ["RevivalHandler.cs"] = 2,                // A revival.
    };

    [Test]
    public void ItemsUsedUpInMemoryOnly_AreTheKnownOnes() {
        string server = Path.Combine(TestsFolder(), "..", "Maple2.Server.Game");
        if (!Directory.Exists(server)) {
            Assert.Ignore("The sources are not on this computer.");
        }

        Dictionary<string, int> found = Directory.EnumerateFiles(server, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Select(file => (Name: Path.GetFileName(file), Count: Regex.Count(System.IO.File.ReadAllText(file), @"\bInventory\.Consume\(")))
            .Where(file => file.Count > 0)
            .ToDictionary(file => file.Name, file => file.Count);

        Assert.That(found, Is.EquivalentTo(Known), "Store the item with what it gives, or add the place here with the reason.");
    }

    private static string TestsFolder([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "..");
}
