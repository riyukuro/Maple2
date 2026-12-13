using System.Reflection;
using System.Runtime.InteropServices;

namespace Maple2.Lab;

// The Lua 5.4 C API, called directly. KeraLua's managed Lua class is not used: it raises managed
// exceptions out of native callbacks, keeps a GCHandle in the state's extra space with a finalizer,
// and does not keep callback delegates alive. Here every callback is an UnmanagedCallersOnly function
// pointer and no Lua error is ever raised while a managed frame is on the native stack (see LabState).
internal static unsafe class LuaNative {
    private const string Lib = "lua54";

    public const int LUA_OK = 0;
    public const int LUA_ERRMEM = 4;

    public const int LUA_TNIL = 0;
    public const int LUA_TBOOLEAN = 1;
    public const int LUA_TNUMBER = 3;
    public const int LUA_TSTRING = 4;
    public const int LUA_TFUNCTION = 6;

    public const int LUA_MASKCOUNT = 1 << 3;

    // LUAI_MAXSTACK is 1,000,000 in the stock build.
    public const int LUA_REGISTRYINDEX = -1000000 - 1000;
    public const int LUA_RIDX_GLOBALS = 2;

    public static int UpvalueIndex(int i) => LUA_REGISTRYINDEX - i;

    // lua_Debug on 64-bit targets: source at 32, currentline at 48, 136 bytes in all.
    public const int DebugSize = 256;
    public const int DebugSourceOffset = 32;
    public const int DebugCurrentLineOffset = 48;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr lua_newstate(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, nuint, nuint, IntPtr> f, IntPtr ud);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_close(IntPtr L);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr lua_getallocf(IntPtr L, IntPtr* ud);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_sethook(IntPtr L, IntPtr f, int mask, int count);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_getstack(IntPtr L, int level, IntPtr ar);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_getinfo(IntPtr L, byte* what, IntPtr ar);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_pcallk(IntPtr L, int nargs, int nresults, int msgh, IntPtr ctx, IntPtr k);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int luaL_loadbufferx(IntPtr L, byte* buff, nuint size, byte* name, byte* mode);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_gettop(IntPtr L);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_settop(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_checkstack(IntPtr L, int n);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_pushvalue(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_pushnil(IntPtr L);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_pushinteger(IntPtr L, long n);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_pushnumber(IntPtr L, double n);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_pushboolean(IntPtr L, int b);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr lua_pushlstring(IntPtr L, byte* s, nuint len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_pushcclosure(IntPtr L, IntPtr fn, int n);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_createtable(IntPtr L, int narr, int nrec);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_type(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_isinteger(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_toboolean(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern long lua_tointegerx(IntPtr L, int idx, int* isnum);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern double lua_tonumberx(IntPtr L, int idx, int* isnum);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* lua_tolstring(IntPtr L, int idx, nuint* len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_rawget(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lua_rawset(IntPtr L, int idx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_rawgeti(IntPtr L, int idx, long n);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lua_getmetatable(IntPtr L, int idx);

    // Exports used as raw function pointers (hooks and lua_CFunctions), not called from managed code.
    public static readonly IntPtr LuaError;
    public static readonly IntPtr OpenBase;
    public static readonly IntPtr OpenString;
    public static readonly IntPtr OpenTable;
    public static readonly IntPtr OpenMath;
    public static readonly IntPtr OpenCoroutine;
    public static readonly IntPtr OpenUtf8;

    static LuaNative() {
        IntPtr lib = NativeLibrary.Load(Lib, typeof(LuaNative).Assembly, null);
        LuaError = NativeLibrary.GetExport(lib, "lua_error");
        OpenBase = NativeLibrary.GetExport(lib, "luaopen_base");
        OpenString = NativeLibrary.GetExport(lib, "luaopen_string");
        OpenTable = NativeLibrary.GetExport(lib, "luaopen_table");
        OpenMath = NativeLibrary.GetExport(lib, "luaopen_math");
        OpenCoroutine = NativeLibrary.GetExport(lib, "luaopen_coroutine");
        OpenUtf8 = NativeLibrary.GetExport(lib, "luaopen_utf8");
    }

    public static void PushString(IntPtr L, string s) {
        int max = System.Text.Encoding.UTF8.GetMaxByteCount(s.Length);
        if (max <= 512) {
            byte* buf = stackalloc byte[max];
            int n = System.Text.Encoding.UTF8.GetBytes(s, new Span<byte>(buf, max));
            lua_pushlstring(L, buf, (nuint) n);
            return;
        }
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(s);
        fixed (byte* p = bytes) {
            lua_pushlstring(L, p, (nuint) bytes.Length);
        }
    }

    // Reads a string value without conversion: numbers and other types return null.
    public static string? ReadString(IntPtr L, int idx, int maxBytes) {
        if (lua_type(L, idx) != LUA_TSTRING) {
            return null;
        }
        nuint len;
        byte* p = lua_tolstring(L, idx, &len);
        if (p == null) {
            return null;
        }
        int n = len > (nuint) maxBytes ? maxBytes : (int) len;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }
}
