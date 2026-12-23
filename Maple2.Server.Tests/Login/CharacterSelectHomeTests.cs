using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Login;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Login;

// A character that logged out in its own home enters it on the instanced Game server, the one a portal into the home
// leads to. A login that took a channel opened a second copy of the home there: its furniture edits and visitors were
// not the home's.
public class CharacterSelectHomeTests {
    private TestLoginSession test = null!;
    private CharacterManagementHandler handler = null!;
    private LoginSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestLoginSession();
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        handler = new CharacterManagementHandler {
            World = test.World, GameStorage = test.Storage, BanWordStorage = new BanWordStorage(words),
            ItemMetadata = null!, TableMetadata = test.Rows.TableMetadata, ServerTableMetadata = test.Rows.ServerTableMetadata,
        };
        session = test.Start();
        test.Rows.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata> {
            [Constant.DefaultHomeMapId] = new(Constant.DefaultHomeMapId, InstanceType.ugcMap, 0, false, 0, false, 0, 0, 0, 0),
        }));
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
    }

    private void SavedOn(int mapId) {
        using var context = new Ms2Context(test.Rows.Options);
        context.Character.Single(character => character.Id == test.CharacterId).MapId = mapId;
        context.SaveChanges();
    }

    private void Select(short channel = 0) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(test.CharacterId);
            writer.WriteShort(channel);
        }));
    }

    [Test]
    public void ALoginInTheOwnHome_AsksForTheInstancedServer() {
        SavedOn(Constant.DefaultHomeMapId);

        Select();

        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Has.Count.EqualTo(1));
            Assert.That(test.World.Moves[0].InstancedContent, Is.True);
            Assert.That(test.World.Moves[0].MapId, Is.EqualTo(Constant.DefaultHomeMapId));
            Assert.That(test.World.Moves[0].OwnerId, Is.EqualTo(test.AccountId));
        });
    }

    // The account is still in game: that session is ended, and its last save says where the character is now.
    [Test]
    public void ALoginThatEndsALiveSession_UsesTheMapOfItsLastSave() {
        test.World.Account = new PlayerInfoResponse { AccountId = test.AccountId, CharacterId = test.CharacterId, Channel = 2 };
        test.World.OnDisconnect = _ => SavedOn(Constant.DefaultHomeMapId);

        Select();

        Assert.Multiple(() => {
            Assert.That(test.World.Moves.Single().InstancedContent, Is.True);
            Assert.That(test.World.Moves.Single().MapId, Is.EqualTo(Constant.DefaultHomeMapId));
        });
    }

    // The live session ends by itself while the character is picked: there is none left to end, but it saved too.
    [Test]
    public void ALoginWhileTheLiveSessionEndsByItself_UsesTheMapOfItsLastSave() {
        test.World.OnAccountInfo = () => SavedOn(Constant.DefaultHomeMapId);

        Select();

        Assert.Multiple(() => {
            Assert.That(test.World.Disconnects, Is.Empty);
            Assert.That(test.World.Moves.Single().InstancedContent, Is.True);
            Assert.That(test.World.Moves.Single().MapId, Is.EqualTo(Constant.DefaultHomeMapId));
        });
    }

    [Test]
    public void ALoginOnAnOpenField_StaysOnAChannel() {
        Select();

        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Has.Count.EqualTo(1));
            Assert.That(test.World.Moves[0].InstancedContent, Is.False);
            Assert.That(test.World.Moves[0].MapId, Is.Zero);
            Assert.That(test.World.Moves[0].OwnerId, Is.Zero);
        });
    }

    // Every indoor home is the same map, so a character that logged out in another's home has the own home's map saved
    // as well: it logs in to its own home (OwnerId is its account, not the visited owner).
    [Test]
    public void ALoginSavedInAnyHome_EntersTheOwnHome() {
        SavedOn(Constant.DefaultHomeMapId);

        Select();

        Assert.That(test.World.Moves.Single().OwnerId, Is.EqualTo(test.AccountId));
        Assert.That(HomeLoginRules.EntersOwnHome(62000001, Constant.DefaultHomeMapId, InstanceFields()), Is.False);
    }

    // The channel picked in the server list is the one the home leads back to.
    [Test]
    public void ALoginInTheOwnHome_StoresThePickedChannelAsTheReturnChannel() {
        SavedOn(Constant.DefaultHomeMapId);

        Select(3);

        using var context = new Ms2Context(test.Rows.Options);
        Assert.Multiple(() => {
            Assert.That(test.World.Moves.Single().InstancedContent, Is.True);
            Assert.That(context.Character.Single(character => character.Id == test.CharacterId).ReturnChannel, Is.EqualTo(3));
        });
    }

    [Test]
    public void ALoginInTheOwnHome_WithNoPickedChannel_KeepsTheReturnChannel() {
        SavedOn(Constant.DefaultHomeMapId);

        Select();

        using var context = new Ms2Context(test.Rows.Options);
        Assert.That(context.Character.Single(character => character.Id == test.CharacterId).ReturnChannel, Is.Zero);
    }

    [Test]
    public void TheRule_NeedsAHomeKindInstanceField() {
        Assert.Multiple(() => {
            Assert.That(HomeLoginRules.EntersOwnHome(Constant.DefaultHomeMapId, Constant.DefaultHomeMapId, InstanceFields()), Is.True);
            Assert.That(HomeLoginRules.EntersOwnHome(Constant.DefaultHomeMapId, Constant.DefaultHomeMapId,
                new Dictionary<int, InstanceFieldMetadata>()), Is.False);
            Assert.That(HomeLoginRules.EntersOwnHome(0, 0, InstanceFields()), Is.False);
        });
    }

    private static Dictionary<int, InstanceFieldMetadata> InstanceFields() => new() {
        [Constant.DefaultHomeMapId] = new(Constant.DefaultHomeMapId, InstanceType.ugcMap, 0, false, 0, false, 0, 0, 0, 0),
    };
}
