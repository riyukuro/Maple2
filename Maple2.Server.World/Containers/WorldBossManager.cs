using System.Collections.Concurrent;
using Grpc.Core;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World.Containers;

public class WorldBossManager {
    public required ChannelClientLookup ChannelClients { get; init; }

    public readonly WorldBoss Boss;
    public readonly ConcurrentDictionary<int, byte> AliveChannels = new();
    // The run's time is over; the channels still in AliveChannels have a boss that is being fought.
    public bool Closed { get; private set; }

    public WorldBossManager(WorldBossMetadata metadata, int id, long endTick, long nextSpawnTimestamp) {
        Boss = new WorldBoss(metadata, id) {
            EndTick = endTick,
            NextSpawnTimestamp = nextSpawnTimestamp,
        };
    }

    public void RemoveChannel(int channel) => AliveChannels.TryRemove(channel, out _);

    public void Announce() {
        // KMS2 sends every player one "boss appeared" row per channel (WorldShareInfo), not only its own channel's.
        int[] channels = ChannelClients.Keys.OrderBy(channel => channel).ToArray();
        TellChannels("announce", (channelId, client) => {
            // The instanced-content channel's players (in dungeons) get the rows too; the boss spawns on the player
            // channels only.
            bool instanced = ChannelClients.IsInstanced(channelId);
            // Listed before the call: a boss killed, or a channel stopped, before the call returns takes it off again.
            if (!instanced) {
                AliveChannels.TryAdd(channelId, 0);
            }
            return OrRemove(channelId, () => client.TimeEvent(new TimeEventRequest {
                AnnounceWorldBoss = new TimeEventRequest.Types.AnnounceWorldBoss {
                    MetadataId = Boss.MetadataId,
                    EventId = Boss.Id,
                    EndTick = Boss.EndTick,
                    NextSpawnTimestamp = Boss.NextSpawnTimestamp,
                    Channels = { channels },
                    NoSpawn = instanced,
                },
            }));
        });
    }

    public void WarnChannels() {
        TellChannels("warning", (_, client) => client.TimeEvent(new TimeEventRequest {
            WarnWorldBoss = new TimeEventRequest.Types.WarnWorldBoss {
                MetadataId = Boss.MetadataId,
                EventId = Boss.Id,
            },
        }));
    }

    public void Close() {
        Closed = true;
        // A channel that went down since the announce takes its boss along.
        foreach (int channelId in AliveChannels.Keys.Except(ChannelClients.Keys)) {
            RemoveChannel(channelId);
        }
        // A channel that did not take the close will not tell when its boss is gone.
        TellChannels("close", (channelId, client) => OrRemove(channelId, () => client.TimeEvent(new TimeEventRequest {
            CloseWorldBoss = new TimeEventRequest.Types.CloseWorldBoss {
                MetadataId = Boss.MetadataId,
                EventId = Boss.Id,
            },
        })));
    }

    // A channel whose call fails leaves the run at once, not when the last channel has answered.
    private TimeEventResponse OrRemove(int channelId, Func<TimeEventResponse> call) {
        try {
            return call();
        } catch {
            RemoveChannel(channelId);
            throw;
        }
    }

    // Every channel at once: one that is down or hangs keeps it from no other.
    private void TellChannels(string what, Func<int, ChannelClient, TimeEventResponse> tell) {
        foreach ((int channelId, _, Exception? error) in ChannelClients.AskAll(tell)) {
            switch (error) {
                case null:
                    break;
                case RpcException { StatusCode: StatusCode.Unavailable }:
                    Log.Warning("Channel {Channel} unavailable for the {What} of field boss {BossId}", channelId, what, Boss.MetadataId);
                    break;
                default:
                    Log.Error(error, "The {What} of field boss {BossId} not sent to channel {Channel}", what, Boss.MetadataId, channelId);
                    break;
            }
        }
    }
}
