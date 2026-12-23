using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The client sends an InteractObject end only when the cast of the row's reactTime it starts with the start packet
// is over (stateinteractdata.cpp:283-293, 378, 470-483); a gather's cast is cut by a running MasteryReduce event
// (interactobject.cpp:1495, gameeventvalue.cpp:644). The server refuses an end that comes too soon, for a gathered
// object only with MS2_INTERACT_CHECKS=enforce, and logs it.
public class InteractCastTimeTests {
    private const int RecipeId = 77;
    private const int RewardItemId = 30000001;

    private TestGameSession test = null!;
    private readonly InteractObjectHandler handler = new();
    private readonly List<string> lines = [];

    [SetUp]
    public void Capture() {
        lines.Clear();
        handler.Checks = InteractCheckMode.Objects;
        ILogger logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(new Lines(lines)).CreateLogger();
        typeof(PacketHandler<GameSession>).GetField("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(handler, logger);
    }

    private static InteractObjectMetadata Row(int id, InteractType type, int react, int recipeId = 0) {
        return new InteractObjectMetadata(id, type, Collection: 0, ReactCount: 0, TargetPortalId: 0, GuildPosterId: 0, WeaponItemId: 0,
            new InteractObjectMetadataItem(0, 0, 0, 0, recipeId), new InteractObjectMetadataTime(0, react, 0),
            new InteractObjectMetadataDrop(0, [], [], 0, 0), new InteractObjectMetadataEffect([], [], 0, 0), []);
    }

    private void Send(GameSession session, byte command, string name) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteInt(1);
            writer.WriteString(name);
        }));
    }

    private List<string> Early() => lines.Where(line => line.Contains("before its cast")).ToList();

    [Test]
    public void CastTime_IsTheReactTime_CutForAGatherByMasteryReduce() {
        Assert.Multiple(() => {
            Assert.That(InteractRules.CastTime(1000, false, 0), Is.EqualTo(1000));
            Assert.That(InteractRules.CastTime(3000, true, 0), Is.EqualTo(3000));
            Assert.That(InteractRules.CastTime(3000, true, 30000), Is.EqualTo(1000));
            Assert.That(InteractRules.CastTime(3000, false, 30000), Is.EqualTo(3000), "not a gather");
            Assert.That(InteractRules.CastTime(0, true, 30000), Is.EqualTo(0));
        });
    }

    [Test]
    public void EndTiming_SlackAndNoStart() {
        Assert.Multiple(() => {
            Assert.That(InteractRules.EndTiming(null, 5000, 3000), Is.EqualTo((InteractRules.EarlyEnd.NoStart, 0L)));
            Assert.That(InteractRules.EndTiming(null, 5000, 500), Is.EqualTo((InteractRules.EarlyEnd.None, 0L)), "a cast of 500 ms or less is not tested");
            Assert.That(InteractRules.EndTiming(5000, 5000, 500), Is.EqualTo((InteractRules.EarlyEnd.None, 0L)));
            Assert.That(InteractRules.EndTiming(1000, 3000, 3000), Is.EqualTo((InteractRules.EarlyEnd.Soon, 500L)));
            Assert.That(InteractRules.EndTiming(1000, 3500, 3000), Is.EqualTo((InteractRules.EarlyEnd.None, 0L)), "within the slack");
            Assert.That(InteractRules.EndTiming(1000, 9000, 3000), Is.EqualTo((InteractRules.EarlyEnd.None, 0L)));
            Assert.That(InteractRules.EndTiming(1000, 1000, 5000, startSilence: 4000), Is.EqualTo((InteractRules.EarlyEnd.Soon, 500L)), "a start held up for 4 s");
            Assert.That(InteractRules.EndTiming(1000, 1000, 5000, startSilence: 9000), Is.EqualTo((InteractRules.EarlyEnd.None, 0L)));
        });
    }

    // What the link may hold up passes once (LagBudget); a test of the refusal starts with it used up.
    private static void SpendLag(GameSession session) {
        Assert.That(session.Config.InteractLag.TryDraw(LagBudget.CapacityMs, session.Field!.FieldTick), Is.True);
    }

    // An end right after the start of a 3 s cast is refused: logged once, the object not used, no answer. With the log
    // switch it is taken as before.
    [TestCase(InteractCheckMode.Objects, true)]
    [TestCase(InteractCheckMode.Enforce, true)]
    [TestCase(InteractCheckMode.LogOnly, false)]
    public void AnEndRightAfterTheStart_IsRefused(InteractCheckMode mode, bool refused) {
        handler.Checks = mode;
        test = new TestGameSession();
        GameSession session = test.Start();
        FieldInteract interact = test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        SpendLag(session);
        Send(session, 11, "ab");
        test.TakeSent();

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(Early()[0], Does.Contain("Soon"));
        Assert.That(Early()[0], Does.Contain(refused ? "(refused)" : "(logged only)"));
        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.TakeSent(), refused ? Is.Empty : Is.Not.Empty);
        Assert.That(interact.State == InteractState.Reactable, Is.EqualTo(refused), "still to be used");
    }

    // After a refusal the object can still be used: a start and an end a cast later.
    [Test]
    public void ARefusedEnd_LeavesTheNextTry() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        SpendLag(session);
        Send(session, 11, "ab");
        Send(session, 12, "ab");
        Send(session, 11, "ab");
        session.InteractStartTick = session.Field!.FieldTick - 3000;
        test.TakeSent();

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(test.TakeSent(), Is.Not.Empty, "the end is answered");
    }

    // An end 1.5 s too early (past the slack) passes once: the allowance for the link holds 2 s.
    [Test]
    public void AnEndHeldUpOnce_IsTaken() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        Send(session, 11, "ab");
        session.InteractStartTick = session.Field!.FieldTick - 1000;
        test.TakeSent();

        Send(session, 12, "ab");

        Assert.That(Early(), Is.Empty);
        Assert.That(test.TakeSent(), Is.Not.Empty);
    }

    // A start that arrives after 6 s without a packet was held up by the link: its end can follow at once. The times are
    // those of the arrival, not of the field's turn.
    [TestCase(6000, 0)]
    [TestCase(0, 1)]
    public void AStartHeldUpByTheLink_CountsItsWait(int silence, int logged) {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 6000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        SpendLag(session);
        long tick = session.Field!.FieldTick;
        session.Arrival = new PacketArrival(tick, silence);
        Send(session, 11, "ab");
        session.Arrival = new PacketArrival(tick + 10, silence);

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(logged));
    }

    // A silence counts for the casts that fit in it, not for each start after it: of two 3 s casts right after 4 s of
    // silence the second is refused, after 7 s neither.
    [TestCase(4000, 1)]
    [TestCase(7000, 0)]
    public void ASilence_CountsOnce(int silence, int refused) {
        test = new TestGameSession();
        GameSession session = test.Start();
        FieldInteract first = test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        FieldInteract second = test.AddInteract(Row(12, InteractType.Mesh, 3000), new InteractMeshObject("cd", new Ms2InteractMesh(12, Vector3.Zero, Vector3.Zero)));
        SpendLag(session);
        session.Arrival = new PacketArrival(session.Field!.FieldTick, silence);

        Send(session, 11, "ab");
        Send(session, 12, "ab");
        Send(session, 11, "cd");
        Send(session, 12, "cd");

        Assert.That(first.State, Is.Not.EqualTo(InteractState.Reactable), "taken");
        Assert.That(second.State == InteractState.Reactable, Is.EqualTo(refused == 1));
        Assert.That(Early(), Has.Count.EqualTo(refused));
    }

    // A start is good for one end: a second one right after it has no start.
    [Test]
    public void AStart_IsGoodForOneEnd() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        FieldInteract second = test.AddInteract(Row(12, InteractType.Mesh, 3000), new InteractMeshObject("cd", new Ms2InteractMesh(12, Vector3.Zero, Vector3.Zero)));
        Send(session, 11, "ab");
        session.InteractStartTick = session.Field!.FieldTick - 3000;

        Send(session, 12, "ab");
        Assert.That(Early(), Is.Empty);
        Send(session, 12, "cd");

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(Early()[0], Does.Contain("NoStart"));
        Assert.That(second.State, Is.EqualTo(InteractState.Reactable));
    }

    // The field's thread was late with both packets: they arrived a cast apart.
    [Test]
    public void PacketsHandledTogether_AreTimedByTheirArrival() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        SpendLag(session);
        long tick = session.Field!.FieldTick;
        session.Arrival = new PacketArrival(tick - 5000, 0);
        Send(session, 11, "ab");
        session.Arrival = new PacketArrival(tick - 2000, 0);

        Send(session, 12, "ab");

        Assert.That(Early(), Is.Empty);
    }

    // The start names the nearest object, whose cast the bar runs; the end names the chosen one.
    [Test]
    public void TheCast_IsThatOfTheStartedObject() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 9000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        test.AddInteract(Row(12, InteractType.Mesh, 1000), new InteractMeshObject("cd", new Ms2InteractMesh(12, Vector3.Zero, Vector3.Zero)));
        SpendLag(session);
        Send(session, 11, "cd");
        session.InteractStartTick = session.Field!.FieldTick - 1000;

        Send(session, 12, "ab");

        Assert.That(Early(), Is.Empty);
    }

    [TestCase(null, InteractCheckMode.Objects)]
    [TestCase("", InteractCheckMode.Objects)]
    [TestCase("other", InteractCheckMode.Objects)]
    [TestCase(" Log ", InteractCheckMode.LogOnly)]
    [TestCase("ENFORCE", InteractCheckMode.Enforce)]
    public void TheSwitch(string? value, InteractCheckMode mode) {
        Assert.That(InteractCheckSetting.Parse(value), Is.EqualTo(mode));
    }

    // The silence before a packet: the longest that ended within the last second.
    [Test]
    public void SilenceBefore_TheLongestThatJustEnded() {
        test = new TestGameSession();
        GameSession session = test.Start();
        session.MarkReceived(100000);
        session.MarkReceived(102000);
        session.MarkReceived(107000);
        session.MarkReceived(107100);
        Assert.Multiple(() => {
            Assert.That(session.SilenceBefore(107100), Is.EqualTo(5000));
            Assert.That(session.SilenceBefore(108000), Is.EqualTo(5000));
            Assert.That(session.SilenceBefore(108001), Is.Zero);
        });
        session.MarkReceived(108100);
        Assert.That(session.SilenceBefore(108100), Is.EqualTo(1000));
    }

    [Test]
    public void AnEndAfterTheCast_IsNotLogged() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        Send(session, 11, "ab");
        session.InteractStartTick = session.Field!.FieldTick - 4000;

        Send(session, 12, "ab");

        Assert.That(Early(), Is.Empty);
    }

    [Test]
    public void AnEndWithoutAStart_IsLoggedAsNoStart() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(Early()[0], Does.Contain("NoStart"));
        Assert.That(Early()[0], Does.Contain("(refused)"));
    }

    // A 3 s gather under a MasteryReduce of 30000 casts 1 s: an end 800 ms after the start is in the slack.
    [TestCase(30000, 0)]
    [TestCase(0, 1)]
    public void AGather_UsesTheMasteryReduceCast(int rate, int logged) {
        GameSession session = StartGather(rate);
        SpendLag(session);
        Send(session, 11, "ab");
        session.InteractStartTick = session.Field!.FieldTick - 800;

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(logged));
    }

    // A gather too early gives nothing and answers as a failed try when enforced; by default it is logged and taken.
    [TestCase(InteractCheckMode.Enforce, true)]
    [TestCase(InteractCheckMode.Objects, false)]
    public void AnEarlyGather_IsRefusedOnlyWhenEnforced(InteractCheckMode mode, bool refused) {
        handler.Checks = mode;
        GameSession session = StartGather(rate: 0);
        SpendLag(session);
        Send(session, 11, "ab");
        test.TakeSent();

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(1));
        Assert.That(Early()[0], Does.Contain(refused ? "(refused)" : "(logged only)"));
        Assert.That(test.TakeSent(), refused ? Has.Count.EqualTo(2) : Has.Count.GreaterThan(2), "answered");
        Assert.That(session.Mastery[MasteryType.Mining] > 0, Is.EqualTo(!refused));
    }

    // A session with a 3 s gathered object "ab" and a MasteryReduce event 520001 of the rate (none for 0).
    private GameSession StartGather(int rate) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(RewardItemId));
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [RecipeId] = new(RecipeId, MasteryType.Mining, NoRewardExp: false, RequiredMastery: 0, RequiredMeso: 0, RequiredQuests: [], RequiredLevel: 0, RewardExp: 0,
                RewardMastery: 10, HighRateLimitCount: 5, NormalRateLimitCount: 10, RequiredItems: [], HabitatMapId: [],
                RewardItems: [new ItemComponent(RewardItemId, 1, 1, ItemTag.None)]),
        }));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> { [ExpType.gathering] = new(1, 1f) }));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, _ => 100L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1_000_000L)));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
        test.SetTable(new MasteryDifferentialFactorTable(new Dictionary<int, MasteryDifferentialFactorTable.Entry> { [0] = new(0, 10000) }));
        if (rate > 0) {
            test.AddEvent(520001, GameEventType.MasteryReduce, new EventRate(rate));
        }
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Drop = new MapMetadataDrop(1, 0, []) });
        test.SetGatheringCounts();
        test.AddInteract(Row(13, InteractType.Gathering, 3000, RecipeId), new InteractGatheringObject("ab", new Ms2InteractActor(13, Vector3.Zero, Vector3.Zero)));
        return session;
    }

    // The event is over: the server no longer finds it.
    private static void EndEvent(GameSession session, int id) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var cache = (IDictionary<int, GameEvent>) typeof(Maple2.Server.Game.GameServer).GetField("eventCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        cache.Remove(id);
    }

    // The client takes the MasteryReduce rate as the cast starts: a gather started under a 30000 rate casts 1 s even
    // if the event is over by the end.
    [Test]
    public void AGather_KeepsTheRateOfItsStart() {
        GameSession session = StartGather(rate: 30000);
        Send(session, 11, "ab");
        Assert.That(session.InteractStartMasteryReduce, Is.EqualTo(30000));
        session.InteractStartTick = session.Field!.FieldTick - 800;
        EndEvent(session, 520001);
        Assert.That(session.FindEvent(GameEventType.MasteryReduce), Is.Empty, "the event is over");

        Send(session, 12, "ab");

        Assert.That(Early(), Is.Empty);
    }

    // An object the client did not find usable gets no start, but the client casts on it all the same and sends the
    // end if it turned usable meanwhile: no line for an object that turned reactable after the last start.
    [Test]
    public void AnObjectTurnedReactableAfterTheStart_IsNotLogged() {
        test = new TestGameSession();
        GameSession session = test.Start();
        FieldInteract interact = test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        session.InteractStartTick = session.Field!.FieldTick - 100;
        interact.SetState(InteractState.Normal);
        interact.SetState(InteractState.Reactable);

        Send(session, 12, "ab");

        Assert.That(Early(), Is.Empty);
    }

    // One reactable since before the start is still timed.
    [Test]
    public void AnObjectReactableBeforeTheStart_IsTimed() {
        test = new TestGameSession();
        GameSession session = test.Start();
        FieldInteract interact = test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        interact.SetState(InteractState.Normal);
        interact.SetState(InteractState.Reactable);
        SpendLag(session);
        Send(session, 11, "ab");
        session.InteractStartTick = interact.ReactableTick + 1;

        Send(session, 12, "ab");

        Assert.That(Early(), Has.Count.EqualTo(1));
    }

    // Every start sets the tick, even one whose names are all refused; leaving the field clears the tick and the rate.
    [Test]
    public void TheStart_IsKeptForAnyStart_AndClearedOnLeavingTheField() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.AddInteract(Row(11, InteractType.Mesh, 3000), new InteractMeshObject("ab", new Ms2InteractMesh(11, Vector3.Zero, Vector3.Zero)));
        session.Player.Position = new Vector3(100000, 0, 0);

        Send(session, 11, "ab");
        Assert.That(session.InteractStarted, Is.Empty, "out of reach");
        Assert.That(session.InteractStartTick, Is.Not.Null, "a start whose names are all refused");
        session.InteractStartMasteryReduce = 30000;

        // What the leave clears that the test session is made without (FishingCastTests); the field's own removal is not under test.
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging))!.SetValue(session, new long[18]);
        FieldInfo dismantle = typeof(GameSession).GetField(nameof(GameSession.DismantleStaging))!;
        dismantle.SetValue(session, System.Array.CreateInstance(dismantle.FieldType.GetElementType()!, 0));
        session.Field = null;
        typeof(GameSession).GetMethod("LeaveField", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);

        Assert.Multiple(() => {
            Assert.That(session.InteractStartTick, Is.Null);
            Assert.That(session.InteractStartMasteryReduce, Is.Zero);
        });
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }
}
