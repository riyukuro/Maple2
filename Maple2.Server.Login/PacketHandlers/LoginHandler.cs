using System;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.Session;
using Maple2.Server.World.Service;
using Maple2.Tools;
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
        // Before the password or the ticket is looked at. The client knows what is missing from the offer it got.
        if (session.LacksServerData) {
            Logger.Information("A login without this server's data refused");
            session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.ErrorPassport, "", 0));
            session.Disconnect();
            return;
        }
        ResponseLoginData request = ResponseLoginData.Read(packet);
        var command = (Command) request.Type;
        Guid machineId = request.MachineId;

        LoginRequest login;
        if (session.Return is { Note.Length: > 0 } back) {
            // After a planned restart. What the form says is not looked at; the note is never logged.
            Logger.Debug("Logging in with a restart's note");
            back.Purpose = request.Type;
            login = new LoginRequest {
                Return = back,
                ClientIp = session.ExtractIp(),
                MachineId = machineId.ToString(),
            };
        } else if (request.Ticket != null) {
            // A ticket from the web login (never logged: it is a credential until it is used).
            Logger.Debug("Logging in with a ticket");
            login = new LoginRequest {
                Ticket = request.Ticket,
                ClientIp = session.ExtractIp(),
                MachineId = machineId.ToString(),
            };
        } else if (ClientVersion.IsGms2 && string.IsNullOrWhiteSpace(request.User)) {
            // The launcher form with no text in it: started without a launcher. Never an account, on a test server either.
            session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.ErrorId, "", 0));
            session.Disconnect();
            return;
        } else if (!Target.PasswordLogin || (ClientVersion.IsGms2 && request.User.Length > ResponseLoginData.MaxLauncherName)) {
            // PASSWORD_LOGIN=false: only ticket logins get in. A longer text is the publisher's own ticket, not a name.
            session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.ErrorPassport, "", 0));
            session.Disconnect();
            return;
        } else {
            Logger.Debug("Logging in with a password, language:{Language}", request.Language);
            login = new LoginRequest {
                Username = request.User,
                Password = request.Password,
                ClientIp = session.ExtractIp(),
                MachineId = machineId.ToString(),
            };
        }

        long accountId = 0;
        try {
            if (Login(session, login, command, machineId, ref accountId)) {
                return;
            }
        } catch (Exception ex) {
            Logger.Error(ex, "Failed to login");
            // The account or World server, or the database, does not answer: the client is told, as for a refused login.
            // Past the login's success (its account is set) the client takes no login result any more.
            if (!session.HasAccount) {
                session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.ErrorDb, "", accountId));
                session.Disconnect();
                return;
            }
        }

        // Disconnect by default if anything goes wrong.
        session.Cut();
    }

    // Whether the client got its answer; accountId is the account once the account server has named it.
    private bool Login(LoginSession session, LoginRequest login, Command command, Guid machineId, ref long accountId) {
        LoginResponse response = Global.Login(login);
        accountId = response.AccountId;

        if (response.Code != LoginResponse.Types.Code.Ok) {
            if (response.Code == LoginResponse.Types.Code.Restricted) {
                session.Send(LoginResultPacket.Restricted(response.Message, response.AccountId, response.BanStart, response.BanExpiry));
            } else {
                session.Send(LoginResultPacket.Error((byte) response.Code, response.Message, response.AccountId));
            }
            session.Disconnect();
            return true;
        }

        // The account is on the character list of another connection: that one is closed and this login goes on. Of two
        // logins at the same moment the last one stays in; told that the account is in use, it was out as well as the
        // one it had closed.
        if (session.Server.GetSession(response.AccountId, out LoginSession? existing) && existing != session) {
            Logger.Information("Account {AccountId} logs in again: its other character list is closed", response.AccountId);
            existing.Cut();
        }

        // The tokens of a client this login replaces end next: one it holds would else get it into a game session
        // that the kick below does not see yet (still loading), next to this login's own select. After the cut, so that
        // one it was given until then ends too; one that is made later does not reach it any more.
        World.EndTokens(new EndTokensRequest { AccountId = response.AccountId });

        PlayerInfoResponse? playerInfo = World.AccountInfo(new PlayerInfoRequest {
            AccountId = response.AccountId,
        });

        if (playerInfo is not null && playerInfo.Channel != -1 && playerInfo.CharacterId > 0) {
            DisconnectResponse? disconnectResponse = null;
            try {
                disconnectResponse = World.Disconnect(new DisconnectRequest {
                    CharacterId = playerInfo.CharacterId,
                    Force = true,
                });
            } catch (RpcException ex) {
                // The account is still in game as far as the World server knows: the answer below says so.
                Logger.Error(ex, "Disconnect failed");
            }
            if (disconnectResponse is null || !disconnectResponse.Success) {
                Logger.Error("Failed to disconnect character: {CharacterId}", playerInfo.CharacterId);
            } else {
                Logger.Debug("Disconnected character: {CharacterId}", playerInfo.CharacterId);
            }

            // A held session had no client any more (it crashed, or lost its connection for good): this login is the
            // same player coming back, and the session is saved and gone. It goes on as it did before sessions
            // were held; only a client that was really playing makes it be told that the account is in game. Held also
            // when no channel has a session: the connection was lost on the way to another channel.
            // It goes on too when the two logins ran side by side and the other one was only quicker into the game:
            // nobody was playing when this one began, and refused it would leave neither of the two in. That session
            // has to be closed and saved.
            bool sideBySide = disconnectResponse is { Success: true, Ended: true } && session.Server.EnteredGameSince(session, response.AccountId);
            if (!sideBySide && disconnectResponse is not { Success: true, Held: true }) {
                session.Send(LoginResultPacket.Error((byte) LoginResponse.Types.Code.AlreadyLogin, "", response.AccountId));
                return true;
            }
        }

        switch (command) {
            case Command.ServerList:
                session.ListServers(response.AccountId, sendChannelLoad: true);
                session.Disconnect();
                return true;
            case Command.CharacterList:
                session.Init(response.AccountId, machineId);

                session.Send(LoginResultPacket.Success(response.AccountId));
                session.Send(UgcPacket.SetEndpoint(Target.WebUri, session.NewUploadToken()));

                session.ListCharacters();
                session.SendEvents();
                return true;
            default:
                Logger.Error("Invalid type: {Type}", command);
                return false;
        }
    }
}
