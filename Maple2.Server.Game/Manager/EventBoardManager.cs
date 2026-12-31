using System.Collections.Immutable;
using System.Globalization;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Game.Manager;

// One character's day on the event boards (SERVER_WINDOWS): how far each goal is and which rewards were taken. Both last
// until the next local midnight and are kept in two event user values of no event that no client is sent
// (GameEventManager.ServerOnly). Only a session whose client draws the windows has one, so nothing is counted for others.
public sealed class EventBoardManager {
    public enum Claimed { Refused, ToBag, ToMail }

    private const char Between = ',';

    private readonly GameSession session;
    private readonly ImmutableArray<(string Name, BoardGoal Goal)> goals;
    private readonly HashSet<ConditionType> types;
    // The field's threads count and claim; held for the state below only, never while a claim is stored.
    private readonly object gate = new();
    private readonly Dictionary<string, long> counts = [];
    private readonly HashSet<string> taken = [];
    private DateTime dayEnd;
    private bool claiming;

    public ImmutableArray<EventBoard> Boards { get; }

    // What the boards show has changed; called without the lock.
    public Action? Changed { get; set; }

    public EventBoardManager(GameSession session, ImmutableArray<EventBoard> boards) {
        this.session = session;
        Boards = boards;
        goals = boards.SelectMany(board => board.Goals.Select(goal => (Name(board, goal), goal))).ToImmutableArray();
        types = goals.Select(entry => entry.Goal.Condition.Type).ToHashSet();
        StartDay(Now);
    }

    private DateTime Now => session.GameEvent.Clock();

    // The day's end and the state of a board's goals in it, in the board's order.
    public (long LeftSeconds, IReadOnlyList<(BoardGoal Goal, long Count, bool Taken)> Goals) Day(EventBoard board) {
        lock (gate) {
            DateTime now = Now;
            StartDay(now);
            return ((long) Math.Ceiling((dayEnd - now).TotalSeconds), board.Goals.Select(goal => {
                string name = Name(board, goal);
                bool done = taken.Contains(name);
                // A file changed since the claim may ask for more: what was taken stays done.
                return (goal, done ? goal.Condition.Value : Math.Min(counts.GetValueOrDefault(name), goal.Condition.Value), done);
            }).ToArray());
        }
    }

    // The counterpart of QuestManager.Update, from the same calls (GameSession.ConditionUpdate).
    public void Update(ConditionType type, long counter, string targetString, long targetLong, string codeString, long codeLong) {
        if (counter <= 0 || !types.Contains(type)) {
            return;
        }
        bool changed;
        lock (gate) {
            changed = StartDay(Now);
            bool counted = false;
            foreach ((string name, BoardGoal goal) in goals) {
                long count = counts.GetValueOrDefault(name);
                if (goal.Condition.Type != type || count >= goal.Condition.Value || taken.Contains(name)
                    || !goal.Condition.Check(session, targetString, targetLong, codeString, codeLong)) {
                    continue;
                }
                long next = AchievementManager.KeepsHighest(type) ? Math.Max(count, counter) : count + Math.Min(counter, goal.Condition.Value);
                next = Math.Min(next, goal.Condition.Value);
                if (next != count) {
                    counts[name] = next;
                    counted = true;
                }
            }
            if (counted) {
                Store(GameEventUserValueType.EventBoardCounts, string.Join(Between, counts.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => string.Create(CultureInfo.InvariantCulture, $"{entry.Key}:{entry.Value}"))));
                changed = true;
            }
        }
        if (changed) {
            Changed?.Invoke();
        }
    }

    // Starts the new day at midnight; once a second is enough.
    public void Tick() {
        bool changed;
        lock (gate) {
            changed = StartDay(Now);
        }
        if (changed) {
            Changed?.Invoke();
        }
    }

    // Gives a goal's reward, once a day. The items and the mark that they were taken are stored in one transaction
    // (EventClaim.Give), before the player sees them.
    public Claimed Claim(EventBoard board, string goalId) {
        if (board.Goals.FirstOrDefault(goal => goal.Id == goalId) is not { } goal) {
            return Claimed.Refused;
        }
        string name = Name(board, goal);
        DateTime day;
        string mark;
        lock (gate) {
            StartDay(Now);
            if (claiming || taken.Contains(name) || counts.GetValueOrDefault(name) < goal.Condition.Value) {
                return Claimed.Refused;
            }
            claiming = true;
            day = dayEnd;
            mark = string.Join(Between, taken.Append(name).Order(StringComparer.Ordinal));
        }

        bool given = false;
        try {
            var items = new List<Item>();
            foreach (BoardReward reward in goal.Reward) {
                if (session.Item.CreateItem(reward.ItemId, reward.Rank, reward.Count) is not { } item) {
                    Log.Logger.Error("Event board {Goal}: item {ItemId} could not be made, nothing given to {CharacterId}", name, reward.ItemId, session.CharacterId);
                    return Claimed.Refused;
                }
                items.Add(item);
            }
            bool toBag = session.Field != null && session.Item.Inventory.TakesAll(items);
            given = EventClaim.Give(session, items, [EventClaim.Of(0, GameEventUserValueType.EventBoardClaims, mark)]) != null;
            return !given ? Claimed.Refused : toBag ? Claimed.ToBag : Claimed.ToMail;
        } finally {
            lock (gate) {
                claiming = false;
                if (given && day == dayEnd) {
                    taken.Add(name);
                }
            }
        }
    }

    // Under the lock (or in the constructor). True when a day began: its values are read, or made empty.
    private bool StartDay(DateTime now) {
        // A claim that is being stored keeps the day it began in: its mark is stored with that day's end.
        if (now < dayEnd || claiming) {
            return false;
        }
        dayEnd = now.Date.AddDays(1);
        counts.Clear();
        taken.Clear();
        foreach (string entry in Stored(GameEventUserValueType.EventBoardCounts, now)) {
            int colon = entry.LastIndexOf(':');
            if (colon > 0 && long.TryParse(entry.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long count)) {
                counts[entry[..colon]] = count;
            }
        }
        taken.UnionWith(Stored(GameEventUserValueType.EventBoardClaims, now));
        return true;
    }

    // now + 1: a value that ends at this second, last midnight's, is made anew.
    private string[] Stored(GameEventUserValueType type, DateTime now) =>
        session.GameEvent.Get(type, 0, dayEnd.ToEpochSeconds(), now.ToEpochSeconds() + 1).Value.Split(Between, StringSplitOptions.RemoveEmptyEntries);

    private void Store(GameEventUserValueType type, string value) => session.GameEvent.Set(0, type, value);

    private static string Name(EventBoard board, BoardGoal goal) => $"{board.Id}/{goal.Id}";
}
