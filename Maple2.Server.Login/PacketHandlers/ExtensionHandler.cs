using System;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.Session;
using Maple2.Server.World.Service;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Login.PacketHandlers;

public class ExtensionHandler : ExtensionHandler<LoginSession> {
    // How long a request for an account waits for the World: its password hash may wait behind others.
    private static readonly TimeSpan RegisterDeadline = TimeSpan.FromSeconds(10);

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public GlobalClient Global { private get; init; } = null!;
    // ReSharper restore All
    #endregion

    public override void Handle(LoginSession session, IByteReader packet) {
        if (packet.Available == 2 + ServerData.HashSize && packet.Peek<ExtensionCommand>() == ExtensionCommand.ServerData) {
            packet.Read<ExtensionCommand>();
            if (session.Extensions.Has(ServerExtension.ServerData) && packet.ReadByte() == 1) {
                session.DataLaid = packet.ReadBytes(ServerData.HashSize);
            }
            return;
        }
        if (packet.Available < 1 || packet.Peek<ExtensionCommand>() != ExtensionCommand.Register) {
            base.Handle(session, packet);
            return;
        }
        packet.Read<ExtensionCommand>();
        if (!session.Extensions.Has(ServerExtension.Register) || session.ReauthRefuses("Register")) {
            return;
        }
        session.Send(ExtensionPacket.RegisterAnswer(Register(session, packet)));
        // One request per connection, as one login: the player logs in on a new one.
        session.Disconnect();
    }

    private RegisterResponse Register(LoginSession session, IByteReader packet) {
        // A client that agreed on the web login sends its password over HTTPS only, and PASSWORD_LOGIN=false takes none here.
        if (session.Extensions.Has(ServerExtension.WebLogin) || !Target.PasswordLogin) {
            return new RegisterResponse { Answer = RegisterResponse.Types.Answer.Closed };
        }
        var request = new RegisterRequest {
            Id = packet.ReadUnicodeString(),
            Password = packet.ReadUnicodeString(),
            Region = packet.ReadUnicodeString(),
            MachineId = new Guid(packet.ReadBytes(16)).ToString(),
            ClientIp = session.ExtractIp(),
        };
        try {
            return Global.Register(request, deadline: DateTime.UtcNow.Add(RegisterDeadline));
        } catch (RpcException ex) {
            Logger.Warning("No new account: the world did not answer ({Status})", ex.StatusCode);
            return new RegisterResponse { Answer = RegisterResponse.Types.Answer.Failed };
        }
    }

    protected override ChannelsResponse? Channels(LoginSession session) => session.ChannelsForLoad();
}
