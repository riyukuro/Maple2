using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Login.Session;

namespace Maple2.Server.Login;

public class LoginServer : Server<LoginSession> {
    private readonly object mutex = new();
    private readonly HashSet<LoginSession> connectingSessions;
    private readonly Dictionary<long, LoginSession> sessions;
    // When an account last left here for the game (Environment.TickCount64): one small entry for each account.
    private readonly Dictionary<long, long> entered = [];
    private readonly IList<SystemBanner> bannerCache;
    private readonly GameStorage gameStorage;

    public LoginServer(PacketRouter<LoginSession> router, IComponentContext context, GameStorage gameStorage, ServerTableMetadataStorage serverTableMetadataStorage)
            : base(Target.LoginPort, router, context, serverTableMetadataStorage) {
        connectingSessions = [];
        sessions = new Dictionary<long, LoginSession>();

        this.gameStorage = gameStorage;
        using GameStorage.Request db = this.gameStorage.Context();
        bannerCache = db.GetBanners();
    }

    // Two logins of one account at the same moment can both pass LoginHandler's check (GetSession) before either is
    // entered here. The later entry wins and the session it replaces is cut, so the account never has two character
    // lists acting on it (two deletes, two creates past the slot cap).
    public override void OnConnected(LoginSession session) {
        LoginSession? replaced = null;
        lock (mutex) {
            connectingSessions.Remove(session);
            if (sessions.TryGetValue(session.AccountId, out LoginSession? current) && current != session) {
                replaced = current;
            }
            sessions[session.AccountId] = session;
        }
        replaced?.Cut();
    }

    public override void OnDisconnected(LoginSession session) {
        lock (mutex) {
            connectingSessions.Remove(session);
            Release(session);
        }
    }

    // Drops the account's entry only while it still names this session: a session of the same account that logged in
    // after it keeps its entry.
    public void Release(LoginSession session) {
        lock (mutex) {
            if (sessions.TryGetValue(session.AccountId, out LoginSession? current) && current == session) {
                sessions.Remove(session.AccountId);
            }
        }
    }

    // The account's client was sent to a game server with a character it picked.
    public void EnteredGame(long accountId) {
        lock (mutex) {
            entered[accountId] = Environment.TickCount64;
        }
    }

    // True when the account was sent into the game after the session's connection was opened: the two logins ran side
    // by side, and the one in the game is not one that was playing when this one began.
    public bool EnteredGameSince(LoginSession session, long accountId) {
        lock (mutex) {
            return entered.TryGetValue(accountId, out long time) && time >= session.OpenedMs;
        }
    }

    // An entry whose socket has closed is dropped, not returned: nobody is on the character list any more.
    public bool GetSession(long accountId, [NotNullWhen(true)] out LoginSession? session) {
        lock (mutex) {
            if (sessions.TryGetValue(accountId, out session) && session.Closed) {
                sessions.Remove(accountId);
                session = null;
            }
            return session != null;
        }
    }

    protected override void AddSession(LoginSession session) {
        lock (mutex) {
            connectingSessions.Add(session);
        }

        Logger.Information("Login client connected: {Session}", session);
        session.Start();
    }

    public IList<SystemBanner> GetSystemBanners() => bannerCache;

    public IEnumerable<GameEvent> GetEvents() => eventCache.Values.Where(gameEvent => gameEvent.IsActive());

    public override Task StopAsync(CancellationToken cancellationToken) {
        lock (mutex) {
            foreach (LoginSession session in connectingSessions) {
                session.Send(NoticePacket.Disconnect(new InterfaceText("LoginServer Maintenance")));
                session.Dispose();
            }
            foreach (LoginSession session in sessions.Values) {
                session.Send(NoticePacket.Disconnect(new InterfaceText("LoginServer Maintenance")));
                session.Dispose();
            }
        }

        return base.StopAsync(cancellationToken);
    }

    public List<LoginSession> GetSessions() {
        lock (mutex) {
            return sessions.Values.ToList();
        }
    }
}
