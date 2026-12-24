using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Maple2.Model.Metadata;

namespace Maple2.Server.World.Containers;

public class WorldBossLookup {
    private readonly ChannelClientLookup channelClients;
    private readonly ConcurrentDictionary<int, WorldBossManager> activeManagers = new();
    private int nextEventId = 1;

    public WorldBossLookup(ChannelClientLookup channelClients) {
        this.channelClients = channelClients;
        channelClients.ChannelInactive += EndChannel;
    }

    // A channel that stopped took its bosses along, and starts again without them: before, it stayed on the world map
    // until the close, and one that stopped after the close until the next run.
    private void EndChannel(int channel) {
        foreach (WorldBossManager manager in activeManagers.Values) {
            manager.RemoveChannel(channel);
            DropIfOver(manager);
        }
    }

    public bool TryGet(int metadataId, [NotNullWhen(true)] out WorldBossManager? manager) {
        return activeManagers.TryGetValue(metadataId, out manager);
    }

    public IEnumerable<WorldBossManager> GetAll() => activeManagers.Values;

    public bool Create(WorldBossMetadata metadata, long endTick, long nextSpawnTimestamp, out int eventId) {
        int id = Interlocked.Increment(ref nextEventId);
        var manager = new WorldBossManager(metadata, id, endTick, nextSpawnTimestamp) {
            ChannelClients = channelClients,
        };

        // A closed run that is still listed (its boss is fought past its time somewhere) does not hold the next one up.
        // The announce lists every channel again: that boss is still there, and a unique one is not spawned beside it.
        while (!activeManagers.TryAdd(metadata.Id, manager)) {
            if (!activeManagers.TryGetValue(metadata.Id, out WorldBossManager? last)) {
                continue;
            }
            if (!last.Closed) {
                eventId = 0;
                return false;
            }
            activeManagers.TryRemove(new KeyValuePair<int, WorldBossManager>(metadata.Id, last));
        }

        eventId = id;
        return true;
    }

    // The start of a boss's run: the event is made and every channel is told (WorldShareInfo + LegionBattle rows, the
    // spawn on the player channels). False, and nobody is told, while the boss is still alive from a run before.
    public bool Start(WorldBossMetadata metadata, long spawnTimestamp, long endTick, long nextSpawnTimestamp, out int eventId) {
        if (!Create(metadata, endTick, nextSpawnTimestamp, out eventId) || !TryGet(metadata.Id, out WorldBossManager? manager)) {
            return false;
        }
        manager.Boss.SpawnTimestamp = spawnTimestamp;
        manager.Announce();
        return true;
    }

    // The boss of this run is gone from this channel (killed, left, or not there at the close). Word of a run before does
    // not take the channel off the run after it.
    public void RemoveChannel(int metadataId, int eventId, int channel) {
        if (activeManagers.TryGetValue(metadataId, out WorldBossManager? manager) && manager.Boss.Id == eventId) {
            manager.RemoveChannel(channel);
            DropIfOver(manager);
        }
    }

    // The end of the run's LifeTime: every channel is told. A boss that was hit just before stays on its channel, so the
    // run stays listed for the world map until the last channel said that its boss is gone.
    public void Close(int metadataId) {
        if (activeManagers.TryGetValue(metadataId, out WorldBossManager? manager)) {
            manager.Close();
            DropIfOver(manager);
        }
    }

    private void DropIfOver(WorldBossManager manager) {
        if (manager is { Closed: true, AliveChannels.IsEmpty: true }) {
            activeManagers.TryRemove(new KeyValuePair<int, WorldBossManager>(manager.Boss.MetadataId, manager));
        }
    }
}
