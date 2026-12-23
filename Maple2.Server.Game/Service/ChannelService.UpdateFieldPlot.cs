using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Service;

public partial class ChannelService {
    public override Task<FieldPlotResponse> UpdateFieldPlot(FieldPlotRequest request, ServerCallContext context) {
        if (request.IgnoreChannel == GameServer.GetChannel()) {
            logger.Debug("Ignoring UpdateFieldPlot request for channel {Channel}", request.IgnoreChannel);
            return Task.FromResult(new FieldPlotResponse());
        }

        if (request.MapId <= 0) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid map ID"));
        }

        switch (request.RequestCase) {
            case FieldPlotRequest.RequestOneofCase.UpdatePlot:
                HandleUpdatePlot(request.MapId, request.PlotNumber, request.UpdatePlot);
                break;
            case FieldPlotRequest.RequestOneofCase.UpdateBlock:
                HandleUpdateBlock(request.MapId, request.PlotNumber, request.UpdateBlock);
                break;
            case FieldPlotRequest.RequestOneofCase.ArchitectScore:
                HomeArchitectScore.Apply(server.FindHome(request.ArchitectScore.OwnerId), server.GetSessionByAccountId(request.ArchitectScore.OwnerId),
                    request.ArchitectScore.Current, request.ArchitectScore.Total);
                break;
            case FieldPlotRequest.RequestOneofCase.HomeVisitorsOut:
                // On the home's thread, as a plot's change.
                if (server.FindHome(request.HomeVisitorsOut.OwnerId) is { } visited) {
                    visited.RunOnField(() => HomeVisitors.MoveOut(visited, request.HomeVisitorsOut.VisitorId));
                }
                break;
            case FieldPlotRequest.RequestOneofCase.None:
            default:
                logger.Error("Invalid request type for UpdateFieldPlot: {RequestType}", request.RequestCase);
                break;
        }

        return Task.FromResult(new FieldPlotResponse());
    }

    private void HandleUpdatePlot(int mapId, int plotNumber, FieldPlotRequest.Types.UpdatePlot request) {
        GameSession? session = null;
        if (request.AccountId > 0) {
            session = server.GetSessionByAccountId(request.AccountId);
            if (session is not null) {
                // Player is online and their plot expired, update their furnishing inventory with the new items and
                // set their outside plot to null: on the player's field thread, beside the player's handlers.
                // The expiry notice goes out after the plot is taken off the session.
                GameSession owner = session;
                ByteWriter? notice = ExpiredNotice(mapId, plotNumber, request);
                owner.RunAsPlayer(() => {
                    owner.Item.ReInstantiateFurnishing();
                    owner.Housing.SetPlot(null);
                    if (notice != null) {
                        owner.Send(notice);
                    }
                });
            }
        }

        FieldManager? fieldManager = server.GetField(mapId);
        if (fieldManager == null) {
            return;
        }
        // On the field's thread, as a block's change below.
        fieldManager.RunOnField(() => UpdatePlotOnField(fieldManager, plotNumber, request.Forfeit, request.AccountId));
    }

    internal static void UpdatePlotOnField(FieldManager fieldManager, int plotNumber, bool forfeit, long previousOwnerId = 0) =>
        fieldManager.ReturnPlotOnField(plotNumber, forfeit, previousOwnerId, broadcastForfeit: forfeit);

    // The World's plot expiry job (WorldServer.FieldPlotExpiryCheck) sends every channel the owner's account with
    // Forfeit set when a plot runs out. The owner's own forfeit comes with the owner's channel left out, and the owner
    // was answered there.
    internal static ByteWriter? ExpiredNotice(int mapId, int plotNumber, FieldPlotRequest.Types.UpdatePlot request) {
        if (!request.Forfeit || request.AccountId <= 0) {
            return null;
        }
        return CubePacket.ConfirmForfeitPlot(mapId, plotNumber, CubePacket.ForfeitExpired);
    }

    private void HandleUpdateBlock(int mapId, int plotNumber, FieldPlotRequest.Types.UpdateBlock request) {
        FieldManager? fieldManager = server.GetField(mapId);
        if (fieldManager == null) {
            return;
        }
        // On the field's thread, so the field's players get the cube packets in the order of its other changes.
        fieldManager.RunOnField(() => UpdateBlockOnField(fieldManager, mapId, plotNumber, request));
    }

    // Called under the plot's edit lock.
    private static void TakeSettingsOnField(FieldManager fieldManager, Plot plot, PlotCube cube, InteractCube stored) {
        if (cube.Interact!.PortalSettings is { } portal && stored.PortalSettings is { } storedPortal) {
            portal.PortalName = storedPortal.PortalName;
            portal.Method = storedPortal.Method;
            portal.Destination = storedPortal.Destination;
            portal.DestinationTarget = storedPortal.DestinationTarget;
            fieldManager.RespawnCubePortals(plot);
        }
        if (cube.Interact.NoticeSettings is { } notice && stored.NoticeSettings is { } storedNotice) {
            notice.Notice = storedNotice.Notice;
            notice.Distance = storedNotice.Distance;
            fieldManager.Broadcast(HomeActionPacket.SendCubeNoticeSettings(cube, editing: false));
        }
    }

    private void UpdateBlockOnField(FieldManager fieldManager, int mapId, int plotNumber, FieldPlotRequest.Types.UpdateBlock request) {
        if (!fieldManager.Plots.TryGetValue(plotNumber, out Plot? plot)) {
            logger.Error("Plot {PlotNumber} not found in map {MapId}", plotNumber, mapId);
            return;
        }

        // The cubes are changed under the plot's edit lock, as a player can build on this channel at that moment. The
        // row is read before it and the field follows after it (a maid and a mannequin read their rows). Only the
        // portals change under it, as on the channel of the change: a door home has its cube and a cube its door.
        switch (request.RequestCase) {
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Replace:
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Add:
                bool isReplace = request.RequestCase == FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Replace;

                PlotCube? plotCube;
                using (GameStorage.Request db = gameStorage.Context()) {
                    plotCube = db.GetCube(request.BlockUid);
                }
                if (plotCube == null) {
                    logger.Error("Plot cube with UID {BlockUid} not found in database", request.BlockUid);
                    return;
                }

                plotCube.PlotId = plot.Number;
                PlotCube? replaced;
                lock (plot.EditLock) {
                    // A replace of a cube by itself: its settings were changed (HousingManager.TellCubeSettings). The
                    // cube stays, and a save here writes the new settings, not the old ones.
                    if (isReplace && plot.Cubes.TryGetValue(plotCube.Position, out PlotCube? same) && same.Id == plotCube.Id
                        && same.Interact is not null && plotCube.Interact is not null
                        && (same.Interact.PortalSettings is not null || same.Interact.NoticeSettings is not null)) {
                        TakeSettingsOnField(fieldManager, plot, same, plotCube.Interact);
                        return;
                    }
                    if (plot.Cubes.TryGetValue(plotCube.Position, out replaced) && !isReplace) {
                        logger.Error("Cube already exists at position {Position} in plot {PlotNumber}", plotCube.Position, plotNumber);
                        return;
                    }
                    // Off and on again, so the new cube is the last one placed.
                    plot.Cubes.Remove(plotCube.Position);
                    plot.Cubes.Add(plotCube.Position, plotCube);
                    plot.MarkCubesChanged();
                    if (replaced is not null) {
                        fieldManager.RemoveCubePortals(replaced, plot.OwnerId);
                    }
                    if (plotCube.Metadata.Install is { IndoorPortal: true } && fieldManager.SpawnFieldToHomePortal(plotCube, plot.OwnerId) is { } portal) {
                        fieldManager.Broadcast(PortalPacket.Add(portal));
                    }
                }

                if (replaced is not null) {
                    if (replaced.Interact is not null) {
                        fieldManager.RemoveFieldFunctionInteract(replaced.Interact.Id);
                    }
                    fieldManager.RemoveMaid(replaced.Id);
                }
                if (plotCube.Interact is not null) {
                    fieldManager.AddFieldFunctionInteract(plotCube, plot, announce: false);
                }
                fieldManager.AddMaid(plotCube, plot);
                if (isReplace) {
                    fieldManager.Broadcast(CubePacket.ReplaceCube(fieldManager.FieldActor.ObjectId, plotCube));
                } else {
                    fieldManager.Broadcast(CubePacket.PlaceCube(fieldManager.FieldActor.ObjectId, plot, plotCube));
                }
                // The cube's records after the cube: the client drops a state record for a cube it has none of.
                fieldManager.AnnounceFunctionCube(plotCube);
                break;
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Remove:
                var positionToRemove = new Vector3B(request.X, request.Y, request.Z);
                PlotCube? cubeToRemove;
                lock (plot.EditLock) {
                    if (!plot.Cubes.Remove(positionToRemove, out cubeToRemove)) {
                        logger.Error("No cube found at position {Position} in plot {PlotNumber}", positionToRemove, plotNumber);
                        return;
                    }
                    plot.MarkCubesChanged();
                    fieldManager.RemoveCubePortals(cubeToRemove, plot.OwnerId);
                }
                if (cubeToRemove.Interact is not null) {
                    fieldManager.RemoveFieldFunctionInteract(cubeToRemove.Interact.Id);
                }
                fieldManager.RemoveMaid(cubeToRemove.Id);
                fieldManager.Broadcast(CubePacket.RemoveCube(fieldManager.FieldActor.ObjectId, positionToRemove));
                break;
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Rotate:
                var position = new Vector3B(request.X, request.Y, request.Z);
                PlotCube? existingCube;
                lock (plot.EditLock) {
                    if (!plot.Cubes.TryGetValue(position, out existingCube)) {
                        logger.Error("No cube found at position {Position} in plot {PlotNumber}", position, plotNumber);
                        return;
                    }
                    existingCube.Rotate(request.Rotate.Clockwise);
                }

                fieldManager.Broadcast(CubePacket.RotateCube(fieldManager.FieldActor.ObjectId, existingCube));
                break;
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.None:
            default:
                logger.Error("Invalid request type for UpdateBlock: {RequestType}", request.RequestCase);
                break;
        }
    }
}
