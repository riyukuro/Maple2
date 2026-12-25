using System.Collections.Concurrent;
using System.Numerics;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;

namespace Maple2.Server.Game.Manager.Field;

public partial class FieldManager {
    public readonly ConcurrentDictionary<int, Plot> Plots = new();
    public readonly ConcurrentDictionary<long, FieldUgcBanner> Banners = new();
    private DateTimeOffset lastBannerUpdate = DateTimeOffset.MinValue;

    private void UpdateBanners() {
        if (DateTimeOffset.UtcNow - lastBannerUpdate < TimeSpan.FromMinutes(1)) {
            return;
        }

        DateTimeOffset dateTimeOffset = DateTimeOffset.UtcNow;
        foreach (FieldUgcBanner ugcBanner in Banners.Values) {
            ugcBanner.Update(FieldTick);
        }

        using GameStorage.Request db = GameStorage.Context();
        foreach (UgcBanner ugcBanner in Banners.Values) {
            List<BannerSlot> expiredSlots = ugcBanner.SlotsSnapshot().Where(x => x.Expired && UgcRules.BannerSlotSaved(x.Id)).ToList(); // a slot not written yet has no row

            db.RemoveBannerSlots(expiredSlots);
            lock (ugcBanner.Slots) {
                foreach (BannerSlot slot in expiredSlots) {
                    ugcBanner.Slots.Remove(slot);
                }
            }
        }

        lastBannerUpdate = dateTimeOffset;
    }

    public bool UpdatePlotInfo(PlotInfo plotInfo) {
        if (MapId != plotInfo.MapId || !Plots.TryGetValue(plotInfo.Number, out Plot? plot)) {
            return false;
        }

        // A name that is gone too: a forfeited plot does not keep its old owner's.
        lock (plot.EditLock) {
            plot.TakeStored(plotInfo);
        }

        Broadcast(CubePacket.UpdatePlot(plot));
        return true;
    }

    // Tells the receivers of the mails a plot save sent (a mannequin's items given back) that they have mail.
    public static void NotifyMailed(GameSession session, IEnumerable<(long CharacterId, long MailId)> mailed) {
        foreach ((long characterId, long mailId) in mailed) {
            session.World.NotifyMail(characterId, mailId);
        }
    }

    private void CommitPlot(GameSession session) {
        Home home = session.Player.Value.Home;
        if (this is HomeFieldManager homeField) {
            if (session.AccountId == homeField.OwnerId && home.Indoor.MapId == MapId && Plots.TryGetValue(home.Indoor.Number, out Plot? indoorPlot) && !indoorPlot.IsPlanner) {
                SavePlot(indoorPlot, homeField);
            }
        }

        if (home.Outdoor != null && home.Outdoor.MapId == MapId && Plots.TryGetValue(home.Outdoor.Number, out Plot? outdoorPlot)) {
            SavePlot(outdoorPlot, null);
        }

        // The cubes are copied under the plot's edit lock (a build helper may edit them on another thread), with
        // the rows the plot has at that point; the copy is written outside it. Rows written after the copy (a place
        // meanwhile) are kept, a cube removed meanwhile is not written again, and a cube turned meanwhile has its
        // rotation written again, so the rows stay what the plot holds. A remove between the save's read of the rows
        // and its write leaves that cube out of the write (SaveCubes); a write that fails otherwise takes a new
        // copy, at most 3 times.
        void SavePlot(Plot plot, HomeFieldManager? homeField) {
            const int attempts = 3;
            for (int attempt = 1; ; attempt++) {
                using GameStorage.Request saveDb = GameStorage.Context();
                bool? done = TrySavePlot(saveDb, plot, homeField);
                if (done != null) {
                    return;
                }
                if (attempt == attempts) {
                    logger.Fatal("Failed to save plot cubes: {PlotId}", plot.Id);
                    throw new InvalidOperationException($"Failed to save plot cubes: {plot.Id}");
                }
                logger.Warning("Saving plot {PlotId} failed (attempt {Attempt}), saving a new copy", plot.Id, attempt);
            }
        }

        // false: not saved (outdated), true: saved, null: the write failed (nothing was swapped in).
        bool? TrySavePlot(GameStorage.Request db, Plot plot, HomeFieldManager? homeField) {
            Dictionary<Vector3B, PlotCube> held;
            List<PlotCube> copy;
            HashSet<long> rows;
            lock (plot.EditLock) {
                // A field whose cubes are no longer the home's saves nothing: its list would replace the home's
                // cubes. The next entry loads the home again (Factory). Checked with the copy taken, under one lock.
                if (homeField != null) {
                    if (homeField.Outdated(db, plot, out rows)) {
                        logger.Warning("Home {PlotId} of {OwnerId} not saved: its cubes were written since this field loaded them", plot.Id, homeField.OwnerId);
                        return false;
                    }
                } else {
                    if (!SettlePlot(plot)) {
                        return false;
                    }
                    rows = db.GetCubeIds(plot.Id);
                }
                // The rows of the cubes the load left off stay until the owner has the cubes back.
                rows.ExceptWith(plot.LeftOut.Select(cube => cube.Id));
                rows.ExceptWith(plot.UnknownRows);
                held = new Dictionary<Vector3B, PlotCube>(plot.Cubes);
                copy = held.Values.Select(Snapshot).ToList();
            }

            var mailed = new List<(long CharacterId, long MailId)>();
            ICollection<PlotCube>? results = db.SaveCubes(plot, copy, session.CharacterId, mailed, deletable: rows);
            if (results == null) {
                return null;
            }
            NotifyMailed(session, mailed);

            Dictionary<Vector3B, PlotCube> saved = results.ToDictionary(result => result.Position);
            lock (plot.EditLock) {
                // The stray rows the save deleted are gone. One it wrote again (a cube copied, then removed with a
                // failed delete, has its row rewritten) is deleted again here, so the row does not outlive this
                // instance in memory only; if that delete fails too it stays a stray for the next save. Each write
                // here has a context of its own: a failed write leaves its change tracked in its context, and the
                // save's would send it again with every later write (a failed delete then failed each rotation).
                HashSet<long> rewritten = saved.Values.Select(result => result.Id).ToHashSet();
                plot.StrayRows.ExceptWith(rows.Where(id => !rewritten.Contains(id)));
                foreach (PlotCube stray in saved.Values.Where(result => plot.StrayRows.Contains(result.Id)).ToList()) {
                    using GameStorage.Request deleteDb = GameStorage.Context();
                    if (deleteDb.DeleteCube(stray)) {
                        plot.StrayRows.Remove(stray.Id);
                    } else {
                        logger.Error("Failed to delete stray cube row {CubeId} at position {Position}.", stray.Id, stray.Position);
                    }
                }
                var turned = new List<(PlotCube Cube, float Rotation)>();
                var changed = new List<PlotCube>();
                foreach ((Vector3B position, PlotCube cube) in held) {
                    // Only a cube still held as it was copied is replaced by its saved row.
                    if (!plot.Cubes.TryGetValue(position, out PlotCube? now) || !ReferenceEquals(now, cube)) {
                        continue;
                    }
                    if (!saved.TryGetValue(position, out PlotCube? result)) {
                        // Its row was gone (deleted outside this instance): the cube is kept, so the instance is
                        // now outdated and is loaded again once it empties.
                        continue;
                    }
                    // The portal's object id and an edit made since the copy stay: the saved row has the settings of
                    // the copy, so an edited cube is written again below.
                    if (result.ItemId == cube.ItemId && result.Interact is not null
                        && (cube.Interact?.PortalSettings is not null || cube.Interact?.NoticeSettings is not null)) {
                        if (!SameSettings(result.Interact, cube.Interact)) {
                            changed.Add(result);
                        }
                        result.Interact = cube.Interact;
                    }
                    if (result.Rotation != cube.Rotation) {
                        turned.Add((result, cube.Rotation)); // turned after the copy
                    }
                    plot.Cubes[position] = result;
                }
                plot.MarkCubesChanged();
                // Written under the edit lock, as a rotation is (HousingManager.TryRotateCube), and not under
                // lock(Plots). A turn whose row cannot be written is undone, so the cube stays what its row holds.
                foreach ((PlotCube cube, float rotation) in turned) {
                    using GameStorage.Request rotationDb = GameStorage.Context();
                    if (rotationDb.SetCubeRotation(cube.Id, rotation)) {
                        cube.Rotation = rotation;
                    } else {
                        logger.Error("Failed to save the rotation of cube {CubeId} at position {Position}.", cube.Id, cube.Position);
                    }
                }
                plot.UnstoredSettings.ExceptWith(rewritten);
                foreach (PlotCube cube in changed) {
                    using GameStorage.Request settingsDb = GameStorage.Context();
                    if (!settingsDb.SetCubeSettings(cube)) {
                        plot.UnstoredSettings.Add(cube.Id);
                        logger.Error("Failed to save the settings of cube {CubeId} at position {Position}, left to the next save.", cube.Id, cube.Position);
                    }
                }
                homeField?.Saved(plot);
            }
            return true;
        }
    }

    // Whether two cubes have the same stored portal and notice settings.
    private static bool SameSettings(InteractCube a, InteractCube b) {
        return SameSettings(a.PortalSettings, b.PortalSettings) && SameSettings(a.NoticeSettings, b.NoticeSettings);
    }

    protected static bool SameSettings(CubePortalSettings? a, CubePortalSettings? b) {
        return (a?.PortalName ?? "", a?.Method, a?.Destination, a?.DestinationTarget ?? "") == (b?.PortalName ?? "", b?.Method, b?.Destination, b?.DestinationTarget ?? "");
    }

    protected static bool SameSettings(CubeNoticeSettings? a, CubeNoticeSettings? b) {
        return (a?.Notice ?? "", a?.Distance) == (b?.Notice ?? "", b?.Distance);
    }

    // Brings the cubes of an outdoor plot left unsettled (Plot.Unsettled) to what the database holds; called under its
    // edit lock. False when the rows cannot be read now: the plot stays unsettled, and nothing of it is saved.
    internal bool SettlePlot(Plot plot) {
        if (!plot.Unsettled) {
            return true;
        }
        Plot? stored;
        try {
            using GameStorage.Request db = GameStorage.Context();
            stored = db.ReadPlotAgain(plot.Id, GameSession.MarkLockWaitSeconds);
        } catch (Exception ex) {
            logger.Error(ex, "Plot {PlotId}: its cubes could not be read again, nothing of it is saved", plot.Id);
            return false;
        }
        if (stored == null) {
            return false;
        }

        Dictionary<long, PlotCube> rows = stored.Cubes.Values.Concat(stored.LeftOut).ToDictionary(cube => cube.Id);
        foreach (PlotCube cube in plot.Cubes.Values.Where(cube => !rows.ContainsKey(cube.Id)).ToList()) {
            plot.Cubes.Remove(cube.Position);
            TakeCubeOffField(cube, plot.OwnerId);
        }
        // The cubes taken off had their door to the old owner's home, the ones put there have the stored owner's.
        plot.TakeStored(stored);
        HashSet<long> held = plot.Cubes.Values.Select(cube => cube.Id).ToHashSet();
        plot.StrayRows.IntersectWith(rows.Keys);
        plot.UnknownRows.Clear();
        plot.UnknownRows.UnionWith(stored.UnknownRows);
        plot.LeftOut.Clear();
        foreach (PlotCube cube in rows.Values.Where(cube => !held.Contains(cube.Id) && !plot.StrayRows.Contains(cube.Id)).OrderBy(cube => cube.Id)) {
            if (!plot.Cubes.TryAdd(cube.Position, cube)) {
                plot.LeftOut.Add(cube);
                continue;
            }
            if (cube.Interact is not null) {
                AddFieldFunctionInteract(cube, plot, announce: false);
            }
            AddMaid(cube, plot);
            Broadcast(CubePacket.PlaceCube(FieldActor.ObjectId, plot, cube));
            AnnounceFunctionCube(cube);
            if (cube.Metadata.Install is { IndoorPortal: true } && SpawnFieldToHomePortal(cube, plot.OwnerId) is { } portal) {
                Broadcast(PortalPacket.Add(portal));
            }
            if (SpawnCubePortal(cube) is { } cubePortal) {
                Broadcast(PortalPacket.Add(cubePortal));
            }
        }
        plot.MarkCubesChanged();
        plot.Unsettled = false;
        logger.Information("Plot {PlotId}: its cubes were read again, {Count} stand on it", plot.Id, plot.Cubes.Count);
        return true;
    }

    // An outdoor plot as the load of the map read it, with what its cubes do: their functions, maids and portals.
    internal void AddLoadedPlot(Plot plot) {
        Plots[plot.Number] = plot;

        foreach (PlotCube plotCube in plot.Cubes.Values.ToList()) {
            if (plotCube.Interact != null) {
                AddFieldFunctionInteract(plotCube, plot);
            }
            AddMaid(plotCube, plot);
            if (plotCube.Metadata.Install is { IndoorPortal: true }) {
                SpawnFieldToHomePortal(plotCube, plot.OwnerId);
            }
        }
        SpawnCubePortals(plot);
    }

    // The portals of a loaded plot's portal cubes, at home and on an outdoor plot; the players that enter get them.
    internal void SpawnCubePortals(Plot plot) {
        foreach (PlotCube cube in plot.Cubes.Values) {
            SpawnCubePortal(cube);
        }
    }

    // Makes the portals of the plot's portal cubes again, from the cubes the plot holds: under the edit lock, or a
    // portal cube removed meanwhile would leave its new portal behind. Only these: the map's exit, a quest's or an
    // event's portal stays.
    internal void RespawnCubePortals(Plot plot) {
        lock (plot.EditLock) {
            List<PlotCube> cubePortals = plot.Cubes.Values
                .Where(cube => cube.ItemId is Constant.InteriorPortalCubeId && cube.Interact?.PortalSettings is not null)
                .ToList();
            foreach (PlotCube cube in cubePortals) {
                RemovePortal(cube.Interact!.PortalSettings!.PortalObjectId);
                cube.Interact.PortalSettings.PortalObjectId = 0;
            }
            foreach (PlotCube cube in cubePortals) {
                if (SpawnCubePortal(cube) is { } portal) {
                    Broadcast(PortalPacket.Add(portal));
                }
            }
        }
    }

    // A cube that left its outdoor plot leaves the field: its portal, its function, its door home and its maid.
    private void TakeCubeOffField(PlotCube cube, long ownerId) {
        RemoveCubePortals(cube, ownerId);
        if (cube.Interact is not null && fieldFunctionInteracts != null) {
            RemoveFieldFunctionInteract(cube.Interact.Id);
        }
        RemoveMaid(cube.Id);
        if (FieldActor != null) {
            Broadcast(CubePacket.RemoveCube(FieldActor.ObjectId, cube.Position));
        }
    }

    // The portals of a cube that left its plot: a portal cube's own, and the door to the owner's home. The door is found
    // by its type too, as the portal of a friend's portal cube to that home has the same home id.
    internal void RemoveCubePortals(PlotCube cube, long ownerId) {
        if (fieldPortals == null) {
            return;
        }
        if (cube.Interact?.PortalSettings is not null) {
            RemovePortal(cube.Interact.PortalSettings.PortalObjectId);
        }
        if (cube.Metadata.Install is { IndoorPortal: true } && ownerId > 0) {
            FieldPortal? homePortal = GetPortals().FirstOrDefault(p => p.HomeId == ownerId && p.Value.Type == PortalType.FieldToHome);
            if (homePortal is not null) {
                RemovePortal(homePortal.ObjectId);
            }
        }
    }

    // A copy of the cube's saved fields, read under the plot's edit lock.
    private static PlotCube Snapshot(PlotCube cube) {
        return new PlotCube(cube.Metadata, cube.Id, cube.Template) {
            Type = cube.Type,
            Position = cube.Position,
            Rotation = cube.Rotation,
            PlotId = cube.PlotId,
            Interact = cube.Interact,
            ExpiryTime = cube.ExpiryTime,
        };
    }

    public void PlaceCube(GameSession session, HeldCube cubeItem, in Vector3B position, float rotation) {
        if (!session.ItemMetadata.TryGet(cubeItem.ItemId, out ItemMetadata? itemMetadata)) {
            logger.Error("Failed to get item metadata for cube {cubeId}.", cubeItem.ItemId);
            session.Send(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_null_cube_item_info, session.Player.ObjectId));
            return;
        }
        Plot? plot;
        switch (session.HeldCube) {
            // The client places only the cube it holds (Unk_PCCubeCraft::ConfirmPlacement, cubecraft_2.cpp:936-960):
            // a place of another item, or with nothing held, is refused with an answer. Chosen here: the code
            // s_ugcmap_null_cube_item_info, as no client check names this case.
            case PlotCube held when held.ItemId != cubeItem.ItemId:
            case null:
                session.Send(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_null_cube_item_info, session.Player.ObjectId));
                return;
            case PlotCube _:
                if (itemMetadata.Install is null || itemMetadata.Housing is null) {
                    logger.Error("Item {CubeItemItemId} is not a housing item.", cubeItem.ItemId);
                    session.Send(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_null_cube_item_info, session.Player.ObjectId));
                    return;
                }
                // No plot to build on here (given up or run out while the cube was held).
                plot = session.Housing.GetBuildFieldPlot(out GameSession owner);
                if (plot == null) {
                    session.Send(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_dont_have_ownership, session.Player.ObjectId));
                    return;
                }

                if (!owner.Housing.TryPlaceCube(cubeItem, plot, itemMetadata, position, rotation, out PlotCube? plotCube, helper: owner == session ? null : session, byPlayer: true)) {
                    return;
                }

                if (!plot.IsPlanner) {
                    owner.ConditionUpdate(ConditionType.interior_point, counter: HousingManager.DecorationScore(plot));
                }
                session.Field!.Broadcast(CubePacket.PlaceCube(session.Player.ObjectId, plot, plotCube));
                session.Field.AnnounceFunctionCube(plotCube);

                if (plot.MapId is not Constant.DefaultHomeMapId) {
                    session.World.TellPlotChange(new FieldPlotRequest {
                        IgnoreChannel = GameServer.GetChannel(),
                        MapId = session.Field.MapId,
                        PlotNumber = plot.Number,
                        UpdateBlock = new FieldPlotRequest.Types.UpdateBlock {
                            BlockUid = plotCube.Id,
                            Add = new FieldPlotRequest.Types.UpdateBlock.Types.Add { },
                        },
                    });
                }

                if (plot.IsPlanner) {
                    return;
                }
                // The decorator's exp (the owner's or a build helper's own), after the plot sync; not for a planner's cubes.
                session.Exp.AddConstructExp();
                break;
            case LiftableCube liftable:
                if (PutDownLift(session, liftable, cubeItem, itemMetadata, position, rotation) is not UgcMapError.s_ugcmap_ok and var error) {
                    // It stays in the player's hands. Whatever the code, the client shows a carrier the text of a taken cell
                    // (0x6c9, scenestategame.cpp:10025).
                    session.Send(CubePacket.EditError(CubePacket.Edit.Place, error, session.Player.ObjectId));
                    return;
                }
                break;
        }

        session.ConditionUpdate(ConditionType.install_item, codeLong: cubeItem.ItemId);
    }

    // A carried liftable put down: a liftable of the field with a cube on plot 0, for its lifetime. Every player gets the
    // liftable before its cube, which the client ties it to. Refused, and still carried: another item than the carried one
    // (it counted for the quests of the item it named), a map that keeps no put-down liftables (a home), a cell out of the
    // character's reach, and a cell that a plot's cube or another liftable takes.
    private UgcMapError PutDownLift(GameSession session, LiftableCube liftable, HeldCube cubeItem, ItemMetadata itemMetadata, in Vector3B position, float rotation) {
        if (cubeItem.ItemId != liftable.ItemId) {
            return UgcMapError.s_ugcmap_null_cube_item_info;
        }
        if (!float.IsFinite(rotation) || !Plots.TryGetValue(0, out Plot? plot)) {
            return UgcMapError.s_ugcmap_cant_create_on_place;
        }
        if (!InteractRules.InReach(session.Player.Position, position, InteractRules.PutDownReach)) {
            logger.Warning("Liftable {ItemId} not put down at {Cell} of map {MapId}: character {CharacterId} is {Distance:F0} away",
                liftable.ItemId, position, MapId, session.CharacterId, Vector3.Distance(session.Player.Position, position));
            return UgcMapError.s_ugcmap_cant_create_on_place;
        }

        var cube = new PlotCube(itemMetadata, liftable.Id) {
            Type = PlotCube.CubeType.Liftable,
            Position = position,
            Rotation = rotation,
        };
        lock (LiftLock) {
            foreach (Plot other in Plots.Values) {
                if (other.Cubes.ContainsKey(position)) {
                    return UgcMapError.s_ugcmap_create_on_non_empty_area;
                }
            }
            // Complete before the field has it: a player who enters meanwhile gets the map's own liftables, those without a
            // finish tick, outside this lock.
            var fieldLiftable = new FieldLiftable(this, NextLocalId(), PutDownLiftId(position), liftable.Liftable) {
                Count = 1,
                State = LiftableState.Default,
                Position = position,
                Rotation = new Vector3(0, 0, rotation),
                FinishTick = FieldTick + liftable.Liftable.ItemLifetime + liftable.Liftable.FinishTime,
            };
            if (!fieldLiftables.TryAdd(fieldLiftable.EntityId, fieldLiftable)) {
                return UgcMapError.s_ugcmap_create_on_non_empty_area;
            }

            session.HeldCube = null;
            Broadcast(LiftablePacket.Add(fieldLiftable));
            // Only liftables stand on plot 0, and they come and go under LiftLock: the cell is still free.
            lock (plot.EditLock) {
                plot.Cubes[position] = cube;
                plot.MarkCubesChanged();
            }
            Broadcast(CubePacket.PlaceLiftable(session.Player.ObjectId, liftable, position, rotation));
            Broadcast(SetCraftModePacket.Stop(session.Player.ObjectId));
            Broadcast(LiftablePacket.Update(fieldLiftable));
        }

        if (Entities.LiftableTargetBoxes.TryGetValue(position, out LiftableTargetBox? liftableTarget)) {
            session.ConditionUpdate(ConditionType.item_move, codeLong: cubeItem.ItemId, targetLong: liftableTarget.LiftableTarget);
        }
        return UgcMapError.s_ugcmap_ok;
    }

    public void UpdateAllPlots(int plotNumber = 0) {
        using GameStorage.Request db = GameStorage.Context();
        bool wasPending = Plots.TryGetValue(plotNumber, out Plot? oldPlot) && oldPlot.State is PlotState.Pending;
        foreach (Plot stored in db.LoadPlotsForMap(MapId)) {
            Plot plot = Plots.GetOrAdd(stored.Number, stored);
            if (plot != stored) {
                TakeStoredPlot(plot, stored);
            }
        }

        lock (Plots) {
            List<Plot> allPlots = Plots.Values.ToList();
            List<Plot> updateExpirationTime = allPlots.Where(x => x.State is not PlotState.Open).ToList();

            Plots.TryGetValue(plotNumber, out Plot? plot);
            if (wasPending && plot?.State is PlotState.Open) {
                updateExpirationTime.Add(plot);
            }
            Broadcast(LoadCubesPacket.PlotOwners(allPlots.Where(x => x.State is PlotState.Taken).ToList()));
            Broadcast(LoadCubesPacket.PlotState(allPlots));
            Broadcast(LoadCubesPacket.PlotExpiry(updateExpirationTime));
        }
        // A forfeited or expired plot comes back without its cubes: its maids go.
        SyncMaids();
    }

    // The field's plot takes its owner, name and expiry from its row, read without the edit lock. Cubes that differ from
    // the rows are settled: an edit can have been stored since that read, so they are read again under the lock.
    private void TakeStoredPlot(Plot plot, Plot stored) {
        lock (plot.EditLock) {
            var held = plot.Cubes.Values.Concat(plot.LeftOut).Select(cube => cube.Id).ToHashSet();
            var rows = stored.Cubes.Values.Concat(stored.LeftOut).Select(cube => cube.Id).ToHashSet();
            rows.ExceptWith(plot.StrayRows);
            if (!held.SetEquals(rows) || !plot.UnknownRows.SetEquals(stored.UnknownRows)) {
                plot.Unsettled = true;
            }
            if (!plot.Unsettled || !SettlePlot(plot)) {
                plot.TakeStored(stored);
            }
        }
    }

    // The cubes of a plot given up or run out leave the field: their rows are deleted, or on their way to the owner's
    // storage. The rows of unknown items stay in the database, and on the plot. Called under the edit lock.
    private void TakeCubesOffPlot(Plot plot, long ownerId) {
        foreach (PlotCube cube in plot.Cubes.Values) {
            TakeCubeOffField(cube, ownerId);
        }
        plot.Cubes.Clear();
        plot.StrayRows.Clear();
        plot.LeftOut.Clear();
        plot.MarkCubesChanged();
    }

    // The owner gave the plot up here: its cubes leave the field with it.
    internal void ForfeitPlotOnField(Plot plot, long previousOwnerId) {
        lock (plot.EditLock) {
            TakeCubesOffPlot(plot, previousOwnerId);
        }
    }

    // Shared field-thread path for returning or reloading an outdoor plot (cross-channel forfeit/expiry via
    // ChannelService.UpdatePlotOnField and GM 'home plot clear'): removes cube portals, function interacts,
    // FieldToHome portals and broadcasts RemoveCube under EditLock, clears cubes/stray rows/walk space, takes
    // the plots' rows from the DB via UpdateAllPlots (Name, State and Cubes as stored, then SyncMaids),
    // and optionally broadcasts ForfeitPlot.
    internal void ReturnPlotOnField(int plotNumber, bool forfeit, long previousOwnerId = 0, bool broadcastForfeit = true) {
        if (forfeit && Plots.TryGetValue(plotNumber, out Plot? plot)) {
            lock (plot.EditLock) {
                long ownerId = previousOwnerId > 0 ? previousOwnerId : plot.OwnerId;
                TakeCubesOffPlot(plot, ownerId);
            }
        }

        UpdateAllPlots(plotNumber);
        if (forfeit && broadcastForfeit && Plots.TryGetValue(plotNumber, out Plot? reloaded)) {
            Broadcast(CubePacket.ForfeitPlot(reloaded));
        }
    }
}
