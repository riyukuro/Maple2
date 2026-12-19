using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Maple2.Model.Enum;
using Maple2.Server.Game.Commands;

namespace Maple2.Server.Tests.Game.Commands;

// Builds docs/commands.md from the command objects themselves: every public non-abstract GameCommand in the Game
// assembly (the set the server registers) is constructed with null services, then its System.CommandLine tree is
// walked. Nothing here parses source, so a renamed option or a changed permission shows up in the next run.
public static class CommandDoc {
    private static readonly string[] PermissionOrder = ["None", "Alert", "StringBoard", "EventManagement", "Ban", "SpawnItem", "SpawnNpc", "Debug", "Quest", "Warp", "Find", "PlayerCommands", "GameMaster", "Admin"];

    public static GameCommand[] Construct() {
        var list = new List<GameCommand>();
        foreach (Type type in typeof(CommandRouter).Assembly.GetTypes()) {
            if (!type.IsPublic || type.IsAbstract || !typeof(GameCommand).IsAssignableFrom(type)) continue;

            // The router builds each command with its session and storages; a null for each is enough to read the tree
            // because a constructor only stores them and wires the handlers.
            ConstructorInfo ctor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
            object?[] args = ctor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
            try {
                list.Add((GameCommand) ctor.Invoke(args));
            } catch (TargetInvocationException ex) {
                throw new InvalidOperationException($"{type.Name} cannot be built with null services: {ex.InnerException?.Message}", ex.InnerException);
            }
        }
        return list.ToArray();
    }

    public static string Generate() {
        GameCommand[] all = Construct().OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
        // The client's own GM command lines (ClientGmCommands.cs) are their own section.
        GameCommand[] client = all.Where(IsClientGm).ToArray();
        GameCommand[] chat = all.Except(client).ToArray();

        var slugs = new SlugSet();
        slugs.Add("Chat commands");
        slugs.Add("Contents");
        var body = new StringBuilder();
        var toc = new StringBuilder("## Contents\n\n");

        AppendGroups(chat, "Commands by permission", toc, body, slugs, false);
        AppendGroups(client, "Client GM command lines", toc, body, slugs, true);

        var sb = new StringBuilder();
        sb.Append("# Chat commands\n\n");
        sb.Append(toc);
        sb.Append(body);
        return sb.ToString().Replace("\r\n", "\n");
    }

    // ClientGmCommands.cs holds the client's own GM command lines. Its types are listed by name so the split is explicit;
    // a test fails when the file declares a class that is not listed.
    private static readonly string[] ClientGmNames = ["MoveFieldCommand", "AddFieldCommand", "ClearInvenCommand", "ToggleInvisibleFromNpcCommand", "ToggleDeathPowerCommand", "PetEvolutionPointCommand", "ManufacturingMasteryCommand", "RecallUserCommand"];

    // The commands every account has (no permission) still check who may use them where it matters. The notes are
    // written from each command's handler; a test fails for a command without a permission that has no note here.
    public static readonly Dictionary<string, string> WhoCanUse = new() {
        ["designlab"] = "Every account has the command. The server setting `DESIGN_LAB` decides who the lab takes: `gm` (the default) GameMaster accounts, `all` any character of level 10 or above, `off` nobody. A lab opens only from an ordinary field, not from a dungeon, a home, a PvP match or an instance.",
        ["hostalarm"] = "Only the owner of a home, inside that home. Anywhere else it does nothing.",
        ["hostball"] = "Only the owner of a home, inside that home. Anywhere else it does nothing.",
        ["hostgravity"] = "Only the owner of a home, inside that home. Anywhere else it does nothing.",
        ["roll"] = "Any player, but only inside a home: everyone in the map sees the roll. Elsewhere it does nothing (rolling outside homes is switched off in the code).",
        ["survey"] = "Only the owner of a home, inside that home. Anywhere else it does nothing.",
    };

    public static bool IsClientGm(GameCommand command) => ClientGmNames.Contains(command.GetType().Name);

    private static void AppendGroups(GameCommand[] commands, string title, StringBuilder toc, StringBuilder body, SlugSet slugs, bool isClient) {
        if (commands.Length == 0) return;

        body.Append($"\n## {title}\n");
        if (isClient) body.Append("\nThe client's own GM tools (the map window, the item window, hotkeys and debug buttons) send these lines. Each needs the permission named in its section below.\n");
        toc.Append($"- [{title}](#{slugs.Add(title)})\n");

        foreach (IGrouping<AdminPermissions, GameCommand> group in commands.GroupBy(c => c.RequiredPermission).OrderBy(g => OrderOf(g.Key))) {
            string heading = $"{(isClient ? "Client GM lines" : "Permission")}: {PermissionName(group.Key)}";
            toc.Append($"  - [{PermissionName(group.Key)}](#{slugs.Add(heading)}): ");
            body.Append($"\n### {heading}\n\n{PermissionNote(group.Key)}\n");
            var names = new List<string>();
            foreach (GameCommand command in group.OrderBy(c => c.Name, StringComparer.Ordinal)) {
                // The heading of the command itself comes next in the body, so its anchor is the next one added.
                string slug = AppendCommand(command, $"/{command.Name}", 4, command, body, slugs);
                names.Add($"[`/{command.Name}`](#{slug})");
            }
            toc.Append(string.Join(", ", names)).Append('\n');
        }
    }

    private static int OrderOf(AdminPermissions p) {
        int i = Array.IndexOf(PermissionOrder, p.ToString());
        return i >= 0 ? i : PermissionOrder.Length + (int) p;
    }

    public static string PermissionName(AdminPermissions p) => p.ToString();

    private static string PermissionNote(AdminPermissions p) {
        if (p == AdminPermissions.None) return "No permission needed: every player can use these.";
        if (p == AdminPermissions.Admin) return "Needs the `Admin` permission (every flag).";
        if (p == AdminPermissions.GameMaster) return $"Needs the `GameMaster` permission ({string.Join(", ", Enum.GetValues<AdminPermissions>().Where(f => f != AdminPermissions.GameMaster && f != AdminPermissions.Admin && f != AdminPermissions.None && AdminPermissions.GameMaster.HasFlag(f)).OrderBy(f => (int) f).Select(f => $"`{f}`"))} together).";
        return $"Needs the `{p}` permission.";
    }

    private static string AppendCommand(Command command, string path, int level, GameCommand root, StringBuilder sb, SlugSet slugs) {
        string heading = new string('#', Math.Min(level, 6)) + $" `{path}`";
        string slug = slugs.Add(path);
        sb.Append($"\n{heading}\n\n");
        if (!string.IsNullOrEmpty(command.Description)) {
            sb.Append(Escape(command.Description!)).Append("\n\n");
        }
        if (command == root && root.RequiredPermission == AdminPermissions.None && WhoCanUse.TryGetValue(command.Name, out string? who)) {
            sb.Append("Who can use it: ").Append(who).Append("\n\n");
        }
        // A hidden command works the same; the in-game /commands list leaves it out.
        if (command.IsHidden) {
            sb.Append("Not shown in the in-game `/commands` list.\n\n");
        }

        string[] aliases = command.Aliases.Where(a => a != command.Name).OrderBy(a => a, StringComparer.Ordinal).ToArray();
        if (aliases.Length > 0) {
            sb.Append($"Aliases: {string.Join(", ", aliases.Select(a => $"`{(command == root ? "/" : string.Empty)}{a}`"))}\n\n");
        }

        Command[] subs = command.Subcommands.Where(s => !s.IsHidden).OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
        Argument[] args = command.Arguments.Where(a => !a.IsHidden).ToArray();
        Option[] options = command.Options.Where(o => !o.IsHidden).ToArray();

        sb.Append("Usage: `").Append(Usage(command, path, args, options, subs.Length > 0)).Append("`\n");

        if (args.Length > 0) {
            sb.Append("\n| Argument | Type | Required | Description |\n| --- | --- | --- | --- |\n");
            foreach (Argument a in args) {
                string required = a.Arity.MinimumNumberOfValues > 0 && !a.HasDefaultValue ? "yes" : "no";
                string def = a.HasDefaultValue ? DefaultText(a.GetDefaultValue()) : string.Empty;
                string desc = Cell(a.Description);
                if (def.Length > 0) desc += (desc.Length > 0 && !".!?:".Contains(desc[^1]) ? "." : string.Empty) + $" Default: `{def}`.";
                sb.Append($"| `{a.Name}` | {TypeName(a.ValueType)}{Many(a)} | {required} | {desc.Trim()} |\n");
            }
        }

        if (options.Length > 0) {
            sb.Append("\n| Option | Type | Default | Description |\n| --- | --- | --- | --- |\n");
            foreach (Option o in options) {
                string names = string.Join(", ", o.Aliases.OrderBy(a => a.StartsWith("--") ? 0 : 1).ThenBy(a => a, StringComparer.Ordinal).Select(a => $"`{a}`"));
                string def = ArgumentOf(o) is { HasDefaultValue: true } oa ? DefaultText(oa.GetDefaultValue()) : string.Empty;
                string type = o.ValueType == typeof(bool) ? "flag" : TypeName(o.ValueType);
                sb.Append($"| {names} | {type} | {(def.Length > 0 ? $"`{def}`" : string.Empty)} | {OptionText(o)} |\n");
            }
        }

        foreach (Command sub in subs) {
            AppendCommand(sub, $"{path} {sub.Name}", level + 1, root, sb, slugs);
        }
        return slug;
    }

    private static string Usage(Command command, string path, Argument[] args, Option[] options, bool hasSubs) {
        var sb = new StringBuilder(path);
        if (hasSubs) sb.Append(command.Handler != null ? " [command]" : " <command>");
        foreach (Argument a in args) {
            bool required = a.Arity.MinimumNumberOfValues > 0 && !a.HasDefaultValue;
            string name = a.Name + (a.Arity.MaximumNumberOfValues > 1 ? "..." : string.Empty);
            sb.Append(required ? $" <{name}>" : $" [{name}]");
        }
        if (options.Length > 0) sb.Append(" [options]");
        return sb.ToString();
    }

    // An option's value argument is internal in this System.CommandLine; its default lives there.
    private static Argument? ArgumentOf(Option option) =>
        typeof(Option).GetProperty("Argument", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(option) as Argument;

    private static string Many(Argument a) => a.Arity.MaximumNumberOfValues > 1 ? " (one or more)" : string.Empty;

    private static string TypeName(Type type) {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsEnum) return $"`{t.Name}`";
        if (t.IsArray) return $"{TypeName(t.GetElementType()!)} list";
        return t.Name switch {
            "Int32" => "int", "Int64" => "long", "Int16" => "short", "Byte" => "byte", "Single" => "float", "Double" => "double",
            "String" => "text", "Boolean" => "true/false", "UInt32" => "uint", "UInt64" => "ulong", "UInt16" => "ushort",
            _ => t.Name,
        };
    }

    private static string DefaultText(object? value) => value switch {
        null => string.Empty,
        Array => string.Empty,
        string s => s,
        bool b => b ? "true" : string.Empty, // a flag that is off by default shows no default
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    // Description, then the notes the table adds; the dash-less note is its own sentence.
    private static string OptionText(Option o) {
        string text = Cell(o.Description).TrimEnd();
        if (o.IsRequired) text += " (required)";
        if (!o.Aliases.Any(a => a.StartsWith('-'))) {
            if (text.Length > 0 && !text.EndsWith('.') && !text.EndsWith('!') && !text.EndsWith('?')) text += ".";
            text += " Typed without dashes.";
        }
        return text.TrimStart();
    }

    // A description may hold line breaks and a flag list; a table cell keeps it on one line.
    private static string Cell(string? text) {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string t = Regex.Replace(Html(text).Replace("\r", string.Empty).Trim(), @"\s*\n\s*", "<br>");
        return t.Replace("|", "\\|");
    }

    private static string Escape(string text) => Html(text).Replace("\r", string.Empty).Replace("\n", "  \n");

    // Descriptions mention <value> placeholders; GitHub would drop them as unknown tags.
    private static string Html(string text) => text.Replace("<", "&lt;").Replace(">", "&gt;");

    // GitHub's heading anchors: lower case, spaces to hyphens, everything but letters, digits, hyphens and underscores dropped,
    // a repeat gets -1, -2 ...
    public sealed class SlugSet {
        private readonly Dictionary<string, int> seen = new();
        public readonly List<string> All = new();

        public string Add(string heading) {
            string slug = Regex.Replace(heading.Trim().ToLowerInvariant().Replace(' ', '-'), @"[^\p{L}\p{N}\-_]", string.Empty);
            string result = slug;
            if (seen.TryGetValue(slug, out int n)) {
                result = $"{slug}-{n}";
                seen[slug] = n + 1;
            } else {
                seen[slug] = 1;
            }
            All.Add(result);
            return result;
        }
    }
}
