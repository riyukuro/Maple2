using Maple2.Database.Extensions;
using Maple2.Database.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HomeLayout = Maple2.Model.Game.HomeLayout;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        // The layout's row and its cubes in the given order; null when nothing was stored. The cubes go in one INSERT
        // where that is possible (InsertRows): the save sends one for each of a full home's cubes, and the home's field
        // waits for them.
        public HomeLayout? SaveHomeLayout(HomeLayout layout) {
            Model.HomeLayout homeLayout = layout;
            if (CanInsertTogether(homeLayout.Cubes)) {
                return SaveTogether(homeLayout) ? ToHomeLayout(homeLayout) : null;
            }

            Context.HomeLayout.Add(homeLayout);
            foreach (HomeLayoutCube cubes in homeLayout.Cubes) {
                Context.UgcCubeLayout.Add(cubes);
            }
            bool success = Context.TrySaveChanges();

            return success ? ToHomeLayout(homeLayout) : null;
        }

        private bool SaveTogether(Model.HomeLayout homeLayout) {
            // What the save would have stored with the rows.
            if (!Context.TrySaveChanges()) {
                return false;
            }
            List<HomeLayoutCube> cubes = homeLayout.Cubes;
            homeLayout.Cubes = [];
            try {
                return AllOrNothing(() => {
                    Context.HomeLayout.Add(homeLayout);
                    if (!Context.TrySaveChanges()) {
                        return false;
                    }
                    foreach (HomeLayoutCube cube in cubes) {
                        cube.HomeLayoutId = homeLayout.Uid;
                    }
                    return InsertRows(homeLayout.Uid, nameof(HomeLayoutCube.HomeLayoutId), cubes);
                });
            } catch (Exception e) {
                Logger.LogError(e, "Failed to store a layout of {Count} cubes", cubes.Count);
                return false;
            } finally {
                // Out of the change tracker before it has its cubes again: the context's next save has nothing to do here.
                Context.Entry(homeLayout).State = EntityState.Detached;
                homeLayout.Cubes = cubes;
            }
        }

        // The row's cubes go with it. A layout whose row is not there (any more) counts as removed.
        public bool RemoveHomeLayout(long layoutUid) {
            Model.HomeLayout? model = Context.HomeLayout.Find(layoutUid);
            if (model == null) {
                return true;
            }

            Context.HomeLayout.Remove(model);
            return Context.TrySaveChanges();
        }

        public HomeLayout? GetHomeLayout(long layoutUid) {
            HomeLayout? layout = Context.HomeLayout
                .Where(homeLayout => homeLayout.Uid == layoutUid)
                .Include(homeLayout => homeLayout.Cubes)
                .Select(ToHomeLayout)
                .FirstOrDefault();

            return layout;
        }
    }
}
