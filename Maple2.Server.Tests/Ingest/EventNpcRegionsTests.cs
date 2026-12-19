using System;
using System.Collections.Generic;
using System.Numerics;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The SpawnNpc game events whose spawn point is no region spawn of their field (EventNpcRegions): the field skips them,
// so the npc never stands there. KR's 202103 CherryBlossom event names spawn point 96 on 02000088, 02000111 and
// 02000115, which have no region spawn 96, while 02000103 has its 96; before, the ingest said nothing about them.
public class EventNpcRegionsTests {
    private static MapEntity Region(string xblock, int id) => new(xblock, Guid.NewGuid(), $"MS2RegionSpawn_{id}") {
        Block = new Ms2RegionSpawn(id, false, Vector3.Zero, Vector3.Zero),
    };

    private static GameEventMetadata Event(int id, GameEventData data) =>
        new(id, GameEventType.SpawnNpc, DateTime.MinValue, DateTime.MaxValue, TimeSpan.Zero, TimeSpan.Zero, [], data,
            string.Empty, string.Empty, string.Empty, string.Empty);

    [Test]
    public void ListsTheEventsWhoseFieldLacksTheRegionSpawn() {
        (int, string)[] maps = [(2000103, "02000103_bf"), (2000088, "02000088_bf"), (2000111, "02000111_bf")];
        MapEntity[] entities = [Region("02000103_bf", 96), Region("02000088_bf", 1), Region("02000088_bf", 95)];
        var events = new GameEventTable(new Dictionary<int, GameEventMetadata> {
            [3] = Event(3, new SpawnNpcEvent(2000111, 96, 11004849, 0)),
            [1] = Event(1, new SpawnNpcEvent(2000103, 96, 11004850, 0)),
            [2] = Event(2, new SpawnNpcEvent(2000088, 96, 11004847, 0)),
            [4] = Event(4, new SpawnNpcEvent(2000999, 1, 11004848, 0)),
        });

        List<string> missing = EventNpcRegions.Missing(maps, entities, [new ServerTableMetadata { Name = "gameEvent.xml", Table = events }]);

        Assert.That(missing, Is.EqualTo(new[] {
            "event 2: npc 11004847 at spawn point 96 of 2000088: the map has no region spawn 96",
            "event 3: npc 11004849 at spawn point 96 of 2000111: the map has no region spawn 96",
            "event 4: npc 11004848 at spawn point 1 of 2000999: no such map",
        }));
    }

    [Test]
    public void WithEveryRegionThere_ListsNothing() {
        var events = new GameEventTable(new Dictionary<int, GameEventMetadata> {
            [1] = Event(1, new SpawnNpcEvent(2000103, 96, 11004850, 0)),
        });
        Assert.That(EventNpcRegions.Missing([(2000103, "02000103_BF")], [Region("02000103_bf", 96)],
            [new ServerTableMetadata { Name = "gameEvent.xml", Table = events }]), Is.Empty);
    }
}
