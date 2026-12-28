using System.Diagnostics;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util.Sync;

namespace Maple2.Server.Game.Session;

// The session's save beside its field's thread. A save takes the account's lock from the World and writes every
// component's rows, tens of milliseconds at best, and on the field's thread that held every player and monster of the
// map. Here the field's thread makes a copy of the state (the same components in the same order, each a write kept for
// later: DatabaseRequest.BeginCopy), another thread writes the copy (SaveWriter: the lock, the resets, the generation
// check, the rows, the mark, the commit, all as SaveRows does), and the field's thread ends the save: it changes what a
// commit changes in memory and goes on with what waited for the answer.
//  - One save of a session at a time: a later store of it (a purchase, a full save, a direct write) waits for the write.
//  - The session's packets wait in the field's queue until the save has ended (FieldManager.ProcessPackets).
//  - A reset or another store of the session that came between the copy and its write makes the copy old: nothing of it
//    is written, and a new copy is made.
//  - A move to another server goes on when its save is stored (SaveForMove). What changed the character meanwhile (a kill
//    of the party, a timer) is saved again first.
//  - Purchases, trades and the entry's first save (EntrySave) are not made here: they answer before anything is given.
public partial class GameSession {
    // The copies made again for one save before it is made on the field's thread.
    private const int MaxOldCopies = 3;

    // The save being written or whose end has not run; null when none.
    private volatile BackgroundSave? running;
    // Counts the session's other stores, each at its begin and its end: a copy made before or during one is old.
    private int otherStores;
    // Counts what changes the character without a packet of its own (StateMark).
    private int stateChanges;
    // The player left for another server or quit (LeaveServer): the close follows on a thread of its own.
    private volatile bool leaving;
    // LeaveServer left the field: the close does not leave it again.
    private volatile bool left;
    // The ended save whose Then or Dropped still runs.
    private volatile BackgroundSave? following;
    // What waits for the end of the move being saved (WhenMoveEnds).
    private Action<bool>? moveEnds;
    // Tests: true saves in the background without a running field loop, false never does.
    internal bool? SavesBehind;
    // Tests: runs on the writing thread before anything of the copy is written.
    internal Action? BeforeWrite;
    // Tests: run between a save's end and what follows it.
    internal Action? BeforeFollow;

    private sealed class BackgroundSave(GameStorage.Request db, RowTokens tokens) {
        public readonly GameStorage.Request Db = db;
        public readonly RowTokens Tokens = tokens;
        // What the copy was made from: the resets the session held, and its other stores.
        public GameStorage.ResetStamps? Seen;
        public int OtherStores;

        public required int Tries;
        public required TimeSpan ResetWait;
        public required bool CutUnknown;
        public required int OldCopies;
        public required Action<SaveResult> Then;
        // A move's save: run instead of Then when the session closes meanwhile. Null for any other save.
        public Action? Dropped;
        // The state a move's copy was made from: one that changed since is saved again.
        public CharacterMark? Mark;

        // Known once the copy is made: what the store changes in memory, and AfterStore's steps queued meanwhile.
        public long[] UgcRemovals = [];
        public ClubManager[] CountedJoins = [];
        public GuildManager.GuildJoin? CountedGuildJoin;
        public List<(GameSession Session, Action Action)> Queued = [];
        public long CopyMs;

        // Known once Written is set.
        public SaveResult Result = SaveResult.Failed;
        public GameStorage.ResetStamps? Stamps;
        public bool Old;
        public bool NoSecondTry;
        public int ItemRows;
        public long WriteMs;

        private int writer, ender;
        private volatile int endThread;
        public readonly ManualResetEventSlim Written = new();
        public readonly ManualResetEventSlim Ended = new();
        // What follows the save has run too (Then, Dropped, a new copy).
        public readonly ManualResetEventSlim Followed = new();

        public bool TakeWrite() => Interlocked.Exchange(ref writer, 1) == 0;

        public bool TakeEnd() {
            if (Interlocked.Exchange(ref ender, 1) != 0) {
                return false;
            }
            endThread = Environment.CurrentManagedThreadId;
            return true;
        }

        // The end runs further up on this thread's own stack.
        public bool EndsHere => endThread == Environment.CurrentManagedThreadId;
    }

    // Saves the session and calls then with the result: later, on the field's thread, when the save can be made beside
    // it, else before this returns (LockedSave). A session that closes meanwhile hears nothing: its last save follows.
    private void SaveThen(int tries, TimeSpan resetWait, bool cutUnknown, Action<SaveResult> then, Action? dropped = null, int oldCopies = 0) {
        if (dropped != null && CloseBegun) {
            dropped();
            return;
        }
        // Known not to answer: no copy is made and the player's packets do not wait for a write.
        if (StoresWait) {
            then(SaveResult.NoAnswer);
            return;
        }
        if (oldCopies >= MaxOldCopies || !CanSaveBehind(out FieldManager? field)) {
            then(LockedSave(tries, resetWait, cutUnknown: cutUnknown));
            return;
        }
        SettleSaves();
        if (running != null || CloseBegun || StoreRefused("SessionSave")) {
            then(SaveResult.Failed);
            return;
        }
        // Rows of their own, so a mail that fails again does not fail the save.
        Item?.MailKept();

        BackgroundSave? save = null;
        while (tries > 0 && save == null) {
            save = CopyState(--tries, resetWait, cutUnknown, then, dropped, oldCopies);
        }
        if (save == null) {
            then(SaveResult.Failed);
            return;
        }
        running = save;
        SaveWriter.Queue(() => {
            if (save.TakeWrite()) {
                Write(save);
            }
            field.RunOnField(() => EndSave(save));
        });
    }

    // Only on the thread of the player's own field, whose loop will run the end; not inside another store.
    // Nor while an item waits for the save's own transaction (ItemManager.MailWithSave): a new mail and its row need
    // the ids the database gives, which a copy written later cannot have.
    private bool CanSaveBehind([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FieldManager? field) {
        return OnOwnField(SavesBehind, out field) && Item?.WaitsForSave != true;
    }

    private bool OnOwnField(bool? forced, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FieldManager? field) {
        field = Field;
        if (field == null || CloseBegun || leaving || afterStore != null || Storing) {
            return false;
        }
        return forced ?? (field.OnFieldThread && field.LoopRuns);
    }

    // The copy of the state, in the order SaveRows writes it; null when a component could not be copied (logged).
    private BackgroundSave? CopyState(int tries, TimeSpan resetWait, bool cutUnknown, Action<SaveResult> then, Action? dropped, int oldCopies) {
        var watch = Stopwatch.StartNew();
        GameStorage.Request db = gameStorage.Context();
        var save = new BackgroundSave(db, new RowTokens(Player)) {
            Tries = tries,
            ResetWait = resetWait,
            CutUnknown = cutUnknown,
            OldCopies = oldCopies,
            Then = then,
            Dropped = dropped,
            Mark = dropped != null ? StateMark() : null,
            Seen = SeenResets(),
            OtherStores = Volatile.Read(ref otherStores),
        };
        bool copied = false;
        bool outer = BeginStoreScope();
        EnterStore();
        try {
            // The PC bang play since the last fold is part of the account's day record.
            if (PcBang != null && PcBang.On) {
                PcBang.Fold(DateTime.Now);
            }
            db.LeaveOutGoneRows = true; // as SaveRows
            db.BeginCopy();
            if (!db.SavePlayer(Player)) {
                Logger.Error("Save: player not saved, nothing stored AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
            } else if (!SaveComponents(db, out save.UgcRemovals, out save.CountedJoins, out save.CountedGuildJoin)) {
                Logger.Error("Save: a component was not saved, nothing stored AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
            } else {
                copied = true;
            }
            db.EndCopy();
        } catch (Exception ex) {
            copied = false;
            Logger.Error(ex, "Save failed AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
        } finally {
            if (!copied) {
                db.Dispose();
                db.RunEndSteps();
            }
            LeaveStore();
            if (copied && outer) {
                // They run once the save has ended, as they run after LockedSave's.
                save.Queued = afterStore ?? [];
                afterStore = null;
            } else {
                EndStoreScope(outer);
            }
        }
        save.CopyMs = watch.ElapsedMilliseconds;
        return copied ? save : null;
    }

    private GameStorage.ResetStamps? SeenResets() {
        ResetsSeen? seen = resetsSeen;
        if (seen == null) {
            return null;
        }
        lock (seen) {
            return seen.Ready ? seen.Stamps : null;
        }
    }

    // Writes the copy: SaveRows' store on another thread than the state's. Nothing of the session's state is read or
    // changed here; what the commit changes waits for EndSave.
    private void Write(BackgroundSave save) {
        var watch = Stopwatch.StartNew();
        try {
            BeforeWrite?.Invoke();
            save.Result = WriteRows(save);
        } catch (Exception ex) {
            save.NoSecondTry = true;
            Logger.Error(ex, "SessionSave failed AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
        } finally {
            save.WriteMs = watch.ElapsedMilliseconds;
            save.Written.Set();
        }
    }

    private SaveResult WriteRows(BackgroundSave save) {
        using GameStorage.Request db = save.Db;
        if (StoreRefused("SessionSave")) {
            save.NoSecondTry = true;
            return SaveResult.Failed;
        }
        LockTake take = StoreLock(out long lockToken, 5);
        if (take == LockTake.NoAnswer) {
            return SaveResult.NoAnswer;
        }
        if (take == LockTake.Held) {
            save.NoSecondTry = true;
            Logger.Error("SessionSave: the account lock is held elsewhere, nothing stored AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
            return SaveResult.Failed;
        }
        try {
            db.BeginTransaction();
            GameStorage.ResetStamps stamps = db.GetResetStamps(save.ResetWait);
            save.Stamps = stamps;
            if (save.Seen is { } seen && (stamps.Daily > seen.Daily || stamps.Weekly > seen.Weekly || stamps.Monthly > seen.Monthly)
                || save.OtherStores != Volatile.Read(ref otherStores)) {
                save.Old = true;
                return SaveResult.Failed;
            }
            if (!HoldsSession(db)) {
                return SaveResult.Failed;
            }
            if (!db.WriteCopy() || !db.SaveChanges()) {
                save.Old = db.Outdated;
                if (!save.Old) {
                    Logger.Error("Save: a component was not saved, nothing stored AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
                }
                return SaveResult.Failed;
            }
            save.ItemRows = db.ItemRowsWritten;
            long mark = WriteMark(db);
            try {
                return db.Commit() ? SaveResult.Stored : SaveResult.Failed;
            } catch (Exception ex) {
                return CommitThrew("Save", db, save.Tokens, ex, mark) switch {
                    true => SaveResult.Stored,
                    false => SaveResult.Failed,
                    null => SaveResult.Unknown,
                };
            }
        } catch (ResetRunningException ex) {
            Logger.Information("Save: {Reason}, nothing written AccountId={AccountId} CharacterId={CharacterId}", ex.Message, AccountId, CharacterId);
            return SaveResult.ResetRunning;
        } catch (Exception ex) {
            // A throw anywhere in the save (a deadlock on a write, the rollback) is a failed save too.
            Logger.Error(ex, "Save failed AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
            return SaveResult.Failed;
        } finally {
            // The transaction ends before the lock is given back.
            db.Rollback();
            if (take == LockTake.Taken) {
                ReleaseLock(AccountId, lockToken);
            }
        }
    }

    // Waits for the write of the session's save, or makes it here when no thread has begun it. Its end
    // (EndSave) may still wait; the player's row versions are set, so another store can follow.
    private void WaitForWrite() {
        if (running is not { } save) {
            return;
        }
        if (save.TakeWrite()) {
            Write(save);
        } else {
            save.Written.Wait();
        }
        if (save.Result == SaveResult.Stored) {
            save.Db.SetRowTimes();
        }
    }

    // Ends the session's save, and the ones it is followed by (a second try, a new copy): called where the state is
    // the caller's and nothing of a store is under way.
    private void SettleSaves() {
        while (true) {
            if (running is { EndsHere: false } save) {
                WaitForWrite();
                EndSave(save);
            } else if (following is { EndsHere: false } last && !last.Followed.IsSet) {
                // A close on another thread: what follows decides what its last save must store (a dropped move takes
                // back "stored by its move"). Bounded: a World call of a move that goes on may be under way there.
                if (!last.Followed.Wait(InlineGateWait)) {
                    Logger.Warning("What follows a save still runs after {Wait}, going on beside it AccountId={AccountId} CharacterId={CharacterId}", InlineGateWait, AccountId, CharacterId);
                    return;
                }
            } else {
                return;
            }
        }
    }

    // The save waits for its write or its end: the field keeps the session's packets. An end that is due runs now.
    internal bool SavePending() {
        if (running is not { } save) {
            return false;
        }
        if (save.Written.IsSet && Field is { OnFieldThread: true }) {
            EndSave(save);
        }
        return running != null;
    }

    // The end of a written save, once, on the state's thread.
    private void EndSave(BackgroundSave save) {
        if (!save.TakeEnd()) {
            if (!save.EndsHere) {
                save.Ended.Wait();
            }
            return;
        }
        following = save;
        try {
            FinishSave(save);
            BeforeFollow?.Invoke();
            FollowSave(save);
        } finally {
            if (following == save) {
                following = null;
            }
            save.Followed.Set();
        }
    }

    private void FinishSave(BackgroundSave save) {
        EnterStore();
        bool outer = BeginStoreScope();
        try {
            save.Db.RunEndSteps();
            if (save.Result == SaveResult.Stored) {
                lastSaveItemRows = save.ItemRows;
                UgcMarket?.RemovalsStored(save.UgcRemovals);
                foreach (ClubManager club in save.CountedJoins) {
                    club.JoinToStore = false;
                }
                if (save.CountedGuildJoin != null) {
                    save.CountedGuildJoin.ToStore = false;
                }
                TakeLeftOut(save.Db);
            }
        } catch (Exception ex) {
            Logger.Error(ex, "After a save: a step failed AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
        } finally {
            LeaveStore();
            running = null;
            save.Ended.Set();
            if (outer) {
                afterStore!.InsertRange(0, save.Queued);
            }
            EndStoreScope(outer);
        }
        LogSave(save);
    }

    private void FollowSave(BackgroundSave save) {
        if (save.Result == SaveResult.Stored && save.Mark is { } mark && mark != StateMark()) {
            save.Old = true;
        }

        bool closing = CloseBegun;
        if (!closing) {
            if (save.Stamps is { } stamps) {
                // A reset the copy did not hold; else this only records the first times the session sees.
                TakeResets(stamps);
            }
            if (save.Old) {
                SaveThen(save.Tries + 1, save.ResetWait, save.CutUnknown, save.Then, save.Dropped, save.OldCopies + 1);
                return;
            }
            if (save.Result == SaveResult.Failed && save.Tries > 0 && !save.NoSecondTry) {
                SaveThen(save.Tries, save.ResetWait, save.CutUnknown, save.Then, save.Dropped, save.OldCopies);
                return;
            }
        }
        if (save.Result == SaveResult.Unknown && save.CutUnknown) {
            Cut();
        }
        if (!closing) {
            save.Then(save.Result);
        } else {
            save.Dropped?.Invoke();
        }
    }

    private void LogSave(BackgroundSave save) {
        long ms = save.CopyMs + save.WriteMs;
        if (ms > SlowSaveMs) {
            Logger.Warning("Save took {Ms} ms, {CopyMs} ms of it on the field's thread AccountId={AccountId} CharacterId={CharacterId}", ms, save.CopyMs, AccountId, CharacterId);
        }
        if (!firstSaveLogged) {
            firstSaveLogged = true;
            Logger.Information("First save took {Ms} ms, {ItemRows} item rows written AccountId={AccountId} CharacterId={CharacterId}", ms, save.ItemRows, AccountId, CharacterId);
        }
        if (save.Result is not (SaveResult.Stored or SaveResult.NoAnswer) && !save.Old) {
            Logger.Error("Save: not stored AccountId={AccountId} CharacterId={CharacterId}", AccountId, CharacterId);
        }
    }

    // Around every other store of the session, before its lock is taken and before it is given back: the save being
    // written ends its write first, and a copy made meanwhile (the store runs on another thread than the field's) does
    // not hold what the store wrote, so it is not written.
    private void BeginOtherStore() {
        WaitForWrite();
        Interlocked.Increment(ref otherStores);
        WaitForWrite();
    }

    private void EndOtherStore() => Interlocked.Increment(ref otherStores);

    // The save after a field entry (EnterField). False: it is not stored and the session is ended. Written behind the
    // field's thread, it answers true at once and ends the session when it fails later.
    private bool SaveAtEntry() {
        if (!CanSaveBehind(out _)) {
            return SessionSave();
        }
        SaveThen(tries: 2, ResetWait, cutUnknown: true, result => {
            if (result == SaveResult.Stored) {
                return;
            }
            if (result == SaveResult.NoAnswer) {
                SaveLater();
                return;
            }
            Logger.Fatal("SessionSave: not stored after a second try, the session is ended; the stored state is the last full save AccountId={AccountId} CharacterId={CharacterId}",
                AccountId, CharacterId);
            Cut();
        });
        return true;
    }

    // What a move's save must hold of the character. While that save is written the player's packets wait, but the field
    // goes on: a kill of the party gives experience, a timer or a trigger an item, a currency or a quest's count, and a
    // dead player is revived. What none of them counts (StateChanged) is here by its value: nothing is stored after the
    // move, so what is missed here is lost.
    private readonly record struct CharacterMark(int Changes, long Meso, long Meret, long GameMeret, int Level, long Exp, long PrestigeExp, long SurvivalExp) {
        public (long, long, long, long, long, long, long, long, long) Tokens { get; init; }
        public (int, int, int, int, int, int, int, int, int, int, int) Mastery { get; init; }
        public long RestExp { get; init; }
        public (long EndTick, short Count, int InstantRevives) Death { get; init; }
        public long PremiumTime { get; init; }
    }

    private CharacterMark StateMark() {
        (Account account, Character character) = (Player.Value.Account, Player.Value.Character);
        (Currency tokens, Mastery mastery) = (Player.Value.Currency, character.Mastery);
        return new CharacterMark(Volatile.Read(ref stateChanges), Currency.Meso, Currency.Meret, Currency.GameMeret,
            character.Level, character.Exp, account.PrestigeExp, account.SurvivalExp) {
            Tokens = (tokens.ValorToken, tokens.Treva, tokens.Rue, tokens.HaviFruit, tokens.ReverseCoin, tokens.MentorToken,
                tokens.MenteeToken, tokens.StarPoint, tokens.MesoToken),
            Mastery = (mastery.Fishing, mastery.Instrument, mastery.Mining, mastery.Foraging, mastery.Ranching, mastery.Farming,
                mastery.Smithing, mastery.Handicrafts, mastery.Alchemy, mastery.Cooking, mastery.PetTaming),
            RestExp = character.RestExp,
            Death = (character.DeathTick, character.DeathCount, Config.InstantReviveCount),
            PremiumTime = account.PremiumTime,
        };
    }

    // The bag, a quest or a trophy changed.
    internal void StateChanged() => Interlocked.Increment(ref stateChanges);

    // The save of a move to another server or to the character select (MigrationSave), and what follows it: stored when
    // the character is stored, else refused after `undo` (which runs as MigrationSave's). On the player's field, whose
    // loop goes on meanwhile, one of the two runs once the save is written; else before this returns. A session that
    // closes meanwhile moves nowhere: only `undo` runs, before its last save. The session's state (SessionState) is
    // changed in `stored`, not before: a close that finds it Connected tells the World that the player is offline.
    internal void SaveForMove(Action? undo, Action stored, Action refused) {
        SettleSaves();
        GiveOwedDungeonResult();
        Dungeon?.SendHeldResult();
        if (preMigrationSaved || !CanSaveBehind(out _)) {
            if (MigrationSave(undo)) {
                Stored();
            } else {
                refused();
            }
            return;
        }
        if (MoveUnanswered) {
            MoveStoredOrEnded(SaveResult.NoAnswer, Undo);
            refused();
            return;
        }
        BeginLeaving(InlineGateWait);
        SaveThen(tries: 2, ResetWait, cutUnknown: false, result => {
            preMigrationSaved = moveStored = result == SaveResult.Stored;
            if (MoveStoredOrEnded(result, Undo)) {
                Stored();
            } else {
                refused();
            }
        }, dropped: () => {
            MigrationRefused();
            Undo();
        });

        void Undo() {
            undo?.Invoke();
            MoveEnded(false);
        }

        // Whatever fails before the player left refuses the move: a session that stayed with the flags of one that left
        // would drop every packet of the player and store nothing any more, not even at its close.
        void Stored() {
            try {
                stored();
            } catch (Exception ex) when (!leaving && !CloseBegun) {
                Logger.Error(ex, "Move of character {CharacterId} failed after its save: the player stays", CharacterId);
                MigrationRefused();
                undo?.Invoke();
                refused();
            }
        }
    }

    // For the caller of a field change that went to another server (FieldChangeMigrated): when that move's save is
    // still being written, `ends` runs once the move is decided, with true when the player left. False: it is decided.
    internal bool WhenMoveEnds(Action<bool> ends) {
        if (running?.Dropped == null) {
            return false;
        }
        moveEnds = ends;
        return true;
    }

    private void MoveEnded(bool went) => Interlocked.Exchange(ref moveEnds, null)?.Invoke(went);

    // A move that is still being saved is decided before another one changes the character: false when it left, and
    // nothing moves the player here any more.
    internal bool MoveSettled() {
        SettleSaves();
        return !leaving;
    }

    // The close of a player who leaves by themselves: a move that was sent, or a quit. On the player's field, whose
    // thread this is, the field is left now, so nothing changes the character after its save, and the rest of the
    // close (the last packets sent, the socket, the cache config, the last save) runs on a thread of its own.
    internal void LeaveServer([CallerMemberName] string caller = "", [CallerLineNumber] int line = 0, [CallerFilePath] string filePath = "") {
        if (!CanSaveBehind(out _)) {
            Disconnect(caller, line, filePath);
            return;
        }
        ClosePackets();
        try {
            LeaveField();
        } catch (Exception ex) {
            Logger.Error(ex, "Leaving the field failed for {Player}", PlayerName);
        }
        left = true;
        leaving = true;
        MoveEnded(true);
        Task.Factory.StartNew(() => {
            try {
                Disconnect(caller, line, filePath);
            } catch (Exception ex) {
                Logger.Error(ex, "Close of {Session} failed", this);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
