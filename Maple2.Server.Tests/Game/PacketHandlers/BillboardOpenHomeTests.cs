using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// UIItemBillBoardDialog (uiitembillboarddialog.cpp:564-567) sends RequestMoveField mode 2 (VisitHome) with
// m_info.secondId, the second i64 of PlayerHost mode 6 (BillBoardInfo::Read, commonstruct.cpp:54-62).
public class BillboardOpenHomeTests {
    [Test]
    public void OpenHomeBuiltFromAdBalloonWindowSecondIdMigratesToOwnersHome() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        // Accounts are 1 (visitor) and 2 (owner); ownerChar is Character 3 on Account 2 so OwnerCharacterId
        // does not match any account's Home row.
        var visitorTest = new TestGameSession(options);
        var ownerFirst = new TestGameSession(options);
        var ownerTest = new TestGameSession(options, accountId: ownerFirst.AccountId);

        using (var context = new Ms2Context(options)) {
            Maple2.Database.Model.UgcMap indoor = context.UgcMap.Single(map => map.OwnerId == ownerFirst.AccountId && map.Indoor);
            indoor.Name = "OwnerHome";
            indoor.ExpiryTime = Home.HomeExpiryTime;
            context.SaveChanges();
        }

        MapMetadata tria = TestGameSession.Map(2000001);
        visitorTest.AddMap(tria);
        ownerTest.Start();
        visitorTest.Start();
        visitorTest.EnterMap(tria);
        visitorTest.TakeSent();

        Character ownerChar = ownerTest.Session.Player.Value.Character;
        Assert.That(ownerChar.AccountId, Is.EqualTo(ownerFirst.AccountId));
        Assert.That(ownerChar.Id, Is.Not.EqualTo(ownerChar.AccountId));
        Assert.That(ownerChar.Id, Is.Not.EqualTo(visitorTest.AccountId));

        var board = new InteractBillBoardObject("BillBoard_1", new Ms2InteractMesh(5, default, default), ownerChar) {
            Title = "Open",
            Description = "Visit",
            PublicHouse = true,
            BoardUid = 42,
        };
        var window = new ByteReader(PlayerHostPacket.AdBalloonWindow(board).ToArray(), 0);
        Assert.That(window.Read<SendOp>(), Is.EqualTo(SendOp.PlayerHost));
        Assert.That(window.ReadByte(), Is.EqualTo(6));
        long firstId = window.ReadLong();
        long secondId = window.ReadLong();

        // MyPC::SendRequestMoveFieldMode2(0, 0, 0, m_info.secondId, "")
        new MoveFieldHandler().Handle(visitorTest.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteLong(secondId);
            writer.WriteUnicodeString("");
        }));

        List<byte[]> sent = visitorTest.TakeSent();
        byte[] homeless = EnterUgcMapPacket.CannotVisitThatCharacterHome().ToArray();
        Assert.That(sent, Has.None.EqualTo(homeless));
        Assert.That(visitorTest.World.Moves, Has.Count.EqualTo(1));
        Assert.That(visitorTest.World.Moves[0].MapId, Is.EqualTo(Constant.DefaultHomeMapId));
        Assert.That(visitorTest.World.Moves[0].OwnerId, Is.EqualTo(ownerChar.AccountId));
        Assert.That(firstId, Is.EqualTo(ownerChar.Id));
    }
}
