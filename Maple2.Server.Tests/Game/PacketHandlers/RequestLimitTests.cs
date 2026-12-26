using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The rate limits on invites and mail, on lookups and on the player's own changes (CharacterLimits). Past one, a request
// does nothing and gets an answer the client has a text or a window state for.
public class RequestLimitTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void Start() {
        test = new TestGameSession();
        test.Start();
        test.TakeSent();
    }

    // Nothing left, and nothing comes back for ten minutes: the last use lies ahead of the clock.
    private static void Empty(TokenBucket bucket) {
        long later = Environment.TickCount64 + 600_000;
        while (bucket.TryTake(later, out _)) { }
    }

    private List<string> Answers(PacketHandler<GameSession> handler, Action<ByteWriter> write) {
        test.TakeSent();
        handler.Handle(session, TestGameSession.Packet(write));
        return test.TakeSent().Select(Convert.ToHexString).ToList();
    }

    private static string[] Only(ByteWriter packet) => [Convert.ToHexString(packet.ToArray())];

    // The most of recorded play in one minute is 8 mails, 3 guild, 2 friend, 1 party and 1 club packets, of either side.
    [Test]
    public void TheBusiestMinute_ThreeTimesOver_Passes() {
        var limits = new CharacterLimits();
        long now = 0;
        for (int minute = 0; minute < 10; minute++, now += 60_000) {
            for (int i = 0; i < (8 + 3 + 2 + 1 + 1) * 3 && i < AbuseLimitSetting.DefaultInviteBurst; i++) {
                Assert.That(limits.Invites.TryTake(now, out _), Is.True, $"invite {i} of minute {minute}");
            }
            for (int i = 0; i < 60; i++) {
                Assert.That(limits.Lookups.TryTake(now, out _), Is.True, $"lookup {i} of minute {minute}");
                Assert.That(limits.Saves.TryTake(now, out _), Is.True, $"save {i} of minute {minute}");
            }
        }
    }

    [Test]
    public void EachLimitHasItsOwnBucket_AndAGmIsNotLimited() {
        Empty(session.Limits.Invites);
        long now = Environment.TickCount64;
        Assert.Multiple(() => {
            Assert.That(CharacterLimits.RefuseInvite(session, now), Is.True);
            Assert.That(CharacterLimits.RefuseLookup(session, now), Is.False);
            Assert.That(CharacterLimits.RefuseSave(session, now), Is.False);
        });
        session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        Assert.That(CharacterLimits.RefuseInvite(session, now), Is.False);
    }

    #region invites
    [Test]
    public void PartyInvite() {
        Empty(session.Limits.Invites);
        Assert.That(Answers(new PartyHandler { World = test.World, ServerTableMetadata = test.ServerTableMetadata }, writer => {
            writer.WriteByte(1);
            writer.WriteUnicodeString("someone");
        }), Is.EqualTo(Only(PartyPacket.Error(PartyError.s_party_err_cannot_invite))));
    }

    [TestCase(1)]
    [TestCase(6)]
    public void ClubCreateAndInvite(byte command) {
        Empty(session.Limits.Invites);
        Assert.That(Answers(new ClubHandler { World = test.World, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteByte(command);
            if (command == 6) {
                writer.WriteLong(1);
            }
            writer.WriteUnicodeString("someone");
        }), Is.EqualTo(Only(ClubPacket.Error(ClubError.s_club_err_unknown))));
    }

    [Test]
    public void GroupChatCreate() {
        session.GroupChats = new System.Collections.Concurrent.ConcurrentDictionary<int, Maple2.Server.Game.Manager.GroupChatManager>();
        Empty(session.Limits.Invites);
        Assert.That(Answers(new GroupChatHandler { World = test.World }, writer => {
            writer.WriteByte(1);
            writer.WriteUnicodeString("someone");
        }), Is.EqualTo(Only(GroupChatPacket.Error(GroupChatError.s_err_groupchat_add_member_target, session.PlayerName, "someone"))));
    }

    [Test]
    public void FriendRequest() {
        Empty(session.Limits.Invites);
        Assert.That(Answers(new BuddyHandler { BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteByte(2);
            writer.WriteUnicodeString("someone");
            writer.WriteUnicodeString("hello");
        }), Is.EqualTo(Only(BuddyPacket.Invite(error: BuddyError.s_buddy_err_unknown))));
    }

    [Test]
    public void MentorInvite() {
        Empty(session.Limits.Invites);
        Assert.That(Answers(new MentorHandler(), writer => {
            writer.WriteByte(5);
            writer.WriteLong();
            writer.WriteUnicodeString("someone");
        }), Is.EqualTo(Only(MentorPacket.Error(MentorError.MentorHasMaxCountWaiting))));
    }

    // The mail window waits for the send's answer.
    [Test]
    public void Mail() {
        Empty(session.Limits.Invites);
        Assert.That(Answers(new MailHandler { BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteByte(1);
            writer.WriteUnicodeString("someone");
            writer.WriteUnicodeString("title");
            writer.WriteUnicodeString("text");
        }), Is.EqualTo(Only(MailPacket.Error(MailError.s_mail_error_sendmail, 1))));
    }

    // An invite, a mail to the guild, an application; a search; a notice.
    [TestCase(3, "invite")]
    [TestCase(71, "invite")]
    [TestCase(82, "invite")]
    [TestCase(88, "lookup")]
    [TestCase(85, "lookup")]
    [TestCase(64, "save")]
    [TestCase(13, "save")]
    public void Guild(byte command, string kind) {
        CharacterLimits limits = session.Limits;
        Empty(kind switch { "invite" => limits.Invites, "lookup" => limits.Lookups, _ => limits.Saves });
        Assert.That(Answers(new GuildHandler {
            World = test.World, ServerTableMetadata = test.ServerTableMetadata, TableMetadata = test.TableMetadata, BanWordStorage = TestGameSession.BanWords(),
        }, writer => writer.WriteByte(command)), Is.EqualTo(Only(GuildPacket.Error(GuildError.s_guild_err_unknown))));
    }

    // Group chat lines share the limit of the other typed lines.
    [Test]
    public void GroupChatLine() {
        session.GroupChats = new System.Collections.Concurrent.ConcurrentDictionary<int, Maple2.Server.Game.Manager.GroupChatManager>();
        session.GroupChats[7] = null!;
        Empty(session.Limits.ChatLines);
        List<string> answers = Answers(new GroupChatHandler { World = test.World }, writer => {
            writer.WriteByte(10);
            writer.WriteUnicodeString("hello");
            writer.WriteInt(7);
        });
        Assert.That(answers, Has.Count.EqualTo(1), "the spam notice, and nothing sent to the World");
    }
    #endregion

    #region lookups
    [Test]
    public void CharacterInfo() {
        Empty(session.Limits.Lookups);
        Assert.That(Answers(new CharacterInfoHandler(), writer => writer.WriteLong(55)), Is.EqualTo(Only(PlayerInfoPacket.NotFound(55))));
    }

    [Test]
    public void CharacterName() {
        Empty(session.Limits.Lookups);
        Assert.That(Answers(new CheckCharacterNameHandler { GameStorage = test.Storage, BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteUnicodeString("someone");
            writer.WriteLong(9);
        }), Is.EqualTo(Only(CheckCharacterNamePacket.Result(true, "someone", 9))));
    }

    private static void Search(ByteWriter writer, string text, int page) {
        writer.WriteByte(2);
        writer.WriteInt();
        writer.WriteInt();
        writer.WriteByte((byte) Enum.GetValues<PartySearchSort>()[0]);
        writer.WriteUnicodeString(text);
        writer.WriteInt(page);
        writer.WriteInt();
    }

    [Test]
    public void PartyFinder() {
        Empty(session.Limits.Lookups);
        Assert.That(Answers(new PartySearchHandler { World = test.World, BanWordStorage = TestGameSession.BanWords() }, writer => Search(writer, "", 1)),
            Is.EqualTo(Only(PartySearchPacket.Error(PartySearchError.s_partysearch_err_server_db))));
    }

    [TestCase(200, 1)]
    [TestCase(3, 1_000_000)]
    [TestCase(3, -4)]
    public void PartyFinder_ATextOrPageNoDialogSends(int length, int page) {
        Assert.That(Answers(new PartySearchHandler { World = test.World, BanWordStorage = TestGameSession.BanWords() }, writer => Search(writer, new string('a', length), page)),
            Is.EqualTo(Only(PartySearchPacket.Error(PartySearchError.s_partysearch_err_server_invalid_type))));
    }

    [TestCase(3)]
    [TestCase(7)]
    public void MesoMarket(byte command) {
        Empty(session.Limits.Lookups);
        Assert.That(Answers(new MesoMarketHandler { ServerTableMetadata = test.ServerTableMetadata }, writer => {
            writer.WriteByte(command);
            writer.WriteLong(1);
            writer.WriteLong(1_000_000_000);
        }), Is.EqualTo(Only(MesoMarketPacket.Error(MesoMarketError.s_mesoMarket_error_errorDB))));
    }

    // The map window still gets its answer.
    [Test]
    public void WorldMap() {
        Empty(session.Limits.Lookups);
        Assert.That(Answers(new WorldMapHandler(), writer => {
            writer.WriteByte();
            writer.WriteByte();
            writer.WriteInt(102);
        }), Is.EqualTo(Only(WorldMapPacket.Load([], []))));
    }

    [Test]
    public void DesignLabBrowse() {
        Empty(session.Limits.Lookups);
        Assert.That(Answers(new UgdHandler { BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteShort(UgdSub.Browse);
            writer.WriteByte();
            writer.WriteInt(1);
            writer.WriteUnicodeString("");
        }), Is.EqualTo(Only(UgdPacket.Browse(DesignLabProjects.Code.TooSoon, 0, null))));
    }
    #endregion

    #region saves
    // The player is shown what stays.
    [Test]
    public void Motto() {
        session.Player.Value.Character.Motto = "old";
        Empty(session.Limits.Saves);
        Assert.That(Answers(new MyInfoHandler { BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteByte();
            writer.WriteUnicodeString("new");
        }), Is.EqualTo(Only(MyInfoPacket.UpdateMotto(session.Player))));
        Assert.That(session.Player.Value.Character.Motto, Is.EqualTo("old"));
    }

    [Test]
    public void Title() {
        session.Player.Value.Character.Title = 77;
        Empty(session.Limits.Saves);
        Assert.That(Answers(new UserEnvHandler(), writer => {
            writer.WriteByte(1);
            writer.WriteInt();
        }), Is.EqualTo(Only(UserEnvPacket.UpdateTitle(session.Player.ObjectId, 77))));
        Assert.That(session.Player.Value.Character.Title, Is.EqualTo(77));
    }

    [KmsClientOnly]
    [Test]
    public void HomeBlockRemove() {
        Empty(session.Limits.Saves);
        Assert.That(Answers(new HomeBlockHandler { BanWordStorage = TestGameSession.BanWords() }, writer => {
            writer.WriteByte(3);
            writer.WriteLong(4);
        }), Is.EqualTo(Only(HomeBlockPacket.Result(HomeBlockPacket.Error.Unknown))));
    }

    // A home setting past the limit stays as it is, and is answered as a layout save past it.
    [Test]
    public void HomeArea() {
        test.EnterHome();
        byte area = session.Player.Value.Home.Area;
        var handler = new RequestCubeHandler { TableMetadata = test.TableMetadata };
        Empty(session.Limits.Saves);
        Assert.Multiple(() => {
            Assert.That(Answers(handler, writer => writer.WriteByte(37)), Is.EqualTo(Only(CubePacket.Error(UgcMapError.s_ugcmap_db))));
            Assert.That(session.Player.Value.Home.Area, Is.EqualTo(area));
        });
    }
    #endregion
}
