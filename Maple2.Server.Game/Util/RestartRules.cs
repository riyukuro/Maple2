namespace Maple2.Server.Game.Util;

// The planned restart's times, and its words for a client without the extension ServerRestart.
public static class RestartRules {
    public const string ENDED = "The announced server restart does not take place.";

    public static bool Same(RestartState a, RestartState b) =>
        a.PlanId.Equals(b.PlanId) && a.Due == b.Due && a.DownSeconds == b.DownSeconds && a.Reason == b.Reason && a.Now == b.Now;

    public static long Seconds(RestartState plan) => plan.Due / 1000;

    public static long MillisecondsLeft(RestartState plan, DateTimeOffset now) => Math.Max(0, plan.Due - now.ToUnixTimeMilliseconds());

    public static string Text(RestartState plan, DateTimeOffset now) {
        long minutes = (MillisecondsLeft(plan, now) + 59_999) / 60_000;
        return $"Server restart in {minutes} min: {plan.Reason}";
    }
}
