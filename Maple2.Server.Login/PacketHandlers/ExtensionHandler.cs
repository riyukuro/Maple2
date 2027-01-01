using System;
using System.Security.Cryptography;
using Google.Protobuf;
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
    private static readonly TimeSpan ReturnDeadline = TimeSpan.FromSeconds(5);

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
