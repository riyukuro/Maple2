using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Database;

// The game event table is kept as JSON of its ServerTable base: the ended Mapleopoly boards must read back with their
// board data, and a table written before they were kept reads back with none.
public class GameEventTableJsonTests {
    private static readonly JsonSerializerOptions Options = (JsonSerializerOptions) typeof(GameStorage).Assembly
        .GetType("Maple2.Database.Extensions.PropertyBuilderExtensions", true)!
        .GetField("Options", BindingFlags.NonPublic | BindingFlags.Static)!
        .GetValue(null)!;

    private static GameEventTable RoundTrip(ServerTable table) =>
        (GameEventTable) JsonSerializer.Deserialize<ServerTable>(JsonSerializer.Serialize(table, Options), Options)!;

    [Test]
    public void EndedBoardsSurvive() {
        var board = new BlueMarble(new ItemComponent(1, 1, 1, ItemTag.None),
            [new BlueMarble.Round(1, new ItemComponent(2, 1, 1, ItemTag.None))],
            [new BlueMarble.Slot(BlueMarbleSlotType.Start, 0, new ItemComponent(0, 0, 0, ItemTag.None))]);
        var row = new GameEventMetadata(270005, GameEventType.BlueMarble, new DateTime(2020, 2, 1), new DateTime(2020, 3, 1),
            TimeSpan.Zero, TimeSpan.Zero, [], board, string.Empty, string.Empty, string.Empty, string.Empty);
        GameEventTable read = RoundTrip(new GameEventTable(new Dictionary<int, GameEventMetadata>()) {
            EndedBoards = new Dictionary<int, GameEventMetadata> { [row.Id] = row },
        });

        Assert.That(read.EndedBoards, Is.Not.Null);
        GameEventMetadata kept = read.EndedBoards![row.Id];
        Assert.Multiple(() => {
            Assert.That(kept.Type, Is.EqualTo(GameEventType.BlueMarble));
            Assert.That(kept.EndTime - kept.StartTime, Is.EqualTo(row.EndTime - row.StartTime));
            Assert.That(kept.Data, Is.TypeOf<BlueMarble>());
            Assert.That(((BlueMarble) kept.Data).Rounds, Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void DefaultBoardIdSurvives() {
        Assert.That(RoundTrip(new GameEventTable(new Dictionary<int, GameEventMetadata>()) { DefaultBoardId = 270005 }).DefaultBoardId, Is.EqualTo(270005));
    }

    [Test]
    public void OlderTableHasNoBoards() {
        Assert.That(RoundTrip(new GameEventTable(new Dictionary<int, GameEventMetadata>())).EndedBoards, Is.Null);
    }
}
