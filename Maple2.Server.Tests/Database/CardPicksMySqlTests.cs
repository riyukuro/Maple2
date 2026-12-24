using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The card game: a shuffle's coin and the three picks it pays are one store, and so are a card and its pick. Picks still
// open when the server stops are given at the next login, once.
public class CardPicksMySqlTests : MySqlSessionTests {
    private const int GameId = 6, CoinId = 30000961;
    private static readonly int[] CardIds = [20000961, 20000962, 20000963, 20000964, 20000965];

    [SetUp]
    public void SetUp() {
        Login();
        test.Store(Stack(CoinId), amount: 2);
        test.Register(CardIds.Select(id => Stack(id)).ToArray());
        test.SetServerTable(new BonusGameTable(
            new Dictionary<int, BonusGameTable.Game> {
                [GameId] = new(GameId, CardReverseGame.GameType, new ItemComponent(CoinId, 1, 1, ItemTag.None), []),
            },
            new Dictionary<int, BonusGameTable.Drop> {
                [GameId] = new(GameId, CardIds.Select(id => new BonusGameTable.Drop.Item(new ItemComponent(id, 1, 1, ItemTag.None), 100, false)).ToArray()),
            }));
        Start();
        test.EnterMap(TestGameSession.Map(63000031));
        OpenPage();
        test.TakeSent();
    }

    private void OpenPage() => session.CardReverseGame =
        CardReverseGame.Of(new InteractObjectMetadataUi(CardReverseGame.Swf, $"{GameId}"), session.ServerTableMetadata.BonusGameTable, session.Field);

    private void Send(byte command) => new CardReverseGameHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteByte(command)));

    private void Shuffle() => Send(1);
    private void Pick() => Send(2);

    // The next login after a stop of the server: what is in memory is gone, the stored picks are read again.
    private void LoginAgain() {
        session.CardReverseGame = null;
        using (GameStorage.Request db = test.Storage.Context()) {
            session.PendingItem = new PendingItemManager(db, session);
        }
        CardReverseGameHandler.GiveStoredPicks(session);
    }

    private int StoredPicks() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetPendingItemResults(test.CharacterId).SingleOrDefault(result => result.Kind == PendingItemKind.CardPicks)?.Rarity ?? 0;
    }

    private int StoredCards() => CardIds.Sum(StoredCount);

    private (int Coins, int Picks, int Cards) Stored() => (StoredCount(CoinId), StoredPicks(), StoredCards());

    private void Stop(string at) {
        switch (at) {
            case "picks":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.PendingItemResult>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "card":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
                    .Any(entry => CardIds.Contains(entry.Entity.ItemId) && entry.State != EntityState.Unchanged);
                break;
            case "commit":
                FailCommit(stored: false);
                break;
            case "answer":
                FailCommit(stored: true);
                break;
        }
    }

    [Test]
    public void AShuffle_IsStoredWithItsCoin([Values("none", "picks", "commit", "answer")] string at) {
        Stop(at);

        Shuffle();

        test.FailSave = null;
        bool stored = at is "none" or "answer";
        Assert.That(Stored(), Is.EqualTo(stored ? (1, 3, 0) : (2, 0, 0)));
        Assert.That((BagCount(CoinId), session.CardReverseGame!.Picks), Is.EqualTo(stored ? (1, 3) : (2, 0)));

        LoginAgain();
        Assert.That(Stored(), Is.EqualTo(stored ? (1, 0, 3) : (2, 0, 0)));
        LoginAgain();
        Assert.That(Stored(), Is.EqualTo(stored ? (1, 0, 3) : (2, 0, 0)), "once");
        test.Errors.Clear();
    }

    [Test]
    public void ACard_IsStoredWithItsPick([Values("none", "picks", "card", "commit", "answer")] string at) {
        Shuffle();
        Stop(at);

        Pick();

        test.FailSave = null;
        bool stored = at is "none" or "answer";
        Assert.That(Stored(), Is.EqualTo(stored ? (1, 2, 1) : (1, 3, 0)));
        Assert.That((CardIds.Sum(BagCount), session.CardReverseGame!.Picks), Is.EqualTo(stored ? (1, 2) : (0, 3)));

        LoginAgain();
        Assert.That(Stored(), Is.EqualTo((1, 0, 3)));
        Assert.That(CardIds.Select(id => StoredCount(id)), Is.All.LessThanOrEqualTo(1), "an opened card is not drawn again");
        test.Errors.Clear();
    }

    [Test]
    public void AllPicksUsed_LeaveNothingToGive() {
        Shuffle();
        Pick();
        Pick();
        Pick();
        Assert.That(Stored(), Is.EqualTo((1, 0, 3)));

        LoginAgain();
        Assert.That(Stored(), Is.EqualTo((1, 0, 3)));
        Assert.That(test.Errors, Is.Empty);
    }

    // A login that cannot store the cards leaves the picks for the next one.
    [Test]
    public void ALoginThatCannotStoreTheCards_KeepsThePicks() {
        Shuffle();
        Stop("card");
        LoginAgain();
        Assert.That(Stored(), Is.EqualTo((1, 3, 0)));

        test.FailSave = null;
        LoginAgain();
        Assert.That(Stored(), Is.EqualTo((1, 0, 3)));
        test.Errors.Clear();
    }

    // The table has no such game any more: the picks stay stored.
    [Test]
    public void PicksOfAGameNoLongerInTheTable_StayStored() {
        Shuffle();
        test.SetServerTable(new BonusGameTable(new Dictionary<int, BonusGameTable.Game>(), new Dictionary<int, BonusGameTable.Drop>()));

        LoginAgain();

        Assert.That(Stored(), Is.EqualTo((1, 3, 0)));
        Assert.That(session.CardReverseGame, Is.Null);
    }
}
