using System;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// For a test of a store's commit in a class that otherwise runs in memory, where nothing is rolled back.
internal static class ScratchDatabase {
    // The scratch MySQL game database of MS2_TEST_GAME_DB; without one the test is ignored.
    public static DbContextOptions Options() {
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (connection == null) {
            Assert.Ignore("a commit needs a real database: set MS2_TEST_GAME_DB");
        }
        return new DbContextOptionsBuilder().UseMySql(connection!, ServerVersion.AutoDetect(connection!)).Options;
    }

    // Runs the action with this thread's next commit stopped. kept: it is made and its answer lost; otherwise it is not made.
    public static void WithCommitStopped(bool kept, Action action) {
        bool stopped = false;
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after == kept && !stopped) {
                stopped = true;
                throw new InvalidOperationException("the test stopped the commit");
            }
        };
        try {
            action();
        } finally {
            DatabaseRequest<Ms2Context>.CommitFault = null;
        }
        Assert.That(stopped, Is.True, "a commit was stopped");
    }
}
