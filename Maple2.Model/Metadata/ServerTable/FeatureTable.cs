namespace Maple2.Model.Metadata;

/// <summary>
/// The client features that are on for the ingested locale and server type (name -> feature.xml level), as the
/// client turns them on (FeatureLevels): the operator's feature.xml decides both the ingested rows and these. A rule
/// of the server that depends on a feature reads it here instead of fixing it in code.
/// </summary>
public record FeatureTable(IReadOnlyDictionary<string, int> Enabled) : ServerTable {
    /// <summary>
    /// The client's IsFeatureEnabledByName: a name the table lacks is off. The client's map is keyed without case
    /// (CFeatureManager m_nameLevels, CStringElementTraitsI; commonfiles/featuremanager.h:112), so "event" finds
    /// "Event". The stored table's dictionary compares exactly, so a miss looks again in a copy keyed without case,
    /// built once per table.
    /// </summary>
    public bool IsOn(string name) => Enabled.ContainsKey(name) || Folded.GetValue(Enabled, Fold).ContainsKey(name);

    // The copies keyed without case, one per Enabled dictionary. Kept outside the record, so its equality, a `with`
    // copy (which gets the copy of its own Enabled) and the stored json stay as they were. A dictionary that already
    // compares without case is its own copy.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyDictionary<string, int>, IReadOnlyDictionary<string, int>> Folded = new();

    private static IReadOnlyDictionary<string, int> Fold(IReadOnlyDictionary<string, int> enabled) {
        if (enabled is Dictionary<string, int> { Comparer: var comparer } && comparer.Equals(StringComparer.OrdinalIgnoreCase)) {
            return enabled;
        }
        var folded = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, int level) in enabled) {
            folded.TryAdd(name, level);
        }
        return folded;
    }
}
