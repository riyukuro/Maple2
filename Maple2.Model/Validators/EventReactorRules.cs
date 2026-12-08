using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// The reactor game event (GameEventReactor, client commonfiles/gameevent.cpp:5441-5518, ReactorContext::Read
// commonfiles/gameeventcontext.cpp:1602-1613). CanCreateReactor -> CheckReactorGameEvent (reactor.cpp:559-582)
// requires an active ReactorContext matching the reactor row's gameEventId, listing the current field id, and
// with the character's daily reward count (user value 0x76d / 1901) below its daily limit.
public static class EventReactorRules {
    public const int DefaultDailyCount = 3;
    public const int MaxDailyCount = 1000;
    public const int DefaultMinutes = 30;
    public const int MaxMinutes = 1440;
    public const int MaxFields = 64;

    // Validates that eventId is positive and named by at least one row of the loaded ReactorTable
    // (ReactorRules.SendsEvent only sends Reactor events that a reactor row names, because the client holds one
    // ReactorContext in CGameRule::m_be0 and a later event replaces an earlier one).
    public static bool ValidateEventId(int eventId, ReactorTable table, out string message) {
        if (eventId <= 0) {
            message = "Event id must be positive.";
            return false;
        }
        int[] valid = table.Entries.Values
            .Select(entry => entry.GameEventId)
            .Where(id => id > 0)
            .Distinct()
            .Order()
            .ToArray();
        if (!valid.Contains(eventId)) {
            message = valid.Length == 0
                ? $"No reactor row names game event {eventId} (reactor table has no event rows)."
                : $"No reactor row names game event {eventId} (valid: {string.Join(", ", valid)}).";
            return false;
        }
        message = string.Empty;
        return true;
    }

    // Parses comma- and/or space-separated positive field ids (deduplicated in input order). When no tokens are
    // given, falls back to fallbackFieldId (the caller's current field).
    public static int[]? ParseFields(IReadOnlyList<string> args, int fallbackFieldId, out string message) {
        if (args.Count == 0) {
            if (fallbackFieldId > 0) {
                message = string.Empty;
                return [fallbackFieldId];
            }
            message = "At least one positive field id is required.";
            return null;
        }

        var result = new List<int>();
        var seen = new HashSet<int>();
        foreach (string arg in args) {
            foreach (string part in arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                if (!int.TryParse(part, out int fieldId) || fieldId <= 0) {
                    message = $"Invalid field id '{part}'. Field ids must be positive integers.";
                    return null;
                }
                if (seen.Add(fieldId)) {
                    if (result.Count >= MaxFields) {
                        message = $"At most {MaxFields} field ids are allowed.";
                        return null;
                    }
                    result.Add(fieldId);
                }
            }
        }

        if (result.Count == 0) {
            message = "At least one positive field id is required.";
            return null;
        }
        message = string.Empty;
        return result.ToArray();
    }

    // Builds an active channel-local Reactor game event window starting at now for minutes, with partTime cleared.
    public static GameEventMetadata Window(int eventId, int[] fieldIds, int dailyCount, DateTime now, int minutes) =>
        new(eventId, GameEventType.reactor, now, now.AddMinutes(minutes), TimeSpan.Zero, TimeSpan.Zero, [],
            new Reactor(fieldIds, dailyCount), string.Join(",", fieldIds), dailyCount.ToString(), string.Empty, string.Empty);
}
