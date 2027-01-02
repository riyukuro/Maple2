using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Health.V1;
using Grpc.Net.Client;
using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Modules;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Sync;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World.Containers;

public class ChannelClientLookup : IEnumerable<(int, ChannelClient)> {
#if DEBUG
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(1);
#else
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(5);
#endif

    private WorldServer worldServer = null!;
    private PlayerInfoLookup playerInfoLookup = null!;

    private enum ChannelStatus {
        Active,
        Inactive,
        Pending,
    }

    public void InjectDependencies(WorldServer worldSv, PlayerInfoLookup playerInfo) {
        worldServer = worldSv;
        playerInfoLookup = playerInfo;
    }

    private readonly ConcurrentDictionary<int, Channel> channels = [];

    // How long a channel whose Game server has not answered yet keeps its id (ChannelRegisterRules.StartGraceMs);
    // tests set a short one.
    public long StartGraceMs { get; init; } = ChannelRegisterRules.StartGraceMs;
    // Sent with every call to a Game server (GRPC_SECRET; empty = none).
    public string GrpcSecret { get; init; } = Target.GrpcSecret;

    private readonly ILogger logger = Log.ForContext<ChannelClientLookup>();

    // Count and Keys: the channels of the server list. What every player gets goes over the lookup itself (its enumerator,
    // TellAll, AskAll), which has the instanced-content channel too: players in homes and dungeons are on that one.
    public int Count => channels.Values.Count(ch => ch is { InstancedContent: false, Status: ChannelStatus.Active });

    public IEnumerable<int> Keys {
        get {
            foreach (Channel channel in channels.Values.Where(ch => ch is { InstancedContent: false, Status: ChannelStatus.Active })) {
                yield return channel.Id;
            }
        }
    }

    // A Game server names its channel id: one that already runs (it ran before this World server started), or one
    // started for that id (GAME_CHANNEL). A channel this World server has for that same Game server is left as it
    // is (known); an id that is free is registered for it, which is what a World server sees after its restart; an
    // inactive channel of another Game server on the same address is given to it, as FindOrCreateChannelByIp gives
    // one to a Game server that names no id; an id that another Game server holds (pending or active) is refused
    // (channel -1).
    public (ushort gamePort, int grpcPort, int channel, bool known) Register(string gameIp, string grpcGameIp, bool instancedContent, int requested, string instance) {
        lock (registerLock) {
            if (channels.TryGetValue(requested, out Channel? existing)) {
                if (!ChannelRegisterRules.SameServer(existing.Instance, instance)) {
                    if (existing.Status != ChannelStatus.Inactive || existing.InstancedContent != instancedContent ||
                        existing.Endpoint.Address.ToString() != gameIp) {
                        return (0, 0, -1, false);
                    }
                    existing.Pending();
                    existing.Instance = instance;
                    return (existing.GamePort, existing.GrpcPort, existing.Id, false);
                }
                // A channel that was marked inactive lost its players here: it is reported again as well.
                if (existing.Status == ChannelStatus.Inactive) {
                    existing.Pending();
                    return (existing.GamePort, existing.GrpcPort, existing.Id, false);
                }
                // A Game server that is still starting registers again every few seconds (until its host has
                // started, then through WorldLink): each register starts its grace again, so a slow start keeps its
                // id and only one that stopped answering loses it.
                if (existing.Status == ChannelStatus.Pending) {
                    existing.Pending();
                }
                return (existing.GamePort, existing.GrpcPort, existing.Id, true);
            }

            (ushort gamePort, int grpcPort, int channel) = AddChannel(gameIp, grpcGameIp, instancedContent, instance, requested);
            return (gamePort, grpcPort, channel, false);
        }
    }

    private readonly object registerLock = new();

    public (ushort gamePort, int grpcPort, int channel) FindOrCreateChannelByIp(string gameIp, string grpcGameIp, bool instancedContent, string instance = "") {
        // An inactive channel on the same address is given to the new Game server. Looked up and taken under the
        // lock: two Game servers that start together do not both get it.
        lock (registerLock) {
            Channel? activeChannel = channels.Values.FirstOrDefault(channel =>
                channel.Endpoint.Address.ToString() == gameIp &&
                channel.Status is ChannelStatus.Inactive &&
                channel.InstancedContent == instancedContent);

            if (activeChannel is not null) {
                activeChannel.Pending();
                activeChannel.Instance = instance;
                return (activeChannel.GamePort, activeChannel.GrpcPort, activeChannel.Id);
            }

            return AddChannel(gameIp, grpcGameIp, instancedContent, instance, null);
        }
    }

    /// Gets the ID of the first active, non-instanced content channel.
    /// <returns>
    /// The channel ID if an active, non-instanced content channel is found; otherwise returns -1.
    /// </returns>
    public int FirstChannel() {
        foreach (Channel channel in channels.Values.Where(ch => ch.Status is ChannelStatus.Active && !ch.InstancedContent)) {
            return channel.Id;
        }

        return -1;
    }

    public bool TryGetInstancedChannelId(out int channelId) {
        foreach (Channel channel in channels.Values.Where(ch => ch.Status is ChannelStatus.Active && ch.InstancedContent)) {
            channelId = channel.Id;
            return true;
        }

        channelId = -1;
        return false;
    }

    // The channel dungeon rooms are made on, closed on and asked about (a solo room, a party's room, a matched room):
    // the instanced-content channel while one is active, else the first channel, as on a server without one.
    public int RoomChannel() {
        return PickRoomChannel(TryGetInstancedChannelId(out int instanced) ? instanced : null, FirstChannel());
    }

    public static int PickRoomChannel(int? activeInstanced, int firstChannel) {
        return activeInstanced ?? firstChannel;
    }

    public bool ValidChannel(int channel) {
        return channel >= 0 && channels.ContainsKey(channel);
    }

    // An instanced-content channel (it runs dungeons only, not a channel of the server list).
    public bool IsInstanced(int channel) {
        return channels.TryGetValue(channel, out Channel? entry) && entry.InstancedContent;
    }

    // A channel of the server list the World has, active or not; an instanced-content channel is not one.
    public bool HasListedChannel(int channel) {
        return channels.TryGetValue(channel, out Channel? entry) && !entry.InstancedContent;
    }

    public bool TryGetClient(int channel, [NotNullWhen(true)] out ChannelClient? client) {
        // One lookup: the channel's monitor may remove the entry at any time.
        client = channel >= 0 && channels.TryGetValue(channel, out Channel? entry) ? entry.Client : null;
        return client != null;
    }

    public bool TryGetActiveEndpoint(int channelId, [NotNullWhen(true)] out IPEndPoint? endpoint) {
        if (!ValidChannel(channelId) || !channels.TryGetValue(channelId, out Channel? channel) || channel.Status is ChannelStatus.Inactive) {
            endpoint = null;
            return false;
        }

        endpoint = channel.Endpoint;
        return true;
    }

    private (ushort gamePort, int grpcPort, int channel) AddChannel(string gameIp, string grpcGameIp, bool instancedContent, string instance, int? requested) {
        int channelId = ChannelRegisterRules.Pick(channels.Keys.ToHashSet(), instancedContent, requested);
        if (channelId < 0) {
            logger.Error("No channel id for {GameIp} (instanced content: {Instanced}, asked for: {Requested})", gameIp, instancedContent, requested);
            return (0, 0, -1);
        }

        int newGamePort = Target.BaseGamePort + channelId;
        int newGrpcChannelPort = Target.BaseGrpcChannelPort + channelId;

        IPAddress ipAddress = IPAddress.Parse(gameIp);
        IPEndPoint gameEndpoint = new IPEndPoint(ipAddress, newGamePort);

        Uri grpcUri;

        bool isDocker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        if (isDocker) {
            // When running in Docker, use the provided grpcGameIp as hostnames
            grpcUri = new Uri($"http://{grpcGameIp}:{newGrpcChannelPort}");
        } else {
            // Outside of Docker, parse the IP addresses normally
            IPAddress grpcIpAddress = IPAddress.Parse(grpcGameIp);
            grpcUri = new Uri($"http://{grpcIpAddress}:{newGrpcChannelPort}");
        }

        GrpcChannel grpcChannel = GrpcChannel.ForAddress(grpcUri);
        CallInvoker calls = grpcChannel.WithGrpcSecret(GrpcSecret);
        var client = new ChannelClient(calls.Intercept(DefaultDeadline.Channel));
        var healthClient = new Health.HealthClient(calls);
        var activeChannel = new Channel(ChannelStatus.Pending, channelId, instancedContent, gameEndpoint, client, healthClient, (ushort) newGamePort, newGrpcChannelPort) {
            Instance = instance,
        };
        if (!channels.TryAdd(channelId, activeChannel)) {
            logger.Error("Failed to add channel {Channel}", channelId);
            return (0, 0, -1);
        }

        var cancel = new CancellationTokenSource();
        Task.Factory.StartNew(() => MonitorChannel(activeChannel, cancel), cancellationToken: cancel.Token);

        return ((ushort) newGamePort, newGrpcChannelPort, channelId);
    }

    private async Task MonitorChannel(Channel channel, CancellationTokenSource cancellationTokenSource) {
        CancellationToken cancellationToken = cancellationTokenSource.Token;
        logger.Information("Begin monitoring game channel: {Channel} for {EndPoint}", channel.Id, channel.Endpoint);

        do {
            TimeSpan nextCheck = MonitorInterval;
            try {
                HealthCheckResponse response = await channel.Health.CheckAsync(new HealthCheckRequest(), deadline: DateTime.UtcNow.AddSeconds(5),
                    cancellationToken: cancellationToken);
                switch (response.Status) {
                    case HealthCheckResponse.Types.ServingStatus.Serving:
                        lock (registerLock) {
                            channel.FailedChecks = 0;
                        }
                        if (SetStatusIf(channel, ch => ch.Status is ChannelStatus.Inactive or ChannelStatus.Pending, ChannelStatus.Active)) {
                            logger.Information("Channel {Channel} has become active", channel.Id);
                            Active(channel);
                        }
                        break;
                    default:
                        if (EndIf(channel, ch => ch.Status is ChannelStatus.Active || ch.Status is ChannelStatus.Pending && ch.StartOver(StartGraceMs))) {
                            Inactive(channel);
                            logger.Information("Channel {Channel} has become inactive due to {Status}", channel.Id, response.Status);
#if !DEBUG
                            await cancellationTokenSource.CancelAsync();
#endif
                        }
                        break;
                }
            } catch (Exception ex) {
                // Any other error counts as a missed check too: one that ended this loop would leave the channel active
                // and its players online for good, with nobody checking it.
                StatusCode status = (ex as RpcException)?.StatusCode ?? StatusCode.Unknown;
                if (ex is not RpcException) {
                    logger.Error(ex, "Monitoring channel {Channel} failed", channel.Id);
                } else if (status != StatusCode.Unavailable) {
                    logger.Warning("{Error} monitoring channel {Channel}", ex.Message, channel.Id);
                }
                // A Game server that is still starting does not answer yet: its channel stays pending (its id is
                // not given to another Game server) until the start grace is over.
                // One that served goes out at the last of FailedChecksToEnd failures in a row; until then it stays
                // active and is asked again soon.
                bool wasActive = false;
                bool startOver = false;
                int failedChecks = 0;
                lock (registerLock) {
                    if (channel.Status is ChannelStatus.Active) {
                        failedChecks = ++channel.FailedChecks;
                        if (ChannelRegisterRules.UnansweredCheckEndsChannel(true, failedChecks, 0)) {
                            wasActive = true;
                            channel.Status = ChannelStatus.Inactive;
                        }
                    } else if (channel.Status is ChannelStatus.Pending && channel.StartOver(StartGraceMs)) {
                        startOver = true;
                        channel.Status = ChannelStatus.Inactive;
                    } else if (channel.Status is not ChannelStatus.Pending) {
                        channel.Status = ChannelStatus.Inactive;
                    }
#if !DEBUG
                    if (wasActive || startOver) {
                        Remove(channel);
                    }
#endif
                }
                if (failedChecks > 0) {
                    logger.Warning("Channel {Channel} did not answer a health check ({Failed} of {Limit}: {Status})", channel.Id, failedChecks,
                        ChannelRegisterRules.FailedChecksToEnd, status);
                }
                if (wasActive) {
                    logger.Information("Channel {Channel} has become inactive", channel.Id);
                    Inactive(channel);
                } else if (failedChecks > 0) {
                    nextCheck = TimeSpan.FromMilliseconds(Math.Min(ChannelRegisterRules.RecheckMs, MonitorInterval.TotalMilliseconds));
                } else if (startOver) {
                    // A Game server that never answered (it stopped while it started) frees its id, as one that
                    // served and stopped does: else its entry stays until the World server restarts.
                    logger.Information("Channel {Channel} did not answer within its start grace", channel.Id);
                }
                // A Debug build keeps the entry inactive with its monitor running (see EndIf).
#if !DEBUG
                if (wasActive || startOver) {
                    await cancellationTokenSource.CancelAsync();
                }
#endif
            }

            try {
                await Task.Delay(nextCheck, cancellationToken);
            } catch (OperationCanceledException) {
                // Handle cancellation gracefully
                break;
            }
        } while (!cancellationToken.IsCancellationRequested);
        logger.Warning("End monitoring game channel: {Channel} for {EndPoint}", channel.Id, channel.Endpoint);
        // Already removed when it went inactive (Release); kept as a safety. This entry only: a new one registered
        // under the same id since is kept.
        Remove(channel);
    }

    private void Remove(Channel channel) {
        channels.TryRemove(new KeyValuePair<int, Channel>(channel.Id, channel));
    }

    public IEnumerator<(int, ChannelClient)> GetEnumerator() {
        foreach (Channel channel in channels.Values.Where(ch => ch.Status is ChannelStatus.Active)) {
            yield return (channel.Id, channel.Client);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() {
        return GetEnumerator();
    }

    // Tells every active channel of a change the World server has already made. A channel that does not take it is
    // logged; the others are still told, and the caller goes on (the change is not undone by a missing notice).
    public void TellAll(string what, Action<int, ChannelClient> tell) {
        foreach ((int channelId, ChannelClient client) in this) {
            try {
                tell(channelId, client);
            } catch (Exception ex) {
                logger.Error(ex, "Channel {Channel} not told of {What}", channelId, what);
            }
        }
    }

    // Asks every active channel at once and gives their answers in channel order: one that hangs until its deadline holds
    // up its own answer only, the others have the request by then. An answer is missing where the call failed (Error).
    // It returns when all have answered or failed, so what a caller asks next comes after this on every channel. The
    // calls run at the same time on threads of their own: ask changes nothing they share.
    public IReadOnlyList<(int Channel, T? Answer, Exception? Error)> AskAll<T>(Func<int, ChannelClient, T> ask) where T : class {
        List<Task<(int Channel, T? Answer, Exception? Error)>> asked = [];
        foreach ((int channelId, ChannelClient client) in this) {
            asked.Add(Task.Run<(int, T?, Exception?)>(() => {
                try {
                    return (channelId, ask(channelId, client), null);
                } catch (Exception ex) {
                    return (channelId, null, ex);
                }
            }));
        }
        return Task.WhenAll(asked).GetAwaiter().GetResult().OrderBy(answer => answer.Channel).ToList();
    }

    // A channel that became inactive (its game server is gone).
    public event Action<int>? ChannelInactive;

    // The monitor changes a channel's status under the registration lock, as the two takers (Register and
    // FindOrCreateChannelByIp) do: a channel taken a moment before is not set back by a check made before it was taken.
    private bool SetStatusIf(Channel channel, Func<Channel, bool> when, ChannelStatus status) {
        lock (registerLock) {
            if (!when(channel)) {
                return false;
            }
            channel.Status = status;
            return true;
        }
    }

    // Sets a channel inactive when it is to end. A Release build removes its entry in the same step, so neither
    // taker hands this entry, whose monitor ends, to a new Game server: a new one for the id gets an entry and a
    // monitor of its own. A Debug build keeps the entry (inactive, monitor running) for a Game server that comes
    // back on the same address; a Game server on another address cannot take that id until the World server
    // restarts.
    private bool EndIf(Channel channel, Func<Channel, bool> when) {
        lock (registerLock) {
            if (!when(channel)) {
                return false;
            }
            channel.Status = ChannelStatus.Inactive;
#if !DEBUG
            Remove(channel);
#endif
            return true;
        }
    }

    // The status is already set (SetStatusIf, EndIf); these tell the rest of the World server.
    // Each step runs whatever the ones before did: the caller still has the monitor to end.
    private void Inactive(Channel channel) {
        // One handler that fails does not keep the others (rooms, matches) from ending theirs.
        foreach (Action<int> handler in ChannelInactive?.GetInvocationList().Cast<Action<int>>() ?? []) {
            Step(() => handler(channel.Id));
        }
        Step(() => UpdateAllPlayersToOffline(channel.Id));
        Step(() => UpdateChannels(channel.Id));

        void Step(Action step) {
            try {
                step();
            } catch (Exception ex) {
                logger.Error(ex, "Channel {Channel} inactive handler failed", channel.Id);
            }
        }
    }

    private void Active(Channel channel) {
        UpdateChannels(channel.Id);
        // Load custom string boards. A failed replay leaves the channel up, as the banner's below.
        try {
            foreach ((int id, string message) in worldServer.GetCustomStringBoards()) {
                channel.Client.Admin(new AdminRequest {
                    AddStringBoard = new AdminRequest.Types.AddStringBoard {
                        Id = id,
                        Message = message,
                    },
                });
            }
        } catch (RpcException ex) {
            logger.Warning(ex, "Channel {Channel}: string board replay failed", channel.Id);
        }
        try {
            channel.Client.Admin(new AdminRequest { RatesState = worldServer.RatesReplay() });
        } catch (RpcException ex) {
            logger.Warning(ex, "Channel {Channel}: rates replay failed", channel.Id);
        }
        // The notice banner, when on (a new channel starts with it off). A failed replay leaves the channel up.
        if (worldServer.NoticeConfig().banner) {
            try {
                channel.Client.Admin(new AdminRequest {
                    Notice = new AdminRequest.Types.Notice {
                        Kind = NoticeRules.Banner,
                        Action = NoticeRules.On,
                    },
                });
            } catch (RpcException ex) {
                logger.Warning(ex, "Channel {Channel}: notice banner replay failed", channel.Id);
            }
        }
        // The planned restart; also that there is none any more, for a channel that ran on while the World started again.
        if (worldServer.RestartReplay() is { } restart) {
            try {
                channel.Client.Admin(new AdminRequest { RestartState = restart });
            } catch (RpcException ex) {
                logger.Warning(ex, "Channel {Channel}: restart replay failed", channel.Id);
            }
        }
    }

    // The other channels are told through the lookup's queue of each: one that hangs delays neither the players after it
    // nor the others.
    private void UpdateAllPlayersToOffline(int channelId) {
        foreach (PlayerInfo playerInfo in playerInfoLookup.GetPlayersOnChannel(channelId)) {
            // Compared and written in one step: a player who logged in on another channel since the list was
            // read stays online there, and the other channels are not told otherwise.
            playerInfoLookup.UpdateIfOn(channelId, new PlayerUpdateRequest {
                AccountId = playerInfo.AccountId,
                CharacterId = playerInfo.CharacterId,
                LastOnlineTime = DateTime.UtcNow.ToEpochSeconds(),
                Channel = -1,
            });
        }
    }

    private void UpdateChannels(int exclueChannelBroadcast = -1) {
        foreach ((int id, ChannelClient channelClient) in this) {
            if (id == exclueChannelBroadcast) {
                continue;
            }

            List<int> channelList = channels.Values.Where(ch => ch.Status is ChannelStatus.Active && !ch.InstancedContent).Select(ch => ch.Id).ToList();
            // A channel that does not answer is skipped: the others still get the list.
            try {
                channelClient.UpdateChannels(new Maple2.Server.Channel.Service.ChannelsUpdateRequest {
                    Channels = {
                        channelList,
                    },
                });
            } catch (RpcException ex) {
                logger.Warning("{Error} sending the channel list to channel {Channel}", ex.Message, id);
            }
        }
    }

    private class Channel {
        public ChannelStatus Status { get; set; }
        // When the channel became pending (Environment.TickCount64).
        private long pendingSince = Environment.TickCount64;
        // Whether a pending channel's start grace is over (ChannelRegisterRules.StartGraceMs).
        public bool StartOver(long graceMs) => ChannelRegisterRules.UnansweredCheckEndsChannel(false, 0, Environment.TickCount64 - pendingSince, graceMs);
        // The health checks in a row the channel did not answer while active (changed under the registration lock).
        public int FailedChecks { get; set; }

        public void Pending() {
            Status = ChannelStatus.Pending;
            pendingSince = Environment.TickCount64;
            FailedChecks = 0;
        }
        // Names the Game server process that holds this channel.
        public string Instance { get; set; } = string.Empty;

        public readonly int Id;
        public readonly bool InstancedContent;

        public readonly IPEndPoint Endpoint;
        public readonly ushort GamePort;
        public readonly int GrpcPort;

        public readonly ChannelClient Client;
        public readonly Health.HealthClient Health;

        public Channel(ChannelStatus status, int id, bool instancedContent, IPEndPoint endpoint, ChannelClient client, Health.HealthClient health, ushort gamePort, int grpcPort) {
            Status = status;
            Id = id;
            InstancedContent = instancedContent;
            Endpoint = endpoint;
            Client = client;
            Health = health;
            GamePort = gamePort;
            GrpcPort = grpcPort;
        }
    }
}
