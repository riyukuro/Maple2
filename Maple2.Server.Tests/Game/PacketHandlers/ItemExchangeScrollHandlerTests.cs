using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using BagItem = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// ItemExchangeScroll 1 (UIItemExchangeScrollDialog::SendItemExchangeScrollMode1, uiitemexchangescrolldialog.cpp:575):
// the scrolls and the materials of an exchange are counted as the dialog counts them, without locked or unlocking
// items (GetItemCountByFilter with m_extra 1, inventory.cpp:743-766; uiitemexchangescrolldialog.cpp:396-420).
public class ItemExchangeScrollHandlerTests {
    private const int ScrollId = 20000001;
    private const int MaterialId = 30000001;
    private const int RewardId = 30000002;

    private TestGameSession test = null!;

    private GameSession Start(out BagItem lockedScroll, out BagItem freeScroll, out BagItem lockedMaterial, out BagItem freeMaterial, long fee = 0, long meso = 0) {
        test = new TestGameSession();
        test.SetTable(new ItemExchangeScrollTable(new Dictionary<int, ItemExchangeScrollMetadata> {
            [77] = new(new ItemComponent(ScrollId, -1, 1, ItemTag.None), new ItemComponent(RewardId, 1, 1, ItemTag.None), 0, fee,
                [new ItemComponent(MaterialId, -1, 1, ItemTag.None)]),
        }));
        ItemMetadata scroll = TestGameSession.Metadata(ScrollId, type: 1, slotMax: 1,
            function: new ItemMetadataFunction(ItemFunction.ItemExchangeScroll, "ItemExchangeScroll", "77", false));
        lockedScroll = test.Store(scroll);
        freeScroll = test.Store(scroll);
        ItemMetadata material = TestGameSession.Metadata(MaterialId, type: 1, slotMax: 1);
        lockedMaterial = test.Store(material);
        freeMaterial = test.Store(material);
        test.Register(TestGameSession.Metadata(RewardId, slotMax: 100));
        GameSession session = test.Start();
        session.Currency.Meso = meso;
        test.TakeSent();
        lockedScroll = session.Item.Inventory.Get(lockedScroll.Uid)!;
        freeScroll = session.Item.Inventory.Get(freeScroll.Uid)!;
        lockedMaterial = session.Item.Inventory.Get(lockedMaterial.Uid)!;
        freeMaterial = session.Item.Inventory.Get(freeMaterial.Uid)!;
        return session;
    }

    private void Exchange(GameSession session, long scrollUid, int count) {
        new ItemExchangeScroll { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(scrollUid);
            writer.WriteLong(0);
            writer.WriteInt(count);
        }));
    }

    private static bool Held(GameSession session, BagItem item) => session.Item.Inventory.Get(item.Uid) != null;
    private static int Rewards(GameSession session) => session.Item.Inventory.Find(RewardId).Sum(item => item.Amount);

    // The reward's row cannot be written: the scroll, the material and the fee stay. Before, they were stored as taken
    // by then and the reward was lost. The next request gives it once; a repeat with the scroll gone gives nothing.
    [Test]
    public void TheRewardIsNotStored_TakesNothing() {
        GameSession session = Start(out BagItem scroll, out _, out BagItem material, out BagItem otherMaterial, fee: 100, meso: 1000);
        test.FailSave = TestGameSession.NewItem(RewardId);
        Exchange(session, scroll.Uid, 1);
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(System.Convert.ToHexString(test.TakeSent()[^1]), Is.EqualTo(System.Convert.ToHexString(
                ItemExchangeScrollPacket.Error(ItemExchangeScrollError.s_itemslot_exchange_unknown).ToArray())));
            Assert.That(Held(session, scroll) && Held(session, material) && Held(session, otherMaterial), Is.True);
            Assert.That(test.StoredInBag(scroll.Uid) && test.StoredInBag(material.Uid) && test.StoredInBag(otherMaterial.Uid), Is.True);
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(Rewards(session) + test.Mailed(RewardId), Is.Zero);
        });

        Exchange(session, scroll.Uid, 1);
        Exchange(session, scroll.Uid, 1);
        Assert.Multiple(() => {
            Assert.That(Held(session, scroll), Is.False);
            Assert.That(session.Currency.Meso, Is.EqualTo(900));
            Assert.That(Rewards(session) + test.Mailed(RewardId), Is.EqualTo(1));
        });
    }

    // An item of another function whose parameter names a scroll row is no scroll: the exchange is refused with the
    // dialog's invalid-scroll code and nothing is taken.
    [Test]
    public void ItemOfAnotherFunction_IsNoScroll() {
        GameSession session = Start(out BagItem lockedScroll, out BagItem freeScroll, out _, out _);
        BagItem box = test.Store(TestGameSession.Metadata(30000003,
            function: new ItemMetadataFunction(ItemFunction.OpenGachaBox, "OpenGachaBox", "77", false)));
        Assert.That(session.Item.Inventory.Add(box, commit: true), Is.True);
        test.TakeSent();

        Exchange(session, box.Uid, 1);

        Assert.Multiple(() => {
            Assert.That(System.Convert.ToHexString(test.TakeSent().Single()), Is.EqualTo(System.Convert.ToHexString(
                ItemExchangeScrollPacket.Error(ItemExchangeScrollError.s_itemslot_exchange_scroll_invalid).ToArray())));
            Assert.That(Rewards(session), Is.Zero);
            Assert.That(Held(session, lockedScroll) && Held(session, freeScroll), Is.True);
        });
    }

    // The reward is a box whose drop box has no rows (its rows are another region's): its opening is refused, so the
    // exchange is too, and nothing is taken. With the rows it goes through.
    [TestCase(ItemFunction.OpenItemBox, "0,1,0,555,1")]
    [TestCase(ItemFunction.SelectItemBox, "1,555")]
    [TestCase(ItemFunction.OpenItemBoxWithKey, "30000009,1,0,0,0,555")]
    public void TheRewardIsABoxWithoutDrops_TakesNothing(ItemFunction function, string parameters) {
        GameSession session = Start(out _, out BagItem scroll, out _, out BagItem material, fee: 100, meso: 1000);
        test.Register(TestGameSession.Metadata(RewardId, slotMax: 100, function: new ItemMetadataFunction(function, function.ToString(), parameters, false)));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));

        Exchange(session, scroll.Uid, 1);
        Assert.Multiple(() => {
            Assert.That(System.Convert.ToHexString(test.TakeSent().Single()), Is.EqualTo(System.Convert.ToHexString(
                ItemExchangeScrollPacket.Error(ItemExchangeScrollError.s_itemslot_exchange_scroll_invalid).ToArray())));
            Assert.That(Held(session, scroll) && Held(session, material), Is.True);
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(Rewards(session) + test.Mailed(RewardId), Is.Zero);
        });

        // A group without items (they are all another region's) gives as little: 4 scrolls of the GMS2 data.
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>> {
            [555] = TestGameSession.DropBox(new (int, int)[0]),
        }));
        Exchange(session, scroll.Uid, 1);
        Assert.That(Held(session, scroll) && Held(session, material) && session.Currency.Meso == 1000, Is.True, "a group without items");

        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>> {
            [555] = TestGameSession.DropBox(new (int, int)[0], [(MaterialId, 1)]),
        }));
        Exchange(session, scroll.Uid, 1);
        Assert.That(Rewards(session) + test.Mailed(RewardId), Is.EqualTo(1));
        Assert.That(session.Currency.Meso, Is.EqualTo(900));
    }

    // A box of a fixed item alone needs no drop box; one that names a global box the data lacks cannot be opened.
    [TestCase("0,1,30000001,0", false)]
    [TestCase("0,1,0,0", true)]
    [TestCase("777,1,30000001,0", true)]
    public void BoxThatGivesNothing(string parameters, bool nothing) {
        GameSession session = Start(out _, out _, out _, out _);
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        ItemMetadata box = TestGameSession.Metadata(30000004, function: new ItemMetadataFunction(ItemFunction.OpenItemBox, "OpenItemBox", parameters, false));
        Assert.That(Maple2.Server.Game.Manager.ItemBoxManager.GivesNothing(box, session.ServerTableMetadata, session.ItemMetadata), Is.EqualTo(nothing));
    }

    // A locked scroll is not one of the two the exchange takes.
    [TestCase(true)]
    [TestCase(false)]
    public void LockedScroll_IsNotCounted(bool locked) {
        GameSession session = Start(out BagItem lockedScroll, out BagItem freeScroll, out _, out _);
        if (locked) {
            lockedScroll.IsLocked = true;
        } else {
            lockedScroll.UnlockTime = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        }

        Exchange(session, freeScroll.Uid, 2);
        Assert.That(Rewards(session), Is.Zero);
        Assert.That(Held(session, lockedScroll), Is.True);

        Exchange(session, freeScroll.Uid, 1);
        Assert.Multiple(() => {
            Assert.That(Rewards(session), Is.EqualTo(1));
            Assert.That(Held(session, lockedScroll), Is.True);
            Assert.That(Held(session, freeScroll), Is.False);
        });
    }

    // A locked material is left; the free one is taken.
    [Test]
    public void LockedMaterial_IsLeft() {
        GameSession session = Start(out BagItem lockedScroll, out _, out BagItem lockedMaterial, out BagItem freeMaterial);
        lockedMaterial.IsLocked = true;

        Exchange(session, lockedScroll.Uid, 2);
        Assert.That(Rewards(session), Is.Zero);
        Exchange(session, lockedScroll.Uid, 1);
        Assert.Multiple(() => {
            Assert.That(Rewards(session), Is.EqualTo(1));
            Assert.That(Held(session, lockedMaterial), Is.True);
            Assert.That(Held(session, freeMaterial), Is.False);
        });
    }

    // A spend on another thread while the materials leave: the fee was held at the check, so the exchange is done
    // and only what was left could go. Before, the fee was taken after the materials; that take threw on the short
    // balance, and the scroll and the material were gone with no reward.
    [Test]
    public void ASpendWhileTheMaterialsLeave_CannotSkipTheFee() {
        GameSession session = Start(out BagItem lockedScroll, out _, out _, out _, fee: 1000, meso: 1500);
        long spent = -1;
        test.OnSend = packet => {
            if (spent >= 0 || TestGameSession.Op(packet) != Maple2.Server.Core.Constants.SendOp.ItemInventory) {
                return;
            }
            long left = session.Currency.Meso;
            spent = session.Currency.TryTakeMeso(left, notify: false) ? left : 0;
        };

        Assert.DoesNotThrow(() => Exchange(session, lockedScroll.Uid, 1));

        Assert.Multiple(() => {
            Assert.That(spent, Is.EqualTo(500));
            Assert.That(session.Currency.Meso, Is.Zero);
            Assert.That(Rewards(session), Is.EqualTo(1));
        });
    }

    // A refusal after the fee is held gives it back: no reward can be made.
    [Test]
    public void RefusedAfterTheFeeIsHeld_TheFeeComesBack() {
        GameSession session = Start(out BagItem lockedScroll, out _, out BagItem lockedMaterial, out BagItem freeMaterial, fee: 1000, meso: 1500);
        lockedMaterial.IsLocked = true;
        freeMaterial.IsLocked = true;

        Exchange(session, lockedScroll.Uid, 1);

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1500));
            Assert.That(Rewards(session), Is.Zero);
            Assert.That(Held(session, lockedScroll), Is.True);
        });
    }

    private long StoredMeso() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(character => character.Id == test.CharacterId).Currency.Meso;
    }

    private int StoredHeld(int itemId) => test.Rows().Where(row => row.ItemId == itemId).Sum(row => row.Amount);

    // The fee, the scroll and the material are stored taken in one save at the exchange, before the reward's row is
    // made. Before, they were taken in memory only until the session save while the reward's row was stored at once:
    // a crash in between kept the reward and gave the price back.
    [Test]
    public void Exchange_StoresThePriceBeforeTheReward() {
        GameSession session = Start(out BagItem lockedScroll, out _, out _, out _, fee: 100, meso: 1000);

        Exchange(session, lockedScroll.Uid, 1);

        Assert.Multiple(() => {
            Assert.That(Rewards(session), Is.EqualTo(1));
            Assert.That(StoredMeso(), Is.EqualTo(900), "the fee is stored at the exchange");
            Assert.That(StoredHeld(ScrollId), Is.EqualTo(1), "one scroll is stored taken");
            Assert.That(StoredHeld(MaterialId), Is.EqualTo(1), "one material is stored taken");
            Assert.That(StoredHeld(RewardId), Is.EqualTo(1));
        });
    }

    // A refused save takes nothing and gives nothing; the fee comes back.
    [Test]
    public void Exchange_RefusedSave_GivesNothing() {
        GameSession session = Start(out BagItem lockedScroll, out BagItem freeScroll, out BagItem lockedMaterial, out BagItem freeMaterial, fee: 100, meso: 1000);
        test.FailSave = _ => true;

        Exchange(session, lockedScroll.Uid, 1);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(Rewards(session), Is.Zero);
            Assert.That(Held(session, lockedScroll) && Held(session, freeScroll), Is.True);
            Assert.That(Held(session, lockedMaterial) && Held(session, freeMaterial), Is.True);
        });
    }
}
