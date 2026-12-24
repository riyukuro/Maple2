using System.Collections.Concurrent;
using Grpc.Core;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World.Containers;

public class WorldBossManager : IDisposable {
    public required ChannelClientLookup ChannelClients { get; init; }

    public readonly WorldBoss Boss;
    public readonly ConcurrentDictionary<int, byte> AliveChannels = new();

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
            TimeEventResponse response = client.TimeEvent(new TimeEventRequest {
                AnnounceWorldBoss = new TimeEventRequest.Types.AnnounceWorldBoss {
                    MetadataId = Boss.MetadataId,
                    EventId = Boss.Id,
                    EndTick = Boss.EndTick,
                    NextSpawnTimestamp = Boss.NextSpawnTimestamp,
                    Channels = { channels },
                    NoSpawn = instanced,
                },
            });
            // Here, not after the others' answers: the boss is alive on this channel from now on.
            if (!instanced) {
                AliveChannels.TryAdd(channelId, 0);
            }
            return response;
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

    public void Dispose() {
        TellChannels("close", (_, client) => client.TimeEvent(new TimeEventRequest {
            CloseWorldBoss = new TimeEventRequest.Types.CloseWorldBoss {
                MetadataId = Boss.MetadataId,
                EventId = Boss.Id,
            },
        }));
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
