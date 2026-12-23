using System.Net;
using System.Net.Sockets;
using Autofac;
using Maple2.Database.Storage;
using Maple2.Server.Core.Constants;
using Maple2.Model.Game.Event;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace Maple2.Server.Core.Network;

public abstract class Server<T> : BackgroundService, IHealthCheck where T : Session {
    private enum ServerState {
        Unstarted,
        Running,
        Stopped,
    }

    private readonly PacketRouter<T> router;
    private readonly IComponentContext context;

    private ServerState state = ServerState.Unstarted;

    protected readonly ILogger Logger = Log.Logger.ForContext<T>();

    public ushort Port { get; private set; }

    private readonly ServerTableMetadataStorage serverTableMetadataStorage;
    protected readonly Dictionary<int, GameEvent> eventCache;

    private readonly ConnectionLimits limits = new(Target.MaxConnections, Target.MaxConnectionsPerIp, Target.MaxWaitingPerIp);
    private readonly DropLogLimiter refusedLog = new();

    private static readonly TimeSpan AcceptRetry = TimeSpan.FromMilliseconds(100);
    private readonly DropLogLimiter failedLog = new();
    private TcpListener? listener;
    private volatile bool stopping;

    protected Server(ushort port, PacketRouter<T> router, IComponentContext context, ServerTableMetadataStorage serverTableMetadataStorage) {
        Port = port;
        this.router = router;
        this.context = context ?? throw new ArgumentException("null context provided");
        this.serverTableMetadataStorage = serverTableMetadataStorage;
        IEnumerable<GameEvent> gameEvents = this.serverTableMetadataStorage.GetGameEvents();
        eventCache = gameEvents.ToDictionary(gameEvent => gameEvent.Id);
    }

    public abstract void OnConnected(T session);
    public abstract void OnDisconnected(T session);
    protected abstract void AddSession(T session);

    protected override async Task ExecuteAsync(CancellationToken cancellationToken) {
        listener = new TcpListener(Target.BindAddress, Port);
        listener.Start();
        state = ServerState.Running;

        Logger.Information("{Type} started on Port:{Port}", GetType().Name, Port);
        await using CancellationTokenRegistration registry = cancellationToken.Register(() => listener.Stop());
        while (!cancellationToken.IsCancellationRequested && !stopping) {
            TcpClient client;
            try {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            } catch (Exception) when (stopping) {
                break;
            } catch (SocketException ex) when (!cancellationToken.IsCancellationRequested) {
                // This connection ended before it was taken, or the process is out of sockets for now.
                LogFailedAccept(ex);
                await Task.Delay(AcceptRetry, cancellationToken);
                continue;
            }

            try {
                Accept(client);
            } catch (Exception ex) {
                // One connection that cannot be served (it is gone already) ends alone: the server takes the next one.
                LogFailedAccept(ex);
                client.Dispose();
            }
        }
    }

    // The start of a stop: no connection is taken from here on. A player who came in while the others' last saves are
    // written would get none: the process ends beside them.
    public void StopListening() {
        stopping = true;
        try {
            listener?.Stop();
        } catch (Exception ex) {
            Logger.Warning(ex, "The listener did not stop");
        }
    }

    private void LogFailedAccept(Exception ex) {
        if (failedLog.ShouldLog(DateTime.UtcNow, out int failed)) {
            Logger.Warning(ex, "A connection could not be served ({Failed} since the last line)", failed);
        }
    }

    // One accepted connection. Past a limit (ConnectionLimits) it is closed before a session is made for it.
    private void Accept(TcpClient client) {
        IPAddress? address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        if (limits.Refuses(address) is { } limit) {
            client.LingerState = new LingerOption(true, 0);
            client.Close();
            if (refusedLog.ShouldLog(DateTime.UtcNow, out int refused)) {
                Logger.Warning("Refused a connection from {Address}: {Limit} are open ({Refused} refused since the last line)", address, limit, refused);
            }
            return;
        }

        // Else a small packet waits until the client acknowledged the one before, up to the time of a round trip. What
        // waits together goes out in one write (Session.SendWorker), so this makes few more TCP packets.
        client.NoDelay = true;

        var session = context.Resolve<T>(new NamedParameter("tcpClient", client));
        limits.Add(session);
        session.OnPacket += router.OnPacket;

        try {
            AddSession(session);
        } catch {
            session.Dispose();
            throw;
        }
        if (stopping) { // the stop may have closed the sessions before this one was among them
            session.Dispose();
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken) {
        switch (state) {
            case ServerState.Unstarted:
                Logger.Information("{Type} has not been started", GetType().Name);
                break;
            case ServerState.Running:
                state = ServerState.Stopped;
                Logger.Information("{Type} was stopped", GetType().Name);
                break;
            case ServerState.Stopped:
                Logger.Information("{Type} has already been stopped", GetType().Name);
                break;
        }

        return Task.CompletedTask;
    }

    public virtual Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext healthContext, CancellationToken cancellationToken = new()) {
        switch (state) {
            case ServerState.Unstarted:
                return Task.FromResult(HealthCheckResult.Unhealthy("Server has not started."));
            case ServerState.Running:
                return Task.FromResult(HealthCheckResult.Healthy("Server is running."));
            case ServerState.Stopped:
                return Task.FromResult(HealthCheckResult.Unhealthy("Server has been stopped."));
        }

        return Task.FromResult(HealthCheckResult.Unhealthy($"Invalid server state: {state}"));
    }
}
