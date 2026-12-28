using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Web.Controllers;
using Maple2.Tools;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace Maple2.Server.Web;

/// <summary>
/// Deletes the uploads the game server never confirmed (a client that stopped in between, or one that only uploads):
/// their row and their files, UgcRules.UnconfirmedKept after the upload's window. A confirmed one is never looked at.
/// </summary>
public class AbandonedUploads(WebStorage storage) : BackgroundService {
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(10); // chosen here
    private const int Batch = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(Every);
        do {
            try {
                await Task.Run(() => Clean(storage, Paths.WEB_DATA_DIR, DateTime.UtcNow, stoppingToken), stoppingToken);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Log.Warning(ex, "Abandoned uploads not cleaned up");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static int Clean(WebStorage storage, string root, DateTime now, CancellationToken stop = default) {
        int deleted = 0;
        long after = 0;
        while (!stop.IsCancellationRequested) {
            List<UgcResource> uploads;
            using (WebStorage.Request db = storage.Context()) {
                uploads = db.UnconfirmedUploads(now - UgcRules.UnconfirmedKept, after, Batch);
            }
            deleted += uploads.Count(upload => WebController.DeleteUnconfirmed(storage, root, upload.Id));
            if (uploads.Count < Batch) {
                break;
            }
            after = uploads[^1].Id;
        }
        if (deleted > 0) {
            Log.Information("Deleted {Count} uploads that were never confirmed", deleted);
        }
        return deleted;
    }
}
