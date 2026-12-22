using System;
using Maple2.Database.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Database;

// A metadata database in memory that tells a test which rows are read. All its users share one interceptor: EF makes a
// service provider for each interceptor object and fails after twenty of them.
public sealed class MetadataRows : IMaterializationInterceptor {
    private static readonly MetadataRows Shared = new();
    private volatile Action<DbContext, object>? onRead;

    private MetadataRows() { }

    // The database of this name; its rows are the ones add saves.
    public static MetadataContext Database(Action<MetadataContext> add) {
        Shared.onRead = null;
        DbContextOptions options = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(Shared).Options;
        using (var rows = new MetadataContext(options)) {
            add(rows);
            rows.SaveChanges();
        }
        var context = new MetadataContext(options);
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return context;
    }

    // Called for each row read from here on, on the thread that reads it.
    public static void OnRead(Action<DbContext, object>? read) {
        Shared.onRead = read;
    }

    public object InitializedInstance(MaterializationInterceptionData data, object entity) {
        onRead?.Invoke(data.Context, entity);
        return entity;
    }
}
