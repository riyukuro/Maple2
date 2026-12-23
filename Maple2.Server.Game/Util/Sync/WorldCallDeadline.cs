using Grpc.Core;
using Grpc.Core.Interceptors;
using Maple2.Server.Core.Modules;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Maple2.Server.Game.Util.Sync;

// The deadline of a World call. Without one a call waits until the World answers: a World that hangs (stuck on its
// database, on a game server it calls in turn, or a host gone from the network) held the caller as long, and on a
// field's thread (its packets, the commands, the triggers, the ticks) every player of that field.
// On a field's thread a call gets at most FieldWait (a call's own longer deadline is cut to it). After one such call
// ran out the World counts as not answering: the next calls on a field's thread are not sent but fail at once
// (Unavailable, as for a World that is down), so a player whose packets each ask the World cannot hold the field
// FieldWait per packet. A call not sent cannot be applied by the World later, so the callers' refunds on a failure
// stay right. Any answered call (on any thread) ends the state: the World link asks every 5 s off the fields' threads
// (WorldLinkService), so a World that goes on is found within seconds. A call of its own that runs out there puts the
// fields' next try off by RetryWait again: a field waits once for a hang, however long it lasts. Without one (a link
// that does not run) one field call is let through every RetryWait with the full FieldWait.
// The account lock's calls are a field call's on every thread (LockCalls): a save writes beside the field's thread, and
// the player's packets wait for its end. Elsewhere (the receive threads, the sessions' loads and closes, the World's own calls to this
// server) a call without a deadline gets OtherWait. Disconnect is left alone: the World answers it once the kicked
// session's close ended (GameSession.Kick asks it off the field thread).
public sealed class WorldCallDeadline : Interceptor {
    public static readonly WorldCallDeadline Instance = new();

    internal static TimeSpan FieldWait = TimeSpan.FromSeconds(5);
    internal static TimeSpan RetryWait = TimeSpan.FromSeconds(30);
    internal static TimeSpan OtherWait = TimeSpan.FromSeconds(10);

    // The calls left as they are (method names of the World service).
    private static readonly HashSet<string> Unbounded = ["Disconnect"];
    // The calls always sent, the World answering or not (they still get the deadline): the release of an account
    // lock the World just granted. Skipped, the lock stayed held to its 30 s expiry and refused the next save.
    private static readonly HashSet<string> NeverSkipped = ["ReleaseLock"];
    // The calls that count as a field call on every thread. The World answers both from its memory.
    private static readonly HashSet<string> LockCalls = ["AcquireLock", "ReleaseLock"];

    private static bool AsField(string method) => fieldThread || LockCalls.Contains(method);

    // The trailer that marks a call not sent (its Unavailable is not a World that is down).
    private const string NotSentKey = "ms2-not-sent";

    // The call was not sent because the World is not answering. Its Unavailable says nothing of the World's state: a
    // World that is down holds nothing, a slow one may (an account lock, so AcquireLock reads this as no answer).
    public static bool NotSent(RpcException ex) =>
        ex.StatusCode == StatusCode.Unavailable && ex.Trailers.Any(entry => entry.Key == NotSentKey);

    // The thread is a field's loop (FieldManager.UpdateLoop).
    [ThreadStatic]
    private static bool fieldThread;
    public static void MarkFieldThread() => fieldThread = true;
    internal static bool FieldThread {
        get => fieldThread;
        set => fieldThread = value;
    }

    // A call on a field's thread ran out and none was answered since.
    private static volatile bool worldSlow;
    // While the World is not answering: the time (UTC ticks) the next call on a field's thread may be sent.
    private static long retryAt;
    // The World does not answer: a store that needs the account lock is not begun (GameSession.SaveThen).
    internal static bool WorldSlow => worldSlow;

    // The World answered nothing for this long: every account lock it granted before is past its 30 s, twice over.
    internal static TimeSpan SilentLimit = TimeSpan.FromSeconds(60);
    // When it was first found not to answer (UTC ticks); 0 while it answers.
    private static long slowSince;
    // It has answered nothing for SilentLimit: a session's own stores are made without the lock from then on, as with a
    // World that is down (GameSession.StoreLock).
    internal static bool WorldSilent =>
        worldSlow && Interlocked.Read(ref slowSince) is var since and not 0 && DateTime.UtcNow.Ticks - since >= SilentLimit.Ticks;

    internal static void SetSlow(DateTime retry, DateTime? since = null) {
        Interlocked.Exchange(ref retryAt, retry.Ticks);
        Interlocked.CompareExchange(ref slowSince, (since ?? DateTime.UtcNow).Ticks, 0);
        worldSlow = true;
    }

    internal static void Reset() {
        worldSlow = false;
        Interlocked.Exchange(ref slowSince, 0);
        Interlocked.Exchange(ref retryAt, 0);
    }

    // This thread's calls are sent, the World answering or not (AlwaysSend).
    [ThreadStatic]
    private static bool alwaysSend;

    // Until disposed this thread's calls are sent to a World that does not answer too: the last save of a session waits
    // for its lock with an ask that is always out, so it has the lock as soon as the World goes on. Found out by the
    // World link's next ask, up to seconds later, another server could enter the account first and that save was
    // refused. Not on a field's thread, which waits for no World that hangs.
    internal static AlwaysSending AlwaysSend() => new();

    internal readonly struct AlwaysSending : IDisposable {
        private readonly bool before = alwaysSend;
        public AlwaysSending() => alwaysSend = !fieldThread;
        public void Dispose() => alwaysSend = before;
    }

    private static readonly ILogger Logger = Log.Logger.ForContext<WorldCallDeadline>();

    private WorldCallDeadline() { }

    // The deadline the call gets: null when it keeps its own (or none).
    internal static DateTime? DeadlineFor(string method, CallOptions options, DateTime now) {
        if (Unbounded.Contains(method)) {
            return null;
        }
        // Off a field's thread a call's own deadline stays, a lock call's too (a token given back has longer).
        if (!fieldThread && options.Deadline != null) {
            return null;
        }
        if (!AsField(method)) {
            return now + OtherWait;
        }
        DateTime cap = now + FieldWait;
        return options.Deadline == null || options.Deadline > cap ? cap : null;
    }

    // A call on a field's thread is sent: the World answers, or the retry time came (this call takes it).
    internal static bool Admit(string method, DateTime now) {
        if (!AsField(method) || !worldSlow || alwaysSend || Unbounded.Contains(method) || NeverSkipped.Contains(method)) {
            return true;
        }
        long retry = Interlocked.Read(ref retryAt);
        if (now.Ticks < retry) {
            return false;
        }
        // The other fields' calls stay skipped while this one is out.
        return Interlocked.CompareExchange(ref retryAt, (now + FieldWait + RetryWait).Ticks, retry) == retry;
    }

    // capped: the call runs on the field thread's FieldWait (not on its own shorter deadline).
    private static ClientInterceptorContext<TRequest, TResponse> WithDeadline<TRequest, TResponse>(ClientInterceptorContext<TRequest, TResponse> context,
        out bool capped) where TRequest : class where TResponse : class {
        DateTime? deadline = DeadlineFor(context.Method.Name, context.Options, DateTime.UtcNow);
        capped = AsField(context.Method.Name) && deadline != null;
        if (deadline == null) {
            return context;
        }
        return new ClientInterceptorContext<TRequest, TResponse>(context.Method, context.Host, context.Options.WithDeadline(deadline.Value));
    }

    // Only a call that ran out on the FieldWait cap makes the World count as not answering: a call's own shorter
    // deadline (MapPopulation's 2 s) can run out on a busy but answering World.
    private static void Answered(string method, bool capped, Exception? error) {
        if (error is RpcException { StatusCode: StatusCode.DeadlineExceeded }) {
            if (!capped) {
                if (worldSlow && !fieldThread) {
                    Interlocked.Exchange(ref retryAt, (DateTime.UtcNow + RetryWait).Ticks);
                }
                return;
            }
            if (!worldSlow) {
                Logger.Warning("World call {Method} ran out: the fields' calls are not sent for {Retry} s, or until one is answered", method, RetryWait.TotalSeconds);
            }
            SetSlow(DateTime.UtcNow + RetryWait);
        } else if (error is null or RpcException { StatusCode: not StatusCode.Unavailable }) {
            if (worldSlow) {
                Logger.Information("World answers again ({Method})", method);
            }
            worldSlow = false;
            Interlocked.Exchange(ref slowSince, 0);
        }
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
        BlockingUnaryCallContinuation<TRequest, TResponse> continuation) {
        if (Unbounded.Contains(context.Method.Name)) {
            return continuation(request, context);
        }
        if (!Admit(context.Method.Name, DateTime.UtcNow)) {
            throw new RpcException(new Status(StatusCode.Unavailable, $"World not answering: {context.Method.Name} not sent"),
                new Grpc.Core.Metadata { { NotSentKey, "1" } });
        }
        context = WithDeadline(context, out bool capped);
        try {
            TResponse response = continuation(request, context);
            Answered(context.Method.Name, capped, null);
            return response;
        } catch (Exception ex) {
            Answered(context.Method.Name, capped, ex);
            throw;
        }
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation) {
        return continuation(request, WithDeadline(context, out _));
    }
}

// The Game server's World client: the calls get WorldCallDeadline's deadlines.
public sealed class GameWorldClientModule : WorldClientModule {
    protected override void ConfigureWorld(IHttpClientBuilder world) {
        world.AddInterceptor(() => WorldCallDeadline.Instance);
    }
}
