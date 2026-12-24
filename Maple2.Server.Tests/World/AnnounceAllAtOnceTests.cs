using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Model.Metadata;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using TimeEventRequest = Maple2.Server.Channel.Service.TimeEventRequest;
using TimeEventResponse = Maple2.Server.Channel.Service.TimeEventResponse;

namespace Maple2.Server.Tests.World;

// What the World tells every channel (chat lines, field boss, field war, global portal) goes to all of them at once:
// a Game server that hangs keeps it from no other. Lines of one player keep their order on every channel.
public class AnnounceAllAtOnceTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        private readonly List<string> heard = [];
        // Set: a call is not answered before this is, and fails then.
        public ManualResetEventSlim? Hang;
        // Called before each chat line is taken.
        public Action? OnChat;

        public string[] Heard {
            get {
                lock (heard) {
                    return heard.ToArray();
                }
            }
        }

        public override ChatResponse Chat(ChatRequest request, CallOptions options) {
            OnChat?.Invoke();
            Hear($"{request.ChatCase} {request.Message}");
            return new ChatResponse();
        }

        public override TimeEventResponse TimeEvent(TimeEventRequest request, CallOptions options) {
            // The rooms of a portal are made on one channel before the announce.
            if (request.GetField == null) {
                Hear(request.TimeEventCase.ToString());
            }
            return new TimeEventResponse();
        }

        private void Hear(string what) {
            if (Hang != null) {
                Hang.Wait(TimeSpan.FromSeconds(30));
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, "hangs"));
            }
            lock (heard) {
                heard.Add(what);
            }
        }
    }

    private FakeChannel[] all = null!;
    private ChannelClientLookup channels = null!;
    private WorldService service = null!;

    // Channel 0 is the instanced-content one (homes and dungeons), 1 and 2 are listed.
    [SetUp]
    public void SetUp() {
        all = [new FakeChannel(), new FakeChannel(), new FakeChannel()];
        channels = new ChannelClientLookup();
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        for (int id = 0; id < all.Length; id++) {
            entries[id] = Activator.CreateInstance(channelType, Any, null,
                [active, id, id == 0, new IPEndPoint(IPAddress.Loopback, 0), all[id], null, (ushort) 0, 0], null)!;
        }
        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, channels);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, new LoggerConfiguration().CreateLogger());
    }

    private void Chat(ChatRequest request) => service.Chat(request, null!).GetAwaiter().GetResult();

    private static ChatRequest WorldLine(string message) => new() {
        AccountId = 11, CharacterId = 11, Name = "sender", Message = message, Channel = 1, World = new ChatRequest.Types.World(),
    };

    private WorldBossManager Boss() => new(new WorldBossMetadata(1000, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1),
        TimeSpan.Zero, TimeSpan.FromMinutes(5), [2000084], [100], [23000013], 1000, true, false, 1, false, false), 1, 0, 0) { ChannelClients = channels };

    private GlobalPortalManager Portal() => new(new GlobalPortalMetadata(90000401, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1),
        TimeSpan.Zero, TimeSpan.FromMinutes(5), "", "", [new GlobalPortalMetadata.Field("", 2000001, 1)]), 1, 0) {
        ChannelClients = channels, GameStorage = null!, ServerTableMetadata = null!,
    };

    private static readonly FieldWarMetadata War = new(1, 1, 100, 2020061, 0, 0);
    private static readonly DateTimeOffset WarClose = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // One Game server hangs: the ones before and after it have the call while it still does.
    private void HoldsUpNoOther(int hanging, string heard, Action tell) {
        using var end = new ManualResetEventSlim();
        all[hanging].Hang = end;
        Task call = Task.Run(tell);
        try {
            Assert.That(() => all.Where((_, id) => id != hanging).SelectMany(channel => channel.Heard).ToArray(),
                Is.EqualTo(new[] { heard, heard }).After(10000, 20));
            Assert.That(call.IsCompleted, Is.False);
        } finally {
            end.Set();
        }
        Assert.DoesNotThrow(() => call.GetAwaiter().GetResult());
        Assert.That(all[hanging].Heard, Is.Empty);
    }

    [Test]
    public void AWorldLine([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "World hello", () => Chat(WorldLine("hello")));

    [Test]
    public void ASuperLine([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "Super hello", () => Chat(new ChatRequest {
        AccountId = 11, CharacterId = 11, Name = "sender", Message = "hello", Channel = 1, Super = new ChatRequest.Types.Super { ItemId = 20800100 },
    }));

    [Test]
    public void ASystemNotice([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "SystemNotice hello", () => Chat(new ChatRequest {
        Message = "hello", SystemNotice = new ChatRequest.Types.SystemNotice(),
    }));

    [Test]
    public void AFieldBossAnnounce([Values(0, 1)] int hanging) {
        WorldBossManager boss = Boss();
        HoldsUpNoOther(hanging, "AnnounceWorldBoss", () => boss.Announce());
        Assert.That(boss.AliveChannels.Keys, Is.EquivalentTo(new[] { 1, 2 }.Where(id => id != hanging)));
    }

    // A channel whose call failed leaves the run at once, also while another still hangs.
    [Test]
    public void AFieldBoss_LeavesAChannelThatFailedAtOnce([Values] bool close) {
        WorldBossManager boss = Boss();
        if (close) {
            boss.Announce();
        }
        using var failed = new ManualResetEventSlim(true);
        using var end = new ManualResetEventSlim();
        all[1].Hang = failed;
        all[2].Hang = end;
        Task call = Task.Run(close ? boss.Close : boss.Announce);
        try {
            Assert.That(() => boss.AliveChannels.Keys.ToArray(), Is.EqualTo(new[] { 2 }).After(10000, 20));
            Assert.That(call.IsCompleted, Is.False);
        } finally {
            end.Set();
        }
        call.GetAwaiter().GetResult();
        Assert.That(boss.AliveChannels, Is.Empty);
    }

    [Test]
    public void AFieldBossWarning([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "WarnWorldBoss", () => Boss().WarnChannels());

    [Test]
    public void AFieldBossClose([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "CloseWorldBoss", () => Boss().Close());

    [Test]
    public void AFieldWarAnnounce([Values(0, 1)] int hanging) =>
        HoldsUpNoOther(hanging, "AnnounceFieldWar", () => new FieldWarLookup(channels, null!).Open(War, WarClose));

    [Test]
    public void AFieldWarClose([Values(0, 1)] int hanging) {
        var lookup = new FieldWarLookup(new ChannelClientLookup(), null!);
        long uid = lookup.Open(War, WarClose);
        typeof(FieldWarLookup).GetField("channelClients", Any)!.SetValue(lookup, channels);
        HoldsUpNoOther(hanging, "CloseFieldWar", () => lookup.Close(uid));
    }

    [Test]
    public void AGlobalPortalAnnounce([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "AnnounceGlobalPortal", () => Portal().CreateFields());

    [Test]
    public void AGlobalPortalClose([Values(0, 1)] int hanging) => HoldsUpNoOther(hanging, "CloseGlobalPortal", () => Portal().Dispose());

    // The sender's Game server sends a line when the call of the one before is over: with channels that take
    // different times, each has the lines in that order.
    [Test]
    public void LinesOfOnePlayer_KeepTheirOrderOnEveryChannel() {
        for (int id = 0; id < all.Length; id++) {
            int turn = id;
            all[id].OnChat = () => Thread.Sleep(turn++ % 3 * 10);
        }
        string[] lines = Enumerable.Range(1, 12).Select(line => $"line {line}").ToArray();
        foreach (string line in lines) {
            Chat(WorldLine(line));
            // The call ends when every channel has the line, the slowest too.
            Assert.That(all.Select(channel => channel.Heard.LastOrDefault()), Is.All.EqualTo("World " + line));
        }
        foreach (FakeChannel channel in all) {
            Assert.That(channel.Heard, Is.EqualTo(lines.Select(line => "World " + line)));
        }
    }
}
