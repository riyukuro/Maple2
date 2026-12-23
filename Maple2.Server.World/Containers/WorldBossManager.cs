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
        foreach ((int channelId, ChannelClient channelClient) in ChannelClients) {
            // The instanced-content channel's players (in dungeons) get the rows too; the boss spawns on the player
            // channels only.
            bool instanced = ChannelClients.IsInstanced(channelId);
            // Listed before the call: a boss killed, or a channel stopped, before the call returns takes it off again.
            if (!instanced) {
                AliveChannels.TryAdd(channelId, 0);
            }
            try {
                channelClient.TimeEvent(new TimeEventRequest {
                    AnnounceWorldBoss = new TimeEventRequest.Types.AnnounceWorldBoss {
                        MetadataId = Boss.MetadataId,
                        EventId = Boss.Id,
                        EndTick = Boss.EndTick,
                        NextSpawnTimestamp = Boss.NextSpawnTimestamp,
                        Channels = { channels },
                        NoSpawn = instanced,
                    },
                });
            } catch (RpcException rpcException) {
                RemoveChannel(channelId);
                if (rpcException.StatusCode == StatusCode.Unavailable) {
                    Log.Warning("Channel {Channel} unavailable when announcing field boss {BossId}", channelId, Boss.MetadataId);
                    continue;
                }
                Log.Error(rpcException, "Error announcing field boss {BossId} to channel {Channel}", Boss.MetadataId, channelId);
            }
        }
    }

    public void WarnChannels() {
        foreach ((int channelId, ChannelClient channelClient) in ChannelClients) {
            try {
                channelClient.TimeEvent(new TimeEventRequest {
                    WarnWorldBoss = new TimeEventRequest.Types.WarnWorldBoss {
                        MetadataId = Boss.MetadataId,
                        EventId = Boss.Id,
                    },
                });
            } catch (RpcException rpcException) {
                if (rpcException.StatusCode == StatusCode.Unavailable) {
                    Log.Warning("Channel {Channel} unavailable when warning field boss {BossId}", channelId, Boss.MetadataId);
                    continue;
                }
                Log.Error(rpcException, "Error warning field boss {BossId} on channel {Channel}", Boss.MetadataId, channelId);
            }
        }
    }

    public void Close() {
        Closed = true;
        // A channel that went down since the announce takes its boss along.
        foreach (int channelId in AliveChannels.Keys.Except(ChannelClients.Keys)) {
            RemoveChannel(channelId);
        }
        foreach ((int channelId, ChannelClient channelClient) in ChannelClients) {
            try {
                channelClient.TimeEvent(new TimeEventRequest {
                    CloseWorldBoss = new TimeEventRequest.Types.CloseWorldBoss {
                        MetadataId = Boss.MetadataId,
                        EventId = Boss.Id,
                    },
                });
            } catch (RpcException rpcException) {
                RemoveChannel(channelId); // it will not tell when its boss is gone
                if (rpcException.StatusCode == StatusCode.Unavailable) {
                    Log.Warning("Channel {Channel} unavailable when closing field boss {BossId}", channelId, Boss.MetadataId);
                    continue;
                }
                Log.Error(rpcException, "Error closing field boss {BossId} on channel {Channel}", Boss.MetadataId, channelId);
            }
        }
    }
}
