using System.Diagnostics;
using Maple2.Database.Storage;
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
//  - Purchases, trades and the entry's first save (EntrySave) are not made here: they answer before anything is given.
public partial class GameSession {
    // The copies made again for one save before it is made on the field's thread.
    private const int MaxOldCopies = 3;

    // The save being written or whose end has not run; null when none.
    private volatile BackgroundSave? running;
    // Counts the session's other stores, each at its begin and its end: a copy made before or during one is old.
    private int otherStores;
    // Tests: true saves in the background without a running field loop, false never does.
    internal bool? SavesBehind;
    // Tests: runs on the writing thread before anything of the copy is written.
    internal Action? BeforeWrite;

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
    private void SaveThen(int tries, TimeSpan resetWait, bool cutUnknown, Action<SaveResult> then) =>
        SaveThen(tries, resetWait, cutUnknown, then, oldCopies: 0);

    private void SaveThen(int tries, TimeSpan resetWait, bool cutUnknown, Action<SaveResult> then, int oldCopies) {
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
            save = CopyState(--tries, resetWait, cutUnknown, then, oldCopies);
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
    private bool CanSaveBehind([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FieldManager? field) {
        field = Field;
        if (field == null || CloseBegun || afterStore != null || Storing) {
            return false;
        }
        return SavesBehind ?? (field.OnFieldThread && field.LoopRuns);
    }

    // The copy of the state, in the order SaveRows writes it; null when a component could not be copied (logged).
    private BackgroundSave? CopyState(int tries, TimeSpan resetWait, bool cutUnknown, Action<SaveResult> then, int oldCopies) {
        var watch = Stopwatch.StartNew();
        GameStorage.Request db = gameStorage.Context();
        var save = new BackgroundSave(db, new RowTokens(Player)) {
            Tries = tries,
            ResetWait = resetWait,
            CutUnknown = cutUnknown,
            OldCopies = oldCopies,
            Then = then,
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
        LockTake take = AcquireLock(AccountId, out long lockToken, 5);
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
        while (running is { } save && !save.EndsHere) {
            WaitForWrite();
            EndSave(save);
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

        if (!CloseBegun) {
            if (save.Stamps is { } stamps) {
                // A reset the copy did not hold; else this only records the first times the session sees.
                TakeResets(stamps);
            }
            if (save.Old) {
                SaveThen(save.Tries + 1, save.ResetWait, save.CutUnknown, save.Then, save.OldCopies + 1);
                return;
            }
            if (save.Result == SaveResult.Failed && save.Tries > 0 && !save.NoSecondTry) {
                SaveThen(save.Tries, save.ResetWait, save.CutUnknown, save.Then, save.OldCopies);
                return;
            }
        }
        if (save.Result == SaveResult.Unknown && save.CutUnknown) {
            Cut();
        }
        if (!CloseBegun) {
            save.Then(save.Result);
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
        if (save.Result != SaveResult.Stored && !save.Old) {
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
            Logger.Fatal("SessionSave: not stored after a second try, the session is ended; the stored state is the last full save AccountId={AccountId} CharacterId={CharacterId}",
                AccountId, CharacterId);
            Cut();
        });
        return true;
    }
}
