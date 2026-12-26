using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Maple2.Tools;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.PacketHandlers;

// On the field thread, as the field thread's handlers change the same inventory, wallet and quests. Some commands
// move the player, and the move saves first (GameSession.Migrate): queued, and the receive thread waits for it
// (FieldPacketHandler.QueueAndWait), as for the channel change.
public class DungeonRoomHandler : FieldPacketHandler {
    public const string FindHelperFeature = "FindDungeonHelp";

    public override RecvOp OpCode => RecvOp.RoomDungeon;

    public override bool TryHandleDeferred(GameSession session, IByteReader reader) => QueueAndWait(session, reader);

    private enum Command : byte {
        PaidReward = 0, // no client sends 0 (ReadCommand)
        Reset = 1,
        Create = 2,
        EnterLobby = 3,
        ChaosRaidLobby = 4,
        AddExtraRewardCount = 8,
        EnterField = 9,
        ReverseRaidLobby = 12,
        ColosseumLobby = 13,
        LapentaLobby = 14,
        FindHelper = 15,
        FindMember = 16,
        ChangeExpert = 17,
        ResetUnitedReward = 21,
        Favorite = 24,
    }

    // The global client's mode 9 is its own: yes in the confirm box of a room's paid reward (0x140846d70), no body. Its
    // later modes are one number higher than these.
    private const byte GLOBAL_PAID_REWARD = 9;

    private static Command ReadCommand(IByteReader packet) {
        byte mode = packet.ReadByte();
        if (!ClientVersion.IsGms2 || mode < GLOBAL_PAID_REWARD) {
            return (Command) mode;
        }
        return mode == GLOBAL_PAID_REWARD ? Command.PaidReward : (Command) (mode - 1);
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        Command command = ReadCommand(packet);
        switch (command) {
            case Command.Reset:
                HandleReset(session);
                break;
            case Command.Create:
                HandleCreate(session, packet);
                break;
            case Command.EnterLobby:
                HandleEnter(session, packet);
                break;
            case Command.EnterField:
                HandleEnterField(session);
                break;
            case Command.Favorite:
                HandleFavorite(session, packet);
                break;
            case Command.ChangeExpert:
                HandleChangeExpert(session, packet);
                break;
            case Command.AddExtraRewardCount:
                HandleAddExtraRewardCount(session, packet);
                break;
            case Command.FindHelper:
                // With FindDungeonHelp off the room info leaves its find-helper button disabled
                // (UIDungeonRoomInfo, uidungeonroomdialog.cpp:822), so no RequestFindHelper is sent.
                if (!session.ServerTableMetadata.FeatureTable.IsOn(FindHelperFeature)) {
                    break;
                }
                HandleFindRecruit(session, packet, DungeonRecruitKind.Helper);
                break;
            case Command.FindMember:
                HandleFindRecruit(session, packet, DungeonRecruitKind.Member);
                break;
            case Command.ChaosRaidLobby:
            case Command.ReverseRaidLobby:
            case Command.ColosseumLobby:
            case Command.LapentaLobby:
                HandleHallLobby(session, (byte) command);
                break;
            case Command.ResetUnitedReward:
                HandleResetUnitedReward(session);
                break;
            case Command.PaidReward:
                // The box opens only on this server's question (RoomDungeon mode 9: room, price), which is never sent: no
                // room of the global table names an item that pays (extraRewardItemType). So nothing is given or taken.
                Logger.Debug("RoomDungeon paid reward from {CharacterId}: no room offers one", session.CharacterId);
                break;
        }
    }

    // UIDungeonRoomInfo::OnUseExtraRewardItem (uidungeonroomdialog.cpp:1502): the dungeon whose extra reward count is
    // bought with its coupon's ticket items, after a confirm box. The client asks only for a room with an
    // extraRewardTicketTableID; the coupon (tag, rates, maximum) comes from the played client's
    // table/dungeonrewardcoupon.xml (PlayedClientRooms). DungeonManager.AddExtraRewardCount charges and answers.
    private static void HandleAddExtraRewardCount(GameSession session, IByteReader packet) {
        int dungeonId = packet.ReadInt();
        if (ClientVersion.IsGms2) {
            packet.ReadLong(); // the coupon item the player chose; the server takes the tickets by the room's own tag
        }
        session.Dungeon.AddExtraRewardCount(dungeonId);
    }

    // UIDungeonRoomInfo::RequestFindHelper and RequestFindMember (uidungeonroomdialog.cpp:1556/1566): the party
    // leader, or a player without a party, recruits helpers (15) or members (16) for a room. World sends the
    // recruiting notice (DungeonHelp 0x0109) and keeps the recruit open for the chat link (Party 39/43). The client
    // shows the buttons only for a room with a HelperRequireClearCount; a room without one, or with the helper search
    // off, gets the client's text for the search being off (DungeonRecordManagerCli::OnError case 0x1b,
    // dungeonrecordcli.cpp:323). No reply on success; inside the party's cooldown the requester gets Party 40.
    private void HandleFindRecruit(GameSession session, IByteReader packet, DungeonRecruitKind kind) {
        int dungeonId = packet.ReadInt();
        if (!TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? metadata)
            || metadata.HelperRequireClearCount == 0 || metadata.DisabledFindHelper) {
            session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_shutdown_find_dungeon_helper, dungeonId));
            return;
        }

        DungeonRecruitRoom room = DungeonRecruitRoom.Of(metadata);
        PartyResponse response;
        try {
            response = World.Party(new PartyRequest {
                RequestorId = session.CharacterId,
                DungeonRecruit = new PartyRequest.Types.DungeonRecruit {
                    Kind = (int) kind,
                    RoomId = room.Id,
                    MinLevel = room.MinLevel,
                    GearScore = room.GearScore,
                    MaxUsers = room.MaxUsers,
                },
            });
        } catch (RpcException ex) {
            // An unreachable World: the server-not-found notice, as for the other party requests.
            Logger.Error(ex, "Dungeon recruit {Kind} for room {RoomId} and {CharacterId}: the World server did not answer", kind, room.Id, session.CharacterId);
            session.Send(PartyManager.WorldDown());
            return;
        }
        if (response.Error != (int) PartyError.none) {
            session.Send(PartyPacket.Error((PartyError) response.Error));
            return;
        }
        if (response.CooldownMilliseconds > 0) {
            session.Send(PartyPacket.DungeonHelperCooldown(response.CooldownMilliseconds));
        }
    }

    // UIDungeonSearchUnitedReward::SendRoomDungeon (uidungeonhelper.cpp:291): the confirmed reset of the united
    // reward's weekly clear count; no body (DungeonManager.ResetUnitedReward).
    private static void HandleResetUnitedReward(GameSession session) {
        session.Dungeon.ResetUnitedReward();
    }

    // The hall buttons of the dungeon search window (DungeonHallRules): the player moves to the group's hall field
    // (a channelScale instance field), or gets the client's refusal. A mode whose hall the server has no map for is
    // dropped with a log line; the client shows those buttons only when the hall's feature is on.
    private void HandleHallLobby(GameSession session, byte mode) {
        int hallFieldId = DungeonHallRules.HallFieldId(mode, session.ServerTableMetadata.ConstantsTable);
        if (hallFieldId == 0 || !session.MapMetadata.TryGet(hallFieldId, out _)) {
            Logger.Debug("RoomDungeon {Mode} from {CharacterId}: no hall field {FieldId}", mode, session.CharacterId, hallFieldId);
            return;
        }
        int dungeonId = session.Field?.DungeonId ?? session.Player.Value.Character.DungeonId;
        DungeonRoomError? error = DungeonHallRules.Error(mode, hallFieldId, session.Field?.MapId ?? 0, dungeonId);
        if (error != null) {
            session.Send(DungeonRoomPacket.Error(error.Value));
            return;
        }
        Character character = session.Player.Value.Character;
        session.Migrate(hallFieldId, beforeMove: () => {
            if (DungeonHallRules.KeepsReturnPosition(session.Field?.MapId ?? 0, character.ReturnMaps.Peek())) {
                character.ReturnPosition = session.Player.Position;
            }
        });
    }

    private void HandleReset(GameSession session) {
        session.Dungeon.Reset();
    }

    private void HandleCreate(GameSession session, IByteReader packet) {
        int dungeonId = packet.ReadInt();
        bool withParty = packet.ReadBool();
        packet.ReadInt(); // portal id
        bool useTicket = packet.ReadBool(); // the extra reward ticket, after AskExtraTicketEnter's confirm box

        session.Dungeon.CreateDungeonRoom(dungeonId, withParty, useTicket);
    }

    private void HandleEnter(GameSession session, IByteReader packet) {
        int unknown = packet.ReadInt();
        session.Dungeon.EnterLobby();
    }

    private void HandleFavorite(GameSession session, IByteReader packet) {
        int dungeonId = packet.ReadInt();
        bool favorite = packet.ReadBool();

        if (!session.Dungeon.Records.TryGetValue(dungeonId, out DungeonRecord? record)) {
            return;
        }

        // The client shows the mark from the record's flag, so the record is sent back.
        record.Flag = favorite ? record.Flag | DungeonRecordFlag.Favorite : record.Flag & ~DungeonRecordFlag.Favorite;
        session.Send(DungeonRoomPacket.Update(record));
    }

    private void HandleChangeExpert(GameSession session, IByteReader packet) {
        int dungeonId = packet.ReadInt();

        // The global client shows the button only for a room with dungeonHelperManualChange, and no global room has it.
        if (ClientVersion.IsGms2) {
            return;
        }
        // The same tests the client makes before it shows the button.
        if (!TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? metadata) || metadata.HelperRequireClearCount == 0) {
            return;
        }
        if (!session.Dungeon.Records.TryGetValue(dungeonId, out DungeonRecord? record)) {
            return;
        }
        if (record.Flag.HasFlag(DungeonRecordFlag.Veteran) || record.TotalClears < metadata.HelperRequireClearCount) {
            return;
        }

        record.Flag |= DungeonRecordFlag.Veteran;
        session.Send(DungeonRoomPacket.Update(record));
        session.Send(DungeonRoomPacket.Modify(DungeonRoomModify.ChangeToExpert, dungeonId));
        // The room's enter state turns Veteran.
        session.Dungeon.UpdateDungeonEnterLimit();
    }

    private void HandleEnterField(GameSession session) {
        // enter first field of dungeon
        session.Dungeon.EnterInitField();
    }
}
