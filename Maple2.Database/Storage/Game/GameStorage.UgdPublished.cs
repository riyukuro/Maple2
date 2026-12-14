using Microsoft.EntityFrameworkCore;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;

namespace Maple2.Database.Storage;

// Published design lab projects (UgdPublishRules). Every time is the caller's (the room's wall clock in UTC).
public partial class GameStorage {
    public partial class Request {
        // The account's project projectId as a new version of its entry (the first publish makes the entry). The
        // description is checked here (UgdPublishRules.Description); the caller checks the words. Null with the reason
        // when refused: no such project, or another publish of the account under PublishGap ago.
        public UgdPublished? PublishUgdProject(long accountId, long projectId, string authorName, string? description, DateTime now,
                                               out UgdPublishRules.Error error) {
            string? text = UgdPublishRules.Description(description);
            if (text == null) {
                error = UgdPublishRules.Error.Description;
                return null;
            }
            Model.UgdProject? project = FindUgdProject(accountId, projectId);
            if (project == null) {
                error = UgdPublishRules.Error.NotFound;
                return null;
            }
            DateTime? last = Context.UgdPublished.Where(entry => entry.AccountId == accountId)
                .Max(entry => (DateTime?) entry.PublishTime);
            if (UgdPublishRules.TooOften(last, now)) {
                error = UgdPublishRules.Error.TooOften;
                return null;
            }

            Model.UgdPublished? model = Context.UgdPublished.AsTracking()
                .FirstOrDefault(entry => entry.AccountId == accountId && entry.ProjectId == projectId);
            if (model == null) {
                // One entry a project: it takes the project's slot (SaveUgdProject counts the entries of deleted ones).
                model = new Model.UgdPublished {
                    AccountId = accountId,
                    ProjectId = projectId,
                    AuthorName = authorName,
                    Name = project.Name,
                    Description = text,
                    Script = string.Empty,
                    Cubes = [],
                    CreationTime = now,
                };
                Context.UgdPublished.Add(model);
            } else {
                // The last version's clears and ratings go with it.
                Context.UgdRating.RemoveRange(Context.UgdRating.AsTracking().Where(rating => rating.PublishedId == model.Id));
            }
            model.AuthorName = authorName;
            model.Name = project.Name;
            model.Description = text;
            model.Script = project.Script;
            model.Cubes = project.Cubes;
            model.CubeCount = project.CubeCount;
            model.ScriptBytes = project.ScriptBytes;
            model.Version++;
            model.RatingCount = 0;
            model.RatingSum = 0;
            model.Clears = 0;
            model.Withdrawn = false;
            model.PublishTime = now;
            if (!Context.TrySaveChanges()) {
                error = UgdPublishRules.Error.Failed;
                return null;
            }
            error = UgdPublishRules.Error.None;
            return Listed(model, false, 0);
        }

        // The account's projects plus its live entries whose project is gone: the slots UgdProjectRules.MaxProjects caps.
        public int UgdSlotsUsed(long accountId) {
            int projects = Context.UgdProject.Count(project => project.AccountId == accountId);
            int orphans = Context.UgdPublished.Count(entry => entry.AccountId == accountId && !entry.Withdrawn
                && !Context.UgdProject.Any(project => project.AccountId == accountId && project.Id == entry.ProjectId));
            return projects + orphans;
        }

        // One page of the live entries: never a withdrawn one, never a hidden one but in the account's own (Mine).
        // Friends: the entries of the accounts of characterId's buddies. search: part of the name (UgdPublishRules.Search
        // gives it lower-case). Each entry says whether characterId cleared its version and the score it gave.
        public UgdBrowsePage BrowseUgdPublished(long accountId, long characterId, UgdPublishRules.Sort sort, int page, string search) {
            IQueryable<Model.UgdPublished> query = Context.UgdPublished.Where(entry => !entry.Withdrawn);
            switch (sort) {
                case UgdPublishRules.Sort.Mine:
                    query = query.Where(entry => entry.AccountId == accountId);
                    break;
                case UgdPublishRules.Sort.Friends: {
                    List<long> friends = Context.Buddy
                        .Where(buddy => buddy.OwnerId == characterId && buddy.Type == BuddyType.Default)
                        .Join(Context.Character, buddy => buddy.BuddyId, character => character.Id, (_, character) => character.AccountId)
                        .Where(friend => friend != accountId)
                        .Distinct()
                        .ToList();
                    query = query.Where(entry => !entry.Hidden && friends.Contains(entry.AccountId));
                    break;
                }
                default:
                    query = query.Where(entry => !entry.Hidden);
                    break;
            }
            if (search.Length > 0) {
                query = query.Where(entry => entry.Name.ToLower().Contains(search));
            }

            int total = query.Count();
            int last = Math.Max(0, (total - 1) / UgdPublishRules.PageSize);
            page = Math.Clamp(page, 0, last);
            IOrderedQueryable<Model.UgdPublished> ordered = sort == UgdPublishRules.Sort.TopRated
                ? query.OrderByDescending(entry => (entry.RatingSum + UgdPublishRules.PriorCount * UgdPublishRules.PriorScore)
                        / (double) (entry.RatingCount + UgdPublishRules.PriorCount))
                    .ThenByDescending(entry => entry.RatingCount)
                    .ThenByDescending(entry => entry.Id)
                : query.OrderByDescending(entry => entry.PublishTime).ThenByDescending(entry => entry.Id);
            var rows = ordered
                .Skip(page * UgdPublishRules.PageSize)
                .Take(UgdPublishRules.PageSize)
                .Select(entry => new {
                    entry.Id, entry.AccountId, entry.ProjectId, entry.AuthorName, entry.Name, entry.Description, entry.Version,
                    entry.CubeCount, entry.ScriptBytes, entry.RatingCount, entry.RatingSum, entry.Clears, entry.Hidden,
                    entry.PublishTime, entry.CreationTime,
                })
                .ToList();
            List<long> ids = rows.Select(row => row.Id).ToList();
            var mine = Context.UgdRating
                .Where(rating => rating.CharacterId == characterId && ids.Contains(rating.PublishedId))
                .Select(rating => new { rating.PublishedId, rating.Version, rating.Score })
                .ToList();

            var entries = new List<UgdPublished>(rows.Count);
            foreach (var row in rows) {
                var rated = mine.FirstOrDefault(rating => rating.PublishedId == row.Id && rating.Version == row.Version);
                entries.Add(new UgdPublished {
                    Id = row.Id,
                    AccountId = row.AccountId,
                    ProjectId = row.ProjectId,
                    AuthorName = row.AuthorName,
                    Name = row.Name,
                    Description = row.Description,
                    Version = row.Version,
                    CubeCount = row.CubeCount,
                    ScriptBytes = row.ScriptBytes,
                    RatingCount = row.RatingCount,
                    RatingSum = row.RatingSum,
                    Clears = row.Clears,
                    Hidden = row.Hidden,
                    PublishTime = row.PublishTime,
                    CreationTime = row.CreationTime,
                    Cleared = rated != null,
                    MyScore = rated?.Score ?? 0,
                });
            }
            return new UgdBrowsePage(entries, total, page);
        }

        // A live entry with its snapshot (Project: a project of the author's account, Id 0), or null when there is
        // none or it was withdrawn. Hidden entries are given too: the caller decides who may play them.
        public UgdPublished? GetUgdPublished(long id) {
            Model.UgdPublished? model = Context.UgdPublished.FirstOrDefault(entry => entry.Id == id && !entry.Withdrawn);
            if (model == null) return null;
            UgdPublished listed = Listed(model, false, 0);
            return new UgdPublished {
                Id = listed.Id, AccountId = listed.AccountId, ProjectId = listed.ProjectId, AuthorName = listed.AuthorName,
                Name = listed.Name, Description = listed.Description, Version = listed.Version, CubeCount = listed.CubeCount,
                ScriptBytes = listed.ScriptBytes, RatingCount = listed.RatingCount, RatingSum = listed.RatingSum,
                Clears = listed.Clears, Hidden = listed.Hidden, PublishTime = listed.PublishTime, CreationTime = listed.CreationTime,
                Project = new UgdProject {
                    Id = 0,
                    AccountId = model.AccountId,
                    Name = model.Name,
                    Script = model.Script,
                    Cubes = UgdProjectRules.Decode(model.Cubes) ?? [],
                    CubeCount = model.CubeCount,
                    ScriptBytes = model.ScriptBytes,
                    Version = model.Version,
                    CreationTime = model.CreationTime,
                    LastModified = model.PublishTime,
                },
            };
        }

        // A character of another account cleared version of entry id: its clear row (what lets it rate) and the
        // entry's clear count, once per character and version. false: nothing written (no such live version, the
        // author's own account, or already cleared).
        public bool RecordUgdClear(long id, int version, long characterId, long accountId, DateTime now) {
            Model.UgdPublished? model = Context.UgdPublished.AsTracking()
                .FirstOrDefault(entry => entry.Id == id && !entry.Withdrawn && entry.Version == version);
            if (model == null || model.AccountId == accountId) return false;
            if (Context.UgdRating.Any(rating => rating.PublishedId == id && rating.Version == version && rating.CharacterId == characterId)) {
                return false;
            }
            Context.UgdRating.Add(new Model.UgdRating {
                PublishedId = id,
                Version = version,
                CharacterId = characterId,
                AccountId = accountId,
                ClearTime = now,
            });
            model.Clears = Context.UgdRating.Count(rating => rating.PublishedId == id && rating.Version == version) + 1;
            return Context.TrySaveChanges();
        }

        // characterId's score for the current version of entry id: once, only after its clear of that version, and
        // never by the author's account (accountId). The entry's count and sum are counted again from the rows, so a
        // lost update between channels heals.
        public UgdPublishRules.Error RateUgdPublished(long id, long accountId, long characterId, byte score, DateTime now, out UgdPublished? rated) {
            rated = null;
            if (!UgdPublishRules.ValidScore(score)) return UgdPublishRules.Error.Score;
            Model.UgdPublished? model = Context.UgdPublished.AsTracking().FirstOrDefault(entry => entry.Id == id && !entry.Withdrawn);
            if (model == null) return UgdPublishRules.Error.NotFound;
            if (model.AccountId == accountId) return UgdPublishRules.Error.OwnEntry;
            Model.UgdRating? rating = Context.UgdRating.AsTracking()
                .FirstOrDefault(row => row.PublishedId == id && row.Version == model.Version && row.CharacterId == characterId);
            if (rating == null) return UgdPublishRules.Error.NotCleared;
            if (rating.Score != 0) return UgdPublishRules.Error.AlreadyRated;

            var others = Context.UgdRating
                .Where(row => row.PublishedId == id && row.Version == model.Version && row.Score > 0 && row.CharacterId != characterId)
                .Select(row => (int) row.Score)
                .ToList();
            rating.Score = score;
            rating.RateTime = now;
            model.RatingCount = others.Count + 1;
            model.RatingSum = others.Sum() + score;
            if (!Context.TrySaveChanges()) return UgdPublishRules.Error.Failed;
            rated = Listed(model, true, score);
            return UgdPublishRules.Error.None;
        }

        // accountId's report of entry id (once an account, never its own). hidden: this report hid the entry (it
        // brought the unreviewed reports to UgdPublishRules.HideReports); false when it was hidden already.
        public UgdPublishRules.Error ReportUgdPublished(long id, long accountId, long characterId, byte reason, DateTime now, out bool hidden) {
            hidden = false;
            if (!UgdPublishRules.ValidReason(reason)) return UgdPublishRules.Error.Reason;
            Model.UgdPublished? model = Context.UgdPublished.AsTracking().FirstOrDefault(entry => entry.Id == id && !entry.Withdrawn);
            if (model == null) return UgdPublishRules.Error.NotFound;
            if (model.AccountId == accountId) return UgdPublishRules.Error.OwnEntry;
            if (Context.UgdReport.Any(report => report.PublishedId == id && report.AccountId == accountId)) {
                return UgdPublishRules.Error.AlreadyReported;
            }
            bool wasHidden = model.Hidden;
            Context.UgdReport.Add(new Model.UgdReport {
                PublishedId = id,
                AccountId = accountId,
                CharacterId = characterId,
                Reason = reason,
                Time = now,
            });
            int open = Context.UgdReport.Count(report => report.PublishedId == id && !report.Reviewed) + 1;
            if (open >= UgdPublishRules.HideReports) {
                model.Hidden = true;
            }
            if (!Context.TrySaveChanges()) return UgdPublishRules.Error.Failed;
            hidden = !wasHidden && model.Hidden;
            return UgdPublishRules.Error.None;
        }

        // A GM's hide or unhide of entry id (withdrawn ones too). An unhide marks the entry's reports reviewed, so they
        // no longer count toward hiding it again.
        public UgdPublishRules.Error HideUgdPublished(long id, bool hide) {
            Model.UgdPublished? model = Context.UgdPublished.AsTracking().FirstOrDefault(entry => entry.Id == id);
            if (model == null) return UgdPublishRules.Error.NotFound;
            model.Hidden = hide;
            if (!hide) {
                foreach (Model.UgdReport report in Context.UgdReport.AsTracking().Where(report => report.PublishedId == id && !report.Reviewed)) {
                    report.Reviewed = true;
                }
            }
            return Context.TrySaveChanges() ? UgdPublishRules.Error.None : UgdPublishRules.Error.Failed;
        }

        // The author takes its entry down: listed nowhere, its payload dropped; the row stays (its publish time, reports
        // and hidden flag). A hidden entry is not withdrawn (a withdraw and republish would clear its reports).
        public UgdPublishRules.Error WithdrawUgdPublished(long accountId, long id) {
            Model.UgdPublished? model = Context.UgdPublished.AsTracking()
                .FirstOrDefault(entry => entry.Id == id && entry.AccountId == accountId && !entry.Withdrawn);
            if (model == null) return UgdPublishRules.Error.NotFound;
            if (model.Hidden) return UgdPublishRules.Error.Hidden;
            model.Withdrawn = true;
            model.Script = string.Empty;
            model.Cubes = [];
            return Context.TrySaveChanges() ? UgdPublishRules.Error.None : UgdPublishRules.Error.Failed;
        }

        private static UgdPublished Listed(Model.UgdPublished model, bool cleared, byte score) => new() {
            Id = model.Id,
            AccountId = model.AccountId,
            ProjectId = model.ProjectId,
            AuthorName = model.AuthorName,
            Name = model.Name,
            Description = model.Description,
            Version = model.Version,
            CubeCount = model.CubeCount,
            ScriptBytes = model.ScriptBytes,
            RatingCount = model.RatingCount,
            RatingSum = model.RatingSum,
            Clears = model.Clears,
            Hidden = model.Hidden,
            PublishTime = model.PublishTime,
            CreationTime = model.CreationTime,
            Cleared = cleared,
            MyScore = score,
        };
    }
}
