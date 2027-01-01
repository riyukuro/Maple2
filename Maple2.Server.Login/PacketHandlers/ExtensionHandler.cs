using System;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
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

    // Asks of the server list taken from one address in a minute. A list asks a server at most once in that time, and for
    // the picture only when it has not that one; the rest is room for players behind one address. Chosen here.
    public const int InfoLimit = 60, PictureLimit = 10;

    // How long a number of players is told before the World is asked again.
    private const long PlayersMs = 10_000;

    private readonly AddressRateLimiter infoAsks = new(InfoLimit, TimeSpan.FromMinutes(1));
    private readonly AddressRateLimiter pictureAsks = new(PictureLimit, TimeSpan.FromMinutes(1));

    private readonly object playersLock = new();
    private long playersAt = -PlayersMs; // one handler serves every connection
    private int? players;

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
        if (packet.Available == 2 && packet.Peek<ExtensionCommand>() == ExtensionCommand.ServerInfo) {
            packet.Read<ExtensionCommand>();
            if (session.Extensions.Has(ServerExtension.ServerInfo) && ServerInfo.Current is { } info) {
                SendInfo(session, info, packet.ReadByte());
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

    private void SendInfo(LoginSession session, ServerInfo info, byte kind) {
        if (kind == 0 ? session.InfoSent : kind != 1 || session.PictureSent || info.Picture.Length == 0) {
            return;
        }
        if (!(kind == 0 ? infoAsks : pictureAsks).TryAcquire(AddressKey.Of(session.ExtractIp()), Environment.TickCount64)) {
            session.Disconnect();
            return;
        }
        if (kind == 0) {
            session.InfoSent = true;
            session.Send(ExtensionPacket.ServerInfo(info, info.ShowsPlayers ? Players(session) : null));
            return;
        }
        session.PictureSent = true;
        for (int offset = 0; offset < info.Picture.Length; offset += ExtensionPacket.PicturePiece) {
            session.Send(ExtensionPacket.ServerPicture(info.Picture, offset));
        }
    }

    // The characters online; null when the World does not say. One ask reads it again, the others take the last number
    // meanwhile, so a World that is slow or down is asked once in that time and holds one connection only.
    private int? Players(LoginSession session) {
        lock (playersLock) {
            if (Environment.TickCount64 - playersAt < PlayersMs) {
                return players;
            }
            playersAt = Environment.TickCount64;
        }
        int? read = session.ChannelsForLoad() is { } channels ? channels.HasPlayers ? channels.Players : channels.Online : null;
        lock (playersLock) {
            return players = read;
        }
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
