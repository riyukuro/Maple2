using System.Text.Json.Nodes;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Model.ServerWindows;

// An event board (SERVER_WINDOWS): the time left today, and a row per goal with its progress, its reward and the button
// that takes it. The first window made with ServerWindow, and the one to copy from.
public sealed class EventBoardWindow(EventBoardManager boards, EventBoard board) : ServerWindow {
    private const string Goals = "goals";
    private const string Claim = "claim";

    public override string Entry => board.Id;

    public override JsonObject Describe(ServerWindowViewer viewer) {
        (long left, IReadOnlyList<(BoardGoal Goal, long Count, bool Taken)> goals) = boards.Day(board);
        var parts = new JsonArray();
        if (viewer.Parts.Contains("countdown")) {
            parts.Add(new JsonObject { ["part"] = "countdown", ["id"] = "end", ["text"] = Text("newGoals", viewer), ["seconds"] = left });
        }
        var rows = new JsonArray();
        foreach ((BoardGoal goal, long count, bool taken) in goals) {
            rows.Add(Row(goal, count, taken, viewer));
        }
        parts.Add(new JsonObject { ["part"] = "list", ["id"] = Goals, ["empty"] = Text("empty", viewer), ["rows"] = rows });
        return new JsonObject { ["title"] = board.Title.In(viewer.Language), ["parts"] = parts };
    }

    private JsonObject Row(BoardGoal goal, long count, bool taken, ServerWindowViewer viewer) {
        bool done = count >= goal.Condition.Value;
        var button = new JsonObject { ["id"] = Claim, ["text"] = Text("claim", viewer) };
        if (taken || !done) {
            button["on"] = false;
            button["why"] = Text(taken ? "claimed" : "notDone", viewer);
        }
        var items = new JsonArray();
        foreach (BoardReward reward in goal.Reward) {
            var item = new JsonObject { ["item"] = reward.ItemId, ["count"] = reward.Count };
            if (reward.Rank > 0) {
                item["rank"] = reward.Rank;
            }
            items.Add(item);
        }
        var row = new JsonObject {
            ["id"] = goal.Id,
            ["picture"] = goal.Picture?.DeepClone() ?? new JsonObject { ["sign"] = done ? "done" : "quest" },
            ["title"] = goal.Title.In(viewer.Language),
            ["value"] = count,
            ["of"] = goal.Condition.Value,
            ["items"] = items,
            ["button"] = button,
        };
        if (goal.Text != null) {
            row["text"] = goal.Text.In(viewer.Language);
        }
        return row;
    }

    public override ServerWindowReply Press(ServerWindowPress press, ServerWindowViewer viewer) {
        if (press.Part != Goals || press.Button != Claim) {
            return ServerWindowReply.Refused;
        }
        return boards.Claim(board, press.Row) switch {
            EventBoardManager.Claimed.ToBag => new ServerWindowReply(true, Text("toBag", viewer)),
            EventBoardManager.Claimed.ToMail => new ServerWindowReply(true, Text("toMail", viewer)),
            _ => ServerWindowReply.Refused,
        };
    }

    private JsonNode Text(string name, ServerWindowViewer viewer) => board.Text(name).In(viewer.Language);
}
