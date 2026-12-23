using System.Data;
using Maple2.Database.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Maple2.Database.Storage;

public abstract class DatabaseRequest<TContext> : IDisposable
    where TContext : DbContext {
    protected readonly TContext Context;
    protected readonly ILogger Logger;

    private IDbContextTransaction? transaction;
    public bool IsTransaction => transaction != null;
    private readonly List<EndStep> afterCommit = [];
    private readonly record struct EndStep(Action Committed, Action? Dropped, bool AnyThread);

    // Runs action once the open transaction is committed: memory that may only change when the writes are kept (the
    // bag's delete list). It is dropped when the transaction is rolled back or disposed uncommitted. Without an open
    // transaction a write that returned true is already kept, so action runs at once.
    public void AfterCommit(Action action) => AfterEnd(action, null);

    // As AfterCommit, and dropped runs instead when the transaction ends without a commit: a rollback, a dispose
    // uncommitted, or a commit that threw (its answer lost: the writes may be kept or not).
    // anyThread: the steps lock what they change, so a copy's (BeginCopy) run on the thread that writes it.
    public void AfterEnd(Action committed, Action? dropped, bool anyThread = false) {
        if (transaction == null && !Copying) {
            committed();
            return;
        }
        afterCommit.Add(new EndStep(committed, dropped, anyThread));
    }

    // A save made in two parts: the caller's thread copies the state (BeginCopy, then the storage's Save methods),
    // another thread writes the copy (WriteCopy, in a transaction it opens itself). In between nothing of this request
    // touches the database and nothing of the copy is shared with the state it was made from.
    private sealed class Copy {
        public readonly List<(Func<bool> Write, bool Required)> Writes = [];
        public readonly List<Action> Ended = [];
        public bool Taken; // the copy is complete, the writes follow
        public readonly Action<bool>? CommitFault = DatabaseRequest<TContext>.CommitFault; // of the thread that made it
    }

    private Copy? copy;
    // The storage methods queue their writes now (Step).
    public bool Copying => copy is { Taken: false };
    // The request's writes are those of a copy: what they change in memory waits for RunEndSteps.
    protected bool IsCopy => copy != null;

    // A row of the copy was written by something else since the copy was made: writing it would undo that.
    public bool Outdated { get; protected set; }

    public void BeginCopy() {
        if (copy != null || transaction != null) {
            throw new InvalidOperationException("A copy needs a request of its own");
        }
        copy = new Copy();
    }

    public void EndCopy() {
        copy!.Taken = true;
    }

    // The database part of a storage method's save. At once on an ordinary request; while a copy is made it is kept
    // for WriteCopy, and the method answers true. A required write fails the copy with its answer; any other as an
    // ordinary save of several parts does, by a save that failed (FailedSaves).
    protected bool Step(Func<bool> write, bool required = false) {
        if (!Copying) {
            return write();
        }
        copy!.Writes.Add((write, required));
        return true;
    }

    // The copy's writes, in the order they were queued. False when one failed or found its rows outdated: the ones
    // after it are not made, and the caller does not commit.
    public bool WriteCopy() {
        foreach ((Func<bool> write, bool required) in copy!.Writes) {
            int failed = FailedSaves;
            bool saved = write();
            if (Outdated || (required ? !saved : FailedSaves != failed)) {
                return false;
            }
        }
        return true;
    }

    // What the copy's commit changes on the rows' versions, which the next write of the same rows needs, also one made
    // before RunEndSteps. Once: a later write's versions are not put back.
    private Action? rowTimes;

    protected void RowTimesAfterCommit(Action set) {
        rowTimes = set;
        AfterCommit(SetRowTimes);
    }

    // On the state's thread, or while it waits. Only after a WriteCopy that was committed.
    public void SetRowTimes() => Interlocked.Exchange(ref rowTimes, null)?.Invoke();

    // Runs what waited for the end of the copy's transaction (AfterEnd's steps), on the thread the state belongs to.
    // Once; the request may be disposed already.
    public void RunEndSteps() {
        if (copy == null) {
            return;
        }
        Action[] steps = copy.Ended.ToArray();
        copy.Ended.Clear();
        foreach (Action step in steps) {
            step();
        }
    }

    private void End(EndStep[] steps, bool committed) {
        foreach (EndStep end in steps) {
            Action? step = committed ? end.Committed : end.Dropped;
            if (copy != null && step != null && !end.AnyThread) {
                copy.Ended.Add(step);
            } else {
                step?.Invoke();
            }
        }
    }

    // The saves on this request that failed, whether or not the storage method that made them reports it: a caller
    // that writes several things in one transaction compares it before and after, and does not commit a part.
    public int FailedSaves { get; private set; }

    // A save that failed and was then made good (its rows are stored) no longer counts.
    protected void SaveMadeGood(int failedBefore) => FailedSaves = failedBefore;

    // A save refused before it was sent to the database counts as one that failed.
    protected void CountFailedSave() => FailedSaves++;

    protected DatabaseRequest(TContext context, ILogger logger) {
        Context = context;
        Logger = logger;
        Context.SaveChangesFailed += (_, _) => FailedSaves++;
    }

    // level: null for the database's own. A store without isolation levels (the tests' in-memory one) ignores it.
    public void BeginTransaction(IsolationLevel? level = null) {
        transaction = level is { } isolation && Context.Database.IsRelational()
            ? Context.Database.BeginTransaction(isolation)
            : Context.Database.BeginTransaction();
    }

    // Tests only: runs before (false) and right after (true) the transaction's commit, on this thread; a throw there
    // is one of the commit itself (after it: a commit kept whose answer was lost).
    [ThreadStatic] internal static Action<bool>? CommitFault;

    // A commit that throws leaves the transaction open here (Dispose rolls it back, the dropped steps run): its writes
    // may have been kept or not. A caller that can learn which (GameSession's purchase save reads its mark again) ends
    // it with SettleCommit.
    public bool Commit() {
        if (transaction == null) {
            return false;
        }

        Action<bool>? fault = copy == null ? CommitFault : copy.CommitFault;
        fault?.Invoke(false);
        transaction.Commit();
        fault?.Invoke(true);
        transaction.Dispose();
        Committed();
        return true;
    }

    private void Committed() {
        transaction = null; // transaction is completed.
        EndStep[] committed = afterCommit.ToArray();
        afterCommit.Clear();
        End(committed, true);
    }

    // After a commit that threw: the transaction is rolled back first (nothing on the database when the commit was
    // kept; a rollback that fails is logged), so no row lock of it is left when kept reads what was stored. kept
    // answers true (the writes were kept), false (they were not) or null (it cannot tell). The steps of that answer
    // run: AfterCommit's when kept, else the dropped ones, as a rollback runs them (memory then is that of a failure).
    public bool? SettleCommit(Func<bool?> kept) {
        IDbContextTransaction? open = transaction;
        transaction = null;
        if (open != null) {
            try {
                open.Rollback();
            } catch (Exception ex) {
                Logger.LogInformation(ex, "Rollback after a commit that threw failed");
            } finally {
                try {
                    open.Dispose();
                } catch (Exception ex) {
                    Logger.LogError(ex, "Disposing a transaction whose commit threw failed");
                }
            }
        }
        bool? answer = kept();
        EndStep[] steps = afterCommit.ToArray();
        afterCommit.Clear();
        if (answer != true) {
            Context.ChangeTracker.Clear();
        }
        End(steps, answer == true);
        return answer;
    }

    // Ends an open transaction without its writes, so the request can go on outside it. The tracked entities are
    // dropped too: a failed save leaves its changes pending, and the request's next save would write them again
    // (an item moved to a mail that was rolled back). A rollback that fails (the connection was lost, as the save
    // that failed may have been) is logged, not thrown: the database drops a transaction that was never committed,
    // and the caller still takes its failure path (the black market's refund of the deposit).
    public void Rollback() {
        if (transaction == null) {
            return;
        }

        IDbContextTransaction open = transaction;
        transaction = null;
        EndStep[] dropped = afterCommit.ToArray();
        afterCommit.Clear();
        End(dropped, false);
        try {
            open.Rollback();
        } catch (Exception ex) {
            Logger.LogError(ex, "Rollback failed; the uncommitted transaction is dropped");
        } finally {
            try {
                open.Dispose();
            } catch (Exception ex) {
                Logger.LogError(ex, "Disposing a transaction that was not rolled back failed");
            }
            Context.ChangeTracker.Clear();
        }
    }

    public bool SaveChanges() {
        return Context.TrySaveChanges();
    }

    // A transaction still open here was not committed: a failure return or an exception left it, so its writes are
    // undone. (It used to be committed here, which kept the first writes of a call that had failed half way.)
    public void Dispose() {
        Rollback();
        if (afterCommit.Count > 0) {
            // A copy that was never written: no transaction was opened for it.
            End(afterCommit.ToArray(), false);
            afterCommit.Clear();
        }
        Context.Dispose();
    }
}
