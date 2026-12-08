using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// The item box event (GameEventItemBox). Its dialog (client uiitemeventopenboxdialog.cpp:164) builds today as
// year * 10000 + month * 100 + day from the server's time and opens only while the day the box was last taken
// (user value 1400) is before it.
public static class EventItemBoxRules {
    public const int DefaultId = 620004;
    public const int DefaultMinutes = 30;
    public const int MaxMinutes = 1440;

    // Structural fields of the four KR ItemBox rows of table/Server/KR/GameEvent.xml (620001-620004, all ended in
    // 2017-09 with partTime="19:00:00-19:17:00", fieldID="02000064", boxItemID="20301063", banner
    // "./Data/Resource/Image/Event/Bobby_Event.png"). Display text is taken from loaded GameEventTable or ItemMetadata.
    public readonly record struct RowSpec(int FieldId, int BoxItemId, string BannerPath);

    private static readonly RowSpec KrSpec = new(2000064, 20301063, "./Data/Resource/Image/Event/Bobby_Event.png");

    public static IReadOnlyDictionary<int, RowSpec> KrRows { get; } = new Dictionary<int, RowSpec> {
        [620001] = KrSpec,
        [620002] = KrSpec,
        [620003] = KrSpec,
        [620004] = KrSpec,
    };

    public static int Day(DateTime time) => time.Year * 10000 + time.Month * 100 + time.Day;
    public static bool CanOpen(int lastDay, int today) => lastDay < today;

    // Picks one of the KR ItemBox rows (0 = DefaultId, 620004), returning null with the valid ids when unknown.
    public static (int Id, RowSpec Spec)? Pick(int id, out string message) {
        int pickedId = id == 0 ? DefaultId : id;
        if (KrRows.TryGetValue(pickedId, out RowSpec spec)) {
            message = string.Empty;
            return (pickedId, spec);
        }
        message = $"No KR ItemBox row {id} (valid: {string.Join(", ", KrRows.Keys.Order())}).";
        return null;
    }

    // Builds the ItemBox payload from an already-loaded GameEventTable row when present, else from the loaded box
    // item's name (falling back to "ItemBox <id>" if unnamed). UIItemEventOpenBoxDialog passes title/desc through
    // CServerStringGroup::GetString, which returns non-$key$ strings verbatim.
    public static ItemBox Build(int id, RowSpec spec, ItemBox? tableBox, string? itemName) {
        if (tableBox != null) {
            return tableBox;
        }
        string title = string.IsNullOrWhiteSpace(itemName) ? $"ItemBox {id}" : itemName;
        return new ItemBox(spec.FieldId, spec.BoxItemId, title, title, spec.BannerPath);
    }

    // Builds an active ItemBox window starting at now for minutes, with partTime cleared so it runs at any hour.
    public static GameEventMetadata Window(int id, ItemBox box, DateTime now, int minutes) =>
        new(id, GameEventType.ItemBox, now, now.AddMinutes(minutes), TimeSpan.Zero, TimeSpan.Zero, [], box,
            string.Empty, string.Empty, string.Empty, string.Empty);
}
