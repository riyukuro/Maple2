using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model.ServerWindows;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

// The windows this server describes itself (the extension ServerWindows, off until SERVER_WINDOWS names a folder). A
// session without the extension has none of this: it is sent and counts nothing more than before.
public partial class GameSession {
    // A player's asks and presses; over it a packet is dropped and the client's button comes back by itself.
    public const int WindowRequestBurst = 20;
    public const long WindowRequestRefillMs = 250;
    private const long BoardTickMs = 1000;

    // Read once per process: a changed file counts from the channel's next start.
    private static ImmutableArray<EventBoard> eventBoards;
    private static readonly object EventBoardsLock = new();

    // Lazy: test sessions are made without a constructor.
    private TokenBucket? windowRequests;
    private long nextBoardTick;

    // Null when the client did not agree on the extension.
    public ServerWindowManager? Windows { get; private set; }
    private EventBoardManager? boardDay;

    public bool TakesWindowRequest(long now) =>
        LazyInitializer.EnsureInitialized(ref windowRequests, () => new TokenBucket(WindowRequestBurst, WindowRequestRefillMs)).TryTake(now, out _);

    // At the end of the entry to the field server: the menu's entries, which also ask the client to say hello.
    private void OfferWindows() {
        if (!Extensions.Has(ServerExtension.ServerWindows)) {
            return;
        }
        if (Windows == null) {
            StartWindows(Boards());
        }
        Windows!.SendOffer();
    }

    internal void StartWindows(ImmutableArray<EventBoard> boards) {
        var day = new EventBoardManager(this, boards);
        var windows = new ServerWindowManager(Send, language => BoardEntries(boards, language),
            entry => boards.FirstOrDefault(board => board.Id == entry) is { } board ? new EventBoardWindow(day, board) : null, () => Environment.TickCount64);
        day.Changed = windows.Touch;
        boardDay = day;
        Windows = windows;
    }

    internal void UpdateWindows(long tickCount) {
        if (Windows == null) {
            return;
        }
        if (tickCount >= nextBoardTick) {
            nextBoardTick = tickCount + BoardTickMs;
            boardDay?.Tick();
        }
        Windows.Update();
    }

    private static JsonObject BoardEntries(ImmutableArray<EventBoard> boards, string language) {
        var entries = new JsonArray();
        foreach (EventBoard board in boards) {
            entries.Add(new JsonObject { ["id"] = board.Id, ["title"] = board.Title.In(language) });
        }
        return new JsonObject { ["entries"] = entries };
    }

    private ImmutableArray<EventBoard> Boards() {
        lock (EventBoardsLock) {
            if (eventBoards.IsDefault) {
                eventBoards = EventBoards.Load(Target.ServerWindows, itemId => ItemMetadata.TryGet(itemId, out _));
            }
            return eventBoards;
        }
    }
}
