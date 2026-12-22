using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Channel.Service;
using FieldWarInfo = Maple2.Server.World.Service.FieldWarInfo;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World.Containers;

// The open field war (one at a time; the two KR events run an hour apart for 5 minutes). Its rooms are on the
// first channel; a room takes players for the constant FieldWarInstanceEnterableDurationSeconds from its first
// join, and up to the map's instancefield maxCount (FieldWarRules.NeedsNewRoom). A character joins a war once: the
// ids are kept here, not on the channel's session, so a player moved out of a room (a new session) is not announced
// the war again and opens no new room with it. The join counts when the character arrives in the room (Arrive): one
// whose move was refused or lost on the way can still join.
public class FieldWarLookup {
    private readonly ChannelClientLookup channelClients;
    private readonly ServerTableMetadataStorage serverTableMetadata;
    private readonly ILogger logger = Log.ForContext<FieldWarLookup>();
    private readonly object mutex = new();

    private OpenWar? open;
    // The uid of the last war opened: the close time the client gets in the announce (FieldWarRules.AnnounceId).
    private long lastUid;

    private sealed class OpenWar(long uid, FieldWarMetadata metadata, int channel) {
        public readonly long Uid = uid;
        public readonly FieldWarMetadata Metadata = metadata;
        public readonly int Channel = channel;
        public int RoomId;
        public long OpenedTick;
        // The characters given a place in the room now open; one that asks again keeps the place it has.
        public readonly HashSet<long> Places = [];
        // Every room of this war, for the arrivals.
        public readonly HashSet<int> Rooms = [];
        public readonly HashSet<long> JoinedCharacters = [];
    }

    public FieldWarLookup(ChannelClientLookup channelClients, ServerTableMetadataStorage serverTableMetadata) {
        this.channelClients = channelClients;
        this.serverTableMetadata = serverTableMetadata;
    }

    // The open war, for the announce at a field enter; null for a character that joined it.
    public FieldWarInfo? Get(long characterId) {
        lock (mutex) {
            return open == null || open.JoinedCharacters.Contains(characterId) ? null : new FieldWarInfo {
                EventId = open.Uid,
                FieldWarId = open.Metadata.Id,
                Channel = open.Channel,
                MapId = open.Metadata.MapId,
            };
        }
    }

    // Opens the war, closing at closeTime, and announces it on every channel. Returns its uid.
    public long Open(FieldWarMetadata war, DateTimeOffset closeTime) {
        long uid;
        lock (mutex) {
            uid = OpenLocked(war, closeTime);
        }
        Announce(war, uid);
        return uid;
    }

    // Opens the war as Open does when no war is open; null (nothing opened) while one is. The check and the opening are
    // one step, so two starts at once open one war.
    public long? TryOpen(FieldWarMetadata war, DateTimeOffset closeTime) {
        long uid;
        lock (mutex) {
            if (open != null) {
                return null;
            }
            uid = OpenLocked(war, closeTime);
        }
        Announce(war, uid);
        return uid;
    }

    private long OpenLocked(FieldWarMetadata war, DateTimeOffset closeTime) {
        long uid = lastUid = FieldWarRules.AnnounceId(closeTime, lastUid);
        open = new OpenWar(uid, war, channelClients.FirstChannel());
        return uid;
    }

    private void Announce(FieldWarMetadata war, long uid) {
        foreach ((int channelId, ChannelClient client) in channelClients) {
            try {
                client.TimeEvent(new TimeEventRequest {
                    AnnounceFieldWar = new TimeEventRequest.Types.AnnounceFieldWar {
                        FieldWarId = war.Id,
                        EventId = uid,
                    },
                });
            } catch (RpcException ex) {
                logger.Error("Channel {Channel} did not take the field war announce: {Message}", channelId, ex.Message);
            }
        }
    }

    public void Close(long uid) {
        lock (mutex) {
            if (open == null || open.Uid != uid) {
                return;
            }
            open = null;
        }
        foreach ((int channelId, ChannelClient client) in channelClients) {
            try {
                client.TimeEvent(new TimeEventRequest {
                    CloseFieldWar = new TimeEventRequest.Types.CloseFieldWar {
                        EventId = uid,
                    },
                });
            } catch (RpcException ex) {
                logger.Error("Channel {Channel} did not take the field war close: {Message}", channelId, ex.Message);
            }
        }
    }

    // A character that arrives at a game server for this field: one of the open war's rooms makes it joined.
    // Every field entry of every player comes here, and Join holds the lock while the channel makes a room, so an
    // arrival on any other map does not wait for it.
    public void Arrive(long characterId, int mapId, int roomId) {
        if (Volatile.Read(ref open) is not { } war || war.Metadata.MapId != mapId) {
            return;
        }
        lock (mutex) {
            if (open != null && open.Metadata.MapId == mapId && open.Rooms.Contains(roomId)) {
                open.JoinedCharacters.Add(characterId);
            }
        }
    }

    // The room a SidePopup enter goes to; null when the war is not open (or not this one), the character joined it
    // already, or no room was made.
    public FieldWarInfo? Join(long uid, long characterId) {
        lock (mutex) {
            if (open == null || open.Uid != uid || open.JoinedCharacters.Contains(characterId)
                || !channelClients.TryGetClient(open.Channel, out ChannelClient? client)) {
                return null;
            }

            int mapId = open.Metadata.MapId;
            int maxCount = serverTableMetadata.InstanceFieldTable.Entries.TryGetValue(mapId, out InstanceFieldMetadata? instance) ? instance.MaxCount : 0;
            long now = Environment.TickCount64;
            if (FieldWarRules.NeedsNewRoom(open.RoomId, open.OpenedTick, now, serverTableMetadata.ConstantsTable.FieldWarInstanceEnterableDurationSeconds,
                    open.Places.Contains(characterId) ? 0 : open.Places.Count, maxCount)) {
                try {
                    // Room 0 of an instance map is a new room (FieldEntryRules.NewFieldPerEntry).
                    TimeEventResponse response = client.TimeEvent(new TimeEventRequest {
                        GetField = new TimeEventRequest.Types.GetField {
                            MapId = mapId,
                            RoomId = 0,
                        },
                    });
                    if (response.Field == null) {
                        return null;
                    }
                    open.RoomId = response.Field.RoomId;
                } catch (RpcException ex) {
                    logger.Error("Channel {Channel} did not make the field war room of map {MapId}: {Message}", open.Channel, mapId, ex.Message);
                    return null;
                }
                open.OpenedTick = now;
                open.Places.Clear();
                open.Rooms.Add(open.RoomId);
            }

            open.Places.Add(characterId);
            return new FieldWarInfo {
                EventId = open.Uid,
                FieldWarId = open.Metadata.Id,
                Channel = open.Channel,
                RoomId = open.RoomId,
                MapId = mapId,
            };
        }
    }
}
