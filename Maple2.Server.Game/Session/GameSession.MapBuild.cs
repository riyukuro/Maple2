using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

// A move to a map that is not open yet: the map is made beside the thread of the field the player stands in
// (FieldManager.Factory.BuildAsync) and the move follows on that thread when it is ready. The player stays in the old
// field until then, with its packets held, as they waited behind the move before.
public partial class GameSession {
    // While a save is being written the ready move asks again after this time.
    private static readonly TimeSpan MoveRetry = TimeSpan.FromMilliseconds(15);

    // The map being made for the player, and what follows it. The place reserved in the made field has one owner at a
    // time, decided by the state: the maker (0, until Complete), the wait (1), then whoever ends it (2: Take or Cancel).
    private sealed class MapBuild(object key, Action go) {
        public readonly object Key = key;
        public Action Go = go;
        private FieldManager? field;
        private int state;

        // False: cancelled meanwhile, the field stays the caller's.
        public bool Complete(FieldManager? made) {
            field = made;
            return Interlocked.CompareExchange(ref state, 1, 0) == 0;
        }

        public bool Take() => Interlocked.CompareExchange(ref state, 2, 1) == 1;

        public void Cancel() {
            if (Interlocked.Exchange(ref state, 2) == 1) {
                TakeField()?.ReleaseEntry();
            }
        }

        // The field with its reservation, once.
        public FieldManager? TakeField() => Interlocked.Exchange(ref field, null);
    }

    private MapBuild? mapBuild;
    // The made map while its move runs: ReserveField takes it. One with no field is a map that could not be made.
    private MapBuild? readyMap;

    // Tests set it: a field without a running loop has no thread to compare with.
    internal bool? BuildsMapsBehind { get; set; }

    // Runs go, which moves the player to this map (PrepareField with the same map, owner and room), once the map is
    // open: at once when it is or when the move will not enter it, else later on the field's thread. The player may
    // leave, die or disconnect before that: go must not count on anything done before this call (no fare is taken, no
    // state changed), and it does not run when the player left. Asked again for the same map (a trigger does so every
    // tick) only go is replaced; another map takes the place of the first.
    internal void WhenMapReady(int mapId, long ownerId, int roomId, Action go) {
        if (!OnOwnField(BuildsMapsBehind, out FieldManager? field)) {
            go();
            return;
        }
        ownerId = MoveOwner(mapId, ownerId);
        var key = (mapId, ownerId, roomId);
        if (readyMap?.Key is ValueTuple<int, long, int> ready && ready == key || !MakesMap(field, mapId, ownerId, roomId)) {
            go();
            return;
        }
        WhenMade(field, key, () => FieldFactory.BuildAsync(mapId, ownerId, roomId), go);
    }

    // The same for a field made by make (called on another thread), known by key: it stays open until go has run.
    // False: nothing was started, the caller makes the field itself.
    internal bool WhenMade(object key, Func<FieldManager?> make, Action go) {
        if (readyMap != null || !OnOwnField(BuildsMapsBehind, out FieldManager? field)) {
            return false;
        }
        WhenMade(field, key, () => FieldFactory.BuildAsync(make), go);
        return true;
    }

    private void WhenMade(FieldManager field, object key, Func<Task<FieldManager?>> make, Action go) {
        if (mapBuild is { } pending && pending.Key.Equals(key)) {
            pending.Go = go;
            return;
        }
        CancelMapBuild();
        var build = new MapBuild(key, go);
        Interlocked.Exchange(ref mapBuild, build);
        // A close that began before this did not see it.
        if (CloseBegun) {
            CancelMapBuild();
            return;
        }
        _ = MakeMap(field, build, make);
    }

    private async Task MakeMap(FieldManager field, MapBuild build, Func<Task<FieldManager?>> make) {
        FieldManager? made = await make();
        if (build.Complete(made)) {
            field.RunOnField(() => EnterMadeMap(field, build));
        } else {
            made?.ReleaseEntry();
        }
    }

    private void EnterMadeMap(FieldManager field, MapBuild build) {
        if (mapBuild != build) {
            return;
        }
        // The move would wait on this thread for a save that is being written.
        if (SavePending()) {
            field.Scheduler.Schedule(() => EnterMadeMap(field, build), MoveRetry);
            return;
        }
        // The end of that save can have closed the session or sent it to another server.
        if (CloseBegun || leaving || Field != field) {
            CancelMapBuild();
            return;
        }
        if (mapBuild != build || !build.Take()) {
            return;
        }
        mapBuild = null;
        readyMap = build;
        try {
            build.Go();
        } finally {
            readyMap = null;
            build.TakeField()?.ReleaseEntry();
        }
    }

    // The player leaves the field another way, or closes.
    private void CancelMapBuild() => Interlocked.Exchange(ref mapBuild, null)?.Cancel();

    // The player waits for a map to move to: its field must not end under it, and nothing else needs to send it away.
    internal bool WaitsForMap => mapBuild != null;

    // The field keeps the session's packets: a save's write or a map being made is waited for.
    internal bool HoldsPackets() => SavePending() || mapBuild != null;

    // Whether the move asks the factory for a field that is not open yet. A move PrepareField refuses or sends to
    // another server makes none.
    private bool MakesMap(FieldManager field, int mapId, long ownerId, int roomId) {
        if (field is DungeonFieldManager || mapId == DesignLabRules.MapId || FieldFactory.Running(mapId, ownerId, roomId) != null) {
            return false;
        }
        return !InstancedGameRules.FieldChangeMigrates(GameServer.InstancedContent, false, ServerTableMetadata.InstanceFieldTable.Entries.ContainsKey(mapId), roomId)
               && MapMetadata.TryGet(mapId, out MapMetadata? target)
               && !target.Property.NotInPlayedClient
               && FieldEntryRules.AdminFieldAllowed(target.Limit.EnterAdminLevel, GmCheck.IsGm(Player.Value.Account.AdminPermissions));
    }

    // Entering a home without an owner is entering the own one.
    private long MoveOwner(int mapId, long ownerId) => mapId == Player.Value.Home.Indoor.MapId && ownerId == 0 ? AccountId : ownerId;

    // The field made for this move, with its place reserved. True with null: it could not be made.
    private bool TakeReadyMap(int mapId, long ownerId, int roomId, out FieldManager? field) {
        field = null;
        if (readyMap is not { Key: ValueTuple<int, long, int> key } ready || key != (mapId, ownerId, roomId)) {
            return false;
        }
        readyMap = null;
        field = ready.TakeField();
        if (field is { Retired: true }) {
            // Its time ran out while the move waited: the factory is asked again.
            field.ReleaseEntry();
            field = null;
            return false;
        }
        return true;
    }

    // WhenMapReady for a move that is refused to the dead: a player killed while the map was made stays. It would arrive
    // alive and healed (RevivalRules.FillsHpOnFieldEntry), a revive for nothing.
    internal void WhenMapReadyAlive(int mapId, long ownerId, int roomId, Action go) {
        WhenMapReady(mapId, ownerId, roomId, () => {
            if (Player.IsDead) {
                Logger.Debug("Move of {CharacterId} to {MapId} dropped: killed while the map was made", CharacterId, mapId);
                return;
            }
            go();
        });
    }

    // A move with nothing to pay: PrepareField and its answer, once the map is open.
    internal void ChangeField(int mapId, int portalId = -1, long ownerId = 0, int roomId = 0, Vector3 position = default, Vector3 rotation = default) {
        WhenMapReady(mapId, ownerId, roomId, () => SendFieldEnter(PrepareField(mapId, portalId, ownerId, roomId, position, rotation)));
    }
}
