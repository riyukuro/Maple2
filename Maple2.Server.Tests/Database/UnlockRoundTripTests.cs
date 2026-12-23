using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Maple2.Database.Model;
using Maple2.Model.Enum;
using GameEmoteState = Maple2.Model.Game.EmoteState;
using GameFishEntry = Maple2.Model.Game.FishEntry;
using GameRankReward = Maple2.Model.Game.Dungeon.DungeonRankReward;
using GameUnlock = Maple2.Model.Game.Unlock;

namespace Maple2.Server.Tests.Database;

// What a character unlocked is saved as one row (CharacterUnlock) and read from it at each login and channel move: a
// collection that the load leaves out is empty for the session, and that session's next save empties it in the row.
public class UnlockRoundTripTests {
    private static readonly JsonSerializerOptions WithFields = new() { IncludeFields = true };

    // Every collection holds something, so one that the save or the load leaves out shows.
    private static GameUnlock Filled() {
        var unlock = new GameUnlock { HairSlotExpand = 6 };
        short slots = 1;
        foreach (PropertyInfo bag in typeof(InventoryExpand).GetProperties()) {
            unlock.Expand[Enum.Parse<InventoryType>(bag.Name)] = slots++;
        }
        unlock.Maps.Add(2000062);
        unlock.Taxis.Add(2000001);
        unlock.Titles.Add(10000001);
        unlock.Emotes.Add(90200001);
        unlock.EmoteStates[90200001] = new GameEmoteState { LearnTime = 1_700_000_000, Favorite = true };
        unlock.StickerSets[1] = 1_800_000_000;
        unlock.MasteryRewardsClaimed[2] = true;
        unlock.DungeonRankRewards[7] = new GameRankReward(7) { RankClaimed = 3, ExpiryTimestamp = 1_800_000_000 };
        unlock.Pets[60000001] = 4;
        unlock.FishAlbum[8] = new GameFishEntry(8) { TotalCaught = 5, TotalPrizeFish = 2, LargestSize = 99 };
        unlock.InteractedObjects.Add(11);
        unlock.CollectedItems[12] = 13;
        unlock.FamePoints[Enum.GetValues<AllianceType>().Last()] = 14;
        unlock.FameLogs[15] = 1_700_000_001;
        return unlock;
    }

    private static Dictionary<string, string[]> Collections(GameUnlock unlock) {
        const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance;
        IEnumerable<(string Name, object? Value)> members = typeof(GameUnlock).GetFields(Public).Select(field => (field.Name, field.GetValue(unlock)))
            .Concat(typeof(GameUnlock).GetProperties(Public).Select(property => (property.Name, property.GetValue(unlock))));
        return members.Where(member => member.Value is IEnumerable)
            .ToDictionary(member => member.Name, member => ((IEnumerable) member.Value!).Cast<object>()
                .Select(entry => JsonSerializer.Serialize(entry, entry.GetType(), WithFields)).Order(StringComparer.Ordinal).ToArray());
    }

    [Test]
    public void EveryCollection_IsLoadedAsItWasSaved() {
        GameUnlock unlock = Filled();
        CharacterUnlock row = unlock;
        GameUnlock loaded = row;

        Dictionary<string, string[]> saved = Collections(unlock);
        Dictionary<string, string[]> read = Collections(loaded);
        Assert.Multiple(() => {
            foreach ((string name, string[] entries) in saved) {
                Assert.That(entries, Is.Not.Empty, $"{name} is not filled by this test");
                Assert.That(read[name], Is.EqualTo(entries), name);
            }
            Assert.That(loaded.HairSlotExpand, Is.EqualTo(unlock.HairSlotExpand));
        });
    }

    [Test]
    public void TheSeasonRanksGiven_AreLoadedFromTheRow() {
        CharacterUnlock row = Filled();
        GameUnlock loaded = row;

        Assert.That(loaded.DungeonRankRewards.Keys, Is.EqualTo(new[] { 7 }));
        Assert.That(loaded.DungeonRankRewards[7].RankClaimed, Is.EqualTo(3));
        Assert.That(loaded.DungeonRankRewards[7].ExpiryTimestamp, Is.EqualTo(1_800_000_000));
    }

    // A row from before the column holds no list, and a row edited by hand can hold an entry without a reward.
    [Test]
    public void ARowWithoutSeasonRanks_LoadsWithNone() {
        CharacterUnlock row = Filled();
        row.DungeonRankRewards = null!;
        GameUnlock loaded = row;
        Assert.That(loaded.DungeonRankRewards, Is.Empty);

        row.DungeonRankRewards = new Dictionary<int, DungeonRankReward> { [7] = null! };
        loaded = row;
        Assert.That(loaded.DungeonRankRewards, Is.Empty);
    }
}
