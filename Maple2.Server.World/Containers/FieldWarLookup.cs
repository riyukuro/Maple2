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
        // The room a join is having made now; its result tells the joins that wait for it whether there is one.
        public TaskCompletionSource<bool>? Making;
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
    // Every field entry of every player comes here: one on another map takes no lock, and one on the war's map does not
    // wait for a room being made (Join).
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
    // already, or no room was made. The channel is asked for a room outside the lock, so arrivals and announces do not
    // wait for its answer. One join at a time asks: the others that need a room wait for that one.
    public FieldWarInfo? Join(long uid, long characterId) {
        while (true) {
            OpenWar war;
            ChannelClient? client;
            TaskCompletionSource<bool>? making;
            TaskCompletionSource<bool>? mine = null;
            long now = Environment.TickCount64;
            lock (mutex) {
                if (open == null || open.Uid != uid || open.JoinedCharacters.Contains(characterId)
                    || !channelClients.TryGetClient(open.Channel, out client)) {
                    return null;
                }

                war = open;
                int maxCount = serverTableMetadata.InstanceFieldTable.Entries.TryGetValue(war.Metadata.MapId, out InstanceFieldMetadata? instance) ? instance.MaxCount : 0;
                if (!FieldWarRules.NeedsNewRoom(war.RoomId, war.OpenedTick, now, serverTableMetadata.ConstantsTable.FieldWarInstanceEnterableDurationSeconds,
                        war.Places.Contains(characterId) ? 0 : war.Places.Count, maxCount)) {
                    return Place(war, characterId);
                }
                making = war.Making;
                if (making == null) {
                    // The joins that wait go on by themselves, not on this thread.
                    mine = war.Making = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            if (mine == null) {
                if (!making!.Task.GetAwaiter().GetResult()) {
                    return null;
                }
                continue;
            }

            int roomId = 0;
            FieldWarInfo? place = null;
            try {
                roomId = MakeRoom(client, war);
            } finally {
                lock (mutex) {
                    war.Making = null;
                    if (roomId != 0) {
                        war.RoomId = roomId;
                        war.OpenedTick = now;
                        war.Places.Clear();
                        war.Rooms.Add(roomId);
                        // The war can have closed while the channel made the room. The place is taken in this step:
                        // the joins that wait could fill the room before this one.
                        if (open == war && !war.JoinedCharacters.Contains(characterId)) {
                            place = Place(war, characterId);
                        }
                    }
                }
                mine.SetResult(roomId != 0);
            }
            return place;
        }
    }

    // Under the lock: the character's place in the room now open.
    private static FieldWarInfo Place(OpenWar war, long characterId) {
        war.Places.Add(characterId);
        return new FieldWarInfo {
            EventId = war.Uid,
            FieldWarId = war.Metadata.Id,
            Channel = war.Channel,
            RoomId = war.RoomId,
            MapId = war.Metadata.MapId,
        };
    }

    // A new room of the war's map, 0 when the channel made none.
    private int MakeRoom(ChannelClient client, OpenWar war) {
        try {
            // Room 0 of an instance map is a new room (FieldEntryRules.NewFieldPerEntry).
            TimeEventResponse response = client.TimeEvent(new TimeEventRequest {
                GetField = new TimeEventRequest.Types.GetField {
                    MapId = war.Metadata.MapId,
                    RoomId = 0,
                },
            });
            return response.Field?.RoomId ?? 0;
        } catch (RpcException ex) {
            logger.Error("Channel {Channel} did not make the field war room of map {MapId}: {Message}", war.Channel, war.Metadata.MapId, ex.Message);
            return 0;
        }
    }
}
