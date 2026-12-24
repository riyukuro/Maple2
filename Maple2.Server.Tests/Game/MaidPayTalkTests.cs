using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The pay choice of a maid's talk. The choice goes to the thanking script, whose function takes the salary
// (table maidsalary.xml), extends the contract and gives mood and closeness; its gotoFail is the script for an owner
// short of money. An owner who cannot pay gets that one and nothing changes. The ids are made up but for the scripts'
// numbers, which are the data's (8000 thanks, 8900 is short of money).
[NonParallelizable]
public class MaidPayTalkTests {
    private const int MaidCube = 50400001;
    private const int MaidId = 3;
    private const int NpcId = 11900031;
    private const int Ask = 80, Thanks = 8000, Short = 8900, Chat = 81;
    private const int PayFunction = 1, ChatFunction = 2;
    private const int Mood = 50, MoodUp = 5, ExpUp = 10, Days = 30;
    private const long Salary = 300;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private NpcScriptManager talk = null!;
    private Maid maid = null!;
    private long expiry;

    private static ScriptFunctionMetadata Function(int scriptId, int functionId, bool pay) =>
        new(NpcId, scriptId, ScriptType.Npc, functionId, false, 0, "", "", "", 0, 0, "", "", [], [], 0, "", "", "", 0, 0, MoodUp, ExpUp, pay);

    private static ScriptState State(int id, int functionId, params CinematicDistractor[] choices) =>
        new(id, ScriptStateType.Script, false, null, [new CinematicContent("", NpcTalkButton.None, functionId, choices, [])]);

    // The owner of a maid whose contract ends in five days, in their home, talking to it on the page that asks for the salary.
    private void Talk(int salaryType, long meso, long meret) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(MaidCube));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { MaidAffinityMax = 3, PeriodOfMaidEmployment = Days });
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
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
        ScriptState[] states = [
            State(Ask, 0, new CinematicDistractor([Thanks], [Short]), new CinematicDistractor([Chat], [Short])),
            State(Thanks, PayFunction), State(Short, 0), State(Chat, ChatFunction),
        ];
        talk = new NpcScriptManager(session, npc, new ScriptMetadata(NpcId, ScriptType.Npc, states.ToDictionary(state => state.Id)), states[0], NpcTalkType.Talk);
        session.NpcScript = talk;
        test.TakeSent();
    }

    private int Pick(int choice) {
        Assert.That(talk.Continue(choice), Is.True);
        test.RunFieldQueue();
        return talk.State!.Id;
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

    // As above, gone before the field's thread takes it.
    [TestCase(0)]
    [TestCase(1)]
    public void MoneyGoneBeforeTheFieldTakesIt_GivesNothing(int salaryType) {
        Talk(salaryType, Salary, Salary);

        typeof(NpcScriptManager).GetMethod("MaidFunction", Any)!.Invoke(talk, [Function(Thanks, PayFunction, true), maid.Uid]);
        session.Currency.Meso = 1;
        session.Currency.Meret = 1;
        test.RunFieldQueue();

        AssertNothingChanged(1, 1);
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
