using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using ChannelGuildRequest = Maple2.Server.Channel.Service.GuildRequest;
using ChannelGuildResponse = Maple2.Server.Channel.Service.GuildResponse;

namespace Maple2.Server.Tests.Game;

// The World tells a change to the channel a player's record names. A change made after a new session read its state and
// before the record names its channel reaches no session, so the session reads the state again after its own update of
// the record (GameSession.RereadWorldState). The guild's part is in GuildJoinCountTests.
public class RereadWorldStateTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private long other;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        test.Start();
        using (GameStorage.Request db = test.Storage.Context()) {
            Account account = db.CreateAccount(new Account { Username = $"other{test.AccountId}" }, "pw");
            var character = new Character { AccountId = account.Id, Name = $"other{test.AccountId}", Mastery = new Mastery() };
            character.ReturnMaps.Push(2000062);
            other = db.CreateCharacter(character)!.Id;
            test.World.AddPlayer(account.Id, other, character.Name);
        }
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        typeof(GameSession).GetProperty(nameof(GameSession.GroupChats))!.SetValue(session, new ConcurrentDictionary<int, Maple2.Server.Game.Manager.GroupChatManager>());
    }

    [TearDown]
    public void TearDown() {
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    [Test]
    public void Friend_AddedAndRemoved() {
        Assert.That(session.Buddy.IsBuddy(other), Is.False);
        BuddyEntry entry;
        using (GameStorage.Request db = test.Storage.Context()) {
            entry = db.CreateBuddy(session.CharacterId, other, BuddyType.Default)!;
        }
        session.RereadWorldState();
        Assert.That(session.Buddy.IsBuddy(other), Is.True);

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.RemoveBuddy(entry), Is.True);
        }
        session.RereadWorldState();
        Assert.That(session.Buddy.IsBuddy(other), Is.False);
    }

    [Test]
    public void GroupChat_OpenedAndClosed() {
        int[] open = [7];
        test.World.GroupChatInfoWorld = _ => {
            var response = new GroupChatInfoResponse();
            response.Infos.AddRange(open.Select(id => new GroupChatInfo {
                Id = id,
                Members = {
                    new GroupChatInfo.Types.Member { CharacterId = session.CharacterId },
                    new GroupChatInfo.Types.Member { CharacterId = other },
                },
            }));
            return response;
        };
        session.RereadWorldState();
        Assert.That(session.GroupChats.Keys, Is.EqualTo(new[] { 7 }));

        open = [8];
        test.TakeSent();
        session.RereadWorldState();
        Assert.That(session.GroupChats.Keys, Is.EqualTo(new[] { 8 }));
        // The client is told that chat 7 is gone (GroupChat 4).
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.GroupChat && packet[2] == 4), Is.EqualTo(1));
    }

    // 23100447: <condition type="wedding_divorce" value="1" />.
    [Test]
    public void Divorce_IsReadAndCountedOnce() {
        long marriageId;
        using (GameStorage.Request db = test.Storage.Context()) {
            marriageId = db.CreateMarriage(session.CharacterId, other)!.Id;
        }
        SetStatus(marriageId, MaritalStatus.Married);
        session.RereadWorldState();
        Assert.That(session.Marriage.Marriage.Id, Is.EqualTo(marriageId));
        Quest quest = test.StartQuest(TestGameSession.QuestData(91000001) with {
            Conditions = [new ConditionMetadata(ConditionType.wedding_divorce, 1, null, null)],
        });

        SetStatus(marriageId, MaritalStatus.Divorced);
        session.RereadWorldState();
        Assert.That(session.Marriage.Marriage.Status, Is.EqualTo(MaritalStatus.Divorced));
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
        session.RereadWorldState();
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    private void SetStatus(long marriageId, MaritalStatus status) {
        using var context = new Ms2Context(test.Options);
        context.Marriage.Find(marriageId)!.Status = status;
        context.SaveChanges();
    }

    // A session is registered before its managers are made. A message to it and to others still reaches the others, and
    // the World is not answered that it was told.
    [Test]
    public void SessionWithoutItsManagersYet_IsNotTold() {
        session.Guild = null!;
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session });
        var channel = new ChannelService(server, session.PlayerInfo, test.Storage, null!, null!, null!);

        ChannelGuildResponse response = channel.Guild(new ChannelGuildRequest {
            GuildId = 5,
            ReceiverIds = { session.CharacterId },
            RemoveMember = new ChannelGuildRequest.Types.RemoveMember { CharacterId = session.CharacterId, RequestorName = "Master" },
        }, null!).GetAwaiter().GetResult();

        Assert.That(response.MemberTold, Is.False);
    }
}
