using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game;

// The planned restart as the World told it (RestartPlans there; the MS2Godot client's docs/planned-restarts.md). A
// client that agreed on the extension ServerRestart gets the extension's commands and none of the notices; any other
// client gets the notices.
public partial class GameServer {
    // A server that is stopped this close to its announced time is stopped for it.
    internal static readonly TimeSpan RestartEarly = TimeSpan.FromMinutes(10);

    // Made on first use: a test's server is uninitialized.
    private object? restartMutex;
    private object RestartMutex => LazyInitializer.EnsureInitialized(ref restartMutex, () => new object())!;
    private RestartState? restart;

    public RestartState? Restart {
        get {
            lock (RestartMutex) {
                return restart;
            }
        }
    }

    // Ends this process, for RESTART_STOPS_SERVER.
    public Action? StopProcess { get; set; }

    // Answers at once: the World waits for every channel. The sessions are told under the lock, as an entry is, so that
    // the newest plan is also the last one each of them gets.
    public void SetRestart(RestartState state) {
        lock (RestartMutex) {
            RestartState? before = restart;
            restart = state.PlanId.Length > 0 ? state : null;
            if (restart == null && before == null) {
                return;
            }
            // Said again to a channel the World lost and found: the players are away already, and the staff stay.
            if (before is { Now: true } && restart != null && !state.Stop && RestartRules.Same(before, restart)) {
                return;
            }
            if (before != null && ShutdownTime == RestartRules.Seconds(before)) {
                ShutdownTime = 0;
            }
            if (restart is { Now: false } && ShutdownRules.Sent(Target.LOCALE)) {
                ShutdownTime = RestartRules.Seconds(restart);
            }
            if (restart is not { Now: true }) {
                // The World says it again to a channel it lost and found.
                if (before != null && restart != null && RestartRules.Same(before, restart)) {
                    return;
                }
                foreach (GameSession session in GetSessions()) {
                    // A session is listed from its connection, before its player is loaded: its entry tells it.
                    if (session.Player is not null) {
                        TellRestart(session, restart, ended: restart == null);
                    }
                }
                return;
            }
        }
        new Thread(() => SendAway(state)) { IsBackground = true, Name = "Restart" }.Start();
    }

    // At the end of a session's entry.
    internal void RestartAtEntry(GameSession session) {
        RestartState plan;
        lock (RestartMutex) {
            if (restart == null) {
                return;
            }
            plan = restart;
            if (!restart.Now) {
                TellRestart(session, restart, ended: false);
                return;
            }
        }
        // It was between two channels when the others were sent away. Staff get in, also to take the restart back.
        if (session.Player.AdminPermissions.HasFlag(AdminPermissions.GameMaster)) {
            return;
        }
        if (session.Extensions.Has(ServerExtension.ServerRestart)) {
            session.Send(ExtensionPacket.RestartDown(plan));
        }
        session.Disconnect();
    }

    // The note of the entry (ShutdownNotice 0xAF) is not for a client that shows the plan itself.
    internal bool TellsShutdownAtEntry(GameSession session, long now) {
        if (!ShutdownRules.SendAtEntry(Target.LOCALE, ShutdownTime, now)) {
            return false;
        }
        return !session.Extensions.Has(ServerExtension.ServerRestart) || Restart is not { } plan || RestartRules.Seconds(plan) != ShutdownTime;
    }

    private static void TellRestart(GameSession session, RestartState? plan, bool ended) {
        if (session.Extensions.Has(ServerExtension.ServerRestart)) {
            session.Send(ended ? ExtensionPacket.RestartEnded() : ExtensionPacket.RestartPlan(plan!, RestartRules.MillisecondsLeft(plan!, DateTimeOffset.UtcNow)));
            return;
        }
        if (ShutdownRules.Sent(Target.LOCALE)) {
            session.Send(ShutdownNoticePacket.Time(ended ? 0 : RestartRules.Seconds(plan!)));
        }
        string text = ended ? RestartRules.ENDED : RestartRules.Text(plan!, DateTimeOffset.UtcNow);
        session.Send(NoticePacket.Notice(NoticePacket.Flags.Message | NoticePacket.Flags.Banner, new InterfaceText(text), 10000));
    }

    private void SendAway(RestartState state) {
        try {
            TellDown(state);
            CloseSessions(state.Reason);
        } catch (Exception ex) {
            Logger.Error(ex, "Restart: sending the players away failed");
        }
        if (state.Stop) {
            StopProcess?.Invoke();
        }
    }

    private void TellDown(RestartState state) {
        foreach (GameSession session in GetSessions()) {
            if (session.Extensions.Has(ServerExtension.ServerRestart)) {
                session.Send(ExtensionPacket.RestartDown(state));
            }
        }
    }

    // The process stops without the World's word for it: the owner is a little early, or the World went first.
    private void StopForRestart() {
        if (Restart is { Now: false } plan && RestartRules.MillisecondsLeft(plan, DateTimeOffset.UtcNow) <= RestartEarly.TotalMilliseconds) {
            TellDown(plan);
        }
    }
}
