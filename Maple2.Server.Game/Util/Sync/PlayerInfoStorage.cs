using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Sync;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.Util.Sync;

public class PlayerInfoStorage : IDisposable {
    private static readonly TimeSpan RpcDeadline = TimeSpan.FromSeconds(5);
    private static readonly int[] RetryDelaysMs = [50, 150];

    private readonly record struct OutboundItem(PlayerUpdateRequest? Request, TaskCompletionSource? Barrier);

    private readonly WorldClient world;
    private readonly bool inlineSend;
    private readonly Channel<OutboundItem> outbound;
    private readonly CancellationTokenSource disposeCts;
    private readonly CancellationToken disposeToken;
    private int workerStarted;
    private int disposed;
    private Task? workerTask;

    // TODO: Just using dictionary for now, might need eviction at some point (LRUCache)
    private readonly ConcurrentDictionary<long, PlayerInfo> cache;
    private readonly ConcurrentDictionary<long, IDictionary<int, PlayerInfoListener>> listeners;

    private readonly ILogger logger = Log.ForContext<PlayerInfoStorage>();

    // private readonly ConcurrentDictionary<Key, IDictionary<PlayerInfoUpdateEvent.Type, PlayerSubscriber>> subscribers;

    public PlayerInfoStorage(WorldClient world) : this(world, inlineSend: false) { }

    internal PlayerInfoStorage(WorldClient world, bool inlineSend) {
        this.world = world;
        this.inlineSend = inlineSend;
        outbound = System.Threading.Channels.Channel.CreateUnbounded<OutboundItem>(new UnboundedChannelOptions { SingleReader = true });
        disposeCts = new CancellationTokenSource();
        disposeToken = disposeCts.Token;

        cache = new ConcurrentDictionary<long, PlayerInfo>();
        listeners = new ConcurrentDictionary<long, IDictionary<int, PlayerInfoListener>>();
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref disposed, 1) != 0) {
            return;
        }
        outbound.Writer.TryComplete();
        disposeCts.Cancel();
        try {
            Volatile.Read(ref workerTask)?.Wait(TimeSpan.FromSeconds(1));
        } catch (AggregateException) { /* ignored */ }
        disposeCts.Dispose();
    }

    public bool GetOrFetch(long characterId, [NotNullWhen(true)] out PlayerInfo? info,
                           [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) {
        if (cache.TryGetValue(characterId, out info)) {
            return true;
        }
        // A name lookup that found no character gives id 0 (a whisper to an unknown name): that is a normal not-found,
        // not a request the World would refuse. The caller is logged so a lookup that should never see id 0 can be found.
        if (characterId <= 0) {
            logger.Debug("No PlayerInfo for character id {CharacterId} (from {CallerFile}:{CallerLine})",
                characterId, Path.GetFileName(callerFile), callerLine);
            return false;
        }

        // Fetch PlayerInfo from World server.
        try {
            PlayerInfoResponse response = world.PlayerInfo(new PlayerInfoRequest {
                CharacterId = characterId,
            });
            var characterInfo = new CharacterInfo(response.AccountId, response.CharacterId, response.Name, response.Motto, response.Picture, (Gender) response.Gender, (Job) response.Job, (short) response.Level) {
                GearScore = response.GearScore,
                CurrentHp = response.Health.CurrentHp,
                TotalHp = response.Health.TotalHp,
                MapId = response.MapId,
                RoomId = response.RoomId,
                DungeonId = response.DungeonId,
                Channel = (short) response.Channel,
                UpdateTime = response.UpdateTime,
                GuildName = response.GuildName,
                GuildId = response.GuildId,
                MentorRole = (MentorRole) response.MentorRole,
                DeathState = (DeathState) response.DeathState,
            };
            var trophy = new AchievementInfo {
                Adventure = response.Trophy.Adventure,
                Combat = response.Trophy.Combat,
                Lifestyle = response.Trophy.Lifestyle,
            };

            info = new PlayerInfo(characterInfo, response.Home.Name, trophy, response.Clubs.Select(club => club.Id).ToList()) {
                PlotMapId = response.Home.MapId,
                PlotNumber = response.Home.PlotNumber,
                ApartmentNumber = response.Home.ApartmentNumber,
                PlotExpiryTime = response.Home.ExpiryTime.Seconds,
                PremiumTime = response.PremiumTime,
                LastOnlineTime = response.LastOnlineTime,
                AccountAdminPermissions = (AdminPermissions) response.AdminPermissions,
                DungeonEnterLimits = response.DungeonEnterLimits.ToDictionary(limit => limit.DungeonId, limit => (DungeonEnterLimit) limit.Limit),
            };

            cache[characterId] = info;
            return true;
        } catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound) {
            return false;
        } catch (RpcException ex) {
            logger.Error("Failed to fetch PlayerInfo for {CharacterId} (from {CallerFile}:{CallerLine}): {Status}",
                characterId, Path.GetFileName(callerFile), callerLine, ex.Status);
            return false;
        }
    }

    public void Listen(long characterId, PlayerInfoListener listener) {
        if (!listeners.ContainsKey(characterId)) {
            listeners[characterId] = new ConcurrentDictionary<int, PlayerInfoListener>();
        }

        listeners[characterId][listener.GetHashCode()] = listener;
    }

    public void SendUpdate(PlayerUpdateRequest request) {
        try {
            //PlayerInfoCache
            world.UpdatePlayer(request, deadline: DateTime.UtcNow + RpcDeadline);
        } catch (RpcException) { /* ignored */ }
    }

    // Non-blocking FIFO dispatch for gameplay updates: keeps strict send order without stalling the field thread
    // or holding session locks across gRPC.
    public void SendUpdateAsync(PlayerUpdateRequest request) {
        if (Volatile.Read(ref disposed) != 0) {
            return;
        }
        if (inlineSend) {
            SendUpdateAsyncInline(request);
            return;
        }
        EnsureWorkerStarted();
        outbound.Writer.TryWrite(new OutboundItem(request, null));
    }

    internal bool Flush(TimeSpan? timeout = null) {
        if (inlineSend || Volatile.Read(ref disposed) != 0) {
            return true;
        }
        EnsureWorkerStarted();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!outbound.Writer.TryWrite(new OutboundItem(null, barrier))) {
            return false;
        }
        try {
            return barrier.Task.Wait(timeout ?? TimeSpan.FromSeconds(5));
        } catch (AggregateException) {
            return false;
        }
    }

    private void EnsureWorkerStarted() {
        if (Volatile.Read(ref disposed) != 0) {
            return;
        }
        if (Interlocked.CompareExchange(ref workerStarted, 1, 0) == 0) {
            Volatile.Write(ref workerTask, Task.Run(DrainOutboundAsync));
        }
    }

    private void SendUpdateAsyncInline(PlayerUpdateRequest request) {
        try {
            using AsyncUnaryCall<PlayerUpdateResponse> call = world.UpdatePlayerAsync(request, deadline: DateTime.UtcNow + RpcDeadline, cancellationToken: disposeToken);
            call.ResponseAsync.GetAwaiter().GetResult();
        } catch (RpcException) { /* ignored */ }
    }

    private static bool IsTransient(StatusCode statusCode) => statusCode is
        StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Aborted or StatusCode.Internal;

    private async Task DrainOutboundAsync() {
        try {
            await foreach (OutboundItem item in outbound.Reader.ReadAllAsync(disposeToken).ConfigureAwait(false)) {
                if (item.Barrier != null) {
                    item.Barrier.TrySetResult();
                    continue;
                }
                if (item.Request == null) {
                    continue;
                }
                for (int attempt = 0; ; attempt++) {
                    try {
                        using AsyncUnaryCall<PlayerUpdateResponse> call = world.UpdatePlayerAsync(
                            item.Request, deadline: DateTime.UtcNow + RpcDeadline, cancellationToken: disposeToken);
                        await call.ResponseAsync.ConfigureAwait(false);
                        break;
                    } catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && Volatile.Read(ref disposed) != 0) {
                        return;
                    } catch (RpcException ex) when (attempt < RetryDelaysMs.Length && IsTransient(ex.StatusCode) && Volatile.Read(ref disposed) == 0) {
                        await Task.Delay(RetryDelaysMs[attempt], disposeToken).ConfigureAwait(false);
                    } catch (RpcException ex) {
                        logger.Warning("[{Status}] Dropped PlayerUpdateRequest for {CharacterId} after {Attempts} attempt(s)",
                            ex.StatusCode, item.Request.CharacterId, attempt + 1);
                        break;
                    } catch (OperationCanceledException) when (Volatile.Read(ref disposed) != 0) {
                        return;
                    } catch (Exception ex) {
                        logger.Warning(ex, "Failed to dispatch async PlayerUpdateRequest for {CharacterId}", item.Request.CharacterId);
                        break;
                    }
                }
            }
        } catch (OperationCanceledException) {
            // Expected during shutdown.
        } catch (ObjectDisposedException) {
            // Expected during shutdown.
        } finally {
            while (outbound.Reader.TryRead(out OutboundItem remaining)) {
                remaining.Barrier?.TrySetCanceled();
            }
        }
    }

    public bool ReceiveUpdate(PlayerUpdateRequest request) {
        if (cache.TryGetValue(request.CharacterId, out PlayerInfo? info)) {
            PlayerInfoUpdateEvent? @event = info.ApplyChanged(request);
            if (@event == null) {
                return false; // No fields changed
            }
            return Notify(info, @event.Type);
        }

        if (!GetOrFetch(request.CharacterId, out info)) {
            return false; // Character does not exist
        }

        // GetOrFetch already read the latest snapshot from World; apply any delta under lock and notify every
        // field carried by the request so listeners never miss fields World already had (while avoiding UpdateField.All
        // wiping ClubIds on partial updates).
        info.ApplyChanged(request);
        UpdateField notifyType = PlayerInfoUpdateEvent.PresentFields(request);
        return notifyType != UpdateField.None && Notify(info, notifyType);
    }

    private bool Notify(PlayerInfo info, UpdateField type) {
        if (!listeners.TryGetValue(info.CharacterId, out IDictionary<int, PlayerInfoListener>? dict)) {
            return false;
        }

        int called = 0;
        foreach ((int id, PlayerInfoListener listener) in dict) {
            if ((listener.Type & type) == default) {
                continue;
            }

            // One listener that fails (a session that is gone) must not keep the others from their update.
            bool completed;
            try {
                completed = listener.Callback(type, info);
            } catch (Exception ex) {
                logger.Error(ex, "PlayerInfo listener for {CharacterId} failed on {Type}", info.CharacterId, type);
                continue;
            }
            called++;
            if (completed) {
                dict.Remove(id, out _);
            }
        }
        if (type.HasFlag(UpdateField.Map)) {
            logger.Debug("PlayerInfo {CharacterId} map {MapId} ({Type}): {Count} listeners", info.CharacterId, info.MapId, type, called);
        }
        return true;
    }
}
