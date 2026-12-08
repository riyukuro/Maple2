using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autofac;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game.Commands;

// The "reactor" debug GM command (AdminPermissions.Debug): starts and stops a channel-local Reactor game event
// (GameEventType.reactor, wire name "Reactor") with the given event id and field ids, broadcasts GameEventPacket.Add
// / Remove to loaded sessions, and lets ItemUseHandler.HandleCreateReactor place reactors until stopped or expired.
public class ReactorCommandTests {
    private const int EventId = 900051;
    private const int SecondEventId = 900080;
    private const int FieldId = 2000001;
    private const int SecondFieldId = 2000062;
    private const int UnlistedFieldId = 2000064;
    private const int ReactorId = 10000000;
    private const int SecondReactorId = 10000002;
    private const int CreateItemId = 30001093;

    private TestGameSession test = null!;
    private Item createItemInstance = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        ItemMetadata createItem = TestGameSession.Metadata(CreateItemId,
            function: new ItemMetadataFunction(ItemFunction.CreateReactor, nameof(ItemFunction.CreateReactor), ReactorId.ToString(), false));
        createItemInstance = test.Store(createItem, amount: 2);
        test.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()));
        test.SetTable(new ReactorTable(new Dictionary<int, ReactorTable.Entry> {
            [ReactorId] = new(ReactorId, 155, 1500, EventId, [
                new ReactorTable.State(100, ReactorStateType.Connect, 0, 60, [new ReactorTable.ConditionItem(30001095, 1, 1, 0)]),
                new ReactorTable.State(101, ReactorStateType.Sleep, 15, 30, []),
                new ReactorTable.State(102, ReactorStateType.Reward, 240, 240, []),
                new ReactorTable.State(103, ReactorStateType.Reward, 1, 1, []),
            ], [new ReactorTable.Reward(30001097, 1, 1)]),
            [SecondReactorId] = new(SecondReactorId, 155, 1500, SecondEventId, [
                new ReactorTable.State(120, ReactorStateType.Connect, 0, 60, []),
            ], [new ReactorTable.Reward(20001150, 1, 1)]),
        }));
        test.Start();
        test.EnterMap(TestGameSession.Map(FieldId));
        InitReactorField(session.Field!);
        Server.LoadEvents(session);
        session.Player.Value.Account.AdminPermissions = AdminPermissions.Debug;
        test.TakeSent();
    }

    private static void InitReactorField(FieldManager field) {
        typeof(FieldManager).GetField("<Navigation>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(field, TriggerHallGameTests.FlatNavigation());
        foreach (string name in new[] { "reactorAddLock", "fieldReactors", "fieldInteracts", "fieldFunctionInteracts", "fieldAdBalloons", "fieldChests", "fieldPortals" }) {
            FieldInfo info = typeof(FieldManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
            if (info.GetValue(field) == null) {
                info.SetValue(field, Activator.CreateInstance(info.FieldType));
            }
        }
    }

    private CommandRouter BuildRouter() {
        var builder = new ContainerBuilder();
        builder.RegisterAssemblyTypes(typeof(CommandRouter).Assembly)
            .Where(type => typeof(GameCommand).IsAssignableFrom(type) && !type.IsAbstract
                && type.GetConstructors().Any(ctor => ctor.GetParameters().Length == 1
                    && ctor.GetParameters()[0].ParameterType == typeof(GameSession)))
            .As<GameCommand>()
            .InstancePerDependency();
        IContainer container = builder.Build();
        var router = new CommandRouter(session, container);
        router.RegisterCommands();
        return router;
    }

    private GameServer Server =>
        (GameServer) typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;

    private List<byte[]> GameEventPackets() =>
        test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.GameEvent).ToList();

    private void UseCreateItem(Item item) {
        new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! }
            .Handle(session, TestGameSession.Packet(writer => {
                writer.WriteLong(item.Uid);
                writer.WriteUnicodeString(string.Empty);
            }));
    }

    // Without the command, no Reactor event runs and CreateReactor ItemUse is refused.
    [Test]
    public void WithoutCommand_NothingActiveAndCreateReactorRefused() {
        Assert.That(session.FindEvent(GameEventType.reactor), Is.Empty);

        UseCreateItem(createItemInstance);

        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(sent.Where(p => TestGameSession.Op(p) == SendOp.Reactor), Is.Empty);
            Assert.That(session.Item.Inventory.Get(createItemInstance.Uid)?.Amount, Is.EqualTo(2));
        });
    }

    // Same gate as the other test GM commands (itembox, mapleopoly): AdminPermissions.Debug (and Admin), not GameMaster or None.
    [Test]
    public void PermissionGate_DebugOnly() {
        var command = new ReactorCommand(session);
        Assert.Multiple(() => {
            Assert.That(CommandRouter.Allowed(AdminPermissions.Debug, command), Is.True);
            Assert.That(CommandRouter.Allowed(AdminPermissions.Admin, command), Is.True);
            Assert.That(CommandRouter.Allowed(AdminPermissions.GameMaster, command), Is.False);
            Assert.That(CommandRouter.Allowed(AdminPermissions.EventManagement, command), Is.False);
            Assert.That(CommandRouter.Allowed(AdminPermissions.None, command), Is.False);
            Assert.That(CommandRouter.Allowed(null, command), Is.False);
        });
    }

    // "reactor start 900051 2000001" registers the Reactor event, broadcasts GameEventPacket.Add with exact
    // ReactorContext wire fields (gameevent.cpp:5498, gameeventcontext.cpp:1602), and enables CreateReactor
    // ItemUse -> ReactorPacket.Add (0x0115 mode 0) + ReactorPacket.StartReact (mode 5).
    [Test]
    public void CommandStart_BroadcastsAddAndEnablesCreateReactorEndToEnd() {
        CommandRouter router = BuildRouter();

        int exitCode = router.Invoke($"reactor start {EventId} {FieldId}");

        List<byte[]> eventPackets = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(exitCode, Is.Zero);
            Assert.That(eventPackets, Has.Count.EqualTo(1));
        });

        GameEvent live = session.FindEvent(GameEventType.reactor).Single();
        Assert.Multiple(() => {
            Assert.That(live.Id, Is.EqualTo(EventId));
            Assert.That(eventPackets[0], Is.EqualTo(GameEventPacket.Add(live).ToArray()));
            Assert.That(live.Metadata.StartPartTime, Is.EqualTo(TimeSpan.Zero));
            Assert.That(live.Metadata.EndPartTime, Is.EqualTo(TimeSpan.Zero));
            Assert.That(live.Metadata.EndTime - live.Metadata.StartTime, Is.EqualTo(TimeSpan.FromMinutes(EventReactorRules.DefaultMinutes)));
        });

        // Verify wire layout against GameEventReactor::vfunc_4 + ReactorContext::Read.
        var reader = new ByteReader(eventPackets[0], 2);
        Assert.That(reader.ReadByte(), Is.EqualTo(1)); // Command.Add
        Assert.That(reader.ReadInt(), Is.EqualTo(1));  // count
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("Reactor"));
        Assert.That(reader.ReadInt(), Is.EqualTo(EventId)); // GameEvent::vfunc_4
        Assert.That(reader.ReadInt(), Is.EqualTo(EventId)); // ReactorContext::Read m_eventId
        Assert.That(reader.ReadInt(), Is.EqualTo(EventReactorRules.DefaultDailyCount)); // m_28 daily limit
        Assert.That(reader.ReadLong(), Is.EqualTo(live.EndTime)); // m_endTime
        Assert.That(reader.ReadInt(), Is.EqualTo(1));       // field count
        Assert.That(reader.ReadInt(), Is.EqualTo(FieldId)); // m_30[0]
        Assert.That(reader.Available, Is.Zero);

        UseCreateItem(createItemInstance);
        List<byte[]> useSent = test.TakeSent();
        List<byte[]> reactorPackets = useSent.Where(p => TestGameSession.Op(p) == SendOp.Reactor).ToList();
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(createItemInstance.Uid)?.Amount, Is.EqualTo(1));
            Assert.That(reactorPackets, Has.Count.EqualTo(2));
            Assert.That(reactorPackets[0][2], Is.EqualTo(0)); // ReactorPacket.Add
            Assert.That(reactorPackets[1], Is.EqualTo(ReactorPacket.StartReact(ReactorId).ToArray()));
        });

        // Verify ReactorPacket.Add layout matches CReactor::FUN_140b79490 (reactor.cpp:346-362).
        var addReader = new ByteReader(reactorPackets[0], 2);
        Assert.That(addReader.ReadByte(), Is.EqualTo(0)); // Command.Add
        Assert.That(addReader.ReadInt(), Is.GreaterThan(0)); // objectId
        Assert.That(addReader.ReadString(), Is.EqualTo(ReactorRules.Name(ReactorRules.CellKey(ReactorRules.Cell(session.Player.Position)))));
        Assert.That(addReader.ReadInt(), Is.EqualTo(ReactorId));

        // A second start while active is refused without replacing the running event.
        Assert.That(ReactorCommand.Start(session, SecondEventId, [FieldId.ToString()], 3, 15, DateTime.Now, out string refused), Is.False);
        Assert.That(refused, Does.Contain($"{EventId}"));
        Assert.That(session.FindEvent(GameEventType.reactor).Single().Id, Is.EqualTo(EventId));
    }

    // Comma- and space-separated field lists, leading zeros, duplicates, --daily and --minutes options.
    [Test]
    public void CommandStart_MultipleFieldsAndOptions_WritesExactFields() {
        CommandRouter router = BuildRouter();

        int exitCode = router.Invoke($"reactor start {EventId} 0{FieldId},{SecondFieldId} {FieldId} --daily 5 --minutes 60");

        List<byte[]> eventPackets = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(exitCode, Is.Zero);
            Assert.That(eventPackets, Has.Count.EqualTo(1));
        });

        GameEvent live = session.FindEvent(GameEventType.reactor).Single();
        Assert.Multiple(() => {
            Assert.That(live.Metadata.Data, Is.InstanceOf<Reactor>());
            var data = (Reactor) live.Metadata.Data;
            Assert.That(data.MapIds, Is.EqualTo(new[] { FieldId, SecondFieldId }));
            Assert.That(data.DailyCount, Is.EqualTo(5));
            Assert.That(live.Metadata.EndTime - live.Metadata.StartTime, Is.EqualTo(TimeSpan.FromMinutes(60)));
        });

        var reader = new ByteReader(eventPackets[0], 2);
        Assert.That(reader.ReadByte(), Is.EqualTo(1));
        Assert.That(reader.ReadInt(), Is.EqualTo(1));
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("Reactor"));
        Assert.That(reader.ReadInt(), Is.EqualTo(EventId));
        Assert.That(reader.ReadInt(), Is.EqualTo(EventId));
        Assert.That(reader.ReadInt(), Is.EqualTo(5));
        Assert.That(reader.ReadLong(), Is.EqualTo(live.EndTime));
        Assert.That(reader.ReadInt(), Is.EqualTo(2));
        Assert.That(reader.ReadInt(), Is.EqualTo(FieldId));
        Assert.That(reader.ReadInt(), Is.EqualTo(SecondFieldId));
        Assert.That(reader.Available, Is.Zero);

        // Moving to an unlisted field causes HandleCreateReactor to refuse.
        test.EnterMap(TestGameSession.Map(UnlistedFieldId));
        InitReactorField(session.Field!);
        test.TakeSent();
        UseCreateItem(createItemInstance);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Reactor), Is.Empty);
            Assert.That(session.Item.Inventory.Get(createItemInstance.Uid)?.Amount, Is.EqualTo(2));
        });
    }

    // Omitting field ids defaults to the caller's current field.
    [Test]
    public void CommandStart_OmittedFields_DefaultsToCurrentField() {
        CommandRouter router = BuildRouter();

        Assert.That(router.Invoke($"reactor start {SecondEventId}"), Is.Zero);

        GameEvent live = session.FindEvent(GameEventType.reactor).Single();
        var data = (Reactor) live.Metadata.Data;
        Assert.Multiple(() => {
            Assert.That(live.Id, Is.EqualTo(SecondEventId));
            Assert.That(data.MapIds, Is.EqualTo(new[] { FieldId }));
        });
    }

    // Sessions loading events after "reactor start" receive the active Reactor event in GameEventPacket.Load.
    [Test]
    public void CommandStart_LaterLoadEventsIncludesActiveReactorEvent() {
        Assert.That(ReactorCommand.Start(session, EventId, [FieldId.ToString()], 3, 30, DateTime.Now, out string msg), Is.True, msg);
        GameEvent live = session.FindEvent(GameEventType.reactor).Single();
        test.TakeSent();

        Server.LoadEvents(session);

        List<byte[]> loads = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(loads, Has.Count.EqualTo(1));
            Assert.That(loads[0], Is.EqualTo(GameEventPacket.Load(live).ToArray()));
        });
    }

    // "reactor stop" (and alias "reactor end") removes the event, broadcasts GameEventPacket.Remove, and causes
    // CreateReactor ItemUse to be refused again.
    [TestCase("reactor stop")]
    [TestCase("reactor end")]
    [TestCase("reactor stop 900051")]
    public void CommandStop_RemovesEventAndRefusesCreateReactor(string stopCommand) {
        CommandRouter router = BuildRouter();
        Assert.That(router.Invoke($"reactor start {EventId} {FieldId}"), Is.Zero);
        test.TakeSent();

        int exitCode = router.Invoke(stopCommand);

        List<byte[]> removes = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(exitCode, Is.Zero);
            Assert.That(removes, Has.Count.EqualTo(1));
            Assert.That(removes[0], Is.EqualTo(GameEventPacket.Remove(EventId).ToArray()));
            Assert.That(session.FindEvent(GameEventType.reactor), Is.Empty);
            Assert.That(ReactorCommand.Stop(session, 0, out _), Is.False);
        });

        UseCreateItem(createItemInstance);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Reactor), Is.Empty);
            Assert.That(session.Item.Inventory.Get(createItemInstance.Uid)?.Amount, Is.EqualTo(2));
        });
    }

    // Stopping a wrong id leaves the running event active.
    [Test]
    public void CommandStop_WrongId_RefusedAndLeavesRunningEvent() {
        CommandRouter router = BuildRouter();
        Assert.That(router.Invoke($"reactor start {EventId} {FieldId}"), Is.Zero);
        test.TakeSent();

        Assert.That(router.Invoke($"reactor stop {SecondEventId}"), Is.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(GameEventPackets(), Is.Empty);
            Assert.That(session.FindEvent(GameEventType.reactor).Single().Id, Is.EqualTo(EventId));
        });
    }

    // When the window expires, SendEventEdges sends GameEventPacket.Remove, refuses CreateReactor, and allows restart.
    [Test]
    public void WindowExpiry_SendsRemoveStopsCreateReactorAndAllowsRestart() {
        DateTime start = DateTime.Now;
        Assert.That(ReactorCommand.Start(session, EventId, [FieldId.ToString()], 3, 15, start, out string msg), Is.True, msg);
        test.TakeSent();

        Server.SendEventEdges(start.AddMinutes(10));
        Assert.That(GameEventPackets(), Is.Empty);

        Server.SendEventEdges(start.AddMinutes(16));
        List<byte[]> removes = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(removes, Has.Count.EqualTo(1));
            Assert.That(removes[0], Is.EqualTo(GameEventPacket.Remove(EventId).ToArray()));
            Assert.That(session.FindEvent(GameEventType.reactor), Is.Empty);
        });

        UseCreateItem(createItemInstance);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Reactor), Is.Empty);
            Assert.That(session.Item.Inventory.Get(createItemInstance.Uid)?.Amount, Is.EqualTo(2));
        });

        Assert.That(ReactorCommand.Start(session, SecondEventId, [FieldId.ToString()], 3, 5, DateTime.Now, out string restartMsg), Is.True, restartMsg);
        Assert.That(session.FindEvent(GameEventType.reactor).Single().Id, Is.EqualTo(SecondEventId));
    }

    [TestCase(0, "2000001", 3, 15)]
    [TestCase(-1, "2000001", 3, 15)]
    [TestCase(999999, "2000001", 3, 15)]
    [TestCase(900051, "0", 3, 15)]
    [TestCase(900051, "-5", 3, 15)]
    [TestCase(900051, "abc", 3, 15)]
    [TestCase(900051, ",,,", 3, 15)]
    [TestCase(900051, "2000001", 0, 15)]
    [TestCase(900051, "2000001", -1, 15)]
    [TestCase(900051, "2000001", 1001, 15)]
    [TestCase(900051, "2000001", 3, 0)]
    [TestCase(900051, "2000001", 3, -5)]
    [TestCase(900051, "2000001", 3, 1441)]
    public void InvalidArguments_RefusedWithNoEventAdded(int eventId, string fields, int daily, int minutes) {
        Assert.That(ReactorCommand.Start(session, eventId, [fields], daily, minutes, DateTime.Now, out string message), Is.False);
        Assert.Multiple(() => {
            Assert.That(message, Is.Not.Empty);
            Assert.That(session.FindEvent(GameEventType.reactor), Is.Empty);
            Assert.That(GameEventPackets(), Is.Empty);
        });
    }

    // An active non-Reactor event sharing the same id is never clobbered.
    [Test]
    public void ConflictingActiveEventId_RefusedWithoutClobbering() {
        var other = new GameEvent(new GameEventMetadata(EventId, GameEventType.FreeAirTaxi, DateTime.Now.AddMinutes(-5),
            DateTime.Now.AddMinutes(30), TimeSpan.Zero, TimeSpan.Zero, [], new FreeAirTaxi(), "", "", "", ""));
        session.AddEvent(other);
        test.TakeSent();

        Assert.That(ReactorCommand.Start(session, EventId, [FieldId.ToString()], 3, 15, DateTime.Now, out string message), Is.False);
        Assert.Multiple(() => {
            Assert.That(message, Does.Contain("FreeAirTaxi"));
            Assert.That(session.FindEvent(EventId)?.Metadata.Type, Is.EqualTo(GameEventType.FreeAirTaxi));
            Assert.That(GameEventPackets(), Is.Empty);
        });
    }
}
