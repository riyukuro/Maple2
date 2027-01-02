using System;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// The World's part of reading the balance tables again: it reads them first, tells every channel, and takes them itself.
[NonParallelizable]
public class BalanceReloadCallTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public int Told;
        public bool Down;
        public AdminResponse Answer = new();

        public override AdminResponse Admin(AdminRequest request, CallOptions options) {
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            Assert.That(request.RequestCase, Is.EqualTo(AdminRequest.RequestOneofCase.BalanceReload));
            Told++;
            return Answer;
        }
    }

    private FakeChannel[] channels = null!;
    private TableMetadataStorage tables = null!;
    private ServerTableMetadataStorage serverTables = null!;
    private WorldService service = null!;
    private MetadataContext? database;

    [SetUp]
    public void SetUp() {
        var lookup = new ChannelClientLookup();
        channels = [new FakeChannel(), new FakeChannel()];
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        for (int id = 0; id < channels.Length; id++) {
            entries[id] = Activator.CreateInstance(channelType, Any, null,
                [active, id, id == 0, new IPEndPoint(IPAddress.Loopback, 0), channels[id], null, (ushort) 0, 0], null)!;
        }
        ILogger logger = new LoggerConfiguration().CreateLogger();
        tables = (TableMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(TableMetadataStorage));
        serverTables = (ServerTableMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(ServerTableMetadataStorage));
        BalanceTablesTests.Small().Use(tables, serverTables);
        var world = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(world);
        typeof(WorldServer).GetField("channelClients", Any)!.SetValue(world, lookup);
        typeof(WorldServer).GetField("logger", Any)!.SetValue(world, logger);
        typeof(WorldServer).GetField("serverTableMetadata", Any)!.SetValue(world, serverTables);
        world.UseTables(tables);
        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, lookup);
        typeof(WorldService).GetField("worldServer", Any)!.SetValue(service, world);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, logger);
    }

    [TearDown]
    public void TearDown() => database?.Dispose();

    private AdminResponse Reload(params string[] without) {
        database = BalanceReloadTests.Database(BalanceTablesTests.Small(new ConstantsTable(TradeMaxMeso: 6000), 301), without);
        BalanceReloadTests.Connect(tables, database);
        BalanceReloadTests.Connect(serverTables, database);
        return service.Admin(new AdminRequest { RequesterId = 5, BalanceReload = new AdminRequest.Types.BalanceReload() }, null!).GetAwaiter().GetResult();
    }

    private (int, long) Own() => (serverTables.ConstantsTable.TradeMaxMeso, tables.ExpTable.NextExp[1]);

    [Test]
    public void EveryChannelIsAsked_AndTheWorldTakesTheRowsToo() {
        AdminResponse response = Reload();

        Assert.Multiple(() => {
            Assert.That((response.Error, response.Message), Is.EqualTo((0, "")));
            Assert.That((channels[0].Told, channels[1].Told), Is.EqualTo((1, 1)));
            Assert.That(Own(), Is.EqualTo((6000, 301L)));
        });
    }

    [Test]
    public void RowsThatDoNotRead_ReachNoChannel() {
        AdminResponse response = Reload(TableNames.GUILD);

        Assert.Multiple(() => {
            Assert.That(response.Error, Is.EqualTo(1));
            Assert.That(response.Message, Does.Contain(TableNames.GUILD));
            Assert.That((channels[0].Told, channels[1].Told), Is.EqualTo((0, 0)));
            Assert.That(Own(), Is.EqualTo((5000, 300L)));
        });
    }

    [Test]
    public void AChannelThatIsDown_IsNamed_AndTheOthersGoOn() {
        channels[1].Down = true;

        AdminResponse response = Reload();

        Assert.Multiple(() => {
            Assert.That(response.Error, Is.Zero);
            Assert.That(response.Message, Does.Contain("Channel 1 ").And.Not.Contain("Channel 0 "));
            Assert.That(channels[0].Told, Is.EqualTo(1));
            Assert.That(Own(), Is.EqualTo((6000, 301L)));
        });
    }

    [Test]
    public void RowsNoChannelTakes_AreNotTheWorldsEither() {
        channels[0].Answer = channels[1].Answer = new AdminResponse { Error = 1, Message = "no good" };

        AdminResponse response = Reload();

        Assert.Multiple(() => {
            Assert.That(response.Error, Is.EqualTo(1));
            Assert.That(response.Message, Does.Contain("no good"));
            Assert.That(Own(), Is.EqualTo((5000, 300L)));
        });
    }
}
