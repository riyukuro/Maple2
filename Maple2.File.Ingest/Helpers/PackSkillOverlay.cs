using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// Lays a change over a row of the database: what the change leaves alone keeps the row's own value, whatever file that came
// from. stock and changed are the same part of the skill built the same way from the game's file and from the changed one.
public static class PackSkillOverlay {
    private static readonly ConcurrentDictionary<Type, (MethodInfo Clone, PropertyInfo[] Values)?> Records = new();

    public static T Lay<T>(T row, T stock, T changed) => (T) Lay((object?) row, stock, changed)!;

    private static object? Lay(object? row, object? stock, object? changed) {
        if (Same(stock, changed)) {
            return row;
        }
        if (row == null || stock == null || changed == null) {
            return changed;
        }
        if (row is Dictionary<BasicAttribute, long> values) {
            var laid = new Dictionary<BasicAttribute, long>(values);
            var before = (Dictionary<BasicAttribute, long>) stock;
            var after = (Dictionary<BasicAttribute, long>) changed;
            foreach (BasicAttribute attribute in before.Keys.Union(after.Keys)) {
                if (!after.TryGetValue(attribute, out long value)) {
                    laid.Remove(attribute);
                } else if (!before.TryGetValue(attribute, out long old) || old != value) {
                    laid[attribute] = value;
                }
            }
            return laid;
        }
        if (row is Array rows) {
            return LayRows(rows, (Array) stock, (Array) changed);
        }
        if (Record(row.GetType()) is not { } record || stock.GetType() != row.GetType() || changed.GetType() != row.GetType()) {
            return changed;
        }
        object result = record.Clone.Invoke(row, null)!;
        foreach (PropertyInfo value in record.Values) {
            value.SetValue(result, Lay(value.GetValue(row), value.GetValue(stock), value.GetValue(changed)));
        }
        return result;
    }

    // The rows pair by place where the database has as many as the game's file. An unchanged one that only stands at another
    // place now takes its own row along.
    private static Array LayRows(Array rows, Array stock, Array changed) {
        if (rows.Length != stock.Length) {
            // The mapper paired them with the changed file already, or the row has the other file's list: the client's goes first.
            return rows.Length == changed.Length ? rows : changed;
        }
        var result = Array.CreateInstance(rows.GetType().GetElementType()!, changed.Length);
        var used = new bool[stock.Length];
        var from = new int[changed.Length];
        for (int i = 0; i < changed.Length; i++) {
            from[i] = i < stock.Length && Same(stock.GetValue(i), changed.GetValue(i)) ? i : -1;
            if (from[i] >= 0) {
                used[i] = true;
            }
        }
        for (int i = 0; i < changed.Length; i++) {
            for (int k = 0; from[i] < 0 && k < stock.Length; k++) {
                if (!used[k] && Same(stock.GetValue(k), changed.GetValue(i))) {
                    from[i] = k;
                    used[k] = true;
                }
            }
        }
        for (int i = 0; i < changed.Length; i++) {
            object? laid = from[i] >= 0 ? rows.GetValue(from[i])
                : i < stock.Length && !used[i] ? Lay(rows.GetValue(i), stock.GetValue(i), changed.GetValue(i))
                : changed.GetValue(i);
            result.SetValue(laid, i);
        }
        return result;
    }

    public static bool Same(object? a, object? b) {
        if (ReferenceEquals(a, b)) {
            return true;
        }
        if (a == null || b == null || a.GetType() != b.GetType()) {
            return false;
        }
        if (a is string) {
            return a.Equals(b);
        }
        if (a is IDictionary first) {
            var second = (IDictionary) b;
            return first.Count == second.Count && first.Keys.Cast<object>().All(key => second.Contains(key) && Same(first[key], second[key]));
        }
        if (a is IEnumerable left) {
            object?[] ours = left.Cast<object?>().ToArray(), theirs = ((IEnumerable) b).Cast<object?>().ToArray();
            return ours.Length == theirs.Length && ours.Zip(theirs).All(pair => Same(pair.First, pair.Second));
        }
        return Record(a.GetType()) is { } record ? record.Values.All(value => Same(value.GetValue(a), value.GetValue(b))) : a.Equals(b);
    }

    private static (MethodInfo Clone, PropertyInfo[] Values)? Record(Type type) => Records.GetOrAdd(type, static type =>
        type.IsClass && type.GetMethod("<Clone>$") is { } clone
            ? (clone, type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Where(value => value.CanWrite && value.GetIndexParameters().Length == 0).ToArray())
            : null);
}
