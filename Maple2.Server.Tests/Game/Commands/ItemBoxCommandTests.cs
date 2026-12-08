using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autofac;
using Maple2.Model.Enum;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Commands;

// The "itembox" test GM command (AdminPermissions.Debug): opens an ItemBox event window for N minutes from a KR
// GameEvent.xml row without a re-ingest, sends GameEventPacket.Add so clients open uiitemeventopenboxdialog, and
// serves EventReward 2 until the window ends or is stopped.
public class ItemBoxCommandTests {
    private const int DefaultEventId = 620004;
    private const int EventFieldId = 2000064;
    private const int BoxItemId = 20301063;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(BoxItemId));
        test.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()));
        test.SetTable(new ReactorTable(new Dictionary<int, ReactorTable.Entry>()));
        test.Start();
        test.EnterMap(TestGameSession.Map(EventFieldId));
        Server.LoadEvents(session);
        session.Player.Value.Account.AdminPermissions = AdminPermissions.Debug;
        test.TakeSent();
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

    private static void OpenBox(GameSession s) =>
        new EventRewardHandler().Handle(s, TestGameSession.Packet(writer => writer.WriteByte(2)));

    private int BoxCount() => session.Item.Inventory.Find(BoxItemId).Sum(item => item.Amount);

    private List<byte[]> GameEventPackets() =>
        test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.GameEvent).ToList();

    // Without the command, nothing changes: no ItemBox event runs and OpenEventBox is refused.
    [Test]
    public void WithoutCommand_NothingActiveAndOpenEventBoxRefused() {
        Assert.That(session.FindEvent(GameEventType.ItemBox), Is.Empty);

        OpenBox(session);

        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(EventRewardPacket.OpenEventBox(false).ToArray()) }));
            Assert.That(BoxCount(), Is.Zero);
        });
    }

    // Same gate as the other test GM commands: AdminPermissions.Debug (and Admin), not GameMaster or None.
    [Test]
    public void PermissionGate_DebugOnly() {
        var command = new ItemBoxCommand(session);
        Assert.Multiple(() => {
            Assert.That(CommandRouter.Allowed(AdminPermissions.Debug, command), Is.True);
            Assert.That(CommandRouter.Allowed(AdminPermissions.Admin, command), Is.True);
            Assert.That(CommandRouter.Allowed(AdminPermissions.GameMaster, command), Is.False);
            Assert.That(CommandRouter.Allowed(AdminPermissions.EventManagement, command), Is.False);
            Assert.That(CommandRouter.Allowed(AdminPermissions.None, command), Is.False);
        });
    }

    // Without a re-ingest (empty GameEventTable), "itembox start 15" sends GameEventPacket.Add with exact
    // ItemBoxEventContext bytes and EventReward 2 gives the box item and stores user value 1400.
    [Test]
    public void CommandStart_WithoutReingest_SendsAddAndServesOpenEventBox() {
        CommandRouter router = BuildRouter();

        int exitCode = router.Invoke("itembox start 15");

        List<byte[]> eventPackets = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(exitCode, Is.Zero);
            Assert.That(eventPackets, Has.Count.EqualTo(1));
        });

        GameEvent live = session.FindEvent(GameEventType.ItemBox).Single();
        Assert.Multiple(() => {
            Assert.That(live.Id, Is.EqualTo(DefaultEventId));
            Assert.That(eventPackets[0], Is.EqualTo(GameEventPacket.Add(live).ToArray()));
            Assert.That(live.Metadata.StartPartTime, Is.EqualTo(TimeSpan.Zero));
            Assert.That(live.Metadata.EndPartTime, Is.EqualTo(TimeSpan.Zero));
            Assert.That(live.Metadata.EndTime - live.Metadata.StartTime, Is.EqualTo(TimeSpan.FromMinutes(15)));
        });

        // Verify ItemBoxEventContext wire fields (gameeventcontext.cpp:830): eventId, fieldId, boxItemId, title, desc, banner, eventId.
        var reader = new ByteReader(eventPackets[0], 2);
        Assert.That(reader.ReadByte(), Is.EqualTo(1)); // Add
        Assert.That(reader.ReadInt(), Is.EqualTo(1));  // count
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("ItemBox"));
        Assert.That(reader.ReadInt(), Is.EqualTo(DefaultEventId));
        Assert.That(reader.ReadInt(), Is.EqualTo(EventFieldId));
        Assert.That(reader.ReadInt(), Is.EqualTo(BoxItemId));
        Assert.That(reader.ReadUnicodeString(), Is.Not.Empty);
        Assert.That(reader.ReadUnicodeString(), Is.Not.Empty);
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("./Data/Resource/Image/Event/Bobby_Event.png"));
        Assert.That(reader.ReadInt(), Is.EqualTo(DefaultEventId));
        Assert.That(reader.Available, Is.Zero);

        OpenBox(session);
        List<byte[]> openSent = test.TakeSent();
        string today = EventItemBoxRules.Day(DateTime.Now).ToString();
        Assert.Multiple(() => {
            Assert.That(openSent.Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(EventRewardPacket.OpenEventBox(true).ToArray())));
            Assert.That(BoxCount(), Is.EqualTo(1));
            Assert.That(session.GameEvent.Peek(GameEventUserValueType.ItemBoxReceivedDay, DefaultEventId), Is.EqualTo(today));
        });

        // A second start while active is refused without replacing the running window.
        Assert.That(ItemBoxCommand.Start(session, 10, 620001, DateTime.Now, out string refused), Is.False);
        Assert.That(refused, Does.Contain($"{DefaultEventId}"));
    }

    // Specific KR row id (620001-620004) can be chosen.
    [Test]
    public void CommandStart_SpecificKrRowId() {
        Assert.That(ItemBoxCommand.Start(session, 10, 620001, DateTime.Now, out string msg), Is.True, msg);
        Assert.That(session.FindEvent(GameEventType.ItemBox).Single().Id, Is.EqualTo(620001));
    }

    // When the N-minute window passes, SendEventEdges sends GameEventPacket.Remove and stops serving OpenEventBox;
    // a subsequent start can open a fresh window.
    [Test]
    public void WindowExpiry_SendsRemoveStopsServingAndAllowsRestart() {
        DateTime start = DateTime.Now;
        Assert.That(ItemBoxCommand.Start(session, 15, DefaultEventId, start, out string msg), Is.True, msg);
        test.TakeSent();

        // Still active before the end: SendEventEdges sends nothing.
        Server.SendEventEdges(start.AddMinutes(10));
        Assert.That(GameEventPackets(), Is.Empty);

        // Past the end: SendEventEdges sends Remove and clears the channel event.
        Server.SendEventEdges(start.AddMinutes(16));
        List<byte[]> removes = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(removes, Has.Count.EqualTo(1));
            Assert.That(removes[0], Is.EqualTo(GameEventPacket.Remove(DefaultEventId).ToArray()));
            Assert.That(session.FindEvent(GameEventType.ItemBox), Is.Empty);
        });

        OpenBox(session);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(EventRewardPacket.OpenEventBox(false).ToArray()) }));
            Assert.That(BoxCount(), Is.Zero);
        });

        Assert.That(ItemBoxCommand.Start(session, 5, DefaultEventId, DateTime.Now, out string restartMsg), Is.True, restartMsg);
        Assert.That(session.FindEvent(GameEventType.ItemBox).Single().Id, Is.EqualTo(DefaultEventId));
    }

    [Test]
    public void CommandEnd_ClosesRunningWindow() {
        CommandRouter router = BuildRouter();
        Assert.That(router.Invoke("itembox start 15"), Is.Zero);
        test.TakeSent();

        Assert.That(router.Invoke("itembox end"), Is.Zero);
        List<byte[]> removes = GameEventPackets();
        Assert.Multiple(() => {
            Assert.That(removes, Has.Count.EqualTo(1));
            Assert.That(removes[0], Is.EqualTo(GameEventPacket.Remove(DefaultEventId).ToArray()));
            Assert.That(session.FindEvent(GameEventType.ItemBox), Is.Empty);
            Assert.That(ItemBoxCommand.End(session, out _), Is.False);
        });
    }

    [TestCase(0, 0)]
    [TestCase(-5, 0)]
    [TestCase(1441, 0)]
    [TestCase(15, 999999)]
    public void InvalidArguments_RefusedWithNoEventAdded(int minutes, int id) {
        Assert.That(ItemBoxCommand.Start(session, minutes, id, DateTime.Now, out string message), Is.False);
        Assert.Multiple(() => {
            Assert.That(message, Is.Not.Empty);
            Assert.That(session.FindEvent(GameEventType.ItemBox), Is.Empty);
            Assert.That(GameEventPackets(), Is.Empty);
        });
    }

    [Test]
    public void MissingBoxItemMetadata_RefusedCleanly() {
        var missingTest = new TestGameSession();
        missingTest.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()));
        missingTest.Start();
        missingTest.EnterMap(TestGameSession.Map(EventFieldId));
        missingTest.TakeSent();

        Assert.That(ItemBoxCommand.Start(missingTest.Session, 15, DefaultEventId, DateTime.Now, out string message), Is.False);
        Assert.Multiple(() => {
            Assert.That(message, Does.Contain($"{BoxItemId}"));
            Assert.That(missingTest.Session.FindEvent(GameEventType.ItemBox), Is.Empty);
        });
    }

    // Without a GameEventTable row, display text comes from loaded ItemMetadata.Name (or "ItemBox <id>" when
    // unnamed) with no embedded Hangul in code.
    [Test]
    public void CommandStart_UsesLoadedItemNameWithNoEmbeddedHangul() {
        var namedTest = new TestGameSession();
        namedTest.Register(TestGameSession.Metadata(BoxItemId) with { Name = "Barbosa Gift Box" });
        namedTest.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()));
        namedTest.SetTable(new ReactorTable(new Dictionary<int, ReactorTable.Entry>()));
        namedTest.Start();
        namedTest.EnterMap(TestGameSession.Map(EventFieldId));
        var srv = (GameServer) typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(namedTest.Session)!;
        srv.LoadEvents(namedTest.Session);
        namedTest.TakeSent();

        Assert.That(ItemBoxCommand.Start(namedTest.Session, 15, DefaultEventId, DateTime.Now, out string msg), Is.True, msg);
        byte[] add = namedTest.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.GameEvent && p[2] == 1);
        var reader = new ByteReader(add, 2);
        reader.ReadByte();
        reader.ReadInt();
        reader.ReadUnicodeString();
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadInt();
        string title = reader.ReadUnicodeString();
        string desc = reader.ReadUnicodeString();
        string banner = reader.ReadUnicodeString();
        Assert.Multiple(() => {
            Assert.That(title, Is.EqualTo("Barbosa Gift Box"));
            Assert.That(desc, Is.EqualTo("Barbosa Gift Box"));
            Assert.That(banner, Is.EqualTo("./Data/Resource/Image/Event/Bobby_Event.png"));
            Assert.That(title.Any(c => (int) c is >= 0xAC00 and <= 0xD7AF), Is.False);
            Assert.That(desc.Any(c => (int) c is >= 0xAC00 and <= 0xD7AF), Is.False);
        });
    }

    // When GameEventTable carries an ItemBox row for the chosen id, its Title and Desc are used.
    [Test]
    public void CommandStart_UsesTableTitleAndDescWhenPresent() {
        var tableBox = new ItemBox(EventFieldId, BoxItemId, "Table Title", "Table Desc", "./Data/Resource/Image/Event/Bobby_Event.png");
        var tableRow = new GameEventMetadata(DefaultEventId, GameEventType.ItemBox, DateTime.Now.AddYears(-1), DateTime.Now.AddYears(-1),
            TimeSpan.Zero, TimeSpan.Zero, [], tableBox, string.Empty, string.Empty, string.Empty, string.Empty);
        var tableTest = new TestGameSession();
        tableTest.Register(TestGameSession.Metadata(BoxItemId) with { Name = "Fallback Name" });
        tableTest.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata> { [DefaultEventId] = tableRow }));
        tableTest.SetTable(new ReactorTable(new Dictionary<int, ReactorTable.Entry>()));
        tableTest.Start();
        tableTest.EnterMap(TestGameSession.Map(EventFieldId));
        var srv = (GameServer) typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tableTest.Session)!;
        srv.LoadEvents(tableTest.Session);
        tableTest.TakeSent();

        Assert.That(ItemBoxCommand.Start(tableTest.Session, 15, DefaultEventId, DateTime.Now, out string msg), Is.True, msg);
        byte[] add = tableTest.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.GameEvent && p[2] == 1);
        var reader = new ByteReader(add, 2);
        reader.ReadByte();
        reader.ReadInt();
        reader.ReadUnicodeString();
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadInt();
        Assert.Multiple(() => {
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo("Table Title"));
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo("Table Desc"));
        });
    }
}
