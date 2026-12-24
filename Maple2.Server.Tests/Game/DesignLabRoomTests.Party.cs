using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Autofac;
using Maple2.Database.Storage;
using Maple2.Lab;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game.PacketHandlers;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The room's guests and its end (DesignLabGuests, the finish clear flow and its reward, DesignLabRewardRules): the
// owner's party members come in and nobody else; a member who leaves the party, all of them when the owner leaves
// or disbands it or leaves the room, and a kicked one go out; a kick lasts the run. finish() shows the closing photo
// and the result window to everyone inside; a clear of another account's project pays once a day after a minute.
public partial class DesignLabRoomTests {
    private const string ClearScript = "after(61, function() finish('clear') end)";
    // The room's wall clock, noon of a fixed day; each test starts from it (the fixture instance is shared).
    private static readonly DateTime Noon = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Local);
    private DateTime wall = Noon;

    // Another player in the room's field (a new account), with a party manager and the tables its exp reads (a mini
    // game row and a base exp that grows with the level, so a level-scaled payment would show in Reward_FixedAtEveryLevel).
    private TestGameSession Visitor(int objectId, bool inField = true) {
        var visitor = new TestGameSession(test.Options);
        visitor.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> {
            [ExpType.userMiniGame] = new(1, 1.5f),
        }));
        visitor.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        visitor.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        visitor.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        visitor.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, level => 1000L * level),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 50_000_000L)));
        visitor.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        visitor.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        visitor.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        visitor.SetServerTable(visitor.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 99 });
        visitor.Start();
        ProgressionOrderTests.LoadConfig(visitor, visitor.Session);
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(visitor.Session.Player, objectId);
        visitor.Session.Field = Field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(visitor.Session.Player, Field);
        if (inField) {
            Field.Players[objectId] = visitor.Session.Player;
        }
        SetParty(visitor, null);
        visitor.TakeSent();
        return visitor;
    }

    // A party manager holding the party (none: out of a party) on a test session, which has none of its own.
    private static void SetParty(TestGameSession member, Party? party) {
        PartyManager? manager = member.Session.Party;
        if (manager == null) {
            manager = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
            typeof(PartyManager).GetField("session", Any)!.SetValue(manager, member.Session);
            member.Session.Party = manager;
        }
        typeof(PartyManager).GetProperty(nameof(PartyManager.Party))!.SetValue(manager, party);
    }

    private static PartyMember Member(TestGameSession member) => new() {
        PartyId = 7,
        Info = new PlayerInfo(new CharacterInfo(member.Session.AccountId, member.Session.CharacterId, member.Session.Player.Value.Character.Name,
            "", "", Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []) { Channel = 1 },
    };

    // A party the owner leads with the given members; every member's manager holds it.
    private Party PartyWith(params TestGameSession[] members) {
        var party = new Party(7, Member(test));
        party.Members[test.Session.CharacterId] = Member(test);
        foreach (TestGameSession member in members) {
            party.Members[member.Session.CharacterId] = Member(member);
        }
        SetParty(test, party);
        foreach (TestGameSession member in members) {
            SetParty(member, party);
        }
        return party;
    }

    // The guests the room's tick sends out, and why.
    private List<(long CharacterId, DesignLabRules.GuestRefusal Refusal)> SentAway(DesignLabGuests guests) {
        var away = new List<(long, DesignLabRules.GuestRefusal)>();
        guests.SendAway = (player, refusal) => away.Add((player.Session.CharacterId, refusal));
        return away;
    }

    private static string NoticesOf(TestGameSession session) => string.Join("\n", session.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.Notice && packet[5] == 0)
        .Select(packet => System.Net.WebUtility.HtmlDecode(Encoding.Unicode.GetString(packet, 12, BitConverter.ToUInt16(packet, 10) * 2))));

    // The owner's saved project with the clear script, the run started by Start; the wall clock is the test's.
    private void StartClearRun(string script = ClearScript) {
        room.WallClock = () => wall;
        if (room.Project == null) {
            SaveNew(script: script);
        }
        Tick(DesignLabRoom.PlayGapMs);
        Assert.That(room.Start().Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(room.IsRunning, Is.True);
    }

    private static long Meso(TestGameSession session) => session.Session.Currency.Meso;

    // The result window a player gets: the clear, the run time, the party flag and the paid lines (none: nothing paid).
    private static byte[] Result(TestGameSession session, bool cleared, int seconds, bool party, long exp = -1) {
        var record = new DungeonUserRecord(0, session.Session.CharacterId) { IsDungeonSuccess = cleared, WithParty = party, TotalSeconds = seconds };
        if (exp >= 0) {
            record.Rewards[DungeonRewardType.Meso] = (int) DesignLabRewardRules.Meso;
            record.Rewards[DungeonRewardType.Exp] = (int) exp;
        }
        return DungeonRewardPacket.Dungeon(record).ToArray();
    }

    private static List<byte[]> OfOp(List<byte[]> sent, SendOp op) => sent.Where(packet => TestGameSession.Op(packet) == op).ToList();

    #region Party entry
    // The owner's party members are admitted, a stranger is not; the owner always is.
    [Test]
    public void Guests_TheOwnersPartyOnly() {
        Lab();
        TestGameSession member = Visitor(2), stranger = Visitor(3, inField: false);
        PartyWith(member);
        DesignLabGuests guests = Field.DesignLabGuests!;

        Assert.Multiple(() => {
            Assert.That(guests.Admission(test.Session.CharacterId), Is.EqualTo(DesignLabRules.GuestRefusal.None));
            Assert.That(guests.Admission(member.Session.CharacterId), Is.EqualTo(DesignLabRules.GuestRefusal.None));
            Assert.That(guests.Admission(stranger.Session.CharacterId), Is.EqualTo(DesignLabRules.GuestRefusal.NotInParty));
            Assert.That(DesignLabRules.MayEnter(test.Session.CharacterId, member.Session.CharacterId, guestAdmitted: true), Is.True);
            Assert.That(DesignLabRules.MayEnter(test.Session.CharacterId, stranger.Session.CharacterId), Is.False);
        });
    }

    // A member in the room who leaves the party is sent out on the next tick, once a ResendMs while still inside;
    // a member who stays is not.
    [Test]
    public void Guests_AnExMemberIsSentOut() {
        Lab();
        TestGameSession stays = Visitor(2), leaves = Visitor(3);
        Party party = PartyWith(stays, leaves);
        DesignLabGuests guests = Field.DesignLabGuests!;
        var away = SentAway(guests);
        guests.Update();
        Assert.That(away, Is.Empty);

        party.Members.TryRemove(leaves.Session.CharacterId, out _);
        SetParty(leaves, null);
        guests.Update();
        Tick(DesignLabGuests.ResendMs - 1);
        guests.Update();
        int beforeResend = away.Count;
        Tick(1);
        guests.Update();

        Assert.Multiple(() => {
            Assert.That(away[0], Is.EqualTo((leaves.Session.CharacterId, DesignLabRules.GuestRefusal.NotInParty)));
            Assert.That(beforeResend, Is.EqualTo(1), "sent once until ResendMs");
            Assert.That(away.Count, Is.EqualTo(2), "sent again after ResendMs");
            Assert.That(away.Select(entry => entry.CharacterId), Has.No.Member(stays.Session.CharacterId));
        });
    }

    // A guest whose way out keeps failing is sent at most MaxResends times, however long it stays; one already on its
    // way elsewhere is left alone, and the default way out does nothing for one not in the game (disconnecting).
    [Test]
    public void Guests_SentOutAtMostMaxResendsTimes() {
        Lab();
        TestGameSession offline = Visitor(4);
        DesignLabGuests guests = Field.DesignLabGuests!;
        guests.Update();
        string offlineNotices = NoticesOf(offline);
        Field.Players.TryRemove(4, out _);

        TestGameSession stuck = Visitor(2), moving = Visitor(3);
        moving.Session.Field = null;
        var away = SentAway(guests);
        for (int i = 0; i <= DesignLabGuests.MaxResends; i++) {
            guests.Update();
            Tick(DesignLabGuests.ResendMs);
        }
        guests.Update();

        Assert.Multiple(() => {
            Assert.That(offline.Session.State, Is.Not.EqualTo(SessionState.Connected));
            Assert.That(offlineNotices, Is.Empty, "not in the game: no line, no move");
            Assert.That(away.Count(entry => entry.CharacterId == stuck.Session.CharacterId), Is.EqualTo(DesignLabGuests.MaxResends));
            Assert.That(away.Select(entry => entry.CharacterId), Has.No.Member(moving.Session.CharacterId));
        });
    }

    // The default way out: the reason as a line, then back to the field the guest came from.
    [Test]
    public void Guests_SentOutWithAReason() {
        Lab();
        TestGameSession leaves = Visitor(2);
        bool returned = false;
        Field.DesignLabGuests!.SendAway = (player, refusal) => {
            player.Session.Send(Maple2.Server.Core.Packets.NoticePacket.Message(DesignLabRules.GuestMessage(refusal, inside: true)));
            returned = true;
        };
        Field.DesignLabGuests.Update();
        Assert.Multiple(() => {
            Assert.That(returned, Is.True);
            Assert.That(NoticesOf(leaves), Is.EqualTo(DesignLabRules.GuestMessage(DesignLabRules.GuestRefusal.NotInParty, inside: true)));
        });
    }

    // The owner disbands or leaves the party: every guest goes. The owner leaves the room: every guest goes.
    [Test]
    public void Guests_GoWhenTheOwnerLeavesThePartyOrTheRoom() {
        Lab();
        TestGameSession first = Visitor(2), second = Visitor(3);
        PartyWith(first, second);
        DesignLabGuests guests = Field.DesignLabGuests!;
        var away = SentAway(guests);

        SetParty(test, null);
        guests.Update();
        var disbanded = away.ToList();
        away.Clear();
        PartyWith(first, second);
        Tick(DesignLabGuests.ResendMs);
        guests.Update();
        bool backInParty = away.Count == 0;
        Field.Players.TryRemove(test.Session.Player.ObjectId, out _);
        guests.Update();

        Assert.Multiple(() => {
            Assert.That(disbanded, Is.EquivalentTo(new[] {
                (first.Session.CharacterId, DesignLabRules.GuestRefusal.NotInParty),
                (second.Session.CharacterId, DesignLabRules.GuestRefusal.NotInParty),
            }));
            Assert.That(backInParty, Is.True, "a party again: they stay");
            Assert.That(away, Is.EquivalentTo(new[] {
                (first.Session.CharacterId, DesignLabRules.GuestRefusal.OwnerAway),
                (second.Session.CharacterId, DesignLabRules.GuestRefusal.OwnerAway),
            }));
        });
    }
    #endregion

    #region Kick
    // A kicked member is sent out and refused while still in the party, until the next Start; the owner cannot be
    // kicked, nor one twice.
    [Test]
    public void Kick_LastsUntilTheNextStart() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        DesignLabGuests guests = Field.DesignLabGuests!;
        var away = SentAway(guests);
        StartClearRun();

        Assert.That(guests.Kick(test.Session.CharacterId), Is.False);
        Assert.That(guests.Kick(member.Session.CharacterId), Is.True);
        Assert.That(guests.Kick(member.Session.CharacterId), Is.False);
        guests.Update();
        Field.Players.TryRemove(2, out _);
        DesignLabRules.GuestRefusal again = guests.Admission(member.Session.CharacterId);
        room.Stop();
        Tick(DesignLabRoom.PlayGapMs);
        DesignLabRules.GuestRefusal afterStop = guests.Admission(member.Session.CharacterId);
        StartClearRun();

        Assert.Multiple(() => {
            Assert.That(away, Is.EqualTo(new[] { (member.Session.CharacterId, DesignLabRules.GuestRefusal.Kicked) }));
            Assert.That(again, Is.EqualTo(DesignLabRules.GuestRefusal.Kicked), "no way back in this run");
            Assert.That(afterStop, Is.EqualTo(DesignLabRules.GuestRefusal.Kicked), "a stop is not a new run");
            Assert.That(guests.Admission(member.Session.CharacterId), Is.EqualTo(DesignLabRules.GuestRefusal.None), "a new run");
        });
    }

    // The owner's kick from the party window (the client's kick menu) in its room is a room kick too, also when it
    // leaves two members and so disbands the party: the guest goes as kicked, not as one out of the party.
    [Test]
    public void Kick_ThePartysKickIsARoomKick() {
        Lab();
        TestGameSession kicked = Visitor(2);
        PartyWith(kicked);
        DesignLabGuests guests = Field.DesignLabGuests!;
        var away = SentAway(guests);

        PartyHandler.ApplyDesignLabKick(test.Session, (int) PartyError.none, kicked.Session.CharacterId);
        SetParty(test, null);
        SetParty(kicked, null);
        guests.Update();

        Assert.Multiple(() => {
            Assert.That(guests.IsKicked(kicked.Session.CharacterId), Is.True);
            Assert.That(away, Is.EqualTo(new[] { (kicked.Session.CharacterId, DesignLabRules.GuestRefusal.Kicked) }));
        });
    }

    // Only the owner's own kick that went, in its own room: not one the party refused, not another leader's (or a
    // vote's) kick, not the owner's kick from outside its room, and never of the owner.
    [Test]
    public void Kick_OnlyTheOwnersKickInItsRoom() {
        Lab();
        TestGameSession target = Visitor(2), otherLeader = Visitor(3);
        PartyWith(target, otherLeader);
        DesignLabGuests guests = Field.DesignLabGuests!;

        PartyHandler.ApplyDesignLabKick(test.Session, (int) PartyError.s_party_err_not_chief, target.Session.CharacterId);
        bool refused = guests.IsKicked(target.Session.CharacterId);
        PartyHandler.ApplyDesignLabKick(otherLeader.Session, (int) PartyError.none, target.Session.CharacterId);
        bool byAnother = guests.IsKicked(target.Session.CharacterId);
        var inRoom = test.Session.Field;
        test.Session.Field = null;
        PartyHandler.ApplyDesignLabKick(test.Session, (int) PartyError.none, target.Session.CharacterId);
        test.Session.Field = inRoom;
        bool fromOutside = guests.IsKicked(target.Session.CharacterId);
        PartyHandler.ApplyDesignLabKick(test.Session, (int) PartyError.none, test.Session.CharacterId);

        Assert.Multiple(() => {
            Assert.That(refused, Is.False, "the party refused the kick");
            Assert.That(byAnother, Is.False, "another member's kick");
            Assert.That(fromOutside, Is.False, "the owner outside its room");
            Assert.That(guests.IsKicked(test.Session.CharacterId), Is.False, "the owner");
            Assert.That(guests.Kick(test.Session.CharacterId), Is.False);
        });
    }

    // /designlab kick name: the owner's, in its room, of a guest inside.
    [Test]
    public void Kick_Command() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        var builder = new ContainerBuilder();
        builder.RegisterType<DesignLabCommand>().As<GameCommand>().InstancePerDependency();
        IContainer container = builder.Build();
        var router = new CommandRouter(test.Session, container);
        router.RegisterCommands();
        var guestRouter = new CommandRouter(member.Session, container);
        guestRouter.RegisterCommands();
        string name = member.Session.Player.Value.Character.Name;

        guestRouter.Invoke($"designlab kick {test.Session.Player.Value.Character.Name}");
        string notOwner = NoticesOf(member);
        router.Invoke("designlab kick Nobody");
        string noGuest = Notices();
        router.Invoke($"designlab kick {name.ToUpperInvariant()}");
        string kicked = Notices();

        Assert.Multiple(() => {
            Assert.That(notOwner, Does.Contain("Only a design lab room's owner"));
            Assert.That(noGuest, Does.Contain("No guest named Nobody"));
            Assert.That(kicked, Does.Contain($"{name} is sent out"));
            Assert.That(Field.DesignLabGuests!.IsKicked(member.Session.CharacterId), Is.True);
        });
    }
    #endregion

    #region Clear flow and reward
    // The script's finish('clear') shows everyone inside the closing photo (one entry each) and a result window with
    // the clear and the run time; the member is paid the fixed mesos and exp; the owner, whose project
    // it is, is not; both see who cleared.
    [Test]
    public void Finish_ShowsTheResultToAllAndPaysTheMember() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        StartClearRun();
        long ownerMeso = Meso(test), memberMeso = Meso(member), memberExp = member.Session.Player.Value.Character.Exp;
        test.TakeSent();
        member.TakeSent();

        Tick(61_000);
        List<byte[]> ownerSent = test.TakeSent(), memberSent = member.TakeSent();
        long exp = member.Session.Player.Value.Character.Exp - memberExp;

        Assert.Multiple(() => {
            Assert.That(room.Finished, Is.True);
            Assert.That(exp, Is.EqualTo(DesignLabRewardRules.Exp), "the fixed exp");
            Assert.That(Meso(member) - memberMeso, Is.EqualTo(DesignLabRewardRules.Meso));
            Assert.That(Meso(test), Is.EqualTo(ownerMeso), "own project");
            foreach (List<byte[]> sent in new[] { ownerSent, memberSent }) {
                byte[] photo = OfOp(sent, SendOp.RoomDungeon).Single();
                Assert.That(photo, Is.EqualTo(DungeonRoomPacket.DungeonResult(DungeonState.Clear, new Dictionary<long, DungeonUserResult> {
                    [test.Session.CharacterId] = new(test.Session.CharacterId, DungeonAccumulationRecordType.TotalDamage, 0),
                    [member.Session.CharacterId] = new(member.Session.CharacterId, DungeonAccumulationRecordType.TotalDamage, 0),
                }).ToArray()));
            }
            Assert.That(OfOp(ownerSent, SendOp.DungeonReward).Single(), Is.EqualTo(Result(test, true, 61, true)));
            Assert.That(OfOp(memberSent, SendOp.DungeonReward).Single(), Is.EqualTo(Result(member, true, 61, true, exp)));
        });
        string ownerLines = string.Join("\n", ownerSent.Where(packet => TestGameSession.Op(packet) == SendOp.Notice && packet[5] == 0)
            .Select(packet => System.Net.WebUtility.HtmlDecode(Encoding.Unicode.GetString(packet, 12, BitConverter.ToUInt16(packet, 10) * 2))));
        Assert.Multiple(() => {
            Assert.That(ownerLines, Does.Contain($"cleared in 1:01 by {test.Session.Player.Value.Character.Name}, {member.Session.Player.Value.Character.Name}"));
            Assert.That(ownerLines, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.OwnProject)));
        });
    }

    // The payment is fixed: members at level 10 and level 70 get the same mesos and exp.
    [Test]
    public void Reward_FixedAtEveryLevel() {
        Lab();
        TestGameSession low = Visitor(2), high = Visitor(3);
        low.Session.Player.Value.Character.Level = 10;
        high.Session.Player.Value.Character.Level = 70;
        PartyWith(low, high);
        StartClearRun();
        long lowMeso = Meso(low), highMeso = Meso(high);
        long lowExp = low.Session.Player.Value.Character.Exp, highExp = high.Session.Player.Value.Character.Exp;
        Tick(61_000);

        Assert.Multiple(() => {
            Assert.That(low.Session.Player.Value.Character.Exp - lowExp, Is.EqualTo(DesignLabRewardRules.Exp), "level 10");
            Assert.That(high.Session.Player.Value.Character.Exp - highExp, Is.EqualTo(DesignLabRewardRules.Exp), "level 70");
            Assert.That(Meso(low) - lowMeso, Is.EqualTo(DesignLabRewardRules.Meso), "level 10");
            Assert.That(Meso(high) - highMeso, Is.EqualTo(DesignLabRewardRules.Meso), "level 70");
        });
    }

    // One payment a character a day: a second clear the same day pays nothing; the next day pays again.
    [Test]
    public void Reward_OnceADay() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        StartClearRun();
        Tick(61_000);
        long paidOnce = Meso(member);
        member.TakeSent();

        wall = wall.AddHours(11);
        StartClearRun();
        Tick(61_000);
        long sameDay = Meso(member);
        string refused = NoticesOf(member);
        wall = wall.AddHours(1.5);
        StartClearRun();
        Tick(61_000);

        Assert.Multiple(() => {
            Assert.That(sameDay, Is.EqualTo(paidOnce));
            Assert.That(refused, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.AlreadyToday)));
            Assert.That(Meso(member) - sameDay, Is.EqualTo(DesignLabRewardRules.Meso), "past midnight");
        });
    }

    // Too short: a clear under a minute pays nothing.
    [Test]
    public void Reward_TooShortPaysNothing() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        StartClearRun("after(59, function() finish('clear') end)");
        long meso = Meso(member);
        member.TakeSent();
        Tick(59_000);
        List<byte[]> sent = member.TakeSent();
        string lines = string.Join("\n", sent.Where(packet => TestGameSession.Op(packet) == SendOp.Notice && packet[5] == 0)
            .Select(packet => System.Net.WebUtility.HtmlDecode(Encoding.Unicode.GetString(packet, 12, BitConverter.ToUInt16(packet, 10) * 2))));

        Assert.Multiple(() => {
            Assert.That(room.Finished, Is.True);
            Assert.That(Meso(member), Is.EqualTo(meso));
            Assert.That(OfOp(sent, SendOp.DungeonReward).Single(), Is.EqualTo(Result(member, true, 59, true)));
            Assert.That(lines, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.TooShort)));
        });
    }

    // A member's time counts from when it came in: one who came in late, or left and came back, less than a minute
    // before the end is not paid; the member in for the whole run is.
    [Test]
    public void Reward_TimeCountsFromComingIn() {
        Lab();
        TestGameSession early = Visitor(2), back = Visitor(3), late = Visitor(4, inField: false);
        PartyWith(early, back, late);
        StartClearRun();
        long earlyMeso = Meso(early), backMeso = Meso(back), lateMeso = Meso(late);
        Tick(10_000);
        Field.Players.TryRemove(3, out _);
        Tick(1000);
        Field.Players[3] = back.Session.Player;
        Field.Players[4] = late.Session.Player;
        Tick(1000);
        back.TakeSent();
        late.TakeSent();
        Tick(49_000);
        List<byte[]> backSent = back.TakeSent(), lateSent = late.TakeSent();

        Assert.Multiple(() => {
            Assert.That(room.Finished, Is.True);
            Assert.That(Meso(early) - earlyMeso, Is.EqualTo(DesignLabRewardRules.Meso), "in for the whole run");
            Assert.That(Meso(back), Is.EqualTo(backMeso), "left and came back 49 s before the end");
            Assert.That(Meso(late), Is.EqualTo(lateMeso), "came in 49 s before the end");
            Assert.That(OfOp(backSent, SendOp.DungeonReward).Single(), Is.EqualTo(Result(back, true, 49, true)));
            Assert.That(OfOp(lateSent, SendOp.DungeonReward).Single(), Is.EqualTo(Result(late, true, 49, true)));
        });
    }

    // No finish, a fail, a run changed by a console line, or a script played by hand: nothing is paid.
    [Test]
    public void Reward_OnlyAProjectsClear() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        long meso = Meso(member);
        StartClearRun();
        Tick(30_000);
        room.Stop();
        Tick(31_000);
        bool noFinish = Meso(member) == meso && !room.Finished;

        Tick(DesignLabRoom.PlayGapMs);
        StartClearRun();
        Tick(30_000);
        Assert.That(room.Execute("x = 1").Status, Is.EqualTo(LabStatus.Ok));
        member.TakeSent();
        Tick(31_000);
        string consoleLine = NoticesOf(member);

        Play("after(61, function() finish('fail') end)");
        Tick(61_000);
        List<byte[]> failSent = member.TakeSent();
        Tick(DesignLabRoom.PlayGapMs);
        StartClearRun();
        Tick(1000);
        Play(ClearScript);
        Tick(61_000);
        string byHand = NoticesOf(member);

        Assert.Multiple(() => {
            Assert.That(noFinish, Is.True);
            Assert.That(consoleLine, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.NotProjectRun)));
            Assert.That(OfOp(failSent, SendOp.DungeonReward).Single(), Is.EqualTo(Result(member, false, 61, true)));
            Assert.That(byHand, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.NotProjectRun)));
            Assert.That(Meso(member), Is.EqualTo(meso));
        });
    }

    // The day's mark is stored before the pay: when the store fails, nothing is paid and the mark stays unset.
    [Test]
    public void Reward_NotStoredPaysNothing() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        StartClearRun();
        long meso = Meso(member);
        member.TakeSent();
        member.FailSave = _ => true;
        Tick(61_000);
        member.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(Meso(member), Is.EqualTo(meso));
            Assert.That(NoticesOf(member), Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.NotStored)));
            Assert.That(member.Session.GameEvent.Held(0, DesignLabRewardRules.DailyMark)?.Long() ?? 0, Is.Zero);
        });
    }

    // Another character on the project's own account gets nothing: the exclusion is the account's, not the owner's.
    [Test]
    public void Reward_SameAccountAltGetsNothing() {
        Lab();
        TestGameSession alt = Visitor(2);
        PartyWith(alt);
        UgdProject held = SaveNew(script: ClearScript);
        room.Saved(new UgdProject {
            Id = held.Id, AccountId = alt.Session.AccountId, Name = held.Name, Script = held.Script, Cubes = held.Cubes,
            CubeCount = held.CubeCount, ScriptBytes = held.ScriptBytes, Version = held.Version,
            CreationTime = held.CreationTime, LastModified = held.LastModified,
        });
        StartClearRun();
        long meso = Meso(alt), exp = alt.Session.Player.Value.Character.Exp;
        alt.TakeSent();
        Tick(61_000);

        Assert.Multiple(() => {
            Assert.That(alt.Session.CharacterId, Is.Not.EqualTo(test.Session.CharacterId));
            Assert.That(Meso(alt), Is.EqualTo(meso));
            Assert.That(alt.Session.Player.Value.Character.Exp, Is.EqualTo(exp));
            Assert.That(NoticesOf(alt), Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.OwnProject)));
        });
    }

    // A paid clear stores the day's mark at once, until the next local midnight.
    [Test]
    public void Reward_StoresThePayWithTheDaysMark() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        StartClearRun();
        (long meso, long exp) = (member.StoredMeso(), member.StoredCharacter().Exp);
        // What a server that stops as soon as the mark's store is done has in the database.
        (long Meso, long Exp)? stopped = null;
        member.World.OnRelease = () => stopped ??= (member.StoredMeso() - meso, member.StoredCharacter().Exp - exp);
        Tick(61_000);
        member.World.OnRelease = null;
        Assert.That(stopped, Is.EqualTo((DesignLabRewardRules.Meso, DesignLabRewardRules.Exp)));

        using GameStorage.Request db = member.Session.GameStorage.Context();
        GameEventUserValue? stored = db.GetEventUserValues(member.Session.CharacterId)
            .FirstOrDefault(value => value.Type == DesignLabRewardRules.DailyMark);
        Assert.Multiple(() => {
            Assert.That(stored?.Long(), Is.GreaterThan(0));
            Assert.That(stored?.ExpirationTime, Is.EqualTo(new DateTimeOffset(wall.Date.AddDays(1)).ToUnixTimeSeconds()));
        });
    }
    #endregion
}
