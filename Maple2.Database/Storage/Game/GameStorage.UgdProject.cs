using Microsoft.EntityFrameworkCore;
using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Maple2.Model.Validators;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        // An account's design lab projects, oldest first, without their cubes and scripts (the counts say what they hold).
        public IList<UgdProject> ListUgdProjects(long accountId) {
            return Context.UgdProject
                .Where(project => project.AccountId == accountId)
                .OrderBy(project => project.Id)
                .Select(project => new UgdProject {
                    Id = project.Id,
                    AccountId = project.AccountId,
                    Name = project.Name,
                    CubeCount = project.CubeCount,
                    ScriptBytes = project.ScriptBytes,
                    Version = project.Version,
                    CreationTime = project.CreationTime,
                    LastModified = project.LastModified,
                })
                .ToList();
        }

        // The whole project, or null when the account keeps none with that id.
        public UgdProject? GetUgdProject(long accountId, long id) {
            return FindUgdProject(accountId, id)?.ToProject();
        }

        // id 0: a new project (name needed, refused past MaxProjects, counting UgdSlotsUsed); otherwise the account's
        // project id takes the cubes and the script, and its name when one is given. Null with the reason when refused.
        public UgdProject? SaveUgdProject(long accountId, long id, string? name, string script, IReadOnlyCollection<UgdCube> cubes,
                                          out UgdProjectRules.Error error) {
            error = UgdProjectRules.Check(script, cubes);
            if (error != UgdProjectRules.Error.None) return null;
            string? trimmed = UgdProjectRules.Name(name);
            if (trimmed == null && (id == 0 || !string.IsNullOrWhiteSpace(name))) {
                error = UgdProjectRules.Error.Name;
                return null;
            }

            DateTime now = DateTime.UtcNow;
            Model.UgdProject? model;
            if (id == 0) {
                // A live published entry whose project was deleted still takes a slot (UgdPublishRules).
                if (UgdSlotsUsed(accountId) >= UgdProjectRules.MaxProjects) {
                    error = UgdProjectRules.Error.Full;
                    return null;
                }
                model = new Model.UgdProject {
                    AccountId = accountId,
                    Name = trimmed!,
                    Script = script,
                    Cubes = [],
                    CreationTime = now,
                };
                Context.UgdProject.Add(model);
            } else {
                model = FindUgdProject(accountId, id);
                if (model == null) {
                    error = UgdProjectRules.Error.NotFound;
                    return null;
                }
                if (trimmed != null) model.Name = trimmed;
            }
            model.Script = script;
            model.Cubes = UgdProjectRules.Encode(cubes);
            model.CubeCount = cubes.Count;
            model.ScriptBytes = UgdProjectRules.ScriptBytes(script);
            model.Version++;
            model.LastModified = now;
            if (!Context.TrySaveChanges()) {
                error = UgdProjectRules.Error.Failed;
                return null;
            }
            return model.ToProject();
        }

        public UgdProjectRules.Error RenameUgdProject(long accountId, long id, string? name) {
            string? trimmed = UgdProjectRules.Name(name);
            if (trimmed == null) return UgdProjectRules.Error.Name;
            Model.UgdProject? model = FindUgdProject(accountId, id);
            if (model == null) return UgdProjectRules.Error.NotFound;
            model.Name = trimmed;
            model.LastModified = DateTime.UtcNow;
            return Context.TrySaveChanges() ? UgdProjectRules.Error.None : UgdProjectRules.Error.Failed;
        }

        public UgdProjectRules.Error DeleteUgdProject(long accountId, long id) {
            Model.UgdProject? model = FindUgdProject(accountId, id);
            if (model == null) return UgdProjectRules.Error.NotFound;
            Context.UgdProject.Remove(model);
            return Context.TrySaveChanges() ? UgdProjectRules.Error.None : UgdProjectRules.Error.Failed;
        }

        // Another account's project is not found: the account id is part of every lookup. Tracked (the context reads
        // untracked by default), so a save, rename or delete of it is written, also in the request that added it.
        private Model.UgdProject? FindUgdProject(long accountId, long id) {
            return Context.UgdProject.AsTracking().FirstOrDefault(project => project.Id == id && project.AccountId == accountId);
        }
    }
}
