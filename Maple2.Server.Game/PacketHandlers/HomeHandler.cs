using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;


namespace Maple2.Server.Game.PacketHandlers;

// On the field thread, as the field thread's handlers change the same inventory, wallet and quests. Some commands
// move the player, and the move saves first (GameSession.Migrate): queued, and the receive thread waits for it
// (FieldPacketHandler.QueueAndWait), as for the channel change.
public class HomeHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestHome;

    public override bool TryHandleDeferred(GameSession session, IByteReader reader) => QueueAndWait(session, reader);

    private enum Command : byte {
        Accept = 0,
        Invite = 1,
        Warp = 3,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required MapMetadataStorage MapMetadataStorage { private get; init; }
    public required WorldClient World { private get; init; }

    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Accept:
                HandleAccept(session, packet);
                return;
            case Command.Invite:
                HandleInvite(session, packet);
                return;
            case Command.Warp:
                HandleWarp(session, packet);
                return;
        }
    }

    private void HandleAccept(GameSession session, IByteReader packet) {
        string name = packet.ReadUnicodeString(); // the inviter
        byte answer = packet.ReadByte(); // 1 accept, 2 decline, 5 invites blocked in the options, 6 timed out

        // The client shows the inviter one notice per answer (CSceneStateGame::OnHomeInviteResult).
        if (answer is not (1 or 2 or 5 or 6) || string.IsNullOrEmpty(name)) {
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long inviterId = db.GetCharacterId(name);
        if (inviterId == 0 || inviterId == session.CharacterId) {
            return;
        }
        // Only an answer to a live invite from that player is passed on; the entry is used up by any answer.
        // Answer 1 grants nothing here: the invited client enters through RequestMoveField (visit home) on its own.
        if (session.FindSession(inviterId, out GameSession? inviter)) {
            if (inviter.HomeInvites.TryAnswer(session.CharacterId, Environment.TickCount64)) {
                inviter.Send(HomeInvitePacket.Result((HomeInvitePacket.InviteResult) answer, session.Player.Value.Character.Name));
            }
            return;
        }

        // The inviter is on another server (homes run on their own server): the answer goes through the World
        // server, and the inviter's server checks the invite.
        try {
            World.PlayerWarp(new PlayerWarpRequest {
                RequesterId = session.CharacterId,
                HomeInviteResult = new PlayerWarpRequest.Types.HomeInviteResult {
                    InviterId = inviterId,
                    InviteeName = session.Player.Value.Character.Name,
                    Result = answer,
                },
            });
        } catch (RpcException) {
            // The inviter is gone; nobody to tell.
        }
    }

    private void HandleInvite(GameSession session, IByteReader packet) {
        string playerName = packet.ReadUnicodeString();

        if (string.IsNullOrEmpty(playerName)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_fail_enterfield_invaliduser));
            return;
        }

        if (string.Equals(playerName, session.Player.Value.Character.Name, StringComparison.CurrentCultureIgnoreCase)) {
            session.Send(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Self, string.Empty));
            return;
        }

        if (!session.Player.Value.Home.IsHomeSetup) {
            session.Send(NoticePacket.MessageBox(StringCode.s_home_returnable_invalid_state));
            return;
        }
        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Offline, playerName));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long characterId = db.GetCharacterId(playerName);
        if (characterId == 0) {
            session.Send(NoticePacket.MessageBox(StringCode.s_fail_enterfield_invaliduser));
            return;
        }

        // KMS2 sends the inviter nothing for a delivered invite; the next packet is the accept or decline result.
        if (session.FindSession(characterId, out GameSession? targetSession)) {
            session.HomeInvites.Add(characterId, Environment.TickCount64);
            targetSession.Send(HomeInvitePacket.Invite(session.Player.Value.Character));
            return;
        }

        // The player may be on another server: an inviter in their home is on the server that runs homes, apart
        // from the channels. The World server passes the invite to the player's server; an error is offline.
        session.HomeInvites.Add(characterId, Environment.TickCount64);
        if (!InviteByWorld(session, characterId)) {
            session.HomeInvites.TryAnswer(characterId, Environment.TickCount64);
            session.Send(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Offline, playerName));
        }
    }

    private bool InviteByWorld(GameSession session, long targetId) {
        try {
            PlayerWarpResponse response = World.PlayerWarp(new PlayerWarpRequest {
                RequesterId = session.CharacterId,
                HomeInvite = new PlayerWarpRequest.Types.HomeInvite {
                    TargetId = targetId,
                    InviterAccountId = session.AccountId,
                    InviterName = session.Player.Value.Character.Name,
                },
            });
            return response.Error == 0;
        } catch (RpcException) {
            return false;
        }
    }

    private void HandleWarp(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }
        long? homeOwnerId = session.Field is HomeFieldManager homeField ? homeField.OwnerId : null;
        StringCode? refusal = WarpRefusal(session.Player.IsDead, session.Field.Metadata.Property.HomeReturnable, homeOwnerId, session.AccountId);
        if (refusal != null) {
            session.Send(NoticePacket.MessageBox(refusal.Value));
            return;
        }

        Home home = session.Player.Value.Home;

        // If the home has no name, initialize home
        if (string.IsNullOrEmpty(home.Indoor.Name)) {
            int templateId = packet.ReadInt(); // -1 = none

            if (templateId is < -1 or > 2) {
                Logger.Warning("Invalid template id {templateId} for initializing home for {CharacterName}", templateId, session.Player.Value.Character.Name);
                return;
            }

            // Template ids in XML are 1-based, but the client uses 0-based
            templateId++;

            MapMetadataStorage.TryGetExportedUgc(templateId.ToString(), out ExportedUgcMapMetadata? exportedUgcMap);

            if (!session.Housing.InitNewHome(session.Player.Value.Character.Name, exportedUgcMap)) {
                return; // told by InitNewHome
            }
        }

        // home_goto (trophy 23500019): KMS2 sends its update, up by 1, just before the migrate packet to the own home.
        // A move the map or the World refuses counts nothing; one whose save after the count does not store keeps it
        // (GameSession.Migrate).
        session.Migrate(home.Indoor.MapId, home.Indoor.OwnerId, () => session.ConditionUpdate(ConditionType.home_goto));
    }

    // KMS2 UIGameMenuDialog (go home): a dead player gets the invalid-state box. Inside a home that is not
    // the player's own, going home is always allowed, whatever the field's homeReturnable flag (all homes
    // share map 62000000, which has homeReturnable 0). Inside the own home it is the same-place box (the
    // client's answer there, as that map is not returnable); elsewhere the field flag decides.
    public static StringCode? WarpRefusal(bool dead, bool homeReturnable, long? homeOwnerId, long accountId) {
        if (dead) {
            return StringCode.s_home_returnable_invalid_state;
        }
        if (homeOwnerId != null) {
            return homeOwnerId == accountId ? StringCode.s_home_returnable_forbidden_to_sameplace : null;
        }
        return homeReturnable ? null : StringCode.s_home_returnable_forbidden;
    }

    // The invited client answers yes by asking to visit the home first and sending the answer after
    // (FUN_141740280). The home is on another server, so the move takes the player away and the answer that
    // follows reaches no session. When the invited player enters the home, the owner's live invite to them
    // is answered as accepted here; the entry is used up, so an answer that did arrive is not told twice.
    // An owner who invited from outside the home (a set-up home is enough to invite) is found on this server
    // or, through the World server, on theirs; that part runs off the field thread and the task ends with it.
    public static Task AnswerInviteOnArrival(GameSession guest) {
        if (guest.Field is not HomeFieldManager home || home.OwnerId == guest.AccountId) {
            return Task.CompletedTask;
        }

        string guestName = guest.Player.Value.Character.Name;
        GameSession? owner = home.Players.Values.Select(player => player.Session).FirstOrDefault(session => session.AccountId == home.OwnerId)
                             ?? guest.FindSessionByAccountId(home.OwnerId);
        if (owner != null) {
            if (owner.HomeInvites?.TryAnswer(guest.CharacterId, Environment.TickCount64) == true) {
                owner.Send(HomeInvitePacket.Result(HomeInvitePacket.InviteResult.Accepted, guestName));
            }
            return Task.CompletedTask;
        }

        WorldClient world = guest.World;
        long ownerAccountId = home.OwnerId;
        long guestId = guest.CharacterId;
        return Task.Run(() => AnswerInviteByWorld(world, ownerAccountId, guestId, guestName));
    }

    // The owner's online character, if any, gets the accept on its server, which checks its live invite.
    private static void AnswerInviteByWorld(WorldClient world, long ownerAccountId, long guestId, string guestName) {
        try {
            PlayerInfoResponse owner = world.AccountInfo(new PlayerInfoRequest { AccountId = ownerAccountId });
            if (owner.CharacterId <= 0) { // the account is offline
                return;
            }
            world.PlayerWarp(new PlayerWarpRequest {
                RequesterId = guestId,
                HomeInviteResult = new PlayerWarpRequest.Types.HomeInviteResult {
                    InviterId = owner.CharacterId,
                    InviteeName = guestName,
                    Result = (int) HomeInvitePacket.InviteResult.Accepted,
                },
            });
        } catch (RpcException) {
            // The World server or the owner is gone; nobody to tell.
        }
    }
}
