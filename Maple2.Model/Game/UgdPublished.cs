namespace Maple2.Model.Game;

// A published design lab project (UgdPublishRules): the snapshot other players browse and play. One entry per account
// and source project; publishing it again makes a new version (Version one more) whose ratings start from none. A
// listed entry (GameStorage BrowseUgdPublished) carries no payload: Project is null.
public class UgdPublished {
    public long Id { get; init; }
    public long AccountId { get; init; }
    // The account's project it was published from (that project may since be changed or deleted; the snapshot stays).
    public long ProjectId { get; init; }
    // The publishing character's name when it was published.
    public string AuthorName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public int Version { get; init; }
    public int CubeCount { get; init; }
    public int ScriptBytes { get; init; }
    // The ratings (1-5) of this version: how many and their sum.
    public int RatingCount { get; init; }
    public int RatingSum { get; init; }
    // The characters (of other accounts) that cleared this version.
    public int Clears { get; init; }
    public bool Hidden { get; init; }
    public DateTime PublishTime { get; init; }
    public DateTime CreationTime { get; init; }

    // The asking character's part (browse only): whether it cleared this version and its score (0: not rated).
    public bool Cleared { get; init; }
    public byte MyScore { get; init; }

    // Play only: the snapshot as a project of its author's account (Id 0: it is no project of the player's).
    public UgdProject? Project { get; init; }

    // The average score times 100 (0 with no ratings).
    public int Average100 => RatingCount == 0 ? 0 : (int) Math.Round(RatingSum * 100.0 / RatingCount);
}

// One page of a browse: the entries and how many match in all.
public record UgdBrowsePage(IList<UgdPublished> Entries, int Total, int Page);
