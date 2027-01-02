using System;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.Session;
using Maple2.Server.World.Service;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Login.PacketHandlers;

public class ExtensionHandler : ExtensionHandler<LoginSession> {
    // How long a request for an account waits for the World: its password hash may wait behind others.
    private static readonly TimeSpan RegisterDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReturnDeadline = TimeSpan.FromSeconds(5);

    // Asks of the server list taken from one address in a minute. A list asks a server at most once in that time, and for
    // the picture only when it has not that one; the rest is room for players behind one address. Chosen here.
    public const int InfoLimit = 60, PictureLimit = 10;

    // How long a number of players, and the rates, are told before the World is asked again.
    private const long PlayersMs = 10_000;

    private readonly AddressRateLimiter infoAsks = new(InfoLimit, TimeSpan.FromMinutes(1));
    private readonly AddressRateLimiter pictureAsks = new(PictureLimit, TimeSpan.FromMinutes(1));

    private readonly object worldLock = new();
    private long worldAt = -PlayersMs; // one handler serves every connection
    private (int? Players, RatesState? Rates) world;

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
        if (packet.Available > 1 && packet.Peek<ExtensionCommand>() == ExtensionCommand.ServerRestart) {
            packet.Read<ExtensionCommand>();
            if (session.Extensions.Has(ServerExtension.ServerRestart)) {
                Return(session, packet.ReadByte(), packet);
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

    // A client that comes back after a planned restart (the MS2Godot client's docs/planned-restarts.md): this server
    // proves that it is the one that gave the note before the client shows the note. Once each per connection, with a
    // number of this connection's own. The ordinary login behind it is then one with the note (LoginHandler).
    private void Return(LoginSession session, byte kind, IByteReader packet) {
        if (kind == 1 && packet.Available == ReturnProof.PLAN_SIZE + ReturnProof.NONCE_SIZE && session.Return == null) {
            byte[] planId = packet.ReadBytes(ReturnProof.PLAN_SIZE);
            session.Return = new ReturnLogin {
                ClientNonce = ByteString.CopyFrom(packet.ReadBytes(ReturnProof.NONCE_SIZE)),
                ServerNonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(ReturnProof.NONCE_SIZE)),
            };
            var request = new ReturnProveRequest {
                PlanId = ByteString.CopyFrom(planId),
                ClientNonce = session.Return.ClientNonce,
                ServerNonce = session.Return.ServerNonce,
            };
            ReturnProveResponse response;
            try {
                response = Global.ReturnProve(request, deadline: DateTime.UtcNow.Add(ReturnDeadline));
            } catch (RpcException ex) {
                Logger.Information("A client waits for the restart to end, the world does not answer ({Status})", ex.StatusCode);
                response = new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Wait };
            }
            session.Send(response.Code == ReturnProveResponse.Types.Code.Ok
                ? ExtensionPacket.ReturnProven(session.Return.ServerNonce.Span, response.Signature.Span)
                : ExtensionPacket.ReturnNotNow(never: response.Code == ReturnProveResponse.Types.Code.Unknown));
        } else if (kind == 2 && packet.Available == ReturnProof.NOTE_SIZE + ReturnProof.SIGNATURE_SIZE && session.Return is { Note.Length: 0 }) {
            session.Return.Note = ByteString.CopyFrom(packet.ReadBytes(ReturnProof.NOTE_SIZE));
            session.Return.Signature = ByteString.CopyFrom(packet.ReadBytes(ReturnProof.SIGNATURE_SIZE));
        }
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
            (int? players, RatesState? state) = info.ShowsPlayers || info.ShowsRates ? OfTheWorld(session) : default;
            (RateSet? rates, int? left) = Rates(state);
            session.Send(ExtensionPacket.ServerInfo(info, info.ShowsPlayers ? players : null, rates, left));
            return;
        }
        session.PictureSent = true;
        for (int offset = 0; offset < info.Picture.Length; offset += ExtensionPacket.PicturePiece) {
            session.Send(ExtensionPacket.ServerPicture(info.Picture, offset));
        }
    }

    // The characters online and the rates; null when the World does not say. One ask reads them again, the others take the last
    // ones meanwhile, so a World that is slow or down is asked once in that time and holds one connection only.
    private (int? Players, RatesState? Rates) OfTheWorld(LoginSession session) {
        lock (worldLock) {
            if (Environment.TickCount64 - worldAt < PlayersMs) {
                return world;
            }
            worldAt = Environment.TickCount64;
        }
        (int?, RatesState?) read = session.ChannelsForLoad() is { } channels ? (channels.HasPlayers ? channels.Players : channels.Online, channels.Rates) : (null, null);
        lock (worldLock) {
            return world = read;
        }
    }

    // The rates at the World's time of that answer, and the seconds an event that runs then has left; nothing at 1x.
    private static (RateSet? Rates, int? Left) Rates(RatesState? state) {
        RatePlan plan = RatesWire.Plan(state);
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(state?.Now ?? 0);
        RateSet rates = plan.At(now);
        if (rates.IsOne) {
            return default;
        }
        return (rates, plan.Runs(now) ? (int) Math.Clamp((plan.Event!.End - now).TotalSeconds, 1, int.MaxValue) : null);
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
