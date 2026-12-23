using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game.Manager;

// A guild raid room (groupType 6) is made for and entered by a party of one guild only (RoomDungeon error 25), and not
// with a member who joined the guild since the raid scores were last reset (error 26). The room, the party and the guild
// are made up.
public class DungeonGuildRaidPartyTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 26001001;
    private const int RoomId = 777;
    private const long GuildId = 8;

    private static readonly long ThisWeek = WeeklyResetRules.LastStart(DateTime.Now).ToEpochSeconds();

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Party party = null!;
    private Guild guild = null!;

    // The player leads a party of four; all four are in the player's guild since before the last reset.
    private void Start(DungeonGroupType groupType = DungeonGroupType.guildRaid) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000006) with { GroupType = groupType };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.Start();
        session.Party = new PartyManager(test.World, session);
        test.World.PartyWorld = _ => new PartyResponse();
        test.World.FieldWorld = _ => new FieldResponse { RoomId = RoomId };

        guild = new Guild(GuildId, "Raid", session.AccountId, session.CharacterId, "Master");
        party = new Party(5, Member(session.CharacterId)) { DungeonId = Room, DungeonLobbyRoomId = RoomId, DungeonSet = true };
        for (int i = 0; i < 4; i++) {
            PartyMember member = Member(session.CharacterId + i);
            party.Members[member.CharacterId] = member;
            guild.Members[member.CharacterId] = new GuildMember { GuildId = GuildId, Info = member.Info, JoinTime = ThisWeek - 1 };
        }
        typeof(PartyManager).GetField("<Party>k__BackingField", Any)!.SetValue(session.Party, party);
        SetGuild(guild);
        test.TakeSent();
        test.World.FieldRequests.Clear();
    }

    private static PartyMember Member(long characterId) => new() {
        PartyId = 5,
        Info = new PlayerInfo(new CharacterInfo(characterId + 1000, characterId, $"member{characterId}", "", "", Gender.Male, Job.Newbie, 60),
            "", new AchievementInfo(), []) { Channel = 1 },
    };

    private void SetGuild(Guild? value) {
        var manager = (GuildManager) RuntimeHelpers.GetUninitializedObject(typeof(GuildManager));
        GC.SuppressFinalize(manager);
        typeof(GuildManager).GetField("<Guild>k__BackingField", Any)!.SetValue(manager, value);
        session.Guild = manager;
    }

    private long Other => session.CharacterId + 3;

    // The room error the request was answered with, or null when the room was made.
    private DungeonRoomError? Create() {
        test.TakeSent();
        test.World.FieldRequests.Clear();
        session.Dungeon.CreateDungeonRoom(Room, withParty: true);
        return Answer(test.World.FieldRequests.Any(request => request.CreateDungeon != null));
    }

    private DungeonRoomError? Enter() {
        session.Dungeon.SetDungeon(Room, RoomId, true);
        test.TakeSent();
        test.World.Moves.Clear();
        session.Dungeon.EnterLobby();
        return Answer(test.World.Moves.Any());
    }

    private DungeonRoomError? Answer(bool went) {
        byte[]? error = test.TakeSent().SingleOrDefault(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon);
        Assert.That(error == null, Is.EqualTo(went));
        return error == null ? null : (DungeonRoomError) BitConverter.ToInt32(error, 2 + 1);
    }

    [Test]
    public void APartyOfOneGuild_MakesAndEntersTheRoom() {
        Start();
        Assert.That(Create(), Is.Null);
        Assert.That(Enter(), Is.Null);
    }

    [Test]
    public void AMemberOfAnotherGuildOrNone_TheSameGuildError() {
        Start();
        guild.Members.TryRemove(Other, out _);
        Assert.That(Create(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_partry));
        Assert.That(Enter(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_partry));

        // An offline member counts as the others do.
        party.Members[Other].Info.Channel = -1;
        Assert.That(Create(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_partry));

        party.Members.TryRemove(Other, out _);
        Assert.That(Create(), Is.Null);
        Assert.That(Enter(), Is.Null);
    }

    [Test]
    public void APlayerWithoutAGuild_TheSameGuildError() {
        Start();
        SetGuild(null);
        Assert.That(Create(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_partry));
        Assert.That(Enter(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_partry));
    }

    // "New guild members cannot participate until the Guild Raid Score is reset."
    [Test]
    public void AMemberWhoJoinedSinceTheReset_TheJoinDateError() {
        Start();
        guild.Members[Other].JoinTime = ThisWeek;
        Assert.That(Create(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_join_date));

        // The room stands already: the new member is kept out of it, the others go in.
        Assert.That(Enter(), Is.Null);
        guild.Members[Other].JoinTime = ThisWeek - 1;
        guild.Members[session.CharacterId].JoinTime = ThisWeek;
        Assert.That(Enter(), Is.EqualTo(DungeonRoomError.s_room_dungeon_require_guild_join_date));
    }

    [Test]
    public void AnotherRoom_AsksForNoGuild() {
        Start(DungeonGroupType.normal);
        SetGuild(null);
        Assert.That(Create(), Is.Null);
        Assert.That(Enter(), Is.Null);
    }

    // A GM is not held to the guild, as not to the user counts.
    [Test]
    public void AGm_MakesTheRoomWithoutAGuild() {
        Start();
        SetGuild(null);
        session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        Assert.That(Create(), Is.Null);
        Assert.That(Enter(), Is.Null);
    }
}
