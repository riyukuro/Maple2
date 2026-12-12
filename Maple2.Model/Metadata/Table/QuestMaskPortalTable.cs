namespace Maple2.Model.Metadata;

// table/questmaskportal.xml as CQuestMaskTable::LoadFile reads it (commonfiles/questmasktable.cpp:317, the same loader
// as the npc table): per field, per portal id, the portal's table mask, which CheckPortal (questmasktable.cpp:294)
// tries after the portal's own mask. A field listed twice is one field; a key listed twice in a field keeps its last
// mask (SetAt). The masks are read as the npc table's are (QuestMaskNpcTable.Mask).
public record QuestMaskPortalTable(IReadOnlyDictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>> Fields) : Table {
    // A data set without the file (no rows): no portal has a table mask.
    public static readonly QuestMaskPortalTable Empty = new(new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>());

    // The table mask of a portal of a field, null for none (GetPortalMask, questmasktable.cpp:209).
    public QuestMaskNpcTable.Mask? Find(int fieldId, int portalId) {
        return Fields.TryGetValue(fieldId, out IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>? keys) && keys.TryGetValue(portalId, out QuestMaskNpcTable.Mask? mask)
            ? mask : null;
    }
}
