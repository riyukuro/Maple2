using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ServerWindows;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The event boards of SERVER_WINDOWS: what a file may say, how the goals of the day are counted, that each reward is
// given once, and that a client without the extension is sent the bytes it was sent before.
[NonParallelizable]
public class EventBoardTests {
    private const int Prize = 20000001;
    private const int Second = 20000002;
    private const int Monster = 21000001;

    private const string Daily = """
        {
          // The operator's own words, in two languages.
          "title": { "en": "Goals of the day", "kr": "KR title" },
          "texts": { "claim": "Take it" },
          "goals": [
            { "id": "hunt", "title": { "key": "s_goal", "args": [ { "npc": 21000001 } ] }, "condition": "npc", "code": "21000001, 21000005-21000007", "times": 3,
              "reward": [ { "item": 20000001, "count": 5 }, { "item": 20000002, "rank": 3 } ] },
            { "id": "dungeon", "title": "Finish a dungeon", "text": "Any of them.", "picture": { "sign": "quest" }, "condition": "dungeon_clear", "times": 1,
              "reward": [ { "item": 20000001 } ] },
          ],
        }
        """;

    private static EventBoard Read(string json) => EventBoards.Read("daily", json, id => id is Prize or Second);

    private static string Goal(string fields) => $"{{ \"title\": \"T\", \"goals\": [ {{ \"id\": \"a\", \"title\": \"A\", {fields} }} ] }}";
    private const string Reward = "\"reward\": [ { \"item\": 20000001 } ]";

    [Test]
    public void AFile_BecomesABoard() {
        EventBoard board = Read(Daily);

        Assert.Multiple(() => {
            Assert.That(board.Title.In("kr").GetValue<string>(), Is.EqualTo("KR title"));
            Assert.That(board.Title.In("fr").GetValue<string>(), Is.EqualTo("Goals of the day"));
            Assert.That(board.Text("claim").In("en").GetValue<string>(), Is.EqualTo("Take it"));
            Assert.That(board.Text("notDone").In("en").GetValue<string>(), Is.EqualTo("Not done yet"));
            Assert.That(board.Goals.Select(goal => goal.Id), Is.EqualTo(new[] { "hunt", "dungeon" }));
            Assert.That(board.Goals[0].Condition.Value, Is.EqualTo(3));
            Assert.That(board.Goals[0].Condition.Codes!.Integers, Is.EqualTo(new[] { Monster }));
            Assert.That(board.Goals[0].Condition.Codes!.Range!.Value.Max, Is.EqualTo(21000007));
            Assert.That(board.Goals[0].Reward, Is.EqualTo(new[] { new BoardReward(Prize, 5, -1), new BoardReward(Second, 1, 3) }));
        });
    }

    // One bad goal leaves the others; the reason is in the log.
    [TestCase("\"condition\": \"npc\", \"times\": 0, " + Reward)]
    [TestCase("\"condition\": \"npc\", \"times\": 1.5, " + Reward)]
    [TestCase("\"condition\": \"nothing\", \"times\": 1, " + Reward)]
    [TestCase("\"condition\": \"5\", \"times\": 1, " + Reward)]
    [TestCase("\"condition\": \"unknown\", \"times\": 1, " + Reward)]
    [TestCase("\"condition\": \"item_collect\", \"times\": 1, " + Reward)]
    [TestCase("\"condition\": \"npc\", \"code\": \"9-2\", \"times\": 1, " + Reward)]
    [TestCase("\"condition\": \"npc\", \"times\": 1")]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"reward\": []")]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"reward\": [ { \"item\": 5 } ]")]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"reward\": [ { \"item\": 20000001, \"count\": -1 } ]")]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"picture\": { \"pack\": \"../a\" }, " + Reward)]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"text\": \"a\\u202Eb\", " + Reward)]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"text\": \"\\u200B\\u3164\", " + Reward)]
    [TestCase("\"condition\": \"npc\", \"times\": 1, \"picture\": { \"sign\": \"qest\" }, " + Reward)]
    public void AGoalThatCannotWork_IsLeftOut(string fields) {
        Assert.That(Read(Goal("\"condition\": \"npc\", \"times\": 1, " + Reward)).Goals, Has.Count.EqualTo(1));
        Assert.That(Read(Goal(fields)).Goals, Is.Empty);
    }

    [TestCase("[]")]
    [TestCase("{ \"goals\": [] }")]
    [TestCase("{ \"title\": \"T\" }")]
    [TestCase("{ \"title\": \"0123456789012345678901234567890123456789+\", \"goals\": [] }")]
    [TestCase("{ \"title\": \"T\", \"texts\": { \"clam\": \"x\" }, \"goals\": [] }")]
    [TestCase("{ \"title\": \"T\", \"texts\": \"Take it\", \"goals\": [] }")]
    [TestCase("{ \"title\": \"T\", \"texts\": [ \"Take it\" ], \"goals\": [] }")]
    [TestCase("{ \"title\": { \"en\": \"T\", \"kr\": \"\\u3164\" }, \"goals\": [] }")]
    public void AFileThatIsNoBoard_SaysWhy(string json) => Assert.That(() => Read(json), Throws.InstanceOf<FormatException>());

    // A window has 64 KB; one that is larger would be offered in the menu and never open.
    [TestCase("kr", 500, false)]
    [TestCase("en", 500, false)]
    [TestCase("kr", 300, true)]
    public void ABoardLargerThanAWindow_IsNoBoard(string language, int length, bool fits) {
        string text = $"{{ \"en\": \"short\", \"{language}\": \"{new string('\uAC00', length)}\" }}".Replace("\"en\": \"short\", \"en\"", "\"en\"");
        string goals = string.Join(',', Enumerable.Range(0, EventBoards.MaxGoals).Select(i =>
            $"{{ \"id\": \"g{i}\", \"title\": {text}, \"text\": {text}, \"condition\": \"npc\", \"times\": 1, {Reward} }}"));
        string json = $"{{ \"title\": \"T\", \"texts\": {{ \"notDone\": {text} }}, \"goals\": [ {goals} ] }}";

        if (!fits) {
            Assert.That(() => Read(json), Throws.InstanceOf<FormatException>().With.Message.Contains(ServerWindowPacket.MaxBody.ToString()));
            return;
        }
        board = Read(json);
        day = new EventBoardManager(session, [board]);
        var window = new EventBoardWindow(day, board);
        Assert.That(ServerWindowPacket.Bytes(window.Describe(new ServerWindowViewer(language, new HashSet<string> { "countdown" }))), Has.Length.InRange(50_000, ServerWindowPacket.MaxBody));
    }

    [Test]
    public void AFolder_GivesTheBoardsThatCanBeRead() {
        string folder = Directory.CreateTempSubdirectory("boards").FullName;
        try {
            System.IO.File.WriteAllText(Path.Combine(folder, "b.json"), Daily);
            System.IO.File.WriteAllText(Path.Combine(folder, "a.json"), Daily);
            System.IO.File.WriteAllText(Path.Combine(folder, "broken.json"), "{");
            System.IO.File.WriteAllText(Path.Combine(folder, "Big Name.json"), Daily);
            System.IO.File.WriteAllText(Path.Combine(folder, "notes.txt"), "x");

            Assert.Multiple(() => {
                Assert.That(EventBoards.Load(folder, _ => true).Select(board => board.Id), Is.EqualTo(new[] { "a", "b" }));
                Assert.That(EventBoards.Load(Path.Combine(folder, "none"), _ => true), Is.Empty);
                Assert.That(EventBoards.Load("", _ => true), Is.Empty);
            });
        } finally {
            Directory.Delete(folder, true);
        }
    }

    private TestGameSession test = null!;
    private EventBoard board = null!;
    private EventBoardManager day = null!;
    private DateTime now;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        board = Read(Daily);
        now = new DateTime(2026, 12, 30, 15, 0, 0);
        test = Live();
        day = new EventBoardManager(session, [board]);
    }

    private TestGameSession Live() {
        var made = new TestGameSession();
        made.Register(TestGameSession.Metadata(Prize), TestGameSession.Metadata(Second));
        made.Start();
        made.SavingConfig(made.Session);
        typeof(GameSession).GetField("preMigrationSaved", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(made.Session, false);
        made.Session.State = SessionState.Connected;
        made.Session.GameEvent.Clock = () => now;
        made.TakeSent();
        return made;
    }

    private void Kill(int count = 1, int npc = Monster) => day.Update(ConditionType.npc, count, "", 0, "", npc);

    private (long Count, bool Taken)[] Goals() => day.Day(board).Goals.Select(goal => (goal.Count, goal.Taken)).ToArray();

    private int InBag(int item) => session.Item.Inventory.Find(item).Sum(found => found.Amount);

    [Test]
    public void AGoal_CountsWhatItsConditionNames_UpToItsNumber() {
        int changed = 0;
        day.Changed = () => changed++;
        Kill(npc: 5);
        day.Update(ConditionType.map, 1, "", 0, "", Monster);
        Assert.That(changed, Is.Zero);
        Kill();
        Kill(npc: 21000006);
        Assert.That((changed, Goals()[0].Count), Is.EqualTo((2, 2L)));
        Kill(50);
        Kill();

        Assert.Multiple(() => {
            Assert.That(Goals(), Is.EqualTo(new[] { (3L, false), (0L, false) }));
            Assert.That(changed, Is.EqualTo(3), "a goal that is reached counts no more");
        });
    }

    [Test]
    public void AReward_IsGivenOnce() {
        test.EnterMap(TestGameSession.Map(2000023));
        Assert.That(day.Claim(board, "hunt"), Is.EqualTo(EventBoardManager.Claimed.Refused), "not reached");
        Kill(3);
        EventBoardManager.Claimed first = day.Claim(board, "hunt"), second = day.Claim(board, "hunt");

        Assert.Multiple(() => {
            Assert.That((first, second), Is.EqualTo((EventBoardManager.Claimed.ToBag, EventBoardManager.Claimed.Refused)));
            Assert.That((InBag(Prize), InBag(Second)), Is.EqualTo((5, 1)));
            Assert.That(session.Item.Inventory.Find(Second).Single().Rarity, Is.EqualTo(3));
            Assert.That(Goals()[0], Is.EqualTo((3L, true)));
            Assert.That(day.Claim(board, "dungeon"), Is.EqualTo(EventBoardManager.Claimed.Refused));
            Assert.That(day.Claim(board, "other"), Is.EqualTo(EventBoardManager.Claimed.Refused));
            Assert.That(test.StoredEventValues(0)[GameEventUserValueType.EventBoardClaims], Is.EqualTo("daily/hunt"));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [Test]
    public void ARewardOfMoreThanAStack_ComesWhole() {
        test.EnterMap(TestGameSession.Map(2000023));
        board = Read(Goal("\"condition\": \"npc\", \"times\": 1, \"reward\": [ { \"item\": 20000001, \"count\": 250 } ]"));
        day = new EventBoardManager(session, [board]);
        Kill();

        Assert.Multiple(() => {
            Assert.That(day.Claim(board, "a"), Is.EqualTo(EventBoardManager.Claimed.ToBag));
            Assert.That(session.Item.Inventory.Find(Prize).Select(item => item.Amount), Is.EquivalentTo(new[] { 100, 100, 50 }));
        });
    }

    // A player between two fields has no bag to look into; the items come by mail.
    [Test]
    public void ARewardTheBagDoesNotTake_ComesByMail() {
        session.Field = null!;
        Kill(3);

        Assert.That(day.Claim(board, "hunt"), Is.EqualTo(EventBoardManager.Claimed.ToMail));
        Assert.That((test.Mailed(Prize), test.Mailed(Second)), Is.EqualTo((5, 1)));
    }

    [Test]
    public void AClaimThatIsNotStored_StaysOpen() {
        test.EnterMap(TestGameSession.Map(2000023));
        Kill(3);
        test.FailSave = TestGameSession.NewItem(Prize);
        EventBoardManager.Claimed failed = day.Claim(board, "hunt");
        (int prizes, bool taken) = (InBag(Prize), Goals()[0].Taken);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((failed, prizes, taken), Is.EqualTo((EventBoardManager.Claimed.Refused, 0, false)));
            Assert.That(day.Claim(board, "hunt"), Is.EqualTo(EventBoardManager.Claimed.ToBag));
            Assert.That(InBag(Prize), Is.EqualTo(5));
        });
    }

    [Test]
    public void ALaterLoginTheSameDay_GoesOn_TheNextDayStartsAnew() {
        test.EnterMap(TestGameSession.Map(2000023));
        Kill(3);
        day.Claim(board, "hunt");
        day.Update(ConditionType.dungeon_clear, 1, "", 0, "", 0);
        day = new EventBoardManager(session, [board]);
        Assert.That(Goals(), Is.EqualTo(new[] { (3L, true), (1L, false) }));

        int changed = 0;
        day.Changed = () => changed++;
        now = new DateTime(2026, 12, 30, 23, 59, 59);
        day.Tick();
        Assert.That(changed, Is.Zero);
        Assert.That(day.Day(board).LeftSeconds, Is.EqualTo(1));
        now = new DateTime(2026, 12, 31);
        day.Tick();

        Assert.Multiple(() => {
            Assert.That(changed, Is.EqualTo(1));
            Assert.That(Goals(), Is.EqualTo(new[] { (0L, false), (0L, false) }));
            Assert.That(day.Day(board).LeftSeconds, Is.EqualTo(86400));
            Assert.That(day.Claim(board, "dungeon"), Is.EqualTo(EventBoardManager.Claimed.Refused), "yesterday's");
        });
        Kill(3);
        Assert.That(day.Claim(board, "hunt"), Is.EqualTo(EventBoardManager.Claimed.ToBag));
        Assert.That(InBag(Prize), Is.EqualTo(10));
    }

    [Test]
    public void TheBoardsValues_AreSentToNoClient() {
        test.TakeSent();
        Kill(3);
        session.GameEvent.Load();

        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(sent, Is.Not.Empty);
            Assert.That(sent.Select(packet => Encoding.Unicode.GetString(packet) + Encoding.Unicode.GetString(packet, 1, packet.Length - 1)), Has.None.Contains("daily/"));
            Assert.That(sent.SelectMany(packet => Enumerable.Range(0, Math.Max(0, packet.Length - 3)).Select(at => BitConverter.ToInt32(packet, at))), Has.None.InRange(2480, 2481));
        });
    }

    #region The whole way: a client's bytes in, the server's bytes out
    private static void Agree(TestGameSession test, ExtensionSet agreed) => typeof(Session).GetProperty(nameof(Session.Extensions))!.SetValue(test.Session, agreed);

    private static byte[][] Extensions(TestGameSession test) => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Extension).ToArray();

    // As the channel hands a packet over: the handler puts it on the field's queue, or takes it itself.
    private void Receive(params byte[] request) {
        var queue = new List<(FieldPacketHandler handler, GameSession session, ByteReader reader)>();
        typeof(FieldManager).GetField("queuedPackets", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Field, queue);
        Assert.That(new ExtensionHandler().TryHandleDeferred(session, TestGameSession.Packet(writer => {
            writer.WriteByte((byte) ExtensionCommand.ServerWindows);
            writer.WriteBytes(request);
        })), Is.True);
        foreach ((FieldPacketHandler handler, GameSession sender, ByteReader reader) in queue) {
            handler.Handle(sender, reader);
        }
    }

    private static byte[] Press(uint act, uint window, uint revision, string row) {
        var writer = new ByteWriter();
        writer.WriteByte(2);
        writer.Write<uint>(act);
        writer.Write<uint>(window);
        writer.Write<uint>(revision);
        foreach (string name in new[] { "goals", row, "claim" }) {
            writer.WriteByte((byte) name.Length);
            writer.WriteBytes(Encoding.ASCII.GetBytes(name));
        }
        writer.WriteByte(0);
        return writer.ToArray();
    }

    [Test]
    public void TheOffer_GoesOutOnlyWhenAFolderIsNamed() {
        string before = Target.ServerWindows;
        try {
            Target.ServerWindows = "";
            GameSession off = new TestGameSession().Start();
            byte[] helloOff = off.WriteHello().ToArray();
            Target.ServerWindows = "boards";
            GameSession on = new TestGameSession().Start();
            byte[] helloOn = on.WriteHello().ToArray();

            Assert.Multiple(() => {
                Assert.That(off.ExtensionsOffered.Has(ServerExtension.ServerWindows), Is.False);
                Assert.That(on.ExtensionsOffered, Is.EqualTo(off.ExtensionsOffered.Union(ExtensionSet.Of(ServerExtension.ServerWindows))));
                // Every client gets the hello. The original one reads its first 19 bytes; the offer's bit is behind them, and nothing else moves.
                Assert.That(helloOn, Has.Length.EqualTo(helloOff.Length));
                Assert.That(Enumerable.Range(0, helloOn.Length).Where(i => helloOn[i] != helloOff[i]), Is.EqualTo(new[] { 19 + 8 + (int) ServerExtension.ServerWindows / 8 }));
            });
        } finally {
            Target.ServerWindows = before;
        }
    }

    // The original client and an older client of ours agree on nothing or on less: the same kills send the same bytes
    // as on a server without boards, and a packet of the extension is dropped.
    [Test]
    public void AClientWithoutTheExtension_SeesNoDifference() {
        string before = Target.ServerWindows;
        try {
            byte[][] Play(string folder, ExtensionSet agreed) {
                Target.ServerWindows = folder;
                test = Live();
                Agree(test, agreed);
                test.EnterMap(TestGameSession.Map(2000023));
                test.TakeSent();
                typeof(GameSession).GetMethod("OfferWindows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
                Receive(1, 1, 0, 0, 0, 5, (byte) 'd', (byte) 'a', (byte) 'i', (byte) 'l', (byte) 'y');
                for (int i = 0; i < 3; i++) {
                    session.ConditionUpdate(ConditionType.npc, codeLong: Monster);
                    session.UpdateWindows(i * 1000);
                }
                session.GameEvent.Load();
                Assert.That(session.Windows, Is.Null);
                Assert.That(test.StoredEventValues(0), Is.Empty);
                return test.TakeSent().Select(TestGameSession.NoClock).ToArray();
            }

            string folder = Path.GetTempPath();
            Assert.Multiple(() => {
                Assert.That(Play(folder, ExtensionSet.Empty), Is.EqualTo(Play("", ExtensionSet.Empty)));
                Assert.That(Play(folder, ExtensionSet.Implemented), Is.EqualTo(Play("", ExtensionSet.Implemented)));
            });
        } finally {
            Target.ServerWindows = before;
        }
    }

    [Test]
    public void AClientWithTheExtension_OpensTheBoard_SeesItMove_AndTakesTheReward() {
        Agree(test, ExtensionSet.Of(ServerExtension.ServerWindows));
        test.EnterMap(TestGameSession.Map(2000023));
        // the offer comes at the entry to the server, and the client says hello while it still loads the field
        session.State = SessionState.ChangeMap;
        session.StartWindows([board]);
        session.Windows!.SendOffer();
        Receive(0, 1, 2, (byte) 'e', (byte) 'n', 2, 4, (byte) 'l', (byte) 'i', (byte) 's', (byte) 't', 9, (byte) 'c', (byte) 'o', (byte) 'u', (byte) 'n', (byte) 't',
            (byte) 'd', (byte) 'o', (byte) 'w', (byte) 'n');
        Assert.That(Extensions(test).Select(packet => packet[3]), Is.EqualTo(new byte[] { 0 }));

        session.State = SessionState.Connected;
        Receive(1, 1, 0, 0, 0, 5, (byte) 'd', (byte) 'a', (byte) 'i', (byte) 'l', (byte) 'y');
        byte[] open = Extensions(test).Single();
        Assert.That((open[3], open[12], open[13]), Is.EqualTo(((byte) 1, (byte) ServerWindowCause.Act, (byte) 1)));

        for (int i = 0; i < 3; i++) {
            session.ConditionUpdate(ConditionType.npc, codeLong: Monster);
        }
        session.UpdateWindows(1000);
        Assert.That(Extensions(test).Select(packet => packet[3]), Is.EqualTo(new byte[] { 2 }));

        Receive(Press(2, 1, 1, "hunt"));
        Assert.That(InBag(Prize), Is.Zero, "the button was off in the revision the press names");
        Assert.That(Extensions(test).Single()[12], Is.EqualTo(1));

        Receive(Press(3, 1, 2, "hunt"));
        byte[][] taken = Extensions(test);
        Assert.Multiple(() => {
            Assert.That(taken.Select(packet => packet[3]), Is.EqualTo(new byte[] { 2, 4 }));
            Assert.That(taken[1][12], Is.Zero, "done");
            Assert.That(InBag(Prize), Is.EqualTo(5));
        });

        Receive(Press(4, 1, 3, "hunt"));
        Receive(Press(3, 1, 2, "hunt"));
        Assert.That(InBag(Prize), Is.EqualTo(5));
        Assert.That(Extensions(test).Select(packet => (packet[3], packet[12])), Is.EqualTo(new[] { ((byte) 4, (byte) 1), ((byte) 4, (byte) 1) }));
    }

    [Test]
    public void APlayerWhoAsksTooOften_IsAnsweredNoMore() {
        Agree(test, ExtensionSet.Of(ServerExtension.ServerWindows));
        Assert.That(Enumerable.Range(0, 100).Count(_ => session.TakesWindowRequest(1000)), Is.EqualTo(GameSession.WindowRequestBurst));
        Assert.That(session.TakesWindowRequest(1000 + GameSession.WindowRequestRefillMs), Is.True);
    }

    [Test]
    public void ARequestOverTheLimit_AndDamagedOnes_AreDropped() {
        Agree(test, ExtensionSet.Of(ServerExtension.ServerWindows));
        test.EnterMap(TestGameSession.Map(2000023));
        session.StartWindows([board]);
        session.Windows!.SendOffer();
        test.TakeSent();
        Receive(new byte[ServerWindowRequest.MaxSize + 1]);
        Receive();
        Receive(9);
        Receive(2, 1);
        Assert.That(Extensions(test), Is.Empty);
        Assert.That(test.Errors, Is.Empty);
    }
    #endregion
}
