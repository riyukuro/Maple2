using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Server.Core.Packets;
using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// RequestCube 46 (save the home to a layout slot) and 48 (load a slot): a slot above the last or below 0 is not saved;
// saving to a slot again replaces its layout and answers the saved one with the home's own size; loading is refused
// while the indoor still holds cubes (a notice), for a slot with no layout (the db error) and otherwise sets the home to
// the layout's size.
public class HomeLayoutSlotTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Plot plot = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.Start();
        session.Housing.InitNewHome("home", null);
        plot = test.EnterHome();
        session.Field!.Players.Clear();
        test.TakeSent();
    }

    private void Save(int slot, string name) => Send(46, writer => { writer.WriteInt(slot); writer.WriteUnicodeString(name); });
    private void Load(int slot) => Send(48, writer => writer.WriteInt(slot));

    private void Send(byte command, Action<ByteWriter> body) {
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            body(writer);
        }));
    }

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();

    [TestCase(-1)]
    [TestCase(Constant.HomeMaxLayoutSlots + 1)]
    public void Save_ToASlotOutOfRange_IsIgnored(int slot) {
        Save(slot, "x");

        Assert.That(session.Player.Value.Home.Layouts, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Save_KeepsTheHomesSize_AndAnswersTheLayout() {
        Home home = session.Player.Value.Home;
        home.SetArea(11);
        home.SetHeight(6);

        Save(2, "first");

        HomeLayout layout = home.Layouts.Single();
        Assert.That((layout.Id, layout.Name, layout.Area, layout.Height), Is.EqualTo((2, "first", (byte) 11, (byte) 6)));
        Assert.That(Sent(), Does.Contain(Convert.ToHexString(CubePacket.SaveLayout(session.AccountId, layout).ToArray())));
    }

    // Both clients say before the save that assistants are not saved (s_err_ugcmap_cant_save_maid).
    [Test]
    public void Save_LeavesTheAssistantsOut() {
        ItemMetadata chair = TestGameSession.Metadata(50400001);
        ItemMetadata assistant = TestGameSession.Metadata(50800017) with { Housing = new ItemMetadataHousing(0, 0, 0, default, false, MaidId: 11000785) };
        test.Register(chair, assistant);
        plot.Cubes[new Vector3B(0, 0, 1)] = new PlotCube(chair) { Id = 1, Position = new Vector3B(0, 0, 1), Type = PlotCube.CubeType.Default };
        plot.Cubes[new Vector3B(-1, 0, 1)] = new PlotCube(assistant) { Id = 2, Position = new Vector3B(-1, 0, 1), Type = PlotCube.CubeType.Default };

        Save(2, "first");

        Assert.That(session.Player.Value.Home.Layouts.Single().Cubes.Select(cube => cube.ItemId), Is.EqualTo(new[] { 50400001 }));
        Assert.That(plot.Cubes, Has.Count.EqualTo(2), "the home keeps it");
    }

    [Test]
    public void Save_ToTheSameSlotAgain_ReplacesTheLayout() {
        Save(2, "first");
        Save(2, "second");

        Assert.That(session.Player.Value.Home.Layouts.Select(layout => layout.Name), Is.EqualTo(new[] { "second" }));
    }

    [Test]
    public void Load_WhileTheIndoorHoldsCubes_IsRefusedWithANotice() {
        Save(1, "layout");
        plot.Cubes[new Vector3B(0, 0, 1)] = new PlotCube(TestGameSession.Metadata(50400001)) { Type = PlotCube.CubeType.Default };
        test.TakeSent();

        Load(1);

        Assert.That(Sent(), Is.EqualTo(new[] {
            Convert.ToHexString(NoticePacket.Message(StringCode.s_err_ugcmap_package_clear_indoor_first, NoticePacket.Flags.Message | NoticePacket.Flags.Alert).ToArray()),
        }));
    }

    [Test]
    public void Load_OfAnEmptySlot_AnswersTheDatabaseError() {
        Load(3);

        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(CubePacket.Error(UgcMapError.s_ugcmap_db).ToArray()) }));
    }

    [Test]
    public void Load_SetsTheHomeToTheLayoutsSize() {
        Home home = session.Player.Value.Home;
        home.SetArea(12);
        home.SetHeight(7);
        Save(1, "layout");
        home.SetArea(8);
        home.SetHeight(4);

        Load(1);

        Assert.That((home.Area, home.Height), Is.EqualTo(((byte) 12, (byte) 7)));
    }

    // The slot keeps the home's look with its size: it is stored with the row and a load brings the look back with the
    // cubes (a layout saved with the look read as 0/0/0 and a load left the look as it was).
    [Test]
    public void SavedLook_IsStoredWithTheSlot_AndAppliedByTheLoad() {
        Home home = session.Player.Value.Home;
        home.SetBackground(HomeBackground.MoonlitForest);
        home.SetLighting(HomeLighting.Warm);
        home.SetCamera(HomeCamera.TopView);
        Save(1, "layout");

        HomeLayout saved = home.Layouts.Single();
        using (GameStorage.Request db = test.Storage.Context()) {
            HomeLayout read = db.GetHomeLayout(saved.Uid)!;
            Assert.That((read.Background, read.Lighting, read.Camera), Is.EqualTo((HomeBackground.MoonlitForest, HomeLighting.Warm, HomeCamera.TopView)));
        }

        home.SetBackground(HomeBackground.Basic);
        home.SetLighting(HomeLighting.Basic);
        home.SetCamera(HomeCamera.QuarterView);
        session.Field!.Players[1] = session.Player; // the field tells its players
        test.TakeSent();
        Load(1);

        Assert.That((home.Background, home.Lighting, home.Camera), Is.EqualTo((HomeBackground.MoonlitForest, HomeLighting.Warm, HomeCamera.TopView)));
        Assert.That(Sent(), Is.SupersetOf(new[] {
            Convert.ToHexString(CubePacket.SetBackground(HomeBackground.MoonlitForest).ToArray()),
            Convert.ToHexString(CubePacket.SetLighting(HomeLighting.Warm).ToArray()),
            Convert.ToHexString(CubePacket.SetCamera(HomeCamera.TopView).ToArray()),
        }));
    }

    // The slot's old layout goes only with the new one stored: a save refused at the new layout, at the home row or at
    // the old layout's removal leaves the old one in the slot and in its row, and the player is told.
    [TestCase("HomeLayout", EntityState.Added)]
    [TestCase("Home", EntityState.Modified)]
    [TestCase("HomeLayout", EntityState.Deleted)]
    public void Save_NotStored_KeepsTheSlotsOldLayout(string row, EntityState state) {
        Save(2, "first");
        HomeLayout first = session.Player.Value.Home.Layouts.Single();
        test.TakeSent();

        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == state && entry.Metadata.ClrType.Name == row);
        Save(2, "second");
        test.FailSave = null;

        Assert.That(session.Player.Value.Home.Layouts, Is.EqualTo(new[] { first }));
        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db).ToArray()) }));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetHomeLayout(first.Uid)?.Name, Is.EqualTo("first"));
    }

    // The commit lands and its answer is lost: the slot has the new layout, in memory and in the home's row.
    [Test]
    public void Save_WhoseAnswerIsLost_IsKept() {
        Save(2, "first");
        HomeLayout first = session.Player.Value.Home.Layouts.Single();
        test.TakeSent();

        LoseTheAnswer();
        Save(2, "second");

        HomeLayout second = session.Player.Value.Home.Layouts.Single();
        Assert.That(second.Name, Is.EqualTo("second"));
        Assert.That(session.StoreUnknown, Is.False);
        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(CubePacket.SaveLayout(session.AccountId, second).ToArray()) }));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetHomeLayout(second.Uid)?.Name, Is.EqualTo("second"));
        Assert.That(db.GetHomeLayout(first.Uid), Is.Null);
    }

    // The database cannot be asked whether the commit landed: the player is told of the error, and the session stores
    // nothing more, as its slots may not be the stored ones.
    [Test]
    public void Save_WithAnUnknownEnd_EndsTheSession() {
        Save(2, "first");
        test.TakeSent();

        LoseTheAnswer();
        session.MarkReadFault = () => throw new InvalidOperationException("the row cannot be read");
        Save(2, "second");

        Assert.That(session.StoreUnknown, Is.True);
        Assert.That(Sent(), Does.Contain(Convert.ToHexString(CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db).ToArray())));
    }

    // The next commit lands and its answer is lost.
    private static void LoseTheAnswer() {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };
    }

    [TearDown]
    public void TearDown() => DatabaseRequest<Ms2Context>.CommitFault = null;
}
