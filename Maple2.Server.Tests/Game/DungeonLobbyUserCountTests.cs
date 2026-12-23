using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// check_dungeon_lobby_user_count in the lobby of a party's room: the entry machines start once the members of the party
// who are online stand in it. The count is taken at every test, not kept from the moment the room was made. The party
// is made up.
public class DungeonLobbyUserCountTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PartyId = 5;
    private const int Lobby = 50000006;

    private Party party = null!;

    // The lobby of a room made for a party of this many members, all of them online; the player stands in it.
    private void EnterLobby(int members, int partyId = PartyId) {
        Start();
        test.EnterDungeon(TestGameSession.DungeonRoom(26001001, Lobby));
        SetTriggers();
        context = NewContext();
        Field.Players[test.Session.Player.ObjectId] = test.Session.Player;
        typeof(DungeonFieldManager).GetField("<PartyId>k__BackingField", Any)!.SetValue(Field, partyId);
        typeof(FieldManager).GetField("<Size>k__BackingField", Any)!.SetValue(Field, members);

        PartyMember me = Member(test.CharacterId);
        party = new Party(PartyId, me);
        party.Members[me.CharacterId] = me;
        for (int i = 1; i < members; i++) {
            party.Members[1000000 + i] = Member(1000000 + i);
        }
        Join(test);
    }

    private static PartyMember Member(long characterId) => new() {
        PartyId = PartyId,
        Info = new PlayerInfo(new CharacterInfo(characterId, characterId, $"member{characterId}", "", "", Gender.Male, Job.Newbie, 60),
            "", new AchievementInfo(), []) { Channel = 1 },
    };

    private void Join(TestGameSession player) {
        player.Session.Party = new PartyManager(player.World, player.Session);
        typeof(PartyManager).GetField("<Party>k__BackingField", Any)!.SetValue(player.Session.Party, party);
    }

    private void LogOut(int members) {
        foreach (PartyMember member in party.Members.Values.Where(member => member.CharacterId >= 1000000).Take(members)) {
            member.Info.Channel = -1;
        }
    }

    private void AssertStarts(bool starts) {
        Assert.That(Condition("""<condition name="check_dungeon_lobby_user_count" />"""), Is.EqualTo(starts));
        Assert.That(Condition("""<condition name="check_dungeon_lobby_user_count" negate="1" />"""), Is.EqualTo(!starts));
    }

    [Test]
    public void MembersWhoAreOnlineAndNotInTheLobby_AreWaitedFor() {
        EnterLobby(4);
        AssertStarts(false);

        LogOut(2);
        AssertStarts(false);
    }

    // A member who is offline, or logs out while the others stand in the lobby, held the machines off until the script gave up.
    [Test]
    public void AMemberWhoIsOffline_IsNotWaitedFor() {
        EnterLobby(4);
        LogOut(3);
        AssertStarts(true);
    }

    [Test]
    public void AMemberWhoLeavesTheParty_IsNotWaitedFor() {
        EnterLobby(2);
        AssertStarts(false);

        party.Members.TryRemove(1000001, out _);
        AssertStarts(true);
    }

    [Test]
    public void AMemberWhoComesIn_Counts() {
        EnterLobby(2);
        TestGameSession other = SecondPlayer();
        AssertStarts(true);

        // One who joins the party after the room was made is waited for.
        party.Members[1000002] = Member(1000002);
        AssertStarts(false);
        Field.Players.TryRemove(other.Session.Player.ObjectId, out _);
        AssertStarts(false);
    }

    // The party is gone, or the room was made by a player alone: who stands in the lobby starts it.
    [TestCase(0)]
    [TestCase(77)]
    public void WithoutTheRoomsParty_ThePlayerStarts(int roomParty) {
        EnterLobby(1, roomParty);
        AssertStarts(true);
        Field.Players.Clear();
        AssertStarts(false);
    }
}
