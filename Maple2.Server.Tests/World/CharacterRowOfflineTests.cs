using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;

namespace Maple2.Server.Tests.World;

// A client that is gone in the middle of a move, or a return to the character list, leaves the row of its character
// with the channel of the move's save, and no later save writes it. What asks the row and not the World's record (the
// picture upload, the mentor list, the wedding hall) took the character for online until its next login and logout.
// The World clears the row where it sets its record offline.
public class CharacterRowOfflineTests {
    private TestGameSession test = null!;
    private PlayerInfoLookup lookup = null!;
    private PlayerInfo info = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        lookup = new PlayerInfoLookup(test.Storage, new ChannelClientLookup());
    }

    [TearDown]
    public void TearDown() {
        lookup.Dispose();
    }

    private void Online(short row, short record) {
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.LoadPlayer(test.AccountId, test.CharacterId, 1, row), Is.Not.Null);
        }
        Assert.That(Row(), Is.EqualTo(row));
        Assert.That(lookup.TryGet(test.CharacterId, out PlayerInfo? found), Is.True);
        info = found!;
        info.Channel = record;
    }

    private short Row() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetPlayerInfo(test.CharacterId)!.Channel;
    }

    private PlayerUpdateRequest Offline(int fromChannel = 0) => new() {
        AccountId = test.AccountId,
        CharacterId = test.CharacterId,
        LastOnlineTime = 1234,
        Channel = -1,
        FromChannel = fromChannel,
    };

    [Test]
    public void ACharacterFoundGone_IsOfflineInItsRow() {
        Online(row: 2, record: 2);
        Assert.That(lookup.UpdateIfOn(2, Offline()), Is.True);
        Assert.That(info.Channel, Is.EqualTo(-1));
        Assert.That(Row(), Is.EqualTo(-1));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.InGame(test.AccountId, test.CharacterId), Is.False);
    }

    [Test]
    public void ALogoutAfterTheSaveOfAMove_ClearsTheRow() {
        Online(row: 2, record: 2);
        Assert.That(lookup.ApplyLogout(Offline(fromChannel: 2)), Is.True);
        Assert.That(Row(), Is.EqualTo(-1));
    }

    // The login on the other channel has written its row; its report to the World is still on the way.
    [Test]
    public void ARowOfALoginOnAnotherChannel_Stays() {
        Online(row: 3, record: 2);
        Assert.That(lookup.UpdateIfOn(2, Offline()), Is.True);
        Assert.That(Row(), Is.EqualTo(3));
    }

    [Test]
    public void ALateLogout_LeavesTheRowOfTheRecordsChannel() {
        Online(row: 3, record: 3);
        Assert.That(lookup.ApplyLogout(Offline(fromChannel: 2)), Is.False);
        Assert.That(info.Channel, Is.EqualTo(3));
        Assert.That(Row(), Is.EqualTo(3));
    }

    // Any other update of a player on the channel leaves the row alone.
    [Test]
    public void AnUpdateThatKeepsTheChannel_LeavesTheRow() {
        Online(row: 2, record: 2);
        Assert.That(lookup.UpdateIfOn(2, new PlayerUpdateRequest {
            AccountId = test.AccountId, CharacterId = test.CharacterId, MapId = 2000066,
        }), Is.True);
        Assert.That(Row(), Is.EqualTo(2));
    }
}
