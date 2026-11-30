using System;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Tests.Game;

// The client reads channel 0 in a party record as "in a dungeon" (the row shows the dungeon word, the world map
// leaves the member out). A member who stands in a dungeon room is written with channel 0; the held record keeps
// the real channel for login and world routing. An offline member stays offline.
public class PartyRoomChannelTests {


    private static PartyMember Member(short channel, int dungeonId) => new() {
        PartyId = 5,
        Info = new PlayerInfo(new CharacterInfo(1001, 1, "Member", "", "", Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []) {
            Channel = channel,
            MapId = 2000001,
            RoomId = 77,
            DungeonId = dungeonId,
        },
    };

    // The channel field of the record, found by writing the record with a recognisable level.
    private static short ChannelOf(ByteWriter packet, PartyMember member, int recordStart) {
        byte[] bytes = packet.ToArray();
        string name = member.Name;
        // account, character, name (length + utf16), gender, grade, account, int 1, map, map, room, level, channel
        int at = recordStart + 8 + 8 + 2 + name.Length * 2 + 1 + 1 + 8 + 4 + 4 + 4 + 4 + 2;
        return (short) (bytes[at] | (bytes[at + 1] << 8));
    }

    private static int RecordStart(ByteWriter packet, PartyMember member) {
        byte[] bytes = packet.ToArray();
        byte[] id = BitConverter.GetBytes(member.Info.AccountId);
        for (int i = 0; i + 8 <= bytes.Length; i++) {
            if (bytes.AsSpan(i, 8).SequenceEqual(id) && bytes.AsSpan(i + 8, 8).SequenceEqual(BitConverter.GetBytes(member.CharacterId))) {
                return i;
            }
        }
        throw new InvalidOperationException("record not found");
    }

    private static short Channel(ByteWriter packet, PartyMember member) => ChannelOf(packet, member, RecordStart(packet, member));

    [Test]
    public void MemberInADungeon_IsWrittenWithChannelZero() {
        PartyMember member = Member(1, dungeonId: 23000001);

        Assert.That(Channel(PartyPacket.Update(member), member), Is.EqualTo(0));
        Assert.That(Channel(PartyPacket.Joined(member), member), Is.EqualTo(0));
        Assert.That(Channel(PartyPacket.NotifyLogin(member), member), Is.EqualTo(0));
        Assert.That(Channel(LoadOf(member), member), Is.EqualTo(0));
    }

    [Test]
    public void MemberOutsideADungeon_KeepsItsChannel() {
        PartyMember member = Member(3, dungeonId: 0);

        Assert.That(Channel(PartyPacket.Update(member), member), Is.EqualTo(3));
        Assert.That(Channel(PartyPacket.Joined(member), member), Is.EqualTo(3));
        Assert.That(Channel(PartyPacket.NotifyLogin(member), member), Is.EqualTo(3));
        Assert.That(Channel(LoadOf(member), member), Is.EqualTo(3));
    }

    [Test]
    public void OfflineMember_StaysOffline() {
        PartyMember member = Member(-1, dungeonId: 23000001);

        Assert.That(Channel(PartyPacket.Update(member), member), Is.EqualTo(-1));
        Assert.That(Channel(LoadOf(member), member), Is.EqualTo(-1));
    }

    [Test]
    public void WritingTheRecord_LeavesTheHeldChannelAlone() {
        PartyMember member = Member(2, dungeonId: 23000001);

        PartyPacket.Update(member);

        Assert.That(member.Info.Channel, Is.EqualTo(2));
        Assert.That(member.Info.Online, Is.True);
    }

    // The field-entry update names the dungeon room: the World's record, then the party's copy of it, carry it, and
    // leaving the dungeon (a request with dungeon 0) brings the channel back.
    [Test]
    public void FieldEntryUpdate_MovesTheMemberIntoAndOutOfTheDungeonRow() {
        PartyMember member = Member(1, dungeonId: 0);
        PlayerInfo held = member.Info.Clone();

        Enter(held, member, new PlayerUpdateRequest { MapId = 2000001, RoomId = 78, DungeonId = 23000001 });
        Assert.That(member.Info.DungeonId, Is.EqualTo(23000001));
        Assert.That(Channel(PartyPacket.Update(member), member), Is.EqualTo(0));

        Enter(held, member, new PlayerUpdateRequest { MapId = 2000001, RoomId = 79, DungeonId = 0 });
        Assert.That(Channel(PartyPacket.Update(member), member), Is.EqualTo(1));
    }

    private static void Enter(PlayerInfo held, PartyMember member, PlayerUpdateRequest request) {
        request.AccountId = held.AccountId;
        request.CharacterId = held.CharacterId;
        var update = new PlayerInfoUpdateEvent(held, request);
        Assert.That(update.Type, Is.EqualTo(UpdateField.Map));
        held.Update(update);
        member.Info.Update(update.Type, held);
    }

    private static ByteWriter LoadOf(PartyMember member) {
        var party = new Party(9, member);
        party.Members[member.CharacterId] = member;
        return PartyPacket.Load(party);
    }
}
