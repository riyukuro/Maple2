using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Field;

// Fields made beside the thread that asks for them (GameSession.WhenMapReady): a new map takes from some 20 to more
// than 100 ms, and every player and monster of the old map stood still for that time.
public partial class FieldManager {
    public sealed partial class Factory {
        // How long a shutdown waits for the maps being made.
        private static readonly TimeSpan BuildStopWait = TimeSpan.FromSeconds(10);

        // Maps made at once on the channel: each keeps a core busy for its time.
        private readonly SemaphoreSlim buildSlots = new(Math.Max(1, Environment.ProcessorCount / 2));
        private int building;
        private int closing;

        // Tests: makes the field in place of the map's data (map id, owner id, room id).
        internal Func<int, long, int, FieldManager?>? FieldMaker;

        // The open field a move to this map enters, when it is known without asking the database or making one; null:
        // the answer needs Get. Homes always do (their cubes are compared), and so do maps with a field per entry or
        // per owner. It takes no lock, so the field may close before the move: Get stays the authority.
        internal FieldManager? Running(int mapId, long ownerId, int roomId) {
            fields.TryGetValue(mapId, out ConcurrentDictionary<int, FieldManager>? rooms);
            if (roomId != 0) {
                FieldManager? room = rooms?.GetValueOrDefault(roomId);
                room ??= subDungeonFields.GetValueOrDefault(roomId);
                room ??= dungeons.GetValueOrDefault(roomId);
                return room is { Retired: false } ? room : null;
            }
            if (ServerTableMetadata.InstanceFieldTable.Entries.TryGetValue(mapId, out InstanceFieldMetadata? instance)
                && instance.Type != InstanceType.channelScale
                && (instance.Type is InstanceType.ugcMap or InstanceType.DungeonLobby
                    || FieldEntryRules.HasOwnerRoom(instance.Type, ownerId, roomId) || FieldEntryRules.NewFieldPerEntry(instance.Type, ownerId, roomId))) {
                return null;
            }
            return rooms?.Values.FirstOrDefault(field => !field.Retired && field.RankDuel is null && field.Arena is null && field.UgcOx is null
                && field.DesignLabOwner == 0);
        }

        // Get on a thread of its own, with a place reserved in the field for the caller (TryReserveEntry), who gives it
        // back. Players who ask for one map at the same time get one field, as from Get: the map's lock is the same.
        // null: no field, or the channel stops.
        internal Task<FieldManager?> BuildAsync(int mapId, long ownerId, int roomId) {
            return Build(GetMapLock(mapId), () => Running(mapId, ownerId, roomId), () => GetInternal(mapId, ownerId, roomId));
        }

        // The same for a field that no map lock guards (the room of a portal); make is called on a thread of its own.
        internal Task<FieldManager?> BuildAsync(Func<FieldManager?> make) => Build(null, () => null, make);

        private async Task<FieldManager?> Build(SemaphoreSlim? mapLock, Func<FieldManager?> find, Func<FieldManager?> make) {
            // A shutdown sets closing before it reads the count, so either it waits for this one or this one stops.
            Interlocked.Increment(ref building);
            bool locked = false, slot = false;
            try {
                if (Volatile.Read(ref closing) != 0) {
                    return null;
                }
                if (mapLock != null) {
                    await mapLock.WaitAsync();
                    locked = true;
                }
                // Another player's wait made it.
                if (find() is { } found && found.TryReserveEntry()) {
                    return found;
                }
                await buildSlots.WaitAsync();
                slot = true;
                return await Task.Factory.StartNew(() => Reserved(make), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            } catch (Exception ex) {
                logger.Error(ex, "A field was not made");
                return null;
            } finally {
                if (slot) {
                    buildSlots.Release();
                }
                if (locked) {
                    mapLock!.Release();
                }
                Interlocked.Decrement(ref building);
            }
        }

        // The field can close between the answer and the reservation: it is asked for again. The count is only a bound.
        private FieldManager? Reserved(Func<FieldManager?> make) {
            for (int i = 0; i < 5 && Volatile.Read(ref closing) == 0; i++) {
                FieldManager? field = make();
                if (field == null) {
                    return null;
                }
                if (field.TryReserveEntry()) {
                    return field;
                }
            }
            return null;
        }

        // No map is made from here on, and the ones being made are ready (so Dispose finds and closes them).
        private void StopBuilding() {
            Interlocked.Exchange(ref closing, 1);
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref building) == 0, BuildStopWait)) {
                logger.Warning("Maps are still being made after {Wait}, the channel closes beside them", BuildStopWait);
            }
        }
    }
}
