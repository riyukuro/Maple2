using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Database;
using Serilog;

namespace Maple2.Server.Tests.Game;

// The balance tables read again while the server runs: the server counts with the new rows, and a client that takes them
// is told at once. Nothing is changed by rows that do not read.
[NonParallelizable]
public class BalanceReloadTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private GameServer server = null!;
    private MetadataContext? database;

    [TearDown]
    public void TearDown() => database?.Dispose();

    private void Play(ExtensionSet agreed) {
        test = BalanceTablesTests.Start(agreed);
        server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(test.Session)!;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [test.Session.CharacterId] = test.Session });
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        typeof(GameServer).BaseType!.GetField("Logger", Any)!.SetValue(server, new LoggerConfiguration().CreateLogger());
    }

    // The rows of the database from here on, but for the ones left out.
    internal static MetadataContext Database(BalanceRows rows, params string[] without) => MetadataRows.Database(context => {
        (string Name, Table Table)[] tables = [
            (TableNames.EXP, rows.Exp), (TableNames.PET_EXP, rows.PetExp), (TableNames.PET_EVOLUTION, rows.PetEvolution),
            (TableNames.ITEM_GEMSTONE_UPGRADE, rows.Gemstone), (TableNames.ITEM_LAPENSHARD_UPGRADE, rows.Lapenshard),
            (TableNames.MASTERY_RECIPE, rows.Recipes), (TableNames.AUTO_ACTION, rows.AutoActions), (TableNames.VIP, rows.PremiumClub),
            (TableNames.DUNGEON_ROOM, rows.Dungeons), (TableNames.GUILD, rows.Guild),
        ];
        foreach ((string name, Table table) in tables.Where(table => !without.Contains(table.Name))) {
            context.TableMetadata.Add(new TableMetadata { Name = name, Table = table });
        }
        if (!without.Contains(ServerTableNames.CONSTANTS)) {
            context.ServerTableMetadata.Add(new ServerTableMetadata { Name = ServerTableNames.CONSTANTS, Table = rows.Constants });
        }
    });

    internal static void Connect(object storage, MetadataContext context) => storage.GetType().GetField("context", Any)!.SetValue(storage, context);

    private AdminResponse Reload(BalanceRows rows, params string[] without) {
        database?.Dispose();
        database = Database(rows, without);
        Connect(test.TableMetadata, database);
        Connect(test.ServerTableMetadata, database);
        return new ChannelService(server, null!, test.Storage, test.ServerTableMetadata, test.TableMetadata, null!)
            .Admin(new AdminRequest { BalanceReload = new AdminRequest.Types.BalanceReload() }, null!).GetAwaiter().GetResult();
    }

    private static BalanceRows Changed() => BalanceTablesTests.Small(new ConstantsTable(TradeMaxMeso: 6000), 301);

    private static byte[] Hash(byte[] sent) {
        var reader = new ByteReader(sent, 2);
        Assert.That(reader.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.BalanceTables));
        Assert.That(reader.ReadByte(), Is.Zero);
        return reader.ReadBytes(32);
    }

    private static byte[] Set(byte[] sent) {
        var reader = new ByteReader(sent, 2);
        Assert.That(reader.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.BalanceTables));
        Assert.That(reader.ReadByte(), Is.EqualTo(1));
        reader.ReadInt();
        return reader.ReadBytes(reader.ReadInt());
    }

    private object[] Tables() => [
        test.ServerTableMetadata.ConstantsTable, test.TableMetadata.ExpTable, test.TableMetadata.PetExpTable, test.TableMetadata.PetEvolutionTable,
        test.TableMetadata.GemstoneUpgradeTable, test.TableMetadata.LapenshardUpgradeTable, test.TableMetadata.MasteryRecipeTable,
        test.TableMetadata.AutoActionTable, test.TableMetadata.PremiumClubTable, test.TableMetadata.DungeonRoomTable, test.TableMetadata.GuildTable,
    ];

    [Test]
    public void AConnectedClient_GetsTheNewNumbersAtOnce() {
        Play(ExtensionSet.Of(ServerExtension.BalanceTables));
        test.Session.SendBalanceHash();
        BalanceTablesTests.Ask(test);
        test.TakeSent();
        object[] before = Tables();

        AdminResponse response = Reload(Changed());

        BalanceTables expected = BalanceTables.Of(Changed());
        Assert.Multiple(() => {
            Assert.That((response.Error, response.Message), Is.EqualTo((0, "")));
            Assert.That(Hash(test.TakeSent().Single()), Is.EqualTo(expected.Hash));
            Assert.That(test.ServerTableMetadata.ConstantsTable.TradeMaxMeso, Is.EqualTo(6000), "the server's own rules");
            Assert.That(test.TableMetadata.ExpTable.NextExp[1], Is.EqualTo(301));
            Assert.That(Tables().Zip(before).Select(pair => ReferenceEquals(pair.First, pair.Second)), Has.All.False, "every table is the one just read");
        });
        BalanceTablesTests.Ask(test);
        Assert.That(Set(BalanceTablesTests.Sent(test).Single()), Is.EqualTo(expected.Deflated));
        BalanceTablesTests.Ask(test);
        Assert.That(BalanceTablesTests.Sent(test), Is.Empty, "one answer for each set");

        // The same rows again: there is nothing to tell.
        Assert.That(Reload(Changed()).Error, Is.Zero);
        BalanceTablesTests.Ask(test);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The client asks for the set of its first hash after the tables have changed: it gets the newer one, once.
    [Test]
    public void AnAskThatComesAfterTheChange_GetsTheNewSet() {
        Play(ExtensionSet.Of(ServerExtension.BalanceTables));
        test.Session.SendBalanceHash();
        Reload(Changed());
        test.TakeSent();

        BalanceTablesTests.Ask(test);
        BalanceTablesTests.Ask(test);

        Assert.That(Set(BalanceTablesTests.Sent(test).Single()), Is.EqualTo(BalanceTables.Of(Changed()).Deflated));
    }

    [Test]
    public void AClientThatDidNotAgree_IsToldNothing() {
        Play(ExtensionSet.Implemented);
        test.Session.SendBalanceHash();

        Assert.That(Reload(Changed()).Error, Is.Zero);

        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(test.TableMetadata.ExpTable.NextExp[1], Is.EqualTo(301), "the server counts with them for everybody");
    }

    // It is named the new set at its entry, as ever.
    [Test]
    public void AClientOnItsWayIn_IsToldAtItsEntryOnly() {
        Play(ExtensionSet.Of(ServerExtension.BalanceTables));
        Reload(Changed());
        Assert.That(test.TakeSent(), Is.Empty);

        test.Session.SendBalanceHash();

        Assert.That(Hash(test.TakeSent().Single()), Is.EqualTo(BalanceTables.Of(Changed()).Hash));
    }

    private static readonly string[] Names = [
        ServerTableNames.CONSTANTS, TableNames.EXP, TableNames.PET_EXP, TableNames.PET_EVOLUTION, TableNames.ITEM_GEMSTONE_UPGRADE,
        TableNames.ITEM_LAPENSHARD_UPGRADE, TableNames.MASTERY_RECIPE, TableNames.AUTO_ACTION, TableNames.VIP, TableNames.DUNGEON_ROOM, TableNames.GUILD,
    ];

    [TestCaseSource(nameof(Names))]
    public void WithOneTableMissing_NothingChanges(string missing) {
        Play(ExtensionSet.Of(ServerExtension.BalanceTables));
        test.Session.SendBalanceHash();
        byte[] before = Hash(test.TakeSent().Single());
        object[] tables = Tables();

        AdminResponse response = Reload(Changed(), missing);

        Assert.Multiple(() => {
            Assert.That(response.Error, Is.EqualTo(1));
            Assert.That(response.Message, Does.Contain(missing));
            Assert.That(Tables().Zip(tables).Select(pair => ReferenceEquals(pair.First, pair.Second)), Has.All.True);
            Assert.That(test.TakeSent(), Is.Empty);
        });
        test.Session.SendBalanceHash();
        Assert.That(Hash(test.TakeSent().Single()), Is.EqualTo(before));
    }

    // A row that reads but lacks a part the clients' set is made from.
    [Test]
    public void ARowWithoutOneOfItsParts_ChangesNothing() {
        Play(ExtensionSet.Of(ServerExtension.BalanceTables));
        object[] tables = Tables();

        AdminResponse response = Reload(Changed() with { Exp = new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), null!) });

        Assert.That(response.Error, Is.EqualTo(1));
        Assert.That(Tables().Zip(tables).Select(pair => ReferenceEquals(pair.First, pair.Second)), Has.All.True);
    }

    [Test]
    public void TheCommand_AsksTheWorld_AndNeedsTheAdminRight() {
        Play(ExtensionSet.Implemented);
        var command = new BalanceCommand(test.Session);

        Assert.That(command.Invoke(["reload"], new TestConsole()), Is.Zero);

        Assert.Multiple(() => {
            Assert.That(command.RequiredPermission, Is.EqualTo(AdminPermissions.Admin));
            Assert.That(test.World.AdminRequests.Single().RequestCase, Is.EqualTo(AdminRequest.RequestOneofCase.BalanceReload));
            Assert.That(test.World.AdminRequests[0].RequesterId, Is.EqualTo(test.Session.CharacterId));
        });
    }
}
