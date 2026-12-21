using System;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.Session;
using Maple2.Server.World.Service;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Login.PacketHandlers;

public class LoginHandler : PacketHandler<LoginSession> {
    public override RecvOp OpCode => RecvOp.ResponseLogin;

    private enum Command : byte {
        ServerList = 1,
        CharacterList = 2,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required GlobalClient Global { private get; init; }
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(LoginSession session, IByteReader packet) {
        // The client sends ResponseLogin once per connection (UILoginDialog::SendLoginRequest,
        // UIServerListDialog::SendLoginRequest after ConnectTo opened a new one). A second login on a socket that already
        // holds an account would move the socket to the other account and leave the first account's entry behind.
        if (session.ReauthRefuses("ResponseLogin")) {
            return;
        }
        ResponseLoginData request = ResponseLoginData.Read(packet);
        var command = (Command) request.Type;
        Guid machineId = request.MachineId;

        LoginRequest login;
        if (request.Ticket != null) {
            // A ticket from the web login (never logged: it is a credential until it is used).
            Logger.Debug("Logging in with a ticket");
            login = new LoginRequest {
                Ticket = request.Ticket,
                ClientIp = session.ExtractIp(),
                MachineId = machineId.ToString(),
            };
        } else if (!Target.PasswordLogin) {
            // PASSWORD_LOGIN=false: only ticket logins get in.
            session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.ErrorPassport, "", 0));
            session.Disconnect();
            return;
        } else {
            Logger.Debug("Logging in with user:{User} language:{Language}", request.User, request.Language);
            login = new LoginRequest {
                Username = request.User,
                Password = request.Password,
                ClientIp = session.ExtractIp(),
                MachineId = machineId.ToString(),
            };
        }
        LoginResponse response = Global.Login(login);

        if (response.Code != LoginResponse.Types.Code.Ok) {
            if (response.Code == LoginResponse.Types.Code.Restricted) {
                session.Send(LoginResultPacket.Restricted(response.Message, response.AccountId, response.BanStart, response.BanExpiry));
            } else {
                session.Send(LoginResultPacket.Error((byte) response.Code, response.Message, response.AccountId));
            }
            session.Disconnect();
            return;
        }

        // The tokens of a client this login replaces end first: one it holds would else get it into a game session
        // that the kick below does not see yet (still loading), next to this login's own select.
        World.EndTokens(new EndTokensRequest { AccountId = response.AccountId });

        // Account is already logged into login server.
        if (session.Server.GetSession(response.AccountId, out LoginSession? existing) && existing != session) {
            existing.Cut();
            session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.AlreadyLogin, "", response.AccountId));
            return;
        }

        PlayerInfoResponse? playerInfo = World.AccountInfo(new PlayerInfoRequest {
            AccountId = response.AccountId,
        });

        if (playerInfo is not null && playerInfo.Channel != -1 && playerInfo.CharacterId > 0) {
            DisconnectResponse? disconnectResponse = World.Disconnect(new DisconnectRequest {
                CharacterId = playerInfo.CharacterId,
                Force = true,
            });
            if (disconnectResponse is null || !disconnectResponse.Success) {
                Logger.Error("Failed to disconnect character: {CharacterId}", playerInfo.CharacterId);
            } else {
                Logger.Debug("Disconnected character: {CharacterId}", playerInfo.CharacterId);
            }

            session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.AlreadyLogin, "", response.AccountId));
            return;
        }

        try {
            switch (command) {
                case Command.ServerList:
                    session.ListServers(response.AccountId, sendChannelLoad: true);
                    session.Disconnect();
                    return;
                case Command.CharacterList:
                    session.Init(response.AccountId, machineId);

                    session.Send(LoginResultPacket.Success(response.AccountId));
                    session.Send(UgcPacket.SetEndpoint(Target.WebUri));

                    session.ListCharacters();
                    session.SendEvents();
                    return;
                default:
                    Logger.Error("Invalid type: {Type}", command);
                    break;
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to login");
        }

        // Disconnect by default if anything goes wrong.
        session.Cut();
    }
}
