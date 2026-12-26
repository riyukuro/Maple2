using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Maple2.Tools.Scheduler;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Field enter and dismount hygiene:
// - KeyTable hotbars are already sent in EnterServer's KeyTable mode 0 when keybinds are stored, and sent once on
//   the first field enter only when EnterServer sent KeyTable mode 0 default=true (no hotbars). Subsequent field
//   enters send no KeyTable, DynamicChannel, or ServerList.
// - Normal dismount (RideManager.Dismount) does not send KeyTable; leaving a skill set (C2S KeyTable mode 7,
//   CKeyTable::SendKeyTableMode7, client/ms2/keytable.cpp:2021-2034) restores hotbars with S2C KeyTable mode 7.
public class FieldEnterHygieneTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly RideMetadata Mount = new(21000021, "", new RideMetadataBasic(RideOnType.Default, 0, 0, 0, false, 0, 2),
        new RideMetadataSpeed(0, 0, 0, 0), new Dictionary<BasicAttribute, long>());

    private TestGameSession test = null!;
    private GameSession Session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long>()));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetTable(new CharacterAbilityTable(new Dictionary<int, CharacterAbilityTable.Entry>()));
        test.SetTable(new PaybackTable([]));
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property>()));
        test.Start();
        test.SavingConfig(Session);
        Session.Survival = new SurvivalManager(Session);
        Session.Ride = new RideManager(Session);
        typeof(GuildManager).GetField("session", Any)!.SetValue(Session.Guild, Session);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler))!.SetValue(Session, new EventQueue(Serilog.Log.Logger));
        test.EnterMap(TestGameSession.Map(2000023));
        FieldEntryTests.Complete(Session.Field!);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Session.Player, Session.Field);
        test.TakeSent();
    }

    private void EnterFieldTwice(out List<SendOp> first, out List<SendOp> second) {
        Assert.That(Session.EnterField(), Is.True);
        first = test.TakeSentOps();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldEntryTests.Complete(Session.Field!);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Session.Player, Session.Field);
        test.TakeSent();
        Assert.That(Session.EnterField(), Is.True);
        second = test.TakeSentOps();
    }

    [Test]
    public void EnterField_WithStoredKeyBinds_DoesNotSendKeyTableDynamicChannelOrServerList() {
        Session.Config.SetKeyBind(new KeyBind(0x41, 2, 300001, 0, 0));
        Session.Config.LoadKeyTable();
        test.TakeSent();

        EnterFieldTwice(out List<SendOp> first, out List<SendOp> second);

        Assert.Multiple(() => {
            Assert.That(first, Does.Not.Contain(SendOp.KeyTable));
            Assert.That(first, Does.Not.Contain(SendOp.DynamicChannel));
            Assert.That(first, Does.Not.Contain(SendOp.ServerList));
            Assert.That(second, Does.Not.Contain(SendOp.KeyTable));
            Assert.That(second, Does.Not.Contain(SendOp.DynamicChannel));
            Assert.That(second, Does.Not.Contain(SendOp.ServerList));
        });
    }

    [Test]
    public void EnterField_WithDefaultKeyTable_SendsHotBarsOnceOnFirstEnterOnly() {
        Session.Config.LoadKeyTable();
        List<byte[]> loginPackets = test.TakeSent();
        Assert.That(loginPackets.Any(p => TestGameSession.Op(p) == SendOp.KeyTable && p.Length >= 4 && p[2] == 0 && p[3] == 1), Is.True);

        EnterFieldTwice(out List<SendOp> first, out List<SendOp> second);

        Assert.Multiple(() => {
            // The hot bars, and in the global mode the question for the key layout after them.
            Assert.That(first.Count(op => op == SendOp.KeyTable), Is.EqualTo(ClientVersion.IsGms2 ? 2 : 1));
            Assert.That(first, Does.Not.Contain(SendOp.DynamicChannel));
            Assert.That(first, Does.Not.Contain(SendOp.ServerList));
            Assert.That(second, Does.Not.Contain(SendOp.KeyTable));
            Assert.That(second, Does.Not.Contain(SendOp.DynamicChannel));
            Assert.That(second, Does.Not.Contain(SendOp.ServerList));
        });
    }

    [Test]
    public void Dismount_DoesNotSendKeyTable() {
        Item item = test.Store(TestGameSession.Metadata(50600001));
        Session.Ride.Ride = new Ride(Session.Player.ObjectId, Mount, new RideOnActionDefault(Mount.Id, 1, item));
        test.TakeSent();

        Session.Ride.Dismount(RideOffType.Default);

        List<SendOp> ops = test.TakeSentOps();
        Assert.That(ops, Does.Contain(SendOp.ResponseRide));
        Assert.That(ops, Does.Not.Contain(SendOp.KeyTable));
    }

    [Test]
    public void LeaveSkillSet_Mode7_RestoresHotBarsWithMode7() {
        new KeyTableHandler().Handle(Session, TestGameSession.Packet(writer => writer.WriteByte(7)));

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(TestGameSession.Op(sent[0]), Is.EqualTo(SendOp.KeyTable));
        Assert.That(sent[0][2], Is.EqualTo(7));
    }
}
