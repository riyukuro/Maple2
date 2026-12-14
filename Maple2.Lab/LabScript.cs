using System.Globalization;
using System.Text;
using static Maple2.Lab.LuaNative;

namespace Maple2.Lab;

public enum LabStatus {
    Ok,
    /// <summary>A compile or runtime error; Message holds "[lab] line N: message".</summary>
    Error,
    /// <summary>A budget ran out or handlers failed too often; the state was closed.</summary>
    Stopped,
    /// <summary>The owner hit budgets too often; nothing ran.</summary>
    CoolingDown,
    /// <summary>The script defines no function by that name.</summary>
    NoHandler,
    /// <summary>No script is running.</summary>
    NotRunning,
    /// <summary>
    /// The tick's time is used up by host work (room work); nothing ran and the script keeps running. The caller
    /// keeps the call for the next tick.
    /// </summary>
    TickFull,
}

public enum LabStop {
    None,
    Instructions,
    WallTime,
    Memory,
    HandlerErrors,
}

public readonly record struct LabResult(LabStatus Status, string? Message = null, LabStop Stop = LabStop.None) {
    public bool Ok => Status == LabStatus.Ok;
}

/// <summary>
/// One sandboxed Lua 5.4 script of a room. Play runs a chunk in a fresh state, Execute runs a console line
/// in the current state, CallHandler calls a global function of the script. Every budget hit stops the
/// script and frees its state; the host never sees a Lua error as an exception.
/// All calls must come from one thread (the room's field thread); another thread gets an
/// InvalidOperationException. That includes Close and Dispose; once that thread has ended (a field
/// closed after its thread was joined), CloseAfterOwnerEnded frees the state from the closing thread.
/// A script that is never closed keeps its native state (up to MemoryBytes) until the process ends.
/// </summary>
public sealed class LabScript : IDisposable {
    internal const int LogId = 1;
    internal const int ChargeId = 2;
    internal const int FirstApiId = 16;
    internal const string ShowKey = "lab.show";
    internal const string EventKey = "lab.event";
    private const string ChunkName = "=lab";
    private const int MaxArgs = 16;
    private const int MaxErrorChars = 500;
    private const int MaxStringBytes = 64 * 1024;

    private readonly LabBudget budget;
    private readonly LabCooldowns cooldowns;
    private readonly long ownerId;
    private readonly long seed;
    private readonly Action<string> log;
    // The wall clock of the time budgets (the system's; tests pass a fake one).
    private readonly TimeProvider clock;
    private readonly (string Name, LabFunction Function)[] functions;
    private readonly string[] functionNames;
    private readonly string? prelude;

    private LabState? state;
    private int threadId;
    private bool busy;
    // The line of an error that carries none, for a one-line console entry: its value is returned, so a failing call
    // in it is a tail call and Lua keeps no position for it.
    private int consoleLine;
    private int logLines;
    private int handlerErrors;
    private long tickUsed;
    // The script's own time in this tick (host call time left out): a time stop is a limit hit only past half the tick.
    private long tickOwnUsed;
    private readonly long tickBudget;

    public LabScript(LabApi api, LabBudget budget, LabCooldowns cooldowns, long ownerId, long seed, Action<string> log,
        TimeProvider? clock = null) {
        ArgumentNullException.ThrowIfNull(api);
        this.budget = budget ?? throw new ArgumentNullException(nameof(budget));
        this.cooldowns = cooldowns ?? throw new ArgumentNullException(nameof(cooldowns));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.ownerId = ownerId;
        this.seed = seed;
        this.clock = clock ?? TimeProvider.System;
        functions = api.Functions.ToArray();
        functionNames = functions.Select(f => f.Name).ToArray();
        prelude = api.Prelude;
        tickBudget = MsToTicks(budget.TickWallMs);
    }

    /// <summary>True while a state is open (after Play, until a stop or Close).</summary>
    public bool IsRunning => state != null;

    /// <summary>Bytes held by the current state, as counted by its allocator.</summary>
    public long MemoryBytes => state?.Bytes ?? 0;

    /// <summary>Most bytes any of this script's states has held.</summary>
    public long PeakMemoryBytes => Math.Max(closedPeak, state?.PeakBytes ?? 0);

    /// <summary>Native states not yet freed (0 or 1).</summary>
    internal int OpenStates { get; private set; }

    private long closedPeak;

    /// <summary>Runs a script in a fresh state. The state stays open for handlers and the console.</summary>
    public LabResult Play(string source) {
        Enter();
        try {
            if (CoolingDown(out LabResult cooling)) {
                return cooling;
            }
            CloseState();
            handlerErrors = 0;
            logLines = 0;
            byte[] bytes = Encoding.UTF8.GetBytes(source);
            if (bytes.Length > budget.ChunkBytes) {
                return new LabResult(LabStatus.Error, $"[lab] error: script is too large ({bytes.Length} bytes, limit {budget.ChunkBytes})");
            }
            int closeLine = LabSource.FindCloseAttribute(source);
            if (closeLine > 0) {
                return new LabResult(LabStatus.Error, $"[lab] line {closeLine}: to-be-closed variables are not allowed");
            }
            if (!Open(out LabResult failed)) {
                return failed;
            }
            return RunChunk(bytes, null);
        } finally {
            busy = false;
        }
    }

    /// <summary>
    /// Runs one console line in the current state (a fresh one when none is open). An expression logs
    /// its values.
    /// </summary>
    public LabResult Execute(string line) {
        Enter();
        try {
            if (CoolingDown(out LabResult cooling)) {
                return cooling;
            }
            logLines = 0;
            byte[] expression = Encoding.UTF8.GetBytes("return " + line);
            if (expression.Length > budget.ChunkBytes) {
                return new LabResult(LabStatus.Error, $"[lab] error: line is too large ({expression.Length - 7} bytes, limit {budget.ChunkBytes})");
            }
            int closeLine = LabSource.FindCloseAttribute(line);
            if (closeLine > 0) {
                return new LabResult(LabStatus.Error, $"[lab] line {closeLine}: to-be-closed variables are not allowed");
            }
            if (state == null) {
                handlerErrors = 0;
                if (!Open(out LabResult failed)) {
                    return failed;
                }
            }
            consoleLine = line.Contains('\n') ? 0 : 1;
            return RunChunk(expression, Encoding.UTF8.GetBytes(line));
        } finally {
            consoleLine = 0;
            busy = false;
        }
    }

    /// <summary>
    /// Starts a room tick: handler calls until the next BeginTick share TickWallMs and LogLinesPerRun.
    /// </summary>
    public void BeginTick() {
        CheckThread();
        tickUsed = 0;
        tickOwnUsed = 0;
        logLines = 0;
    }

    /// <summary>
    /// Calls the script's global function name with the given arguments (null, bool, int, long, float,
    /// double or string). A runtime error is reported and the script keeps running until
    /// HandlerErrorLimit errors.
    /// </summary>
    public LabResult CallHandler(string name, params object?[] args) {
        ArgumentNullException.ThrowIfNull(name);
        return Call(name, args);
    }

    /// <summary>
    /// Calls the event function the prelude returned (see <see cref="LabApi.Prelude"/>) with the given
    /// arguments, under the same rules as <see cref="CallHandler"/>. NoHandler when the prelude returned none.
    /// </summary>
    public LabResult CallEvent(params object?[] args) => Call(null, args);

    // name null: the prelude's event function from the registry; else the global function name.
    private LabResult Call(string? name, object?[] args) {
        Enter();
        try {
            if (args.Length > MaxArgs) {
                throw new ArgumentException($"at most {MaxArgs} arguments", nameof(args));
            }
            foreach (object? arg in args) {
                if (!IsHostValue(arg)) {
                    throw new ArgumentException($"a {arg!.GetType().Name} cannot be passed to a lab script", nameof(args));
                }
            }
            if (state == null) {
                return new LabResult(LabStatus.NotRunning);
            }
            IntPtr L = state.L;
            lua_settop(L, 0);
            if (lua_checkstack(L, args.Length + 8) == 0) {
                return new LabResult(LabStatus.NotRunning);
            }
            lua_rawgeti(L, LUA_REGISTRYINDEX, LUA_RIDX_GLOBALS);
            state.PushMessageHandler();
            PushString(L, name ?? EventKey);
            if (lua_rawget(L, name == null ? LUA_REGISTRYINDEX : 1) != LUA_TFUNCTION) {
                lua_settop(L, 0);
                return new LabResult(LabStatus.NoHandler);
            }
            foreach (object? arg in args) {
                LabState.PushValue(L, arg);
            }

            long remaining = tickBudget - tickUsed;
            if (remaining <= 0) {
                // Only host call time can use up the tick and return: the script's own time past what was left
                // stops the call that ran it (below, and the hook), and a stall is not counted. So this is no stop
                // and no hit.
                lua_settop(L, 0);
                return new LabResult(LabStatus.TickFull);
            }
            long start = Now();
            state.BeginRun(budget.CallbackInstructions, start + remaining, stallGate: true);
            int status = state.Call(args.Length, 2);
            long end = Now();
            // Host call time (room work, a refused call, a log line) always counts against the tick: the room
            // thread spent it, so a tick it used up holds the next handler calls (TickFull) even when no call
            // was the script's fault. The script's own time counts once the call ran two hook periods
            // (LabState.PastDeadline): a shorter call that ran long was stalled (a GC pause, the thread
            // preempted, first-call JIT), and that stall uses none of the tick.
            bool worked = state.Used >= 2L * state.Period;
            long own = end - start - state.HostTicks;
            tickUsed += (worked ? own : 0) + state.HostTicks;
            long ownBefore = tickOwnUsed;
            if (worked) {
                tickOwnUsed += own;
            }
            // The hook only looks at the clock every HookPeriod instructions: a call that ran past its
            // deadline between two looks is a time stop too, once it ran two hook periods (as the hit rule
            // in CheckStopped). Host function time is left out here; it still counts against the tick.
            bool ownTimeOver = own > remaining;
            if (!state.Tripped && worked && ownTimeOver) {
                state.Trip(LabStop.WallTime);
            }

            // A time stop is a limit hit only when the script's own time in this tick (this call's and the earlier
            // handlers') was more than half the tick, so most of it. Not the whole tick: the deadline stops a call at
            // what the tick has left, so own time reaches the whole tick only when no host call took any of it. Host
            // call time that ran the call past its deadline, or that used most of the tick before this call's
            // ordinary work, stops it without a hit.
            LabResult? stopped = CheckStopped(status, wallTimeHit: worked && 2 * (ownBefore + own) > tickBudget);
            if (stopped != null) {
                return stopped.Value;
            }
            if (status != LUA_OK) {
                string message = FormatError(L);
                lua_settop(L, 0);
                handlerErrors++;
                if (handlerErrors >= budget.HandlerErrorLimit) {
                    CloseState();
                    return new LabResult(LabStatus.Stopped,
                        $"{message}\n[lab] script stopped after {handlerErrors} handler errors", LabStop.HandlerErrors);
                }
                return new LabResult(LabStatus.Error, message);
            }
            lua_settop(L, 0);
            return new LabResult(LabStatus.Ok);
        } finally {
            busy = false;
        }
    }

    /// <summary>Stops the script and frees its state.</summary>
    public void Close() {
        Enter();
        try {
            CloseState();
        } finally {
            busy = false;
        }
    }

    /// <summary>
    /// Stops the script and frees its state from another thread, once the thread that used it has ended
    /// (it must not run the script again). The closing thread becomes the script's thread.
    /// </summary>
    public void CloseAfterOwnerEnded() {
        Interlocked.Exchange(ref threadId, Environment.CurrentManagedThreadId);
        Close();
    }

    public void Dispose() => Close();

    private bool Open(out LabResult failed) {
        state = LabState.Create(this, budget, functionNames, seed, prelude);
        if (state == null) {
            failed = new LabResult(LabStatus.Error, "[lab] error: the script could not start");
            return false;
        }
        OpenStates++;
        failed = default;
        return true;
    }

    // Compiles and runs a chunk with the Play budget. With a plain form, the chunk is an expression whose
    // values are logged when it compiles, else the plain form runs.
    private LabResult RunChunk(byte[] chunk, byte[]? plain) {
        LabState s = state!;
        IntPtr L = s.L;
        lua_settop(L, 0);
        s.PushMessageHandler();
        int nargs = 0;
        if (plain != null) {
            PushString(L, ShowKey);
            lua_rawget(L, LUA_REGISTRYINDEX);
            nargs = 1;
        }
        s.Limited = true;
        int status = s.Load(chunk, ChunkName);
        if (status != LUA_OK && plain != null) {
            lua_settop(L, 1);
            nargs = 0;
            status = s.Load(plain, ChunkName);
        }
        s.Limited = false;
        LabResult? stopped = CheckStopped(status);
        if (stopped != null) {
            return stopped.Value;
        }
        if (status != LUA_OK) {
            string message = FormatError(L);
            lua_settop(L, 0);
            return new LabResult(LabStatus.Error, message);
        }

        long wall = MsToTicks(budget.PlayWallMs);
        long start = Now();
        s.BeginRun(budget.PlayInstructions, start + wall, stallGate: false);
        status = s.Call(nargs, 1);
        long own = Now() - start - s.HostTicks;
        if (!s.Tripped && own > wall) {
            s.Trip(LabStop.WallTime);
        }
        // Host call time (room work, refused calls) that ran the line past its wall time stops it, as in a handler
        // call, but a time stop is a limit hit only when the script's own time was most of the wall time.
        stopped = CheckStopped(status, wallTimeHit: s.Used >= 2L * s.Period && 2 * own > wall);
        if (stopped != null) {
            return stopped.Value;
        }
        if (status != LUA_OK) {
            string message = FormatError(L);
            lua_settop(L, 0);
            return new LabResult(LabStatus.Error, message);
        }
        lua_settop(L, 0);
        return new LabResult(LabStatus.Ok);
    }

    private LabResult? CheckStopped(int status, bool? wallTimeHit = null) {
        LabState s = state!;
        if (status == LUA_ERRMEM) {
            s.Trip(LabStop.Memory);
        }
        if (!s.Tripped) {
            return null;
        }
        int line = s.StopLine > 0 ? s.StopLine : s.ErrorLine;
        // A time stop after less than two hook periods of script work is a host stall (a GC pause, a
        // slow host function or the thread being preempted): the script stops but records no hit.
        bool hit = s.Stop != LabStop.WallTime || (wallTimeHit ?? s.Used >= 2L * s.Period);
        return StopState(s.Stop, line, hit);
    }

    private LabResult StopState(LabStop stop, int line, bool hit) {
        string what = stop switch {
            LabStop.Instructions => $"used its instruction budget ({state!.Limit})",
            LabStop.WallTime => "used its time budget",
            LabStop.Memory => $"used its memory budget ({budget.MemoryBytes / 1024} KB)",
            _ => "stopped",
        };
        CloseState();
        string message = line > 0 ? $"[lab] line {line}: script stopped: {what}" : $"[lab] script stopped: {what}";
        if (hit && cooldowns.RecordHit(ownerId)) {
            message += $"\n[lab] scripts are paused for {Minutes(budget.CooldownLength)} min after {budget.CooldownHits} limit hits";
        }
        return new LabResult(LabStatus.Stopped, message, stop);
    }

    private bool CoolingDown(out LabResult result) {
        if (!cooldowns.IsCoolingDown(ownerId, out TimeSpan left)) {
            result = default;
            return false;
        }
        CloseState();
        result = new LabResult(LabStatus.CoolingDown,
            $"[lab] scripts are paused for {Minutes(left)} min after {budget.CooldownHits} limit hits");
        return true;
    }

    private void CloseState() {
        if (state == null) {
            return;
        }
        closedPeak = Math.Max(closedPeak, state.PeakBytes);
        state.Dispose();
        state = null;
        OpenStates--;
    }

    // "[lab] line N: message" from the error value on top of the stack.
    private string FormatError(IntPtr L) {
        string text = ErrorText(L, -1);
        int line = 0;
        int colon = text.IndexOf(':');
        if (colon > 0 && (text.AsSpan(0, colon) is "lab" or "?")) {
            int end = colon + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end])) {
                end++;
            }
            if (end > colon + 1 && end + 1 < text.Length && text[end] == ':' && text[end + 1] == ' ') {
                if (text.AsSpan(0, colon) is "lab") {
                    int.TryParse(text.AsSpan(colon + 1, end - colon - 1), NumberStyles.None, CultureInfo.InvariantCulture, out line);
                }
                text = text[(end + 2)..];
            }
        }
        if (line == 0 && state != null) {
            line = state.ErrorLine;
        }
        if (line == 0) {
            line = consoleLine;
        }
        if (text.Length > MaxErrorChars) {
            text = text[..MaxErrorChars] + "...";
        }
        return line > 0 ? $"[lab] line {line}: {text}" : $"[lab] error: {text}";
    }

    private static unsafe string ErrorText(IntPtr L, int idx) {
        switch (lua_type(L, idx)) {
            case LUA_TSTRING:
                return ReadString(L, idx, MaxErrorChars * 4) ?? "";
            case LUA_TNUMBER:
                if (lua_isinteger(L, idx) != 0) {
                    return lua_tointegerx(L, idx, null).ToString(CultureInfo.InvariantCulture);
                }
                return lua_tonumberx(L, idx, null).ToString("R", CultureInfo.InvariantCulture);
            case LUA_TNIL:
                return "nil";
            default:
                return $"(error object is a {TypeName(lua_type(L, idx))} value)";
        }
    }

    private static string TypeName(int type) => type switch {
        LUA_TNIL => "nil",
        LUA_TBOOLEAN => "boolean",
        2 => "userdata",
        LUA_TNUMBER => "number",
        LUA_TSTRING => "string",
        5 => "table",
        LUA_TFUNCTION => "function",
        7 => "userdata",
        8 => "thread",
        _ => "no value",
    };

    // Called from the state's trampoline, on the script's thread, with the arguments on L's stack.
    internal unsafe LabCallResult Invoke(int id, IntPtr L) {
        int top = lua_gettop(L);
        if (id == LogId) {
            string line = ReadString(L, 1, budget.LogLineChars * 4) ?? "";
            Log(line);
            return new LabCallResult(true, null);
        }
        int index = id - FirstApiId;
        if (index < 0 || index >= functions.Length) {
            return new LabCallResult(false, "unknown function");
        }
        (string name, LabFunction function) = functions[index];
        if (name.StartsWith(LabApi.HiddenPrefix, StringComparison.Ordinal)) {
            name = name[LabApi.HiddenPrefix.Length..];
        }
        if (top > MaxArgs) {
            return new LabCallResult(false, $"{name}: at most {MaxArgs} arguments");
        }
        var args = new object?[top];
        for (int i = 0; i < top; i++) {
            int idx = i + 1;
            int type = lua_type(L, idx);
            args[i] = type switch {
                LUA_TNIL => null,
                LUA_TBOOLEAN => lua_toboolean(L, idx) != 0,
                LUA_TNUMBER => lua_isinteger(L, idx) != 0 ? (object) lua_tointegerx(L, idx, null) : lua_tonumberx(L, idx, null),
                LUA_TSTRING => ReadString(L, idx, MaxStringBytes),
                _ => new LabOpaque(TypeName(type)),
            };
        }
        object? result;
        try {
            result = function(args);
        } catch (LabScriptException ex) {
            return new LabCallResult(false, ex.Message);
        } catch (Exception) {
            return new LabCallResult(false, $"{name}: internal error");
        }
        if (!IsHostValue(result)) {
            return new LabCallResult(false, $"{name}: internal error");
        }
        if (result is string s && Encoding.UTF8.GetByteCount(s) > MaxStringBytes) {
            return new LabCallResult(false, $"{name}: result is too large");
        }
        return new LabCallResult(true, result);
    }

    private void Log(string line) {
        logLines++;
        if (logLines > budget.LogLinesPerRun) {
            if (logLines == budget.LogLinesPerRun + 1) {
                Sink("[lab] log limit reached");
            }
            return;
        }
        if (line.Length > budget.LogLineChars) {
            line = line[..budget.LogLineChars];
        }
        Sink(line);
    }

    private void Sink(string line) {
        try {
            log(line);
        } catch (Exception) {
            // A failing log sink does not stop the script.
        }
    }

    private static bool IsHostValue(object? value) =>
        value is null or bool or int or long or float or double or string;

    private void Enter() {
        CheckThread();
        if (busy) {
            throw new InvalidOperationException("a lab script cannot be entered from its own host function");
        }
        busy = true;
    }

    private void CheckThread() {
        int current = Environment.CurrentManagedThreadId;
        int owner = Interlocked.CompareExchange(ref threadId, current, 0);
        if (owner != 0 && owner != current) {
            throw new InvalidOperationException("a lab script is used from one thread only");
        }
    }

    /// <summary>The budget clock's timestamp.</summary>
    internal long Now() => clock.GetTimestamp();

    private long MsToTicks(double ms) => (long) (ms * clock.TimestampFrequency / 1000.0);

    private static int Minutes(TimeSpan span) => Math.Max(1, (int) Math.Ceiling(span.TotalMinutes));
}
