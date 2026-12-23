using System;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Database;

// Failures of a real database, for a store under test: AddInterceptors(faults.Interceptors) on its options.
public sealed class StoreFaults {
    // A statement with this text throws before it runs, also one the change tracker does not know (raw SQL and bulk
    // updates, which TestGameSession.FailSave does not see).
    public string? Statement;
    // Called with the context of the statement that is about to throw.
    public Action<DbContext>? OnStatement;
    // The next commit is stored, then throws: its answer was lost.
    public bool LoseCommitAnswer;

    // The transactions committed.
    public int Committed;

    public readonly IInterceptor[] Interceptors;

    public StoreFaults() {
        Interceptors = [new Statements(this), new Commits(this)];
    }

    private sealed class Statements(StoreFaults faults) : DbCommandInterceptor {
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
            if (faults.Statement == null || !command.CommandText.Contains(faults.Statement)) {
                return result;
            }
            faults.OnStatement?.Invoke(eventData.Context!);
            throw new InvalidOperationException("the test made this statement fail");
        }
    }

    private sealed class Commits(StoreFaults faults) : DbTransactionInterceptor {
        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) {
            faults.Committed++;
            if (faults.LoseCommitAnswer) {
                faults.LoseCommitAnswer = false;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        }
    }
}
