using Maple2.Model.Game;

namespace Maple2.Model.Validators;

// Published design lab projects (UgdPublished): publishing, browsing, rating and reports.
//
// Chosen here:
// - A description is 0-200 characters after trimming, without control characters (one line, as the name).
// - An account publishes at most once every 10 minutes. Each publish stores a full snapshot (up to a 64 KB script and
//   4000 cubes, the D4 limits) and starts the version's ratings over, so a tighter pace would let one account churn
//   storage and the "newest" list, and a looser one would hold back the honest fix of a broken version. The time is
//   kept with the entry (also after a withdraw), so a restart or another channel does not reset it.
// - Published entries count toward the account's project cap (UgdProjectRules.MaxProjects): one entry per source
//   project, and a live entry whose project was deleted still takes its slot until it is withdrawn. Only the latest
//   version keeps its payload, so an account stores at most twice its project cap.
// - An entry is hidden once 3 different accounts report it (reports a GM reviewed by unhiding do not count). One
//   account cannot hide another's work alone, and a handful of players can take down an offensive entry before a GM
//   sees it; a GM unhides a wrongly hidden one. An author cannot report its own entry, nor withdraw a hidden one (a
//   withdraw and republish would clear the reports), and a republish keeps an entry hidden.
// - A score is 1-5, given once per character per version and only after that character cleared that version.
// - Top rated orders by a weighted average (sum + 3 x 5) / (count + 5): five ratings of 3 are counted in, so one 5
//   does not outrank many 4s.
// - A browse page holds 10 entries; a search matches a part of the name, case not counted, up to 30 characters.
public static class UgdPublishRules {
    public const int MaxDescriptionLength = 200;
    public static readonly TimeSpan PublishGap = TimeSpan.FromMinutes(10);
    public const int HideReports = 3;
    public const int PageSize = 10;
    public const int MaxSearchLength = UgdProjectRules.MaxNameLength;
    public const byte MinScore = 1, MaxScore = 5;
    public const int PriorCount = 5, PriorScore = 3;

    // A count with its noun for the chat lines: "1 rating", "6 ratings".
    public static string Counted(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    public enum Sort : byte {
        Newest = 0,
        TopRated = 1,
        // Entries of the asking character's buddies' accounts.
        Friends = 2,
        // The asking account's own entries, hidden ones included.
        Mine = 3,
    }

    // A request's sort byte: an unknown one is Newest.
    public static Sort SortOf(byte sort) => System.Enum.IsDefined((Sort) sort) ? (Sort) sort : Sort.Newest;

    public enum Reason : byte {
        Offensive = 1,
        Copied = 2,
        Broken = 3,
        Spam = 4,
        Other = 5,
    }

    public enum Error {
        None,
        NotFound,
        Failed,
        // Another publish of the account came less than PublishGap ago.
        TooOften,
        // The description is too long or holds a control character.
        Description,
        // No clear of this version by this character.
        NotCleared,
        AlreadyRated,
        Score,
        // The author's own entry (rate or report).
        OwnEntry,
        AlreadyReported,
        Reason,
        // Hidden by reports or a GM.
        Hidden,
    }

    public static string Message(Error error) => error switch {
        Error.NotFound => "There is no such published project.",
        Error.Failed => "The published project could not be saved.",
        Error.TooOften => $"You can publish once every {(int) PublishGap.TotalMinutes} minutes.",
        Error.Description => $"A description is at most {MaxDescriptionLength} characters on one line.",
        Error.NotCleared => "Clear this version of the project first.",
        Error.AlreadyRated => "You already rated this version.",
        Error.Score => $"A rating is {MinScore}-{MaxScore}.",
        Error.OwnEntry => "That is your own project.",
        Error.AlreadyReported => "You already reported this project.",
        Error.Reason => "Give a report reason of 1-5.",
        Error.Hidden => "This published project is hidden.",
        _ => string.Empty,
    };

    // The trimmed description (empty allowed), or null when it is refused.
    public static string? Description(string? description) {
        string trimmed = description?.Trim() ?? string.Empty;
        if (trimmed.Length > MaxDescriptionLength || trimmed.Any(char.IsControl)) {
            return null;
        }
        return trimmed;
    }

    // The trimmed lower-case search text (empty: every name), or null when it is too long.
    public static string? Search(string? search) {
        string trimmed = search?.Trim() ?? string.Empty;
        return trimmed.Length > MaxSearchLength ? null : trimmed.ToLowerInvariant();
    }

    public static bool ValidScore(byte score) => score is >= MinScore and <= MaxScore;
    public static bool ValidReason(byte reason) => reason is >= (byte) Reason.Offensive and <= (byte) Reason.Other;

    // When the account may publish again: PublishGap after its last publish.
    public static bool TooOften(DateTime? lastPublish, DateTime now) => lastPublish != null && now - lastPublish.Value < PublishGap;
}
