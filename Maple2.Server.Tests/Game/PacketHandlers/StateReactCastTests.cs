using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Metadata;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The client sends StateReact for a reactor with a reactTimeMSec only when the react state's cast of that time is over
// (actionkeyobject.cpp:2909-2934, statereact.cpp:157-168, 302-314), one react at a time. The server logs a react that
// comes sooner than its cast after the last one, and refuses it with MS2_INTERACT_CHECKS=enforce.
public class StateReactCastTests {
    private const int ObjectId = 7001;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private readonly StateReactHandler handler = new();
    private readonly List<string> lines = [];

    [SetUp]
    public void Capture() {
        lines.Clear();
        handler.Checks = InteractCheckMode.Objects;
        ILogger logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new Lines(lines)).CreateLogger();
        typeof(PacketHandler<GameSession>).GetField("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(handler, logger);
    }

    // A reactor in its sleep state where the player stands: the react is handled up to the state test and takes nothing.
    private void Start(int reactTimeMs, ReactorStateType type = ReactorStateType.Sleep) {
        test = new TestGameSession();
        test.Start();
        typeof(ConfigManager).GetField(nameof(ConfigManager.ReactLog))!.SetValue(session.Config, new LogGate());
        var metadata = new ReactorTable.Entry(10000000, 155, reactTimeMs, 0, [new ReactorTable.State(101, type, 15, 30, [])], []);
        FieldInfo field = typeof(FieldManager).GetField("fieldReactors", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (field.GetValue(session.Field) == null) {
            field.SetValue(session.Field, new ConcurrentDictionary<int, FieldReactor>());
        }
        var reactors = (ConcurrentDictionary<int, FieldReactor>) field.GetValue(session.Field)!;
        reactors[ObjectId] = new FieldReactor(session.Field!, ObjectId, "a", metadata, session.Player.Position, default);
        // What the link may hold up passes once; used up here.
        Assert.That(session.Config.InteractLag.TryDraw(LagBudget.CapacityMs, session.Field!.FieldTick), Is.True);
    }

    private void React(int objectId = ObjectId) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(objectId);
        }));
    }

    private List<string> Early() => lines.Where(line => line.Contains("before its cast")).ToList();

    [Test]
    public void ReactEarlyBy_TheCastLessTheSlack() {
        Assert.Multiple(() => {
            Assert.That(ReactorRules.ReactEarlyBy(null, 1000, 1500), Is.Zero, "no react before");
            Assert.That(ReactorRules.ReactEarlyBy(1000, 1500, 1500), Is.EqualTo(500));
            Assert.That(ReactorRules.ReactEarlyBy(1000, 2000, 1500), Is.Zero, "within the slack");
            Assert.That(ReactorRules.ReactEarlyBy(1000, 1500, 1500, lastSilence: 700), Is.Zero, "the last one was held up");
            Assert.That(ReactorRules.ReactEarlyBy(1000, 1000, 500), Is.Zero, "a cast of 500 ms or less is not tested");
            Assert.That(ReactorRules.ReactEarlyBy(1000, 1000, 0), Is.Zero, "no cast");
        });
    }

    [Test]
    public void TwoReactsAtOnce_LogTheSecond() {
        Start(1500);

        React();
        Assert.That(Early(), Is.Empty, "the first react has nothing to be timed against");
        React();

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void AReactAfterItsCast_IsNotLogged() {
        Start(1500);
        React();
        session.LastReactTick = session.Field!.FieldTick - 2000;

        React();

        Assert.That(Early(), Is.Empty);
    }

    // A reactor without a cast sends at once.
    [Test]
    public void AReactorWithoutACast_IsNotTimed() {
        Start(0);

        React();
        React();

        Assert.That(Early(), Is.Empty);
    }

    // A react naming a reactor the field lacks still counts as the last react (the client cast for it).
    [Test]
    public void AReactOnAGoneReactor_StillSetsTheTick() {
        Start(1500);

        React(ObjectId + 1);
        React();

        Assert.That(Early(), Has.Count.EqualTo(1));
    }

    // A react that is logged is handled as before: a connect state still takes the player.
    [Test]
    public void ALoggedReact_IsStillHandled() {
        Start(1500, ReactorStateType.Connect);

        React(ObjectId + 1);
        React();

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(Reactor().IsConnected(session.CharacterId), Is.True);
    }

    // Enforced, an early react does nothing, and the time until the next is counted from the last one taken.
    [Test]
    public void AnEarlyReact_IsRefusedWhenEnforced() {
        handler.Checks = InteractCheckMode.Enforce;
        Start(1500, ReactorStateType.Connect);
        React(ObjectId + 1);
        long? first = session.LastReactTick;

        React();
        Assert.That(Early()[0], Does.Contain("(refused)"));
        Assert.That(Reactor().IsConnected(session.CharacterId), Is.False);
        Assert.That(session.LastReactTick, Is.EqualTo(first));

        session.LastReactTick = session.Field!.FieldTick - 1500;
        React();
        Assert.That(Reactor().IsConnected(session.CharacterId), Is.True);
    }

    // One line per LogGate.EveryMs; the reacts in between are counted into the next line.
    [Test]
    public void EarlyReacts_AreLoggedOncePerGate() {
        Start(1500);

        React();
        React();
        React();
        React();

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(session.Config.ReactLog.Count(session.Field!.FieldTick + LogGate.EveryMs), Is.EqualTo(3), "the two held back and this one");
    }

    // A new field starts with no react to time against (GameSession.LeaveField).
    [Test]
    public void LeavingTheField_ClearsTheLastReact() {
        Start(1500);
        React();
        Assert.That(session.LastReactTick, Is.Not.Null);

        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging))!.SetValue(session, new long[18]);
        FieldInfo dismantle = typeof(GameSession).GetField(nameof(GameSession.DismantleStaging))!;
        dismantle.SetValue(session, System.Array.CreateInstance(dismantle.FieldType.GetElementType()!, 0));
        session.Field = null;
        typeof(GameSession).GetMethod("LeaveField", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);

        Assert.That(session.LastReactTick, Is.Null);
    }

    // A reward state that takes one of a stack of 3 and gives an item, with no session save after it (a crash): the
    // stack's row is one less, as the reward's row is there. Before, the take was in memory only and came back with
    // the reward kept.
    [TestCase(false)]
    [TestCase(true)]
    public void ARewardReact_TheTakeIsStoredWithTheReward(bool rewardFails) {
        test = new TestGameSession();
        Maple2.Model.Game.Item stack = test.Store(TestGameSession.Metadata(20000001, type: 2), amount: 3);
        test.Register(TestGameSession.Metadata(20000002, type: 2));
        test.Start();
        typeof(ConfigManager).GetField(nameof(ConfigManager.ReactLog))!.SetValue(session.Config, new LogGate());
        var metadata = new ReactorTable.Entry(10000000, 155, 0, 0,
            [new ReactorTable.State(101, ReactorStateType.Reward, 15, 30, [new ReactorTable.ConditionItem(20000001, 0, 1, 1)])],
            [new ReactorTable.Reward(20000002, 1, 1)]);
        FieldInfo field = typeof(FieldManager).GetField("fieldReactors", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (field.GetValue(session.Field) == null) {
            field.SetValue(session.Field, new ConcurrentDictionary<int, FieldReactor>());
        }
        var reactors = (ConcurrentDictionary<int, FieldReactor>) field.GetValue(session.Field)!;
        reactors[ObjectId] = new FieldReactor(session.Field!, ObjectId, "a", metadata, session.Player.Position, default);
        reactors[ObjectId].Connect(session.CharacterId);

        test.FailSave = rewardFails ? TestGameSession.NewItem(20000002) : null;
        React();
        test.FailSave = null;

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        int Rows(int itemId) => context.Item.Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(stack.Uid)!.Amount, Is.EqualTo(rewardFails ? 3 : 2));
            Assert.That(Rows(20000002), Is.EqualTo(rewardFails ? 0 : 1));
            Assert.That(Rows(20000001), Is.EqualTo(rewardFails ? 3 : 2));
        });
    }

    private FieldReactor Reactor() {
        var reactors = (ConcurrentDictionary<int, FieldReactor>) typeof(FieldManager).GetField("fieldReactors", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Field)!;
        return reactors[ObjectId];
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }
}
