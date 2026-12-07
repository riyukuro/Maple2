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
        // The plots and their cubes are the field thread's (its handlers and LoadUgcMap iterate them).
        fieldManager.RunOnField(() => UpdatePlotOnField(fieldManager, plotNumber, request.Forfeit));
    }

    internal static void UpdatePlotOnField(FieldManager fieldManager, int plotNumber, bool forfeit) {
        if (forfeit) {
            // remove all cubes from the plot
            if (fieldManager.Plots.TryGetValue(plotNumber, out Plot? plot)) {
                foreach (KeyValuePair<Vector3B, PlotCube> plotCube in plot.Cubes) {
                    fieldManager.Broadcast(CubePacket.RemoveCube(fieldManager.FieldActor.ObjectId, plotCube.Key));
                }
            }
        }

        fieldManager.UpdateAllPlots(plotNumber);
        if (forfeit) {
            if (fieldManager.Plots.TryGetValue(plotNumber, out Plot? plot)) {
                fieldManager.Broadcast(CubePacket.ForfeitPlot(plot));
            }
        }
    }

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
        // The plot's cubes are the field thread's (its handlers and LoadUgcMap iterate them).
        fieldManager.RunOnField(() => UpdateBlockOnField(fieldManager, mapId, plotNumber, request));
    }

    private void UpdateBlockOnField(FieldManager fieldManager, int mapId, int plotNumber, FieldPlotRequest.Types.UpdateBlock request) {
        if (!fieldManager.Plots.TryGetValue(plotNumber, out Plot? plot)) {
            logger.Error("Plot {PlotNumber} not found in map {MapId}", plotNumber, mapId);
            return;
        }

        using GameStorage.Request db = gameStorage.Context();

        switch (request.RequestCase) {
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Replace:
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Add:
                bool isReplace = request.RequestCase == FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Replace;

                PlotCube? plotCube = db.GetCube(request.BlockUid);
                if (plotCube == null) {
                    logger.Error("Plot cube with UID {BlockUid} not found in database", request.BlockUid);
                    return;
                }

                if (plot.Cubes.ContainsKey(plotCube.Position) && !isReplace) {
                    logger.Error("Cube already exists at position {Position} in plot {PlotNumber}", plotCube.Position, plotNumber);
                    return;
                }

                if (isReplace && plot.Cubes.Remove(plotCube.Position, out PlotCube? cube)) {
                    if (cube.Interact is not null) {
                        fieldManager.RemoveFieldFunctionInteract(cube.Interact.Id);
                    }
                    fieldManager.RemoveMaid(cube.Id);
                }

                plotCube.PlotId = plot.Number;

                plot.Cubes.Add(plotCube.Position, plotCube);
                plot.MarkCubesChanged();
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
                if (!plot.Cubes.TryGetValue(positionToRemove, out PlotCube? cubeToRemove)) {
                    logger.Error("No cube found at position {Position} in plot {PlotNumber}", positionToRemove, plotNumber);
                    return;
                }
                if (!plot.Cubes.Remove(positionToRemove)) {
                    logger.Error("Failed to remove cube at position {Position} in plot {PlotNumber}", positionToRemove, plotNumber);
                    return;
                }
                plot.MarkCubesChanged();
                if (cubeToRemove.Interact is not null) {
                    fieldManager.RemoveFieldFunctionInteract(cubeToRemove.Interact.Id);
                }
                fieldManager.RemoveMaid(cubeToRemove.Id);
                fieldManager.Broadcast(CubePacket.RemoveCube(fieldManager.FieldActor.ObjectId, positionToRemove));
                break;
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.Rotate:
                var position = new Vector3B(request.X, request.Y, request.Z);
                if (!plot.Cubes.TryGetValue(position, out PlotCube? existingCube)) {
                    logger.Error("No cube found at position {Position} in plot {PlotNumber}", position, plotNumber);
                    return;
                }

                existingCube.Rotate(request.Rotate.Clockwise);

                fieldManager.Broadcast(CubePacket.RotateCube(fieldManager.FieldActor.ObjectId, existingCube));
                break;
            case FieldPlotRequest.Types.UpdateBlock.RequestOneofCase.None:
            default:
                logger.Error("Invalid request type for UpdateBlock: {RequestType}", request.RequestCase);
                break;
        }
    }
}
