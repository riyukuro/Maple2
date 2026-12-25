using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Sync;
using Serilog;

using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World.Containers;

public class PlayerInfoLookup : IPlayerInfoProvider, IDisposable {
    internal static TimeSpan ChannelNotifyDeadline = TimeSpan.FromSeconds(2);
    private readonly TimeSpan syncInterval = TimeSpan.FromSeconds(2);

    private readonly GameStorage gameStorage;
    private readonly ChannelClientLookup channels;
    private readonly CancellationTokenSource tokenSource;
    private readonly AutoResetEvent flushSignal;
    private readonly ConcurrentQueue<TaskCompletionSource> flushBarriers;
    private readonly ConcurrentDictionary<int, ChannelNotifier> notifiers;
    private readonly Task syncTask;
    private int disposed;

    // TODO: Just using dictionary for now, might need eviction at some point (LRUCache)
    private readonly ConcurrentDictionary<long, PlayerInfo> cache;
    private readonly ConcurrentQueue<PlayerUpdateRequest> events;

    private readonly ILogger logger = Log.ForContext<PlayerInfoLookup>();

    public PlayerInfoLookup(GameStorage gameStorage, ChannelClientLookup channels) {
        this.gameStorage = gameStorage;
        this.channels = channels;
        tokenSource = new CancellationTokenSource();
        flushSignal = new AutoResetEvent(false);
        flushBarriers = new ConcurrentQueue<TaskCompletionSource>();
        notifiers = new ConcurrentDictionary<int, ChannelNotifier>();

        cache = new ConcurrentDictionary<long, PlayerInfo>();
        events = new ConcurrentQueue<PlayerUpdateRequest>();

        WaitHandle[] handles = [tokenSource.Token.WaitHandle, flushSignal];
        syncTask = Task.Factory.StartNew(() => {
            try {
                while (!tokenSource.Token.IsCancellationRequested) {
                    int signaled = WaitHandle.WaitAny(handles, syncInterval);
                    if (signaled == 0 || tokenSource.Token.IsCancellationRequested) {
                        break;
                    }
                    try {
                        Sync();
                    } catch (Exception ex) when (ex is not ObjectDisposedException) {
                        // One failed step (a database error on a record load) must not end the loop: every later
                        // queued update (health, map, death) would stay queued for good.
                        logger.Error(ex, "Player info sync step failed");
                    }
                }
            } catch (ObjectDisposedException) {
                // Expected during shutdown, safe to ignore
            }
        }, tokenSource.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref disposed, 1) != 0) {
            return;
        }
        tokenSource.Cancel();
        try {
            syncTask.Wait(TimeSpan.FromSeconds(1));
        } catch (AggregateException) { /* ignored */ }
        foreach (ChannelNotifier notifier in notifiers.Values) {
            notifier.Complete();
        }
        foreach (ChannelNotifier notifier in notifiers.Values) {
            notifier.Wait(TimeSpan.FromSeconds(1));
        }
        notifiers.Clear();
        while (flushBarriers.TryDequeue(out TaskCompletionSource? barrier)) {
            barrier.TrySetCanceled();
        }
        flushSignal.Dispose();
        tokenSource.Dispose();
    }

    internal bool Flush(TimeSpan? timeout = null) {
        if (flushBarriers == null || flushSignal == null || Volatile.Read(ref disposed) != 0) {
            return true;
        }
        TimeSpan wait = timeout ?? TimeSpan.FromSeconds(5);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        flushBarriers.Enqueue(barrier);
        try {
            flushSignal.Set();
        } catch (ObjectDisposedException) {
            return false;
        }
        if (!barrier.Task.Wait(wait)) {
            return false;
        }
        if (notifiers != null) {
            foreach (ChannelNotifier notifier in notifiers.Values) {
                if (!notifier.Flush(wait)) {
                    return false;
                }
            }
        }
        return true;
    }

    public bool TryGet(long characterId, [NotNullWhen(true)] out PlayerInfo? info) {
        if (cache.TryGetValue(characterId, out info)) {
            return true;
        }

        // If data is not cached, fetch from database.
        using GameStorage.Request db = gameStorage.Context();
        info = db.GetPlayerInfo(characterId);
        if (info == null) {
            return false;
        }
        // Two first lookups of one player at once both read it; both take the one that is cached.
        info = cache.GetOrAdd(characterId, info);
        return true;
    }

    // Try to get a cached player by account id and that's online, since we need a ChannelClient to notify.
    // If the player is not cached just return false since it was never online.
    // This is a very specific use case, and should be used with caution, mainly used for account wide mail notifications.
    public bool TryGetByAccountId(long accountId, [NotNullWhen(true)] out PlayerInfo? info) {
        info = cache.Values.FirstOrDefault(player => player.AccountId == accountId && player.Online);
        return info is not null;
    }

    public bool Update(PlayerUpdateRequest request) {
        bool result = UpdateOne(request);
        if (request.HasAdminPermissions) {
            // The permissions belong to the account: its other cached characters take the same value.
            foreach (long characterId in PlayerInfoSiblings.Of(cache.Values, request.CharacterId, (AdminPermissions) request.AdminPermissions)) {
                UpdateOne(new PlayerUpdateRequest {
                    AccountId = request.AccountId,
                    CharacterId = characterId,
                    AdminPermissions = request.AdminPermissions,
                    Async = request.Async,
                });
            }
        }
        return result;
    }

    private bool UpdateOne(PlayerUpdateRequest request) {
        // Lifecycle channel changes (login/logout) and uninitialized test lookups apply immediately; gameplay updates
        // preserve strict FIFO order in the queue, with Async = false waking Sync() immediately without blocking RPCs.
        if (request.HasChannel || events == null) {
            return Update(request, out PlayerInfo? info, out UpdateField type) && Notify(info, type);
        }

        events.Enqueue(request);
        if (!request.Async && Volatile.Read(ref disposed) == 0) {
            try {
                flushSignal?.Set();
            } catch (ObjectDisposedException) { /* shutting down */ }
        }
        return true;
    }

    private void Sync() {
        List<TaskCompletionSource>? barriers = null;
        if (flushBarriers != null) {
            while (flushBarriers.TryDequeue(out TaskCompletionSource? barrier)) {
                (barriers ??= []).Add(barrier);
            }
        }

        if (!events.IsEmpty) {
            var updated = new Dictionary<long, Notification>();
            while (events.TryDequeue(out PlayerUpdateRequest? request)) {
                if (!Update(request, out PlayerInfo? info, out UpdateField type)) {
                    continue;
                }

                if (!updated.ContainsKey(request.CharacterId)) {
                    updated[request.CharacterId] = new Notification(info);
                }
                updated[request.CharacterId].Type |= type;
            }

            foreach ((long _, Notification notification) in updated) {
                Notify(notification.Info, notification.Type);
            }
        }

        if (barriers != null) {
            foreach (TaskCompletionSource barrier in barriers) {
                barrier.TrySetResult();
            }
        }
    }

    // The request is compared with the record at the time it is applied (see ApplyChanged). False: no entry to
    // update, or no field changed.
    private bool Update(PlayerUpdateRequest request, [NotNullWhen(true)] out PlayerInfo? info, out UpdateField type) {
        type = UpdateField.None;
        if (!TryGet(request.CharacterId, out info)) {
            info = null;
            return false;
        }

        PlayerInfoUpdateEvent? @event = info.ApplyChanged(request);
        type = @event?.Type ?? UpdateField.None;
        return @event != null;
    }

    // Applies the request at once, and only while the record still names `expectedChannel`: the compare and the
    // write are one step, so a login on another channel is never overwritten.
    public bool UpdateIfOn(int expectedChannel, PlayerUpdateRequest request) {
        if (!cache.TryGetValue(request.CharacterId, out PlayerInfo? info)) {
            return false;
        }

        if (request is { HasChannel: true, Channel: < 0 } && expectedChannel >= 0 && info.Channel == expectedChannel) {
            ClearRow(info.CharacterId, (short) expectedChannel);
        }

        PlayerInfoUpdateEvent? @event = info.ApplyIfOn(expectedChannel, request);
        return @event != null && Notify(info, @event.Type);
    }

    // The row of a character that leaves without a save after its move's keeps that save's channel, and what reads the
    // row (WebController, the wedding hall) takes it for online. Cleared before the record goes offline: from then on
    // the character may log in on the same channel again, and that login's row must stay.
    private void ClearRow(long characterId, short channel) {
        if (gameStorage == null) { // Uninitialized test lookup
            return;
        }
        try {
            using GameStorage.Request db = gameStorage.Context();
            db.SetCharacterOffline(characterId, channel);
        } catch (Exception ex) {
            // The record goes offline all the same.
            logger.Warning(ex, "The row of character {CharacterId} keeps channel {Channel}", characterId, channel);
        }
    }

    // A channel's logout (channel -1 with from_channel, sent after the session's final save): applied while the
    // record names that channel or is already offline (the World set it so first), each compare and write in one
    // step. False: the record names another channel, a login there since, and the late logout changes nothing.
    public bool ApplyLogout(PlayerUpdateRequest request) {
        if (UpdateIfOn(request.FromChannel, request) || UpdateIfOn(-1, request)) {
            return true;
        }
        return !cache.TryGetValue(request.CharacterId, out PlayerInfo? info) || info.Channel < 0;
    }

    private bool Notify(PlayerInfo info, UpdateField type) {
        var request = new PlayerUpdateRequest {
            AccountId = info.AccountId,
            CharacterId = info.CharacterId,
        };
        request.SetFields(type, info);

        if (notifiers == null) {
            // Uninitialized test lookup without background loops: dispatch directly without blocking.
            DateTime deadline = DateTime.UtcNow + ChannelNotifyDeadline;
            foreach ((int channelId, ChannelClient client) in channels) {
                try {
                    AsyncUnaryCall<PlayerUpdateResponse> call = client.UpdatePlayerAsync(request, deadline: deadline);
                    call.ResponseAsync.ContinueWith(task => {
                        if (task.Exception?.InnerException is RpcException ex) {
                            logger.Warning("[{Error}] Failed to notify channel {Channel} with events: {CharacterId}|{Type}",
                                ex.StatusCode, channelId, info.CharacterId, type);
                        } else if (task.IsFaulted && task.Exception != null) {
                            logger.Warning(task.Exception.InnerException,
                                "Failed to notify channel {Channel} with events: {CharacterId}|{Type}",
                                channelId, info.CharacterId, type);
                        }
                        call.Dispose();
                    }, TaskScheduler.Default);
                } catch (RpcException ex) {
                    logger.Warning("[{Error}] Failed to notify channel {Channel} with events: {CharacterId}|{Type}",
                        ex.StatusCode, channelId, info.CharacterId, type);
                } catch (Exception ex) {
                    logger.Warning(ex, "Failed to notify channel {Channel} with events: {CharacterId}|{Type}",
                        channelId, info.CharacterId, type);
                }
            }
            return true;
        }

        if (Volatile.Read(ref disposed) != 0) {
            return true;
        }

        // Serialize notifications per channel so rapid updates for the same player never overlap or reorder on a
        // channel, while each channel runs independently so one stalled channel never delays healthy channels.
        int seenCount = 0;
        foreach ((int channelId, ChannelClient client) in channels) {
            seenCount++;
            ChannelNotifier notifier = notifiers.GetOrAdd(channelId, id => new ChannelNotifier(id, logger, tokenSource.Token));
            notifier.Enqueue(client, request, type);
        }

        if (notifiers.Count > seenCount) {
            foreach (int channelId in notifiers.Keys) {
                if (!channels.ValidChannel(channelId) && notifiers.TryRemove(channelId, out ChannelNotifier? stale)) {
                    stale.Complete();
                }
            }
        }

        return true;
    }

    private sealed class ChannelNotifier {
        private readonly record struct NotifyItem(ChannelClient? Client, PlayerUpdateRequest? Request, UpdateField Type, TaskCompletionSource? Barrier);

        private readonly int channelId;
        private readonly ILogger logger;
        private readonly CancellationToken ct;
        private readonly System.Threading.Channels.Channel<NotifyItem> queue =
            System.Threading.Channels.Channel.CreateUnbounded<NotifyItem>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task worker;

        public ChannelNotifier(int channelId, ILogger logger, CancellationToken ct) {
            this.channelId = channelId;
            this.logger = logger;
            this.ct = ct;
            worker = Task.Run(DrainAsync);
        }

        public void Enqueue(ChannelClient client, PlayerUpdateRequest request, UpdateField type) {
            queue.Writer.TryWrite(new NotifyItem(client, request, type, null));
        }

        public bool Flush(TimeSpan timeout) {
            if (ct.IsCancellationRequested) {
                return true;
            }
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!queue.Writer.TryWrite(new NotifyItem(null, null, UpdateField.None, barrier))) {
                return true;
            }
            return barrier.Task.Wait(timeout);
        }

        public void Complete() => queue.Writer.TryComplete();

        public void Wait(TimeSpan timeout) {
            try {
                worker.Wait(timeout);
            } catch (AggregateException) { /* ignored */ }
        }

        private async Task DrainAsync() {
            try {
                await foreach (NotifyItem item in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false)) {
                    if (item.Barrier != null) {
                        item.Barrier.TrySetResult();
                        continue;
                    }
                    if (item.Client == null || item.Request == null) {
                        continue;
                    }
                    try {
                        using AsyncUnaryCall<PlayerUpdateResponse> call = item.Client.UpdatePlayerAsync(
                            item.Request, deadline: DateTime.UtcNow + ChannelNotifyDeadline, cancellationToken: ct);
                        await call.ResponseAsync.ConfigureAwait(false);
                    } catch (RpcException ex) {
                        logger.Warning("[{Error}] Failed to notify channel {Channel} with events: {CharacterId}|{Type}",
                            ex.StatusCode, channelId, item.Request.CharacterId, item.Type);
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                        break;
                    } catch (Exception ex) {
                        logger.Warning(ex, "Failed to notify channel {Channel} with events: {CharacterId}|{Type}",
                            channelId, item.Request.CharacterId, item.Type);
                    }
                }
            } catch (OperationCanceledException) {
                // Expected during shutdown.
            } finally {
                while (queue.Reader.TryRead(out NotifyItem remaining)) {
                    remaining.Barrier?.TrySetCanceled();
                }
            }
        }
    }

    private record Notification(PlayerInfo Info) {
        public UpdateField Type;
    }

    public PlayerInfo? GetPlayerInfo(long id) {
        TryGet(id, out PlayerInfo? info);
        return info;
    }

    public PlayerInfo[] GetOnlinePlayerInfos() {
        return cache.Values
            .Where(player => player.Online)
            .ToArray();
    }

    public PlayerInfo[] GetPlayersOnChannel(int channelId) {
        return cache.Values
            .Where(player => player.Channel == channelId)
            .ToArray();
    }
}
