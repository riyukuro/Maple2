using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Login;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Tests.Login;

// A LoginSession for handler tests: no socket, no world server and no database server.
//
//   var test = new TestLoginSession();              // an account with one character, in an in-memory storage
//   long other = test.AddCharacter("Name");         // more rows, of this account or another
//   LoginSession session = test.Start();            // the session after its account is known (LoginSession.Init)
//   handler.Handle(session, TestGameSession.Packet(writer => ...));
//   test.TakeSent()                                 // the packets sent since the last call, in order
//
// The rows and the storage are TestGameSession's. The session is made without its constructor: it has its send
// queue, its logger, the storage, a world that grants every lock and accepts every move and player update, and a
// server without banners or events. A close (Disconnect, Cut) ends the session; nothing sent after it is kept.
public sealed class TestLoginSession {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public readonly TestGameSession Rows = new();
    public readonly LoginWorld World = new();
    public readonly List<string> Errors = [];
    public long AccountId => Rows.AccountId;
    public long CharacterId => Rows.CharacterId;
    public GameStorage Storage => Rows.Storage;
    // The login server's events (its event cache): GetEvents gives the active ones.
    public readonly Dictionary<int, GameEvent> Events = [];

    private readonly BlockingCollection<(byte[] packet, int length)> sendQueue = new(new ConcurrentQueue<(byte[], int)>());

    // A character row; of the test's account unless another is given. The name is stored as given (a name longer
    // than a create allows, too).
    public long AddCharacter(string name, long accountId = 0) {
        using GameStorage.Request db = Storage.Context();
        Character character = db.CreateCharacter(new Character {
            AccountId = accountId == 0 ? AccountId : accountId,
            Name = name,
            Gender = Gender.Male,
            Job = Job.Newbie,
            Mastery = new Mastery(),
            MapId = 2000023,
            ReturnMaps = new Maple2.Tools.LimitedStack<int>(3, 2000023),
        }) ?? throw new InvalidOperationException("character row not created");
        return character.Id;
    }

    public GameEvent AddEvent(int id, GameEventType type, GameEventData data, DateTime? start = null, DateTime? end = null) {
        var gameEvent = new GameEvent(new Maple2.Model.Metadata.GameEventMetadata(id, type, start ?? DateTime.Now.AddDays(-3),
            end ?? DateTime.Now.AddDays(30), TimeSpan.Zero, TimeSpan.Zero, [], data, string.Empty, string.Empty, string.Empty, string.Empty));
        Events[id] = gameEvent;
        return gameEvent;
    }

    // The stored name of a character.
    public string Name(long characterId) {
        using var context = new Ms2Context(Rows.Options);
        return context.Character.Find(characterId)!.Name;
    }

    public void SetName(long characterId, string name) {
        using var context = new Ms2Context(Rows.Options);
        context.Character.Find(characterId)!.Name = name;
        context.SaveChanges();
    }

    // init: the account is known, as after ResponseKey (false for a test of that handler itself).
    public LoginSession Start(bool init = true) {
        var server = (LoginServer) RuntimeHelpers.GetUninitializedObject(typeof(LoginServer));
        GC.SuppressFinalize(server);
        SetField(server, "mutex", new object());
        SetField(server, "connectingSessions", new HashSet<LoginSession>());
        SetField(server, "sessions", new Dictionary<long, LoginSession>());
        SetField(server, "entered", new Dictionary<long, long>());
        SetField(server, "bannerCache", new List<SystemBanner>());
        SetField(server, "eventCache", Events);

        var session = (LoginSession) RuntimeHelpers.GetUninitializedObject(typeof(LoginSession));
        GC.SuppressFinalize(session);
        SetField(session, "sendQueue", sendQueue);
        SetField(session, "lastSentPackets", new ConcurrentDictionary<SendOp, byte[]>());
        SetField(session, "Logger", new LoggerConfiguration().WriteTo.Sink(new ErrorSink(Errors)).CreateLogger());
        SetField(session, nameof(LoginSession.Server), server);
        SetField(session, "<World>k__BackingField", World);
        SetField(session, "<GameStorage>k__BackingField", Storage);
        if (init) {
            session.Init(AccountId, Guid.NewGuid());
        }
        return session;
    }

    // The packets sent since the last call, in the order they were sent; each starts with its opcode.
    public List<byte[]> TakeSent() {
        var sent = new List<byte[]>();
        while (sendQueue.TryTake(out (byte[] packet, int length) entry)) {
            sent.Add(entry.packet.Take(entry.length).ToArray());
        }
        return sent;
    }

    public List<SendOp> TakeSentOps() => TakeSent().Select(TestGameSession.Op).ToList();

    public static void SetField(object target, string name, object value) {
        for (Type? type = target.GetType(); type != null; type = type.BaseType) {
            FieldInfo? field = type.GetField(name, Any | BindingFlags.DeclaredOnly);
            if (field != null) {
                field.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }

    public sealed class LoginWorld : WorldClient {
        public readonly List<MigrateOutRequest> Moves = [];
        public readonly List<MigrateInRequest> Arrivals = [];
        public readonly List<PlayerUpdateRequest> PlayerUpdates = [];

        // Characters online on the world (ChannelsResponse.online).
        public int Online;

        // The characters on channel 1 (ChannelsResponse.channel_online); null: a World that sends no counts.
        public int? ChannelOnline;

        // Everyone online, also on a channel that is not listed (ChannelsResponse.players); null: a World that does not say.
        public int? Players;

        // The rates (ChannelsResponse.rates); null: none is raised, or a World that does not say.
        public RatesState? Rates;

        // How often Channels was asked.
        public int ChannelsAsked;

        // Thrown by Channels: a world that cannot list its channels.
        public RpcException? ChannelsError;

        // The deadline of the last Channels call (null: none was set).
        public DateTime? ChannelsDeadline;

        public override ChannelsResponse Channels(ChannelsRequest request, CallOptions options) {
            ChannelsDeadline = options.Deadline;
            ChannelsAsked++;
            if (ChannelsError != null) {
                throw ChannelsError;
            }
            var response = new ChannelsResponse { Channels = { 1 }, Online = Online };
            if (ChannelOnline != null) {
                response.ChannelOnline.Add(ChannelOnline.Value);
            }
            if (Players != null) {
                response.Players = Players.Value;
            }
            response.Rates = Rates;
            return response;
        }

        public override MigrateInResponse MigrateIn(MigrateInRequest request, CallOptions options) {
            Arrivals.Add(request);
            return new MigrateInResponse();
        }

        // The accounts whose move tokens a login ended, in order.
        public readonly List<long> EndedTokens = [];

        // Runs at an EndTokens.
        public Action? OnEndTokens;

        // Thrown by EndTokens after the request is recorded.
        public RpcException? EndTokensError;

        public override EndTokensResponse EndTokens(EndTokensRequest request, CallOptions options) {
            EndedTokens.Add(request.AccountId);
            OnEndTokens?.Invoke();
            if (EndTokensError != null) {
                throw EndTokensError;
            }
            return new EndTokensResponse();
        }

        // The channel address MigrateOut answers with.
        public string MigrateOutAddress = "127.0.0.1";

        // Thrown by MigrateOut after the move is recorded, as the world server refuses a move.
        public RpcException? MigrateOutError;

        public override MigrateOutResponse MigrateOut(MigrateOutRequest request, CallOptions options) {
            Moves.Add(request);
            if (MigrateOutError != null) {
                throw MigrateOutError;
            }
            return new MigrateOutResponse { IpAddress = MigrateOutAddress, Port = 20002, Token = 1 };
        }

        // The account's online record (AccountInfo); offline (channel -1) unless set. Disconnect ends it.
        public PlayerInfoResponse Account = new() { Channel = -1 };
        public readonly List<DisconnectRequest> Disconnects = [];
        // The Success of a Disconnect's answer: false when the channel did not find the session to end.
        public bool DisconnectSucceeds = true;
        // The Held of its answer: the ended session had no client any more.
        public bool DisconnectedHeld;
        // The Ended of its answer: the session has closed and is saved.
        public bool DisconnectedEnded = true;
        // Thrown by Disconnect after the request is recorded.
        public RpcException? DisconnectError;

        // Thrown by AccountInfo: a world that cannot be asked.
        public Exception? AccountInfoError;

        // Runs before AccountInfo answers, as something that happened since the caller's last read.
        public Action? OnAccountInfo;

        public override PlayerInfoResponse AccountInfo(PlayerInfoRequest request, CallOptions options) {
            OnAccountInfo?.Invoke();
            return AccountInfoError != null ? throw AccountInfoError : Account;
        }

        // Runs at a Disconnect, as the ended game session's last save.
        public Action<DisconnectRequest>? OnDisconnect;

        public override DisconnectResponse Disconnect(DisconnectRequest request, CallOptions options) {
            Disconnects.Add(request);
            if (DisconnectError != null) {
                throw DisconnectError;
            }
            OnDisconnect?.Invoke(request);
            Account = new PlayerInfoResponse { Channel = -1 };
            return new DisconnectResponse { Success = DisconnectSucceeds, Held = DisconnectedHeld, Ended = DisconnectSucceeds && DisconnectedEnded };
        }

        // The lock answers: an error text refuses the request; an exception is thrown instead of an answer.
        public int LockRequests;
        public string AcquireLockErrorText = string.Empty;
        public RpcException? AcquireLockError;
        public string ReleaseLockErrorText = string.Empty;
        public RpcException? ReleaseLockError;

        public override LockResponse AcquireLock(LockRequest request, CallOptions options) {
            LockRequests++;
            if (AcquireLockError != null) {
                throw AcquireLockError;
            }
            return new LockResponse { Error = AcquireLockErrorText };
        }

        public override LockResponse ReleaseLock(LockRequest request, CallOptions options) {
            if (ReleaseLockError != null) {
                throw ReleaseLockError;
            }
            return new LockResponse { Error = ReleaseLockErrorText };
        }

        // Thrown by UpdatePlayer after the update is recorded.
        public RpcException? UpdatePlayerError;

        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) {
            PlayerUpdates.Add(request);
            if (UpdatePlayerError != null) {
                throw UpdatePlayerError;
            }
            return new PlayerUpdateResponse();
        }

        // The world's notice config (NoticeRules): NoticeLogin is what a status request answers.
        public readonly List<AdminRequest> Admins = [];
        public bool NoticeLogin;

        // Thrown by Admin after the request is recorded.
        public RpcException? AdminError;

        public override AdminResponse Admin(AdminRequest request, CallOptions options) {
            Admins.Add(request);
            if (AdminError != null) {
                throw AdminError;
            }
            return new AdminResponse { NoticeLogin = NoticeLogin };
        }

        // The club requests; ClubError is what the world answers (0: done).
        public readonly List<ClubRequest> Clubs = [];
        public int ClubError;
        // Thrown by Club after the request is recorded: a failure no answer was written for.
        public Exception? ClubThrows;

        public override Maple2.Server.World.Service.ClubResponse Club(ClubRequest request, CallOptions options) {
            Clubs.Add(request);
            if (ClubThrows != null) {
                throw ClubThrows;
            }
            return new Maple2.Server.World.Service.ClubResponse { Error = ClubError };
        }
    }

    private sealed class ErrorSink(List<string> errors) : Serilog.Core.ILogEventSink {
        public void Emit(Serilog.Events.LogEvent logEvent) {
            if (logEvent.Level >= Serilog.Events.LogEventLevel.Error) {
                lock (errors) {
                    errors.Add($"{logEvent.RenderMessage()} {logEvent.Exception}");
                }
            }
        }
    }
}
