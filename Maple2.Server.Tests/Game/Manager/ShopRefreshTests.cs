using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.Manager;

// The client asks for a new list (Shop 10) once the restock time it was shown has passed (uishopdialog.cpp:746-751).
public class ShopRefreshTests {
    private const int ShopId = 109;
    private const int ProductId = 12;
    private const int ItemId = 20000002;
    private static readonly int WireId = ShopItem.WireIdOf(ShopId, ProductId, ClientVersion.IsGms2);

    private static GameSession Open(out TestGameSession test) {
        test = new TestGameSession();
        test.SetServerTable(new ShopTable(new Dictionary<int, ShopMetadata> {
            [ShopId] = new(ShopId, 0, "shop", ShopFrameType.Default, false, false, false, false, false, false, false, 0, true,
                new ShopRestockData(ResetType.Day, ShopCurrencyType.Meso, ShopCurrencyType.Meso, 1, 5, 1000, false, true, false)),
        }));
        var requirements = new ShopItemMetadata.Requirement(0, new ShopItemMetadata.Achievement(0, 0), new ShopItemMetadata.Championship(0, 0),
            new ShopItemMetadata.GuildNpc(default, 0), new ShopItemMetadata.QuestAlliance(default, 0));
        test.SetServerTable(new ShopItemTable(new Dictionary<int, Dictionary<int, ShopItemMetadata>> {
            [ShopId] = new() {
                [ProductId] = new(ProductId, ShopId, ItemId, 1, new ShopCost { Type = ShopCurrencyType.Meso, Amount = 20 }, 5, "", requirements,
                    null, 1, default, "", false, false, 10000, false),
            },
        }));
        test.Register(TestGameSession.Metadata(ItemId));
        GameSession session = test.Start();
        session.Currency.Meso = 10000;
        session.Shop.Load(ShopId);
        return session;
    }

    private static void Send(TestGameSession test, GameSession session, byte command, params int[] values) {
        new ShopHandler { GameStorage = test.Storage }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            foreach (int value in values) {
                writer.WriteInt(value);
            }
        }));
    }

    private static int Held(GameSession session) => session.Item.Inventory.Find(ItemId).Sum(item => item.Amount);

    [Test]
    public void Refresh_BeforeTheRestockTime_KeepsTheBoughtStock() {
        GameSession session = Open(out TestGameSession test);
        Send(test, session, 4, WireId, 5, ShopId);
        Assert.That(Held(session), Is.EqualTo(5));
        long meso = session.Currency.Meso;
        test.TakeSent();

        Send(test, session, 10);
        // The client emptied its window before it asked: it gets the kept list.
        Assert.That(test.TakeSentOps(), Has.Some.EqualTo(SendOp.Shop));
        Send(test, session, 4, WireId, 5, ShopId);

        Assert.Multiple(() => {
            Assert.That(test.Errors, Is.Empty);
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(5));
        });
    }

    [Test]
    public void Refresh_AfterTheRestockTime_GivesNewStock() {
        GameSession session = Open(out TestGameSession test);
        Send(test, session, 4, WireId, 5, ShopId);
        var shop = (Shop) typeof(ShopManager).GetField("activeShop", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Shop)!;
        shop.RestockTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;

        Send(test, session, 10);
        Send(test, session, 4, WireId, 5, ShopId);

        Assert.Multiple(() => {
            Assert.That(test.Errors, Is.Empty);
            Assert.That(Held(session), Is.EqualTo(10));
        });
    }
}
