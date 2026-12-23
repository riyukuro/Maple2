namespace Maple2.Server.Game.Model.Widget;

// The scene movies the field's triggers started, by movie id: how often, and how many answers of each character were
// taken. The client sends one answer for each start: the id it was started with (UICutSceneMovie::Exit). Kept by the
// field, not by the SceneMovie widget: the scripts of several maps create a new widget between two movies.
public sealed class MovieStarts {
    private sealed class Movie {
        public int Starts;
        public readonly Dictionary<long, int> Answers = new();
    }

    private readonly object mutex = new();
    private readonly Dictionary<int, Movie> movies = new();

    // Started, or started again: every player may answer it once more. The answer to the start before it may still be
    // on its way and does not take the place of the answer to this one.
    public void Start(int movieId) {
        lock (mutex) {
            if (!movies.TryGetValue(movieId, out Movie? movie)) {
                movies[movieId] = movie = new Movie();
            }
            movie.Starts++;
        }
    }

    // Takes the character's answer; false when the movie was not started or the character has answered every start.
    public bool TryAnswer(int movieId, long characterId) {
        lock (mutex) {
            if (!movies.TryGetValue(movieId, out Movie? movie)) {
                return false;
            }
            int answers = movie.Answers.GetValueOrDefault(characterId);
            if (answers >= movie.Starts) {
                return false;
            }
            movie.Answers[characterId] = answers + 1;
            return true;
        }
    }
}
