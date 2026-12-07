using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game.Manager;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// BonusGameDrop rows with notice="1": a won item of such a row is announced on the channel with ItemDropNotice
// (the winner's name and the item); a row without it sends nothing.
public class BonusGameNoticeTests {
    private static BonusGameTable.Drop.Item Row(int itemId, bool notice) => new(new ItemComponent(itemId, 1, 1, ItemTag.None), 100, notice);

    [Test]
    public void OnlyNoticeRowsAreAnnounced() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        // The channel's sessions: only this player.
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object server = typeof(GameSession).GetField("server", any)!.GetValue(session)!;
        var sessions = new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session };
        typeof(Maple2.Server.Game.GameServer).GetField("sessions", any)!.SetValue(server, sessions);
        test.TakeSent();

        var plain = new Item(TestGameSession.Metadata(20000001), 1, 1) { Uid = 7 };
        var rare = new Item(TestGameSession.Metadata(20000002), 4, 1) { Uid = 8 };
        BonusGameHandler.SendDropNotices(session, [(Row(20000001, false), plain), (Row(20000002, true), rare)]);

        List<byte[]> notices = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.ItemDropNotice).ToList();
        string name = session.Player.Value.Character.Name;
        Assert.That(notices, Has.Count.EqualTo(1));
        Assert.That(notices[0], Is.EqualTo(ItemDropNoticePacket.Notice(name, rare).ToArray()));
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int CoinId = 30000536;
    private const int WonId = 20000002;

    // The channel's sessions: only this player.
    private static void OnlyPlayerOnChannel(GameSession session) {
        object server = typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        var sessions = new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session };
        typeof(Maple2.Server.Game.GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
    }

    // The uid of the one ItemDropNotice sent (text name, int id, int grade, long uid).
    private static long NoticeUid(TestGameSession test) {
        List<byte[]> notices = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.ItemDropNotice).ToList();
        Assert.That(notices, Has.Count.EqualTo(1));
        byte[] packet = notices[0];
        int nameLength = BitConverter.ToUInt16(packet, 2);
        return BitConverter.ToInt64(packet, 4 + nameLength * 2 + 8);
    }

    private static List<long> BagUids(GameSession session) => session.Item.Inventory.Find(WonId).Select(item => item.Uid).ToList();

    private static List<long> MailUids(TestGameSession test) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAllMail(test.CharacterId).SelectMany(mail => mail.Items).Where(item => item.Id == WonId).Select(item => item.Uid).ToList();
    }

    private static void FillBag(GameSession session) {
        Item sample = session.Field!.ItemDrop.CreateItem(WonId)!;
        BagSplitTests.Bag(session, sample, (short) (session.Item.Inventory.Filter(_ => true, sample.Inventory).Count + 1), locked: 1);
    }

    // A card pick of a notice row: the notice links the item the bag or the mail holds. Before, it linked the made
    // item, whose uid is 0 (the bag and the mail store a copy).
    [TestCase(false)]
    [TestCase(true)]
    public void CardPick_NoticeLinksTheHeldItem(bool fullBag) {
        var test = new TestGameSession();
        test.Store(TestGameSession.Metadata(CoinId), 2);
        test.Register(TestGameSession.Metadata(WonId));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(63000031));
        // Items are owned by a character, account or mail id; the in-memory database starts each at 1, so one mail
        // id is used up first (see BagSplitTests.Mail).
        using (GameStorage.Request db = test.Storage.Context()) {
            db.CreateMail(new Mail { ReceiverId = test.CharacterId + 1, Type = MailType.System, Title = "t", Content = "c" });
        }
        if (fullBag) {
            FillBag(session);
        }
        OnlyPlayerOnChannel(session);
        var game = new BonusGameTable.Game(6, CardReverseGame.GameType, new ItemComponent(CoinId, 1, 1, ItemTag.None), []);
        var drop = new BonusGameTable.Drop(6, [Row(WonId, true)]);
        session.CardReverseGame = new CardReverseGame(game, drop) { Field = session.Field };
        var handler = new CardReverseGameHandler();
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(1)));
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(2)));

        long uid = NoticeUid(test);
        List<long> held = fullBag ? MailUids(test) : BagUids(session);
        Assert.Multiple(() => {
            Assert.That(uid, Is.GreaterThan(0));
            Assert.That(held, Is.EqualTo(new[] { uid }));
        });
    }

    // A wheel spin of a notice row: the same, for the item in the bag.
    [Test]
    public void Spin_NoticeLinksTheHeldItem() {
        const int npcId = 11000001;
        const int stateId = 1;
        var test = new TestGameSession();
        test.SetServerTable(new BonusGameTable(
            new Dictionary<int, BonusGameTable.Game> { [6] = new(6, 0, new ItemComponent(CoinId, 1, 1, ItemTag.None), []) },
            new Dictionary<int, BonusGameTable.Drop> { [6] = new(6, [Row(WonId, true)]) }));
        test.Register(TestGameSession.Metadata(WonId));
        var condition = (ScriptConditionMetadata) RuntimeHelpers.GetUninitializedObject(typeof(ScriptConditionMetadata));
        typeof(ScriptConditionMetadata).GetField("<Items>k__BackingField", Any)!.SetValue(condition,
            new List<KeyValuePair<ItemComponent, bool>> { new(new ItemComponent(CoinId, 1, 1, ItemTag.None), true) });
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>> {
            [npcId] = new() { [stateId] = condition },
        }));
        test.Store(TestGameSession.Metadata(CoinId), 1);
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(63000031));
        typeof(FieldManager).GetField("<BonusGameWins>k__BackingField", Any)!.SetValue(session.Field, new BonusGameWins());
        var metadata = (NpcMetadata) RuntimeHelpers.GetUninitializedObject(typeof(NpcMetadata));
        typeof(NpcMetadata).GetField("<Id>k__BackingField", Any)!.SetValue(metadata, npcId);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", Any)!.SetValue(npc, new Npc(metadata, null));
        var state = (ScriptState) RuntimeHelpers.GetUninitializedObject(typeof(ScriptState));
        typeof(ScriptState).GetField("<Id>k__BackingField", Any)!.SetValue(state, stateId);
        session.NpcScript = new NpcScriptManager(session, npc, null, state, NpcTalkType.Talk);
        session.BonusGameId = 6;
        OnlyPlayerOnChannel(session);
        test.TakeSent();

        new BonusGameHandler { TableMetadata = null!, ServerTableMetadata = test.ServerTableMetadata }.Handle(session,
            TestGameSession.Packet(writer => writer.WriteByte(2)));

        long uid = NoticeUid(test);
        Assert.Multiple(() => {
            Assert.That(uid, Is.GreaterThan(0));
            Assert.That(BagUids(session), Is.EqualTo(new[] { uid }));
        });
    }
}
