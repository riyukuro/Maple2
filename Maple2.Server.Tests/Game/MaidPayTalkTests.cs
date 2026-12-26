using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The pay choice of a maid's talk. The choice goes to the thanking script, whose function takes the salary
// (table maidsalary.xml), extends the contract and gives mood and closeness; its gotoFail is the script for an owner
// short of money. An owner who cannot pay gets that one and nothing changes. The choice lists one more script, for a
// salary that is not due (it is paid). The ids are made up but for the scripts' numbers, which are the data's
// (8000 thanks, 8901 is paid already, 8900 is short of money).
// Run a second time on MySQL when MS2_TEST_GAME_DB holds the connection string of a scratch game database: the contract
// end is stored by a statement of its own there (SetMaidExpiry), which the in-memory database has not.
[TestFixture(false)]
[TestFixture(true)]
[NonParallelizable]
public class MaidPayTalkTests(bool mySql) {
    private const int MaidCube = 50400001;
    private const int MaidId = 3;
    private const int NpcId = 11900031;
    private const int Ask = 80, Thanks = 8000, Paid = 8901, Short = 8900, Chat = 81;
    private const int PayFunction = 1, ChatFunction = 2;
    private const int Mood = 50, MoodUp = 5, ExpUp = 10, Days = 30;
    private const long Salary = 300;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private NpcScriptManager talk = null!;
    private Maid maid = null!;
    private FieldNpc npc = null!;
    private long expiry;
    private IDisposable? held;
    private DbContextOptions? options;
    private long homeRow;

    private DbContextOptions? Options() {
        if (!mySql) {
            return null;
        }
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (connection == null) {
            Assert.Ignore("the contract end's own statement needs a real database: set MS2_TEST_GAME_DB");
        }
        return new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options;
    }

    [TearDown]
    public void TearDown() {
        if (options != null) {
            using var context = new Ms2Context(options);
            context.Maid.Where(row => row.OwnerId == test.AccountId).ExecuteDelete();
            context.UgcMap.Where(row => row.Id == homeRow).ExecuteDelete(); // its cubes go with it
        }
        held?.Dispose();
        held = null;
    }

    private static ScriptFunctionMetadata Function(int scriptId, int functionId, bool pay) =>
        new(NpcId, scriptId, ScriptType.Npc, functionId, false, 0, "", "", "", 0, 0, "", "", [], [], 0, "", "", "", 0, 0, MoodUp, ExpUp, pay);

    // npcScriptCondition maid_auth="1" maid_ready_to_pay="1".
    private static ScriptConditionMetadata ReadyToPay(int scriptId) =>
        new(NpcId, scriptId, ScriptType.Npc, new ScriptConditionMetadata.MaidData(true, null, true, 0, default, default, default),
            new ScriptConditionMetadata.WeddingData(null, default, null, 0, ""), [], new Dictionary<int, bool>(), new Dictionary<int, bool>(), [],
            default, default, default, default, false, false);

    // npcScriptCondition maid_auth="1" maid_ready_to_pay="!1" maid_expired="!1".
    private static ScriptConditionMetadata NotDue(int scriptId) =>
        ReadyToPay(scriptId) with { Maid = new ScriptConditionMetadata.MaidData(true, false, false, 0, default, default, default) };

    private static ScriptState State(int id, int functionId, params CinematicDistractor[] choices) =>
        new(id, ScriptStateType.Script, false, null, [new CinematicContent("", NpcTalkButton.None, functionId, choices, [])]);

    // The owner of a maid whose contract ends in five days, in their home, talking to it on the page that asks for the salary.
    private void Talk(int salaryType, long meso, long meret) {
        options = Options();
        test = new TestGameSession(options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        test.Register(TestGameSession.Metadata(MaidCube));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { MaidAffinityMax = 3, PeriodOfMaidEmployment = Days, MaidReadyToPay = 7 });
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>> {
            [NpcId] = new() { [Thanks] = ReadyToPay(Thanks), [Paid] = NotDue(Paid), [Short] = ReadyToPay(Short) },
        }));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [NpcId] = new() {
                [Thanks] = new() { [PayFunction] = Function(Thanks, PayFunction, true) },
                [Chat] = new() { [ChatFunction] = Function(Chat, ChatFunction, false) },
            },
        }));
        test.SetTable(new MaidTable(new Dictionary<int, MaidTable.Entry> { [MaidId] = new(MaidId, 1, NpcId, SalaryType: salaryType, Salary: (int) Salary) },
            new Dictionary<int, int> { [1] = 100, [2] = 200, [3] = 300 },
            new Dictionary<int, MaidTable.Recipe>(), new Dictionary<int, IReadOnlyList<MaidTable.RecipeLevel>>()));
        test.Start();
        Plot plot = test.EnterHome();
        if (options != null) {
            // The home's row, which its cubes' rows name.
            using var context = new Ms2Context(options);
            var home = new Maple2.Database.Model.UgcMap { OwnerId = test.AccountId, MapId = plot.MapId, Indoor = true, Number = plot.Number };
            context.UgcMap.Add(home);
            context.SaveChanges();
            plot.Id = homeRow = home.Id;
        }
        expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5 * 86400;
        using (GameStorage.Request db = test.Storage.Context()) {
            session.ItemMetadata.TryGet(MaidCube, out ItemMetadata? cubeMetadata);
            PlotCube? cube = db.CreateCube(plot, new PlotCube(cubeMetadata!) { Type = PlotCube.CubeType.Construction });
            maid = db.CreateMaid(new Maid {
                Uid = cube!.Id, OwnerId = session.AccountId, ItemId = MaidCube, MaidId = MaidId, CreationTime = 1700000000,
                ExpiryTime = expiry, Mood = Mood, Profile = new MaidProfile { Name = "Mia" },
            })!;
        }
        object slot = Activator.CreateInstance(typeof(FieldManager).GetNestedType("MaidSlot", BindingFlags.NonPublic)!, maid)!;
        object maids = typeof(FieldManager).GetField("maids", Any)!.GetValue(session.Field!)!;
        maids.GetType().GetMethod("TryAdd")!.Invoke(maids, [maid.Uid, slot]);
        session.State = SessionState.Connected;
        session.Currency.Meso = meso;
        session.Currency.Meret = meret;

        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(NpcId, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", Any)!.SetValue(npc, new Npc(metadata, null));
        typeof(FieldNpc).GetField("<MaidUid>k__BackingField", Any)!.SetValue(npc, maid.Uid);
        this.npc = npc;
        talk = NewTalk();
        test.TakeSent();
    }

    // The owner opens the talk, on the page that asks for the salary.
    private NpcScriptManager NewTalk() {
        ScriptState[] states = [
            State(Ask, 0, new CinematicDistractor([Thanks, Paid], [Short]), new CinematicDistractor([Chat], [Short])),
            State(Thanks, PayFunction), State(Paid, 0), State(Short, 0), State(Chat, ChatFunction),
        ];
        var opened = new NpcScriptManager(session, npc, new ScriptMetadata(NpcId, ScriptType.Npc, states.ToDictionary(state => state.Id)), states[0], NpcTalkType.Talk);
        session.NpcScript = opened;
        return opened;
    }

    private int Pick(int choice) {
        Assert.That(talk.Continue(choice), Is.True);
        test.RunFieldQueue();
        return talk.State!.Id;
    }

    // The pages sent since the last call.
    private int[] SentPages() {
        byte[] Page(int id) => NpcTalkPacket.Continue(NpcTalkType.Talk, new NpcDialogue(id, 0, NpcTalkButton.Close)).ToArray();
        int[] pages = [Ask, Thanks, Paid, Short, Chat];
        return test.TakeSent().Select(packet => pages.FirstOrDefault(id => packet.SequenceEqual(Page(id)))).Where(id => id != 0).ToArray();
    }

    private Maid Stored() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetMaid(maid.Uid)!;
    }

    private void AssertNothingChanged(long meso, long meret) {
        Maid stored = Stored();
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(meso), "mesos");
            Assert.That(session.Currency.Meret, Is.EqualTo(meret), "merets");
            Assert.That((maid.ExpiryTime, maid.Mood, maid.Exp), Is.EqualTo((expiry, Mood, 0)), "the maid in the field");
            Assert.That((stored.ExpiryTime, stored.Mood, stored.Exp), Is.EqualTo((expiry, Mood, 0)), "the stored maid");
        });
    }

    // One short of the salary, with plenty of the other money.
    [TestCase(0, Salary - 1, 1_000_000)]
    [TestCase(1, 1_000_000, Salary - 1)]
    public void AnOwnerWhoCannotPay_GetsTheFailPage_AndNothingChanges(int salaryType, long meso, long meret) {
        Talk(salaryType, meso, meret);

        Assert.That(Pick(0), Is.EqualTo(Short));
        AssertNothingChanged(meso, meret);
    }

    // The exact salary is enough: it is taken once, in its own money, and the contract runs a period longer from its end.
    [TestCase(0, Salary, 7)]
    [TestCase(1, 7, Salary)]
    public void AnOwnerWhoCanPay_PaysOnce_AndTheContractRunsLonger(int salaryType, long meso, long meret) {
        Talk(salaryType, meso, meret);

        Assert.That(Pick(0), Is.EqualTo(Thanks));

        Maid stored = Stored();
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(salaryType == 0 ? 0 : 7), "mesos");
            Assert.That(session.Currency.Meret, Is.EqualTo(salaryType == 0 ? 7 : 0), "merets");
            Assert.That((stored.ExpiryTime, stored.Mood, stored.Exp), Is.EqualTo((expiry + Days * 86400, Mood + MoodUp, ExpUp)));
        });
    }

    // The money went between the choice and its function: no mood, no closeness and no longer contract without the salary.
    [TestCase(0)]
    [TestCase(1)]
    public void MoneyGoneAfterTheChoice_GivesNothing(int salaryType) {
        Talk(salaryType, Salary, Salary);
        session.Currency.Meso = 1;
        session.Currency.Meret = 1;

        typeof(NpcScriptManager).GetMethod("MaidFunction", Any)!.Invoke(talk, [Function(Thanks, PayFunction, true), maid.Uid]);
        test.RunFieldQueue();

        AssertNothingChanged(1, 1);
    }

    // The salary is not stored: nothing is paid, nothing of the talk is given or shown, and the page is the one for a salary
    // that was not paid, not the thanks.
    [TestCase(0)]
    [TestCase(1)]
    public void ASalaryThatIsNotStored_GivesNothing(int salaryType) {
        Talk(salaryType, Salary, Salary);
        long moodTime = maid.MoodTime, affinityTime = maid.AffinityTime;
        test.FailSave = _ => true;

        int page = Pick(0);
        test.FailSave = null;

        Assert.That(page, Is.EqualTo(Short));
        AssertNothingChanged(Salary, Salary);
        Assert.Multiple(() => {
            Assert.That((maid.MoodTime, maid.AffinityTime), Is.EqualTo((moodTime, affinityTime)), "the talk's waits");
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Has.None.EqualTo(Convert.ToHexString(NpcTalkPacket.MaidMood(MoodUp).ToArray())));
        });
    }

    // The choice picked again in a second talk of the same update: the salary is no longer due, so it is taken once.
    // The thanking script asks for it (maid_ready_to_pay), as the data's do.
    [Test]
    public void ASecondPickInOneUpdate_PaysNothingMore() {
        Talk(1, 0, 2 * Salary);
        Assert.That(talk.Continue(0), Is.True);
        NpcScriptManager second = NewTalk();
        Assert.That(second.Continue(0), Is.True);
        test.RunFieldQueue();

        Maid stored = Stored();
        Assert.Multiple(() => {
            Assert.That(second.State!.Id, Is.EqualTo(Paid), "already paid");
            Assert.That(session.Currency.Meret, Is.EqualTo(Salary));
            Assert.That((stored.ExpiryTime, stored.Mood), Is.EqualTo((expiry + Days * 86400, Mood + MoodUp)));
        });
    }

    // The salary was paid in another channel that has the same home open, so this field's maid still shows the old
    // end: nothing is taken for the time paid already, and this field's maid gets the stored end.
    [Test]
    public void ASalaryPaidInAnotherChannel_IsNotTakenAgain() {
        Talk(1, 0, Salary);
        long paid = expiry + Days * 86400;
        using (var context = new Maple2.Database.Context.Ms2Context(test.Options)) {
            context.Maid.Single(row => row.Id == maid.Uid).ExpiryTime = paid.FromEpochSeconds();
            context.SaveChanges();
        }

        int page = Pick(0);

        Assert.Multiple(() => {
            Assert.That(page, Is.EqualTo(Paid), "already paid");
            Assert.That(SentPages(), Is.EqualTo(new[] { Paid }), "the one page sent");
            Assert.That(session.Currency.Meret, Is.EqualTo(Salary));
            Assert.That((maid.ExpiryTime, maid.Mood), Is.EqualTo((paid, Mood)), "the maid in the field");
            Assert.That((Stored().ExpiryTime, Stored().Mood), Is.EqualTo((paid, Mood)), "the stored maid");
        });
    }

    // The one page the client is sent: the thanks for a salary paid, else the answer to the refusal.
    [TestCase(false, Thanks)]
    [TestCase(true, Short)]
    public void OnePageIsSent(bool notStored, int page) {
        Talk(1, 0, Salary);
        test.FailSave = notStored ? _ => true : null;

        Pick(0);
        test.FailSave = null;

        Assert.That(SentPages(), Is.EqualTo(new[] { page }));
    }

    // The maid left the home while the page that asks for the salary was open: nothing is paid, no thanks, the talk ends.
    [Test]
    public void AMaidThatIsGone_IsNotPaid() {
        Talk(1, 0, Salary);
        object maids = typeof(FieldManager).GetField("maids", Any)!.GetValue(session.Field!)!;
        maids.GetType().GetMethod("Clear")!.Invoke(maids, []);

        Assert.That(talk.Continue(0), Is.False);

        Assert.That(SentPages(), Is.Empty);
        Assert.That(session.Currency.Meret, Is.EqualTo(Salary));
    }

    // Two channels store the end of the same contract at the same moment: one of them does, however often it is tried.
    [Test]
    public void TwoChannelsAtOnce_StoreOneEnd() {
        Assume.That(mySql, "only a real database runs the two at once");
        Talk(1, 0, 0);
        const int tries = 20;
        int stored = 0;
        for (int i = 0; i < tries; i++) {
            long from = expiry + i * 60;
            using var start = new Barrier(2);
            Task<bool>[] channels = Enumerable.Range(0, 2).Select(_ => Task.Run(() => {
                using GameStorage.Request db = test.Storage.Context();
                start.SignalAndWait();
                return db.SetMaidExpiry(maid.Uid, from, from + 60);
            })).ToArray();
            Task.WaitAll(channels);
            stored += channels.Count(channel => channel.Result);
        }

        Assert.That((stored, Stored().ExpiryTime), Is.EqualTo((tries, expiry + tries * 60)));
    }

    // A script that takes no salary is as before for an owner without any money: its mood and closeness are given.
    [Test]
    public void AScriptWithoutASalary_NeedsNoMoney() {
        Talk(1, 0, 0);

        Assert.That(Pick(1), Is.EqualTo(Chat));

        Maid stored = Stored();
        Assert.That((stored.ExpiryTime, stored.Mood, stored.Exp), Is.EqualTo((expiry, Mood + MoodUp, ExpUp)));
    }
}
