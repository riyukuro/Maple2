using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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
    private readonly Task syncTask;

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
        tokenSource.Cancel();
        try {
            syncTask.Wait(TimeSpan.FromSeconds(1));
        } catch (AggregateException) { /* ignored */ }
        while (flushBarriers.TryDequeue(out TaskCompletionSource? barrier)) {
            barrier.TrySetCanceled();
        }
        flushSignal.Dispose();
        tokenSource.Dispose();
    }

    internal bool Flush(TimeSpan? timeout = null) {
        if (flushBarriers == null || flushSignal == null || tokenSource.IsCancellationRequested) {
            return true;
        }
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        flushBarriers.Enqueue(barrier);
        try {
            flushSignal.Set();
        } catch (ObjectDisposedException) {
            return false;
        }
        return barrier.Task.Wait(timeout ?? TimeSpan.FromSeconds(5));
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
        if (!request.Async) {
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

        PlayerInfoUpdateEvent? @event = info.ApplyIfOn(expectedChannel, request);
        return @event != null && Notify(info, @event.Type);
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

        // Forward all updates to channels asynchronously with a bounded deadline so one stalled channel never
        // blocks World or delays healthy channels.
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
