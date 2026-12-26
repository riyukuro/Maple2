using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Ugc 3 (the upload's confirmation) for a layout blueprint's preview: the staged blueprint takes the stored picture,
// and the client is sent Ugc 0x10 (i32 object id, i64 blueprint uid, i64 item uid, i32 item id, wstr name, the
// look) and then Ugc 4 (the stored path). Another upload's uid is refused.
public class UgcConfirmBlueprintTests {
    private TestGameSession test = null!;
    private GameSession Session => test.Session;
    private WebStorage web = null!;
    private Item blueprint = null!;
    private long ugcUid;

    private void Start() {
        test = new TestGameSession();
        blueprint = test.Store(TestGameSession.Metadata(Constant.BlueprintId, type: 22));
        test.Start();
        web = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options, NullLogger<WebStorage>.Instance);
        using (WebStorage.Request request = web.Context()) {
            ugcUid = request.CreateUgc(UgcType.LayoutBlueprint, Session.CharacterId, Constant.BlueprintId, System.DateTime.UtcNow.AddMinutes(5))!.Id;
        }
        blueprint = Session.Item.Inventory.Find(Constant.BlueprintId).Single();
        blueprint.Blueprint = new ItemBlueprint { BlueprintUid = 4242, AccountId = Session.AccountId };
        Session.StagedBlueprint = (blueprint, new UgcItemLook { Id = ugcUid, Name = "my home", CharacterId = Session.CharacterId, AccountId = Session.AccountId });
        test.TakeSent();
    }

    // What the web server does with the uploaded picture before the client confirms.
    private void Stored(long uid) {
        using WebStorage.Request request = web.Context();
        Assert.That(request.TakeUpload(uid, UgcRules.UploadFile, System.DateTime.UtcNow, $"blueprint/ms2/01/{uid}/{uid}.png"), Is.True);
    }

    private void Confirm(long uid) {
        new UgcHandler { WebStorage = web, ItemMetadata = Session.ItemMetadata, TableMetadata = test.TableMetadata, World = null! }
            .Handle(Session, TestGameSession.Packet(writer => {
                writer.WriteByte(3);
                writer.WriteByte((byte) UgcType.LayoutBlueprint);
                writer.WriteShort(0);
                writer.WriteInt(0);
                writer.WriteLong(Session.AccountId);
                writer.WriteLong(Session.CharacterId);
                writer.WriteUnicodeString("");
                writer.WriteUnicodeString("");
                writer.WriteLong(uid);
                writer.WriteUnicodeString("");
                writer.WriteByte(0);
                writer.WriteByte(0);
                writer.WriteUnicodeString("");
            }));
    }

    private List<byte[]> Ugc(byte mode) {
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Ugc && packet[2] == mode).ToList();
    }

    [Test]
    public void TheStagedPreview_UpdatesTheBlueprint() {
        Start();
        Stored(ugcUid);

        Confirm(ugcUid);

        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Ugc).ToList();
        Assert.That(sent.Select(packet => packet[2]), Is.EqualTo(new byte[] { 16, 4 }));
        var reader = new ByteReader(sent[0], 3);
        Assert.Multiple(() => {
            Assert.That(reader.ReadInt(), Is.EqualTo(Session.Player.ObjectId));
            Assert.That(reader.ReadLong(), Is.EqualTo(4242));
            Assert.That(reader.ReadLong(), Is.EqualTo(blueprint.Uid));
            Assert.That(reader.ReadInt(), Is.EqualTo(Constant.BlueprintId));
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo("my home"));
            Assert.That(reader.ReadClassWithNew<UgcItemLook>().Id, Is.EqualTo(ugcUid));
            Assert.That(reader.Available, Is.EqualTo(0));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A preview this session did not stage is not made the blueprint's picture: no Ugc 0x10.
    [Test]
    public void AnotherUpload_IsNotTaken() {
        Start();
        long other;
        using (WebStorage.Request request = web.Context()) {
            other = request.CreateUgc(UgcType.LayoutBlueprint, Session.CharacterId, Constant.BlueprintId, System.DateTime.UtcNow.AddMinutes(5))!.Id;
        }
        Stored(other);

        Confirm(other);

        Assert.That(Ugc(16), Is.Empty);
        Assert.That(blueprint.Template!.Id, Is.EqualTo(0));
    }

    // Confirmed without the upload: a look with an id and no picture would keep the blueprint from ever taking one.
    [Test]
    public void AConfirmationWithoutAStoredPicture_IsRefused() {
        Start();

        Confirm(ugcUid);

        Assert.That(Ugc(16), Is.Empty);
        Assert.That(blueprint.Template!.Id, Is.EqualTo(0));
        long again = Upload();
        Stored(again);
        Confirm(again);
        Assert.That(blueprint.Template!.Id, Is.EqualTo(again));
    }

    // The database refused the write: the blueprint has no picture in the session either and can be registered again.
    [Test]
    public void APictureThatIsNotStored_IsNotKeptInTheSession() {
        Start();
        Stored(ugcUid);

        test.FailSave = _ => true;
        Confirm(ugcUid);
        test.FailSave = null;

        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Ugc).Select(packet => packet[2]), Is.EqualTo(new byte[] { 0 }));
        Assert.That(blueprint.Template!.Id, Is.EqualTo(0));
        long again = Upload();
        Stored(again);
        Confirm(again);
        Assert.That(blueprint.Template!.Id, Is.EqualTo(again));
    }

    // Ugc 1 for the blueprint in the bag. The answer's uid, 0 when it is refused (Ugc 0).
    private long Upload(long blueprintUid = 4242, int itemId = Constant.BlueprintId) {
        test.TakeSent();
        new UgcHandler { WebStorage = web, ItemMetadata = Session.ItemMetadata, TableMetadata = test.TableMetadata, World = null! }
            .Handle(Session, TestGameSession.Packet(writer => {
                writer.WriteByte(1);
                writer.WriteLong(0);
                writer.WriteByte((byte) UgcType.LayoutBlueprint);
                writer.WriteShort(0);
                writer.WriteInt(0);
                writer.WriteLong(Session.AccountId);
                writer.WriteLong(Session.CharacterId);
                writer.WriteUnicodeString("");
                writer.WriteUnicodeString("");
                writer.WriteLong(0);
                writer.WriteUnicodeString("");
                writer.WriteByte(0);
                writer.WriteByte(0);
                if (!ClientVersion.IsGms2) { // the path, which the global client does not write
                    writer.WriteUnicodeString("");
                }
                writer.WriteLong(blueprintUid);
                writer.WriteLong(blueprint.Uid);
                writer.WriteInt(itemId);
                writer.WriteUnicodeString("again");
            }));
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Ugc).ToList();
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(sent[0][2], Is.EqualTo(Session.StagedBlueprint == null ? 0 : 2));
        return Session.StagedBlueprint?.Look.Id ?? 0;
    }

    // An upload that failed, then a new login: nothing of the first upload is in the session, the bag still has the
    // blueprint. The client opens the create window with it and uploads again.
    [Test]
    public void AfterAFailedUpload_TheBlueprintIsRegisteredFromTheBag() {
        Start();
        Session.StagedBlueprint = null;

        Assert.That(Upload(), Is.Not.EqualTo(0));
        Assert.That(blueprint.Template!.Id, Is.EqualTo(0), "not registered before the picture is there");
        Confirm(ugcUid); // the first upload's: refused
        Assert.That(blueprint.Template!.Id, Is.EqualTo(0));

        long again = Upload();
        Stored(again);
        Confirm(again);

        Assert.That((blueprint.Template!.Id, blueprint.Template.Name), Is.EqualTo((again, "again")));
        Assert.That(Ugc(16), Has.Count.EqualTo(1));
        Assert.That(Upload(), Is.EqualTo(0), "a registered blueprint takes no second picture");
    }

    [Test]
    public void AnUploadForAnotherBlueprint_IsRefused() {
        Start();
        Session.StagedBlueprint = null;

        Assert.That(Upload(blueprintUid: 4243), Is.EqualTo(0));
        Assert.That(Upload(itemId: Constant.BlueprintId + 1), Is.EqualTo(0));
        blueprint.Blueprint!.AccountId++;
        Assert.That(Upload(), Is.EqualTo(0), "made by another account");
    }

    // Sold, dropped or stored between the upload and its confirmation.
    [Test]
    public void ABlueprintThatLeftTheBag_IsNotTouched() {
        Start();
        Stored(ugcUid);
        Assert.That(Session.Item.Inventory.Remove(blueprint.Uid, out _), Is.True);

        Confirm(ugcUid);

        Assert.That(Ugc(16), Is.Empty);
        Assert.That(blueprint.Template!.Id, Is.EqualTo(0));
    }
}
