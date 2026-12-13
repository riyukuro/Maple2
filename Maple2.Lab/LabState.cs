using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Maple2.Lab.LuaNative;

namespace Maple2.Lab;

// One Lua state and the native callbacks that enforce its budgets.
//
// No Lua error may be raised while a managed frame is on the native stack: a longjmp over a managed
// frame corrupts the runtime. So the callbacks below never raise:
//  - The count hook does not raise when a budget runs out. It records the stop, then replaces itself
//    with lua_error as the hook, count 1. Lua then raises from its own C frame before the next
//    instruction, and keeps raising after every pcall in the script, until the error reaches the host.
//  - The allocator refuses growth over the cap only while script code runs (Limited). Lua raises the
//    memory error itself after the call returns. Host calls (setup, pushes, host functions) are never
//    refused, so an unprotected API call cannot fail.
//  - Host functions return (ok, value) and a Lua wrapper raises (LabSandbox).
internal sealed unsafe class LabState : IDisposable {
    public IntPtr L { get; private set; }
    public readonly LabScript Owner;
    private GCHandle handle;
    private IntPtr debug;

    public long Bytes;
    public long PeakBytes;
    public long Cap;
    public bool Limited;

    public long Used;
    public long Limit;
    public long Deadline;
    public readonly int Period;
    // Time spent in host functions during this run; the end-of-run deadline check leaves it out.
    public long HostTicks;
    // The part of HostTicks spent in host calls that did room work (MarkWork); only that counts against a tick.
    public long HostWorkTicks;
    // Set by MarkWork during the current host call.
    public bool HostCallWork;
    // Handler calls: the hook and __charge check the deadline only after two hook periods (PastDeadline).
    public bool StallGate;

    public bool Tripped;
    public LabStop Stop;
    public int StopLine;
    public int ErrorLine;

    private bool refused;

    private static ReadOnlySpan<byte> InfoWhat => "Sl\0"u8;
    private static ReadOnlySpan<byte> ScriptSource => "=lab\0"u8;

    private LabState(LabScript owner, LabBudget budget) {
        Owner = owner;
        Cap = budget.MemoryBytes;
        Period = Math.Max(1, budget.HookPeriod);
        debug = (IntPtr) NativeMemory.AllocZeroed(DebugSize);
        handle = GCHandle.Alloc(this);
    }

    /// <summary>A sandboxed state with the given functions table, or null when setup fails.</summary>
    public static LabState? Create(LabScript owner, LabBudget budget, IReadOnlyList<string> functionNames, long seed, string? prelude = null) {
        var state = new LabState(owner, budget);
        IntPtr L = lua_newstate(&Alloc, GCHandle.ToIntPtr(state.handle));
        if (L == IntPtr.Zero) {
            state.Dispose();
            return null;
        }
        state.L = L;
        if (!state.Setup(budget, functionNames, seed, prelude)) {
            state.Dispose();
            return null;
        }
        return state;
    }

    private bool Setup(LabBudget budget, IReadOnlyList<string> functionNames, long seed, string? prelude) {
        if (!Open(OpenBase, null) || !Open(OpenString, "string") || !Open(OpenTable, "table")
            || !Open(OpenMath, "math") || !Open(OpenCoroutine, "coroutine") || !Open(OpenUtf8, "utf8")) {
            return false;
        }

        // Lock the string metatable before any script runs: getmetatable("") returns false.
        PushString(L, "");
        if (lua_getmetatable(L, -1) == 0) {
            return false;
        }
        PushString(L, "__metatable");
        lua_pushboolean(L, 0);
        lua_rawset(L, -3);
        lua_settop(L, 0);

        byte[] boot = System.Text.Encoding.UTF8.GetBytes(LabSandbox.Source);
        if (Load(boot, LabSandbox.ChunkName) != LUA_OK) {
            return false;
        }
        lua_createtable(L, 0, functionNames.Count + 2);
        PushFunction("__log", LabScript.LogId);
        PushFunction("__charge", LabScript.ChargeId);
        for (int i = 0; i < functionNames.Count; i++) {
            if (lua_checkstack(L, 4) == 0) {
                return false;
            }
            PushFunction(functionNames[i], LabScript.FirstApiId + i);
        }
        lua_pushinteger(L, seed);
        lua_pushnumber(L, budget.PatternCostLimit);
        lua_pushinteger(L, budget.MemoryBytes);
        if (lua_pcallk(L, 4, 2, 0, IntPtr.Zero, IntPtr.Zero) != LUA_OK) {
            return false;
        }
        // The console helper goes to the registry, out of the script's reach.
        PushString(L, LabScript.ShowKey);
        lua_pushvalue(L, 1);
        lua_rawset(L, LUA_REGISTRYINDEX);

        // The prelude gets the hidden functions; the event function it returns goes to the registry too.
        if (prelude != null) {
            byte[] source = System.Text.Encoding.UTF8.GetBytes(prelude);
            if (Load(source, LabSandbox.ChunkName) != LUA_OK) {
                return false;
            }
            lua_pushvalue(L, 2);
            if (lua_pcallk(L, 1, 1, 0, IntPtr.Zero, IntPtr.Zero) != LUA_OK) {
                return false;
            }
            PushString(L, LabScript.EventKey);
            lua_pushvalue(L, -2);
            lua_rawset(L, LUA_REGISTRYINDEX);
        }
        lua_settop(L, 0);

        lua_sethook(L, (IntPtr) (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>) &Hook, LUA_MASKCOUNT, Period);
        return true;
    }

    private bool Open(IntPtr opener, string? global) {
        lua_pushcclosure(L, opener, 0);
        if (lua_pcallk(L, 0, 1, 0, IntPtr.Zero, IntPtr.Zero) != LUA_OK) {
            return false;
        }
        if (global != null) {
            lua_rawgeti(L, LUA_REGISTRYINDEX, LUA_RIDX_GLOBALS);
            PushString(L, global);
            lua_pushvalue(L, -3);
            lua_rawset(L, -3);
        }
        lua_settop(L, 0);
        return true;
    }

    private void PushFunction(string name, int id) {
        PushString(L, name);
        lua_pushinteger(L, id);
        lua_pushcclosure(L, (IntPtr) (delegate* unmanaged[Cdecl]<IntPtr, int>) &Trampoline, 1);
        lua_rawset(L, -3);
    }

    /// <summary>Compiles text source as a function on the stack, or an error message.</summary>
    public int Load(ReadOnlySpan<byte> source, string chunkName) {
        Span<byte> name = stackalloc byte[chunkName.Length + 1];
        System.Text.Encoding.ASCII.GetBytes(chunkName, name);
        name[^1] = 0;
        ReadOnlySpan<byte> mode = "t\0"u8;
        fixed (byte* s = source)
        fixed (byte* n = name)
        fixed (byte* m = mode) {
            // A zero-length span has no address; Lua only needs a valid pointer.
            byte empty = 0;
            return luaL_loadbufferx(L, s == null ? &empty : s, (nuint) source.Length, n, m);
        }
    }

    public void BeginRun(long instructions, long deadline, bool stallGate) {
        StallGate = stallGate;
        Used = 0;
        Limit = instructions;
        Deadline = deadline;
        HostTicks = 0;
        HostWorkTicks = 0;
        ErrorLine = 0;
        refused = false;
    }

    /// <summary>Runs the function below nargs arguments, with the message handler at index msgh.</summary>
    public int Call(int nargs, int msgh) {
        Limited = true;
        int status = lua_pcallk(L, nargs, 0, msgh, IntPtr.Zero, IntPtr.Zero);
        Limited = false;
        return status;
    }

    public void PushMessageHandler() {
        lua_pushcclosure(L, (IntPtr) (delegate* unmanaged[Cdecl]<IntPtr, int>) &MessageHandler, 0);
    }

    public void Trip(LabStop stop) {
        if (!Tripped) {
            Tripped = true;
            Stop = stop;
        }
    }

    // The script line of the innermost "=lab" frame, or 0.
    private int FindLine(IntPtr L) {
        fixed (byte* what = InfoWhat) {
            for (int level = 0; level < 256; level++) {
                if (lua_getstack(L, level, debug) == 0) {
                    return 0;
                }
                lua_getinfo(L, what, debug);
                byte* source = *(byte**) ((byte*) debug + DebugSourceOffset);
                if (source != null && IsScriptSource(source)) {
                    int line = *(int*) ((byte*) debug + DebugCurrentLineOffset);
                    if (line > 0) {
                        return line;
                    }
                }
            }
        }
        return 0;
    }

    private static bool IsScriptSource(byte* s) {
        ReadOnlySpan<byte> want = ScriptSource;
        for (int i = 0; i < want.Length; i++) {
            if (s[i] != want[i]) {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static LabState? From(IntPtr L) {
        IntPtr ud;
        lua_getallocf(L, &ud);
        return ud == IntPtr.Zero ? null : GCHandle.FromIntPtr(ud).Target as LabState;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static IntPtr Alloc(IntPtr ud, IntPtr ptr, nuint osize, nuint nsize) {
        try {
            var state = (LabState) GCHandle.FromIntPtr(ud).Target!;
            // With no block, osize is a type tag, not a size.
            nuint old = ptr == IntPtr.Zero ? 0 : osize;
            if (nsize == 0) {
                if (ptr != IntPtr.Zero) {
                    NativeMemory.Free((void*) ptr);
                    state.Bytes -= (long) old;
                }
                return IntPtr.Zero;
            }
            if (state.Limited && nsize > old
                && (state.Stop == LabStop.Memory || state.Bytes - (long) old + (long) nsize > state.Cap)) {
                // Lua retries a refused request once after a full collection; a second refusal with no
                // growth in between means the script really holds the cap. A request over the whole cap
                // cannot succeed (and the string buffer of string.rep/concat/format raises a plain error
                // on its first refusal, with no retry).
                if (state.refused || nsize > (nuint) state.Cap) {
                    state.Trip(LabStop.Memory);
                }
                state.refused = true;
                return IntPtr.Zero;
            }
            void* block = NativeMemory.Realloc((void*) ptr, nsize);
            state.Bytes += (long) nsize - (long) old;
            if (state.Bytes > state.PeakBytes) {
                state.PeakBytes = state.Bytes;
            }
            if (nsize > old) {
                state.refused = false;
            }
            return (IntPtr) block;
        } catch {
            return IntPtr.Zero;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Hook(IntPtr L, IntPtr ar) {
        try {
            LabState? state = From(L);
            if (state == null) {
                return;
            }
            if (!state.Tripped) {
                state.Used += state.Period;
                if (state.Used > state.Limit) {
                    state.Trip(LabStop.Instructions);
                } else if (state.PastDeadline()) {
                    state.Trip(LabStop.WallTime);
                } else {
                    return;
                }
            }
            if (state.StopLine == 0) {
                state.StopLine = state.FindLine(L);
            }
            lua_sethook(L, LuaError, LUA_MASKCOUNT, 1);
        } catch {
            // Nothing may escape into Lua.
        }
    }

    // Message handler of the host's pcall: notes the script line, returns the error value unchanged.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MessageHandler(IntPtr L) {
        try {
            LabState? state = From(L);
            if (state is { ErrorLine: 0 }) {
                state.ErrorLine = state.FindLine(L);
            }
        } catch {
            // Nothing may escape into Lua.
        }
        return 1;
    }

    // Host functions: upvalue 1 is the function id. Returns (true, result) or (false, message).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Trampoline(IntPtr L) {
        try {
            if (lua_checkstack(L, 4) == 0) {
                return 0;
            }
            LabState? state = From(L);
            if (state == null) {
                return 0;
            }
            int id = (int) lua_tointegerx(L, UpvalueIndex(1), null);
            bool limited = state.Limited;
            state.Limited = false;
            try {
                if (id == LabScript.ChargeId) {
                    state.Charge(L);
                    lua_pushboolean(L, state.Tripped ? 0 : 1);
                    return 1;
                }
                if (state.Tripped) {
                    lua_pushboolean(L, 0);
                    PushString(L, "script stopped");
                    return 2;
                }
                long start = Stopwatch.GetTimestamp();
                LabCallResult result;
                state.HostCallWork = false;
                try {
                    result = state.Owner.Invoke(id, L);
                } finally {
                    long spent = Stopwatch.GetTimestamp() - start;
                    state.HostTicks += spent;
                    if (state.HostCallWork) {
                        state.HostWorkTicks += spent;
                    }
                }
                // The hook looks only every Period instructions and a host call is one instruction: without this
                // look a loop of heavy host calls ran a hundred of them between two looks.
                state.CheckAfterHost(L);
                lua_pushboolean(L, result.Ok ? 1 : 0);
                PushValue(L, result.Value);
                return 2;
            } finally {
                state.Limited = limited;
            }
        } catch {
            lua_pushboolean(L, 0);
            PushString(L, "internal error");
            return 2;
        }
    }

    // __charge(units): adds units (one hook period when absent) to the instruction count, then checks the
    // budget and the deadline like the hook does. Library wrappers call it before or after C work that
    // grows with its input or output, so that work cannot run unchecked between two hook calls.
    private void Charge(IntPtr L) {
        if (!Tripped) {
            long units = Period;
            if (lua_type(L, 1) == LUA_TNUMBER) {
                double d = lua_tonumberx(L, 1, null);
                units = d >= MaxCharge ? MaxCharge : d > 0 ? (long) d : 0;
            }
            Used = Used > long.MaxValue - units ? long.MaxValue : Used + units;
            if (Used > Limit) {
                Trip(LabStop.Instructions);
            } else if (PastDeadline()) {
                Trip(LabStop.WallTime);
            }
        }
        if (Tripped && StopLine == 0) {
            StopLine = FindLine(L);
        }
    }

    private const long MaxCharge = 1L << 48;

    /// <summary>
    /// The run is past its deadline (the hook's and __charge's check). Time past the deadline before two hook
    /// periods of work is a stall (a slow host call, a GC pause, the thread preempted), not the script's work: a
    /// handler call (StallGate) is not stopped for it; a Play or console line is, without a hit (CheckStopped).
    /// </summary>
    public bool PastDeadline() => (!StallGate || Used >= 2L * Period) && Stopwatch.GetTimestamp() > Deadline;

    // After a host function: the deadline, once the script has run two hook periods, in every run. Before that,
    // time past the deadline is a stall (one slow host call, a GC pause): a handler call is not stopped for it, a
    // Play or console line is stopped by the hook or the end-of-run check without a hit (CheckStopped). A stop
    // raises at the script's next instruction, as from the hook.
    private void CheckAfterHost(IntPtr L) {
        if (Tripped || Used < 2L * Period || Stopwatch.GetTimestamp() <= Deadline) {
            return;
        }
        Trip(LabStop.WallTime);
        if (StopLine == 0) {
            StopLine = FindLine(L);
        }
        lua_sethook(L, LuaError, LUA_MASKCOUNT, 1);
    }

    public static void PushValue(IntPtr L, object? value) {
        switch (value) {
            case null:
                lua_pushnil(L);
                break;
            case bool b:
                lua_pushboolean(L, b ? 1 : 0);
                break;
            case int i:
                lua_pushinteger(L, i);
                break;
            case long l:
                lua_pushinteger(L, l);
                break;
            case float f:
                lua_pushnumber(L, f);
                break;
            case double d:
                lua_pushnumber(L, d);
                break;
            case string s:
                PushString(L, s);
                break;
            default:
                throw new ArgumentException($"a {value.GetType().Name} cannot be passed to a lab script");
        }
    }

    public void Dispose() {
        if (L != IntPtr.Zero) {
            Limited = false;
            lua_close(L);
            L = IntPtr.Zero;
        }
        if (handle.IsAllocated) {
            handle.Free();
        }
        if (debug != IntPtr.Zero) {
            NativeMemory.Free((void*) debug);
            debug = IntPtr.Zero;
        }
    }
}

internal readonly record struct LabCallResult(bool Ok, object? Value);
