using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Tests.Game.Manager;

// A reward contents row (rewardcontent.xml) with an adventureExpTableID gives that row's fixed amount from the
// server's AdventureIdExpTable as prestige exp (the KR field war rows name 10049, the Colosseum round rows 10050), sent as
// Prestige 1, and its record (the result window's prestige) carries the amount. That amount is the row's whole
// prestige (chosen here): its exp brings none of the message's type (the client's reward of a row has a single
// adventure exp, rewardcontentstable.cpp:222).
public class RewardContentPrestigeTests {
    private const int Row = 10000009;
    private const int IdExp = 10050;
    private const long Amount = 50000;
    private const int StaticExp = 100003; // KR: the Colosseum rounds' exp row
    private const int StaticMeso = 100007;
    private const long ClearRow = 7500; // the test's dungeonClear row (KR 75000)

    private TestGameSession test = null!;

    private GameSession Start(int idExp, short level, int expTableId = 0, long meso = 0, float mesoFactor = 0f) {
        test = new TestGameSession();
        test.SetTable(new RewardContentTable(new Dictionary<int, RewardContentTable.Base> {
            [Row] = new(Row, MesoTableId: meso > 0 ? StaticMeso : 0, ExpTableId: expTableId, MesoFactor: mesoFactor, ExpFactor: 0f, ItemTableId: 0, PrestigeExpTableId: idExp),
        }, new Dictionary<int, RewardContentTable.Item>(), new Dictionary<int, long> { [StaticMeso] = meso }, new Dictionary<int, Dictionary<int, long>>(),
            new Dictionary<int, long> { [StaticExp] = 1000 }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long> { [ExpType.dungeonClear] = ClearRow }));
        test.SetServerTable(new PrestigeIdExpTable(new Dictionary<int, PrestigeIdExpTable.Entry> {
            [IdExp] = new(IdExp, Amount, ExpType.none),
        }));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { AdventureLevelStartLevel = 50 });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000173));
        session.Player.Value.Character.Level = level;
        test.TakeSent();
        return session;
    }

    private long PrestigeSent() {
        byte[]? packet = test.TakeSent().Find(packet => TestGameSession.Op(packet) == SendOp.Prestige && packet[2] == 1);
        return packet == null ? 0 : BitConverter.ToInt64(packet, 11);
    }

    [Test]
    public void Reward_GivesTheRowsPrestigeExp() {
        GameSession session = Start(IdExp, 60);
        long before = session.Exp.PrestigeCurrentExp;

        RewardRecord record = session.GetRewardContent(Row);

        Assert.That(record.PrestigeExp, Is.EqualTo(Amount));
        Assert.That(PrestigeSent(), Is.EqualTo(Amount));
        Assert.That(session.Exp.PrestigeCurrentExp - before, Is.EqualTo(Amount));
    }

    // A row's mesos are the table's times the factor in doubles, cut, as the client computes the amount it shows
    // (rewardcontentstable.cpp:213,338): the record, the wallet and a quest's amount of the row are the same. In single
    // floats the first four gave one meso more.
    [TestCase(1750804, 1.2f, 2100964)]
    [TestCase(16540, 0.35f, 5788)]
    [TestCase(875902, 2.4f, 2102164)]
    [TestCase(1000, 0.7f, 699)]
    [TestCase(1000, 1.5f, 1500)]
    [TestCase(1000, 0f, 1000)] // no factor
    public void Reward_GivesTheMesosTheClientShows(long meso, float factor, long expected) {
        GameSession session = Start(0, 60, meso: meso, mesoFactor: factor);
        long before = session.Currency.Meso;

        RewardRecord record = session.GetRewardContent(Row);

        Assert.That((record.Meso, session.Currency.Meso - before), Is.EqualTo((expected, expected)));
        if (factor > 0f) {
            Assert.That(test.TableMetadata.RewardContentTable.RewardMeso(Row, 60), Is.EqualTo(expected));
        }
    }

    // A trigger's reward contents in a design lab (a room that rewards nothing) give nothing; the record still names them.
    [Test]
    public void Reward_InADesignLab_GivesNothing() {
        GameSession session = Start(IdExp, 60, expTableId: StaticExp);
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Field,
            new InstanceFieldMetadata(DesignLabRules.MapId, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0));
        long before = session.Exp.PrestigeCurrentExp;

        RewardRecord record = session.GetRewardContent(Row);

        Assert.Multiple(() => {
            Assert.That(record.PrestigeExp, Is.EqualTo(Amount));
            Assert.That(PrestigeSent(), Is.Zero);
            Assert.That(session.Exp.PrestigeCurrentExp, Is.EqualTo(before));
            Assert.That(session.Player.Value.Character.Exp, Is.Zero);
        });
    }

    [TestCase(IdExp, (short) 40, Amount, TestName = "Reward_BelowTheStartLevel_NoPrestige")]
    [TestCase(9999, (short) 60, 0L, TestName = "Reward_UnknownIdExp_NoPrestige")]
    public void Reward_PrestigeOnlyFromAKnownRowAtTheStartLevel(int idExp, short level, long recorded) {
        GameSession session = Start(idExp, level);
        long before = session.Exp.PrestigeCurrentExp;

        RewardRecord record = session.GetRewardContent(Row);

        Assert.That(record.PrestigeExp, Is.EqualTo(recorded));
        Assert.That(PrestigeSent(), Is.Zero);
        Assert.That(session.Exp.PrestigeCurrentExp, Is.EqualTo(before));
    }

    // A Colosseum round (KR 10000009: exp, meso, items and 10050) under the dungeon message: the 50000 of 10050,
    // not that plus the dungeonClear row. A row whose id is not in the table keeps the message's row.
    [TestCase(IdExp, Amount, TestName = "Reward_WithExp_GivesTheFixedAmountOnly")]
    [TestCase(9999, ClearRow, TestName = "Reward_WithExp_UnknownIdExp_GivesTheMessageRow")]
    public void Reward_WithExp_PrestigeOnce(int idExp, long gained) {
        GameSession session = Start(idExp, 60, StaticExp);
        long before = session.Exp.PrestigeCurrentExp;

        (RewardRecord record, Action give) = session.PrepareRewardContent(Row, ExpMessageCode.dungeonRelative);
        give();

        Assert.That(record.Exp, Is.EqualTo(1000));
        Assert.That(session.Exp.PrestigeCurrentExp - before, Is.EqualTo(gained));
    }

    private static void Set<T>(object target, string field, object? value) {
        (typeof(T).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
         ?? throw new MissingFieldException(typeof(T).Name, field)).SetValue(target, value);
    }

    // give_reward_content (9 KR uses; 02020061_bf main reward_id="31000001", the field war's end): every player of
    // the field gets the row, run from the script line on a bare trigger context.
    [Test]
    public void ScriptLine_EachPlayerOfTheFieldGetsTheRow() {
        GameSession session = Start(IdExp, 60);
        long before = session.Exp.PrestigeCurrentExp;

        var trigger = (FieldTrigger) RuntimeHelpers.GetUninitializedObject(typeof(FieldTrigger));
        Set<FieldEntity<TriggerModel>>(trigger, "<Field>k__BackingField", session.Field);
        Set<FieldEntity<TriggerModel>>(trigger, "<Value>k__BackingField", new TriggerModel(1, "main", Vector3.Zero, Vector3.Zero));
        var context = (TriggerContext) RuntimeHelpers.GetUninitializedObject(typeof(TriggerContext));
        Set<TriggerContext>(context, "owner", trigger);
        Set<TriggerContext>(context, "logger", new LoggerConfiguration().CreateLogger());
        Set<TriggerContext>(context, "lastDebugKey", "");
        var document = new XmlDocument();
        document.LoadXml($"""<action name="give_reward_content" reward_id="{Row}" />""");
        TriggerFunctionMapping.ActionMap["give_reward_content"](document.DocumentElement!.Attributes).Execute(context);

        Assert.That(session.Exp.PrestigeCurrentExp - before, Is.EqualTo(Amount));
    }

    // An exp table without the character's level gives no exp; the rest of the row is still given.
    [Test]
    public void Reward_NoExpForTheLevel_GivesTheRest() {
        GameSession session = Start(IdExp, 60, expTableId: 7);
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> { [7] = new Dictionary<int, long> { [1] = 10 } }, new Dictionary<int, long>()));

        RewardRecord record = default!;
        Assert.DoesNotThrow(() => record = session.GetRewardContent(Row));

        Assert.That(record.PrestigeExp, Is.EqualTo(Amount));
    }
}
