using System.Text.RegularExpressions;

namespace Maple2.Lab;

/// <summary>
/// A host function callable from a lab script. Arguments arrive as null, bool, long, double, string or
/// <see cref="LabOpaque"/> (any other Lua value). The result may be null, bool, int, long, double or string.
/// Throw <see cref="LabScriptException"/> to raise a script error with that text; any other exception
/// raises "name: internal error".
/// </summary>
public delegate object? LabFunction(IReadOnlyList<object?> args);

/// <summary>A script error raised by a host function.</summary>
public sealed class LabScriptException(string message) : Exception(message);

/// <summary>A Lua value with no host form (table, function, coroutine); only its type name is kept.</summary>
public sealed record LabOpaque(string TypeName);

/// <summary>
/// The host functions a script sees as globals, the hidden ones only the prelude sees, and the prelude.
/// Register before Play. Functions lists both; a hidden one's name starts with "__".
/// </summary>
public sealed partial class LabApi {
    // Names the sandbox owns; host functions may not replace them.
    private static readonly HashSet<string> Reserved = [
        "assert", "error", "getmetatable", "ipairs", "next", "pairs", "pcall", "rawequal", "rawget", "rawlen",
        "rawset", "select", "setmetatable", "tonumber", "tostring", "type", "xpcall", "collectgarbage",
        "_G", "_VERSION", "string", "table", "math", "coroutine", "utf8", "log", "print",
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if", "in",
        "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while",
    ];

    private readonly List<(string Name, LabFunction Function)> functions = [];

    public IReadOnlyList<(string Name, LabFunction Function)> Functions => functions;

    public void Register(string name, LabFunction function) {
        Add(name, name, function);
    }

    /// <summary>
    /// Registers a function the script cannot see: only the <see cref="Prelude"/> gets it, as hidden[name],
    /// called raw (it returns true, result or false, message and never raises).
    /// </summary>
    public void RegisterHidden(string name, LabFunction function) {
        Add(name, HiddenPrefix + name, function);
    }

    /// <summary>
    /// Lua source run once in every new state, after the sandbox and before the script. It gets the hidden
    /// functions as its one argument (a table) and may set globals that build on them. It may return an
    /// event function, which <see cref="LabScript.CallEvent"/> calls. Its errors raised at level 2 point at
    /// the script line, like the sandbox wrappers'.
    /// </summary>
    public string? Prelude { get; set; }

    internal const string HiddenPrefix = "__";

    private void Add(string name, string key, LabFunction function) {
        ArgumentNullException.ThrowIfNull(function);
        if (!Identifier().IsMatch(name) || Reserved.Contains(name) || name.StartsWith("__", StringComparison.Ordinal)) {
            throw new ArgumentException($"'{name}' is not a usable lab function name", nameof(name));
        }
        if (functions.Exists(f => f.Name == key)) {
            throw new ArgumentException($"'{name}' is already registered", nameof(name));
        }
        functions.Add((key, function));
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex Identifier();
}
