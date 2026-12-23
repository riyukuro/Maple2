namespace Maple2.Server.Game.Model.Widget;

// The scene movies the field's triggers started, by movie id, with the characters whose answer was taken. The client
// sends one answer for each start: the id it was started with (UICutSceneMovie::Exit). Kept by the field, not by the
// SceneMovie widget: the scripts of several maps create a new widget between two movies.
public sealed class MovieStarts {
    private readonly object mutex = new();
    private readonly Dictionary<int, HashSet<long>> answered = new();

    // Started, or started again: every player may answer it once more.
    public void Start(int movieId) {
        lock (mutex) {
            answered[movieId] = [];
        }
    }

    // Takes the character's answer; false when the movie was not started or the character has answered this start.
    public bool TryAnswer(int movieId, long characterId) {
        lock (mutex) {
            return answered.TryGetValue(movieId, out HashSet<long>? characters) && characters.Add(characterId);
        }
    }
}
