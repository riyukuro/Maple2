using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Numerics;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Serilog;
using MigrationType = Maple2.Server.World.Service.MigrationType;

namespace Maple2.Server.Game.Util;

public static class PlayerWarpUtil {
    // Vertical offset to prevent players from spawning inside the ground or other players
    private const float VERTICAL_SPAWN_OFFSET = 75f;

    // The address a channel change goes to; false for a text that is no IP address or a port outside 1-65535.
    public static bool TryEndpoint(string? address, int port, [NotNullWhen(true)] out IPEndPoint? endpoint) {
        return EndpointHelper.TryEndpoint(address, port, out endpoint);
    }

    public enum GoToKind { Portal, Field, Channel }

    // How the player gets to the target. The channel is tested first: room ids and map ids repeat on every
    // channel, so the same room id and map id on another channel is still another place.
    // Every home has the same map id, so two homes are told apart by their owners (0: not a home).
    public static GoToKind Decide(int targetChannel, int ownChannel, int targetRoomId, int ownRoomId, int targetMapId, int ownMapId, long targetOwnerId = 0, long ownOwnerId = 0) {
        if (targetChannel != ownChannel) {
            return GoToKind.Channel;
        }
        return targetRoomId == ownRoomId && targetMapId == ownMapId && targetOwnerId == ownOwnerId ? GoToKind.Portal : GoToKind.Field;
    }

    // The map a move to a player goes to: the one the target's channel read with the position; the World's record
    // (playerInfo.MapId) only when the channel named none. The record can still hold the map the target just left,
    // and the position on the new map was used on the old one.
    public static int TargetMap(int warpMapId, int recordMapId) => warpMapId != 0 ? warpMapId : recordMapId;

    // The home a move to a player goes into: the home the target is in when the move may enter homes, else
    // none (0), which for the home map means the mover's own home (GameSession.PrepareField).
    public static long TargetHome(bool intoHome, long targetOwnerId) {
        return intoHome ? targetOwnerId : 0;
    }

    /// <summary>
    /// Moves the player to where the target player stands: same room, another room on this channel, or another channel.
    /// Returns false when the target's position could not be found or the field could not be prepared.
    /// intoHome: the target's home field is entered when the target is in one, whatever its entry rules. Only
    /// the recall invite of a GM and the GM goto command set it.
    /// expectedMapId: when not 0, the move goes only if the target stands on that map (a recall goes to the map
    /// its notice named); the World's record can still name the map the target just left.
    /// </summary>
    public static bool GoToPlayer(GameSession session, PlayerInfo playerInfo, bool intoHome = false, int expectedMapId = 0) {
        if (session.Field is null) return false;

        PlayerWarpResponse? warpResponse;
        try {
            warpResponse = session.World.PlayerWarp(new PlayerWarpRequest {
                RequesterId = session.CharacterId,
                GoToPlayer = new PlayerWarpRequest.Types.GoToPlayer {
                    Channel = playerInfo.Channel,
                    CharacterId = playerInfo.CharacterId,
                },
            });
        } catch (RpcException ex) {
            // The caller answers as for a player who cannot be reached.
            Log.Warning("GoToPlayer: no answer for {CharacterId} on channel {Channel}: {Status}", playerInfo.CharacterId, playerInfo.Channel, ex.StatusCode);
            return false;
        }

        if (warpResponse is not { Error: 0 }) {
            return false;
        }

        int targetMapId = TargetMap(warpResponse.MapId, playerInfo.MapId);
        if (expectedMapId != 0 && targetMapId != expectedMapId) {
            return false;
        }
        var position = new Vector3(warpResponse.X, warpResponse.Y, warpResponse.Z + VERTICAL_SPAWN_OFFSET);
        long ownerId = TargetHome(intoHome, warpResponse.OwnerId);
        long ownOwnerId = session.Field is Manager.Field.HomeFieldManager ownHome ? ownHome.OwnerId : 0;
        GoToKind kind = intoHome
            ? Decide(playerInfo.Channel, session.Player.Value.Character.Channel, warpResponse.RoomId, session.Field.RoomId,
                targetMapId, session.Player.Value.Character.MapId, ownerId, ownOwnerId)
            : Decide(playerInfo.Channel, session.Player.Value.Character.Channel, warpResponse.RoomId, session.Field.RoomId,
                targetMapId, session.Player.Value.Character.MapId);
        if (kind == GoToKind.Portal) {
            session.Send(PortalPacket.MoveByPortal(session.Player, position, session.Player.Rotation));
            return true;
        }

        if (kind == GoToKind.Field) {
            if (!session.PrepareField(targetMapId, ownerId: ownerId, roomId: warpResponse.RoomId, position: position)) {
                session.SendFieldEnter(false);
                return false;
            }
            session.Send(FieldEnterPacket.Request(session.Player));
            return true;
        }

        // A move onto the instanced channel (0) records the channel the player comes from, so the way back lands on
        // it (as every other move into an instance does); put back when the move does not happen.
        Character character = session.Player.Value.Character;
        short returnBefore = character.ReturnChannel;
        if (playerInfo.Channel == 0) {
            character.ReturnChannel = InstancedGameRules.ReturnChannelOnEntry(GameServer.InstancedContent, character.Channel, character.ReturnChannel);
        }
        void Undo() => character.ReturnChannel = returnBefore;

        // A save that did not store refuses the move (GameSession.MigrationSave).
        if (!session.MigrationSave(Undo)) {
            session.Send(MigrationPacket.GameToGameError(MigrationError.s_move_err_default));
            return false;
        }
        bool moved = false;
        try {
            var request = new MigrateOutRequest {
                AccountId = session.AccountId,
                CharacterId = session.CharacterId,
                MachineId = session.MachineId.ToString(),
                Server = Server.World.Service.Server.Game,
                Channel = playerInfo.Channel,
                MapId = targetMapId,
                RoomId = warpResponse.RoomId,
                PositionX = position.X,
                PositionY = position.Y,
                PositionZ = position.Z,
                Type = MigrationType.Normal,
                PetUid = session.SummonedPetUid,
                PetAttackOff = session.PetAttackOff,
            };

            if (ownerId != 0) {
                request.OwnerId = ownerId;
            }

            MigrateOutResponse response = session.World.MigrateOut(request);
            if (TryEndpoint(response.IpAddress, response.Port, out IPEndPoint? endpoint)) {
                session.Send(MigrationPacket.GameToGame(endpoint, response.Token, targetMapId));
                session.State = SessionState.ChangeMap;
                moved = true;
            } else {
                // Refused like a failed call: the player is told and nothing is thrown at the caller.
                Log.Error("GoToPlayer: channel {Channel} answered with the address '{Address}' port {Port} for character {CharacterId}", playerInfo.Channel, response.IpAddress, response.Port, session.CharacterId);
                session.Send(MigrationPacket.GameToGameError(MigrationError.s_move_err_default));
            }
        } catch (RpcException ex) {
            Log.Warning("GoToPlayer: the move of character {CharacterId} to channel {Channel} was refused by the World server: {Status}", session.CharacterId, playerInfo.Channel, ex.StatusCode);
            session.Send(MigrationPacket.GameToGameError(GameSession.MoveRefusedError(ex.StatusCode)));
        }
        // Only a move that was sent ends the connection; a refused one (the client shows its move error box) leaves
        // the player where they stand, as GameSession.Migrate does, and the session saves again.
        if (moved) {
            session.Disconnect();
        } else {
            Undo();
            session.MigrationRefused();
        }
        return moved; // false: the World server refused the channel change
    }
}
