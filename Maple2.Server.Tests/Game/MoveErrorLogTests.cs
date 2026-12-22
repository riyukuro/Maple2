using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// The client shows every refused move without a text of its own as "An unknown error has occurred while moving the
// server. Code=255" (s_move_err_default), so the server's log is the only place that says why. Each such answer leaves
// one line of level Warning or above with the character's id.
[NonParallelizable] // Log.Logger is process wide
public class MoveErrorLogTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MissingMap = 900007711, OtherMap = 90000771;

    private sealed class Sink : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) {
            lock (Events) {
                Events.Add(logEvent);
            }
        }
    }

    private ILogger before = null!;
    private Sink log = null!;
    private TestGameSession test = null!;
    private GameSession session = null!;

    [SetUp]
    public void SetUp() {
        before = Log.Logger;
        log = new Sink();
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
        test = new TestGameSession();
        session = test.Start();
        typeof(Maple2.Server.Core.Network.Session).GetField("Logger", Any)!.SetValue(session, Log.Logger);
        test.EnterMap(TestGameSession.Map(2000023));
        test.SavingConfig(session);
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        test.TakeSent();
        log.Events.Clear();
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
        Log.Logger = before;
    }

    private static string Hex(ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // The refused move's one line: the character's id, and the texts that say what was refused.
    private void AssertLogged(params string[] texts) {
        LogEvent[] lines = log.Events.Where(line => line.Level >= LogEventLevel.Warning).ToArray();
        Assert.That(lines, Has.Length.EqualTo(1), string.Join("\n", lines.Select(line => line.RenderMessage())));
        Assert.Multiple(() => {
            Assert.That(lines[0].Properties.GetValueOrDefault("CharacterId")?.ToString(), Is.EqualTo(test.CharacterId.ToString()), lines[0].RenderMessage());
            foreach (string text in texts) {
                Assert.That(lines[0].RenderMessage(), Does.Contain(text));
            }
        });
    }

    private void AssertFieldEnterError() =>
        Assert.That(test.TakeSent().Select(Convert.ToHexString).Last(), Is.EqualTo(Hex(FieldEnterPacket.Error(MigrationError.s_move_err_default))));

    [Test]
    public void AFieldChangeToAMapWithNoData() {
        session.SendFieldEnter(session.PrepareField(MissingMap));

        AssertFieldEnterError();
        AssertLogged(MissingMap.ToString(), "2000023", "no metadata");
    }

    [Test]
    public void AFieldChangeToAGmMap() {
        test.AddEnterableMap(TestGameSession.Map(OtherMap) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true, EnterAdminLevel: 1) });

        session.SendFieldEnter(session.PrepareField(OtherMap));

        AssertFieldEnterError();
        AssertLogged(OtherMap.ToString(), "GM");
    }

    [Test]
    public void AFieldChangeToAMapThePlayedClientLacks() {
        test.AddEnterableMap(TestGameSession.Map(OtherMap, notInPlayedClient: true));

        session.SendFieldEnter(session.PrepareField(OtherMap));

        AssertFieldEnterError();
        AssertLogged(OtherMap.ToString(), "played client");
    }

    // The reason is the last field change's own: one that was refused before does not name the next.
    [Test]
    public void ARefusalWithNoFieldChange_NamesNoOldReason() {
        session.PrepareField(MissingMap);
        session.SendFieldEnter(false);
        log.Events.Clear();
        test.TakeSent();

        session.SendFieldEnter(false);

        AssertFieldEnterError();
        AssertLogged("2000023");
        Assert.That(log.Events.Single(line => line.Level >= LogEventLevel.Warning).RenderMessage(), Does.Not.Contain(MissingMap.ToString()));
    }

    private void Refuse(bool badAddress) {
        if (badAddress) {
            test.World.MoveAddress = "";
        } else {
            test.World.MoveError = new RpcException(new Status(StatusCode.Internal, "refused"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AMoveToAnotherServer(bool badAddress) {
        Refuse(badAddress);

        session.Migrate(2000062);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Hex(MigrationPacket.GameToGameError(MigrationError.s_move_err_default))));
        AssertLogged();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AMoveToAPlayerOnAnotherChannel(bool badAddress) {
        test.World.PlayerWarpAnswer = new Maple2.PlayerWarpResponse { RoomId = 5, X = 1, Y = 2, Z = 3 };
        var target = new PlayerInfo(new CharacterInfo(20000000002, 20000000003, "x", "", "", Gender.Female, Job.Newbie, 10), "", new AchievementInfo(), []) {
            Channel = (short) (session.Player.Value.Character.Channel + 1),
            MapId = 2000062,
        };
        Refuse(badAddress);

        PlayerWarpUtil.GoToPlayer(session, target);

        AssertLogged();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AGlobalPortal(bool badAddress) {
        test.World.OpenPortal = new GlobalPortalInfo { EventId = 7, Channel = 1, MapId = 65000001, RoomId = 3, PortalId = 1 };
        Refuse(badAddress);

        new Maple2.Server.Game.PacketHandlers.GlobalPortal { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(7);
            writer.WriteInt(0);
        }));

        AssertLogged();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ADungeonLobby(bool badAddress) {
        session.Dungeon.Metadata = TestGameSession.DungeonRoom(23000001, 2000062);
        Refuse(badAddress);

        typeof(Maple2.Server.Game.Manager.DungeonManager).GetMethod("MigrateToDungeon", Any)!.Invoke(session.Dungeon, null);

        AssertLogged();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void APvpMatch(bool badAddress) {
        Refuse(badAddress);

        PvpHandler.MoveToMatch(session, new PvpResponse { Channel = 1, MapId = 65010004, RoomId = 321 }, new ByteWriter());

        AssertLogged("65010004");
    }
}
