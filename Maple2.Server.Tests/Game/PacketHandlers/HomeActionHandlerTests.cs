using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using UgcMapCube = Maple2.Database.Model.UgcMapCube;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// HomeAction commands 6 (portal cube settings), 12 (notice cube settings) and 13 (the dialog's settings request): the
// owner of the plot edits the settings of a cube that has them; the client's dialog limits (HomeEditRules) hold.
public class HomeActionHandlerTests {
    private static readonly Vector3B PortalCell = new(1, 2, 3);
    private static readonly Vector3B OtherPortalCell = new(4, 2, 3);
    private static readonly Vector3B NoticeCell = new(5, 2, 3);
    private static readonly Vector3B PlainCell = new(6, 2, 3);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private HomeActionHandler handler = null!;
    private Plot plot = null!;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        test = new TestGameSession(options);
        test.Start();
        plot = test.EnterHome();
        // The field is made without its constructor: the portal list a portal edit walks is made here.
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("fieldPortals", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session.Field, new System.Collections.Concurrent.ConcurrentDictionary<int, Maple2.Server.Game.Model.FieldPortal>());
        AddCube(PortalCell, ConfigurableCubeType.UGCPortal);
        AddCube(OtherPortalCell, ConfigurableCubeType.UGCPortal).Interact!.PortalSettings!.PortalName = "taken";
        AddCube(NoticeCell, ConfigurableCubeType.UGCNotice);
        AddCube(PlainCell, ConfigurableCubeType.None);
        handler = new HomeActionHandler();
        test.TakeSent();
    }

    private PlotCube AddCube(Vector3B cell, ConfigurableCubeType type) {
        long id = 100 + plot.Cubes.Count;
        var cube = new PlotCube(TestGameSession.Metadata(Constant.InteriorPortalCubeId), id) { Position = cell, Type = PlotCube.CubeType.Default };
        cube.Interact = new InteractCube(cell, new FunctionCubeMetadata(Constant.InteriorPortalCubeId, 0, type,
            InteractCubeState.Available, InteractCubeControlType.None, [], 0, null));
        plot.Cubes[cell] = cube;
        return cube;
    }

    private void Portal(Vector3B cell, string name, byte method = 0, byte destination = 0, string target = "") {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(6);
            writer.WriteByte(0);
            writer.Write<Vector3B>(cell);
            writer.WriteUnicodeString(name);
            writer.WriteByte(method);
            writer.WriteByte(destination);
            writer.WriteUnicodeString(target);
        }));
    }

    private void Notice(Vector3B cell, string notice, byte distance) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteByte(0);
            writer.Write<Vector3B>(cell);
            writer.WriteUnicodeString(notice);
            writer.WriteByte(distance);
        }));
    }

    private void Request(Vector3B cell) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(13);
            writer.Write<Vector3B>(cell);
        }));
    }

    private CubePortalSettings PortalSettings => plot.Cubes[PortalCell].Interact!.PortalSettings!;
    private CubeNoticeSettings NoticeSettings => plot.Cubes[NoticeCell].Interact!.NoticeSettings!;

    [Test]
    public void Portal_Saved() {
        Portal(PortalCell, "gate", 1, 1, "2000001"); // touch, selected map

        Assert.Multiple(() => {
            Assert.That(PortalSettings.PortalName, Is.EqualTo("gate"));
            Assert.That((byte) PortalSettings.Method, Is.EqualTo(1));
            Assert.That((byte) PortalSettings.Destination, Is.EqualTo(1));
            Assert.That(PortalSettings.DestinationTarget, Is.EqualTo("2000001"));
        });
    }

    // An edit makes the portals of the plot's own cubes again and leaves every other portal of the field: the exit,
    // a quest's, an event's.
    [Test]
    public void Portal_Saved_KeepsTheOtherPortalsOfTheField() {
        FieldPortal exit = session.Field!.SpawnPortal(new Portal(500, session.Field.MapId, -1, default, PortalActionType.Interact,
            new Vector3(450, 600, 150), Vector3.Zero, new Vector3(75, 75, 75), 0, 0, true, false, true));
        int cubePortals = plot.Cubes.Values.Count(x => x.Interact?.PortalSettings is not null);

        Portal(PortalCell, "gate");
        int[] first = session.Field.GetPortals().Select(x => x.ObjectId).ToArray();
        Portal(PortalCell, "door");
        int[] second = session.Field.GetPortals().Select(x => x.ObjectId).ToArray();

        Assert.Multiple(() => {
            Assert.That(first, Does.Contain(exit.ObjectId));
            Assert.That(second, Does.Contain(exit.ObjectId));
            Assert.That(first, Has.Length.EqualTo(cubePortals + 1));
            Assert.That(second, Has.Length.EqualTo(cubePortals + 1));
            Assert.That(second, Does.Contain(PortalSettings.PortalObjectId));
        });
    }

    // A portal to another portal cube of the home puts the player on that cube, turned the way it stands: the KMS2
    // recorded moves carry the destination cube's own yaw (90 for cubes placed at 90) in UserMoveByPortal.
    [TestCase(90f)]
    [TestCase(180f)]
    public void Portal_ToAnotherCube_TurnsThePlayerAsTheCube(float rotation) {
        plot.Cubes[OtherPortalCell].Rotation = rotation;
        Portal(PortalCell, "gate", 1, 0, "taken");
        test.TakeSent();

        int portalId = session.Field!.GetPortals().Single(portal => portal.ObjectId == PortalSettings.PortalObjectId).Value.Id;
        Assert.That(session.Field.UsePortal(session, portalId, string.Empty), Is.True);

        byte[] moved = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.UserMoveByPortal);
        Assert.That(moved, Is.EqualTo(PortalPacket.MoveByPortal(session.Player, plot.Cubes[OtherPortalCell].Position,
            new Vector3(0, 0, rotation), flyCamera: true).ToArray()));
    }

    private FieldPortal CubePortal => session.Field!.GetPortals().Single(portal => portal.ObjectId == PortalSettings.PortalObjectId);

    // The client's use of a portal (RequestMoveField 0).
    private void UsePortal(int portalId) {
        new MoveFieldHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteInt(session.Field!.MapId);
            writer.WriteInt(portalId);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteUnicodeString("");
            writer.WriteUnicodeString("");
        }));
    }

    // KMS2 (recorded, every cube portal): FieldPortal carries a box of 150 each way, 75 under the cube's position.
    [Test]
    public void Portal_IsSentAsABoxOfOneBlockUnderTheCube() {
        Portal(PortalCell, "gate", 1, 0, "taken");

        byte[] sent = PortalPacket.Add(CubePortal).ToArray();
        // Opcode, command, portal id, visible and enabled come before the position, the rotation and the size.
        float[] values = Enumerable.Range(0, 9).Select(i => BitConverter.ToSingle(sent, 2 + 1 + 4 + 1 + 1 + i * 4)).ToArray();
        Assert.That(values, Is.EqualTo(new float[] { 150, 300, 375, 0, 0, 0, 150, 150, 150 }));
    }

    // The box the client tests: the packet's, moved up by the spawned portal's offset. It holds a character that stands in
    // the cube or arrives there (25 up), and nothing of the cells beside, above or below it.
    [TestCase(0, 0, 0, true)]
    [TestCase(0, 0, 25, true)]
    [TestCase(70, -70, 0, true)]
    [TestCase(80, 0, 0, false)]
    [TestCase(0, -80, 0, false)]
    [TestCase(150, 0, 0, false)]
    [TestCase(-150, 0, 0, false)]
    [TestCase(0, 150, 0, false)]
    [TestCase(0, 0, 150, false)]
    public void Portal_BoxHoldsOnlyItsOwnCell(float x, float y, float z, bool inside) {
        Portal(PortalCell, "gate", 1, 0, "taken");

        FieldPortal portal = CubePortal;
        Vector3 player = plot.Cubes[PortalCell].Position + new Vector3(x, y, z);
        Assert.That(PortalRules.InBox(player, portal.Position, portal.Rotation, portal.Value.Dimension, portal.Value.Offset, 0), Is.EqualTo(inside));
    }

    // The server's use check is that box grown by one block for the lag of the player's state sync.
    [TestCase(0, 0, true)]
    [TestCase(0, 25, true)]
    [TestCase(220, 0, true)]
    [TestCase(240, 0, false)]
    [TestCase(300, 0, false)]
    public void Portal_IsUsedFromTheCubeAndTheLagAllowance(float x, float z, bool used) {
        Portal(PortalCell, "gate", 1, 0, "taken");
        session.Player.Position = plot.Cubes[PortalCell].Position + new Vector3(x, 0, z);
        session.Player.State = ActorState.Idle;
        test.TakeSent();

        UsePortal(CubePortal.Value.Id);

        Assert.That(test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.UserMoveByPortal), Is.EqualTo(used));
    }

    // The end of a plot save, a build helper or another channel holds the plot's edit lock while it changes the cubes:
    // a settings change waits for it, and goes to the cube that stands there then.
    [Test]
    public void Settings_WaitForTheEditLock([Values] bool portal) {
        Vector3B cell = portal ? PortalCell : NoticeCell;
        Task change;
        lock (plot.EditLock) {
            change = Task.Run(() => {
                if (portal) {
                    Portal(cell, "gate");
                } else {
                    Notice(cell, "gate", 3);
                }
            });
            Assert.That(change.Wait(200), Is.False);
            AddCube(cell, portal ? ConfigurableCubeType.UGCPortal : ConfigurableCubeType.UGCNotice);
        }
        Assert.That(change.Wait(10_000), Is.True);

        Assert.That(portal ? PortalSettings.PortalName : NoticeSettings.Notice, Is.EqualTo("gate"));
    }

    private void AddRow(PlotCube cube) {
        using var context = new Ms2Context(test.Options);
        UgcMapCube row = cube!;
        row.UgcMapId = plot.Id;
        context.UgcMapCube.Add(row);
        context.SaveChanges();
    }

    private UgcMapCube Row(PlotCube cube) {
        using var context = new Ms2Context(test.Options);
        return context.UgcMapCube.Single(row => row.Id == cube.Id);
    }

    // The settings are in the cube's row with the change, not with the owner's leave: a home that ends before it (a
    // crash) keeps them. The row's other values stay.
    [Test]
    public void Settings_AreStoredWithTheChange() {
        plot.Id = 77;
        PlotCube portal = plot.Cubes[PortalCell], notice = plot.Cubes[NoticeCell];
        portal.Rotation = 90;
        AddRow(portal);
        AddRow(notice);

        Portal(PortalCell, "gate", 1, 1, "2000001");
        Notice(NoticeCell, "hello", 3);

        UgcMapCube portalRow = Row(portal), noticeRow = Row(notice);
        Assert.Multiple(() => {
            Assert.That(portalRow.Interact?.PortalSettings?.PortalName, Is.EqualTo("gate"));
            Assert.That(portalRow.Interact?.PortalSettings?.Method, Is.EqualTo((PortalActionType) 1));
            Assert.That(portalRow.Interact?.PortalSettings?.Destination, Is.EqualTo(CubePortalDestination.SelectedMap));
            Assert.That(portalRow.Interact?.PortalSettings?.DestinationTarget, Is.EqualTo("2000001"));
            Assert.That((portalRow.UgcMapId, portalRow.ItemId, portalRow.Rotation), Is.EqualTo((77L, portal.ItemId, 90f)));
            Assert.That(noticeRow.Interact?.NoticeSettings?.Notice, Is.EqualTo("hello"));
            Assert.That(noticeRow.Interact?.NoticeSettings?.Distance, Is.EqualTo(3));
        });
    }

    // A row that cannot be written keeps the change in the home: the next save of the plot writes it.
    [Test]
    public void Settings_NotStored_StayOnTheCube() {
        plot.Id = 77;
        AddRow(plot.Cubes[NoticeCell]);
        test.FailSave = _ => true;

        Notice(NoticeCell, "hello", 3);
        test.FailSave = null;

        Assert.That(NoticeSettings.Notice, Is.EqualTo("hello"));
        Assert.That(Row(plot.Cubes[NoticeCell]).Interact?.NoticeSettings?.Notice, Is.Empty);
    }

    // An outdoor plot stands on every channel of its map: a stored change is told to the others, as a replace of the cube
    // by itself. A change that is not in the row yet would tell them the old settings, and a home has no other channels.
    [Test]
    public void Settings_OfAnOutdoorPlot_AreToldToTheOtherChannels([Values] bool portal, [Values] bool stored) {
        plot.Id = 77;
        plot.MapId = 2000001;
        PlotCube cube = plot.Cubes[portal ? PortalCell : NoticeCell];
        AddRow(cube);
        test.FailSave = _ => !stored;

        Change(portal);
        test.FailSave = null;

        Assert.That(test.World.PlotUpdates, Has.Count.EqualTo(stored ? 1 : 0));
        if (stored) {
            FieldPlotRequest told = test.World.PlotUpdates.Single();
            Assert.Multiple(() => {
                Assert.That((told.MapId, told.PlotNumber), Is.EqualTo((2000001, plot.Number)));
                Assert.That(told.UpdateBlock.BlockUid, Is.EqualTo(cube.Id));
                Assert.That(told.UpdateBlock.Replace, Is.Not.Null);
            });
        }
    }

    [Test]
    public void Settings_OfAHome_AreNotTold([Values] bool portal) {
        plot.Id = 77;
        plot.MapId = Constant.DefaultHomeMapId;
        AddRow(plot.Cubes[portal ? PortalCell : NoticeCell]);

        Change(portal);

        Assert.That(test.World.PlotUpdates, Is.Empty);
    }

    private void Change(bool portal) {
        if (portal) {
            Portal(PortalCell, "gate");
        } else {
            Notice(NoticeCell, "gate", 3);
        }
    }

    // Runs action with a database that does not answer: nothing listens there, so already the read of a row throws.
    private void WithoutDatabase(Action action) {
        FieldInfo options = typeof(GameStorage).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object there = options.GetValue(test.Storage)!;
        options.SetValue(test.Storage, new DbContextOptionsBuilder()
            .UseMySql("Server=127.0.0.1;Port=1;User ID=nobody;Database=nothing;Connection Timeout=2", new MySqlServerVersion(new Version(8, 0, 33))).Options);
        try {
            action();
        } finally {
            options.SetValue(test.Storage, there);
        }
    }

    // No database at that moment is as a write that fails: the cube keeps the notice, and the field is told.
    [Test]
    public void Settings_WithoutDatabase_StayOnTheCube() {
        plot.Id = 77;
        AddRow(plot.Cubes[NoticeCell]);

        WithoutDatabase(() => Notice(NoticeCell, "hello", 3));

        Assert.Multiple(() => {
            Assert.That(NoticeSettings.Notice, Is.EqualTo("hello"));
            Assert.That(SentHex(), Does.Contain(Convert.ToHexString(HomeActionPacket.SendCubeNoticeSettings(plot.Cubes[NoticeCell], editing: false).ToArray())));
            Assert.That(Row(plot.Cubes[NoticeCell]).Interact?.NoticeSettings?.Notice, Is.Empty);
        });
    }

    // A rotation that cannot be stored is undone, also when the database does not answer.
    [Test]
    public void Rotation_WithoutDatabase_IsUndone() {
        plot.Id = 77;
        PlotCube cube = plot.Cubes[NoticeCell];
        AddRow(cube);
        float before = cube.Rotation;
        bool turned = true;

        WithoutDatabase(() => turned = session.Housing.TryRotateCube(plot, NoticeCell, clockwise: true, out _));

        Assert.Multiple(() => {
            Assert.That(turned, Is.False);
            Assert.That(cube.Rotation, Is.EqualTo(before));
        });
    }

    [TestCase("taken", 0, 0, TestName = "Portal_NameOfAnotherPortal_Refused")]
    [TestCase("a-name-that-is-far-too-long-for-the-dialog-a-name-that-is-far-too-long-for-the-dialog", 0, 0, TestName = "Portal_NameTooLong_Refused")]
    [TestCase("gate", 2, 0, TestName = "Portal_MethodOutOfRange_Refused")]
    [TestCase("gate", 0, 3, TestName = "Portal_DestinationOutOfRange_Refused")]
    public void Portal_Refused_KeepsTheSettings(string name, byte method, byte destination) {
        Portal(PortalCell, name, method, destination);

        Assert.That(PortalSettings.PortalName, Is.Not.EqualTo(name));
    }

    [Test]
    public void Portal_CubeWithoutPortalSettings_Ignored() {
        Portal(NoticeCell, "gate");
        Portal(PlainCell, "gate");
        Portal(new Vector3B(9, 9, 9), "gate");

        Assert.That(NoticeSettings.Notice, Is.Empty);
    }

    [Test]
    public void Portal_OtherPlayersPlot_Ignored() {
        plot.OwnerId = session.AccountId + 1;

        Portal(PortalCell, "gate");

        Assert.That(PortalSettings.PortalName, Is.Not.EqualTo("gate"));
    }

    [Test]
    public void Notice_Saved_BroadcastToTheField() {
        Notice(NoticeCell, "hello", 3);

        Assert.Multiple(() => {
            Assert.That(NoticeSettings.Notice, Is.EqualTo("hello"));
            Assert.That(NoticeSettings.Distance, Is.EqualTo(3));
            Assert.That(test.TakeSent().Select(p => Convert.ToHexString(p.ToArray())),
                Does.Contain(Convert.ToHexString(HomeActionPacket.SendCubeNoticeSettings(plot.Cubes[NoticeCell], editing: false).ToArray())));
        });
    }

    [Test]
    public void Notice_TooLong_Refused() {
        Notice(NoticeCell, new string('x', 1025), 1);

        Assert.That(NoticeSettings.Notice, Is.Empty);
    }

    [Test]
    public void Notice_CubeWithoutNoticeSettings_Ignored() {
        Notice(PortalCell, "hello", 1);
        Notice(new Vector3B(9, 9, 9), "hello", 1);

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Request_PortalCube_AnswersWithTheOtherNames() {
        Request(PortalCell);

        // The list holds every other portal cube's name: the plain cubes carry the portal item id here too, so theirs is empty.
        List<string> others = plot.Cubes.Values.Where(x => x.Id != plot.Cubes[PortalCell].Id)
            .Select(x => x.Interact!.PortalSettings?.PortalName ?? string.Empty).ToList();
        byte[] expected = HomeActionPacket.SendCubePortalSettings(plot.Cubes[PortalCell], others).ToArray();
        Assert.That(test.TakeSent().Select(p => Convert.ToHexString(p.ToArray())), Does.Contain(Convert.ToHexString(expected)));
    }

    [Test]
    public void Request_NoticeCube_AnswersEditing() {
        Request(NoticeCell);

        Assert.That(test.TakeSent().Select(p => Convert.ToHexString(p.ToArray())),
            Does.Contain(Convert.ToHexString(HomeActionPacket.SendCubeNoticeSettings(plot.Cubes[NoticeCell], editing: true).ToArray())));
    }

    [Test]
    public void Request_PlainCube_Silent() {
        Request(PlainCell);
        Request(new Vector3B(9, 9, 9));

        Assert.That(test.TakeSent(), Is.Empty);
    }

    // ---- survey (command 5): the owner's started survey; a visitor's answer is kept once and ends it at the last one.

    private const long SurveyId = 77;

    private HomeSurvey StartSurvey(params string[] voters) {
        var survey = new HomeSurvey(SurveyId, "best?", publicQuestion: true);
        survey.Options["a"] = [];
        survey.Options["b"] = [];
        survey.AvailableCharacters = voters.ToList();
        survey.Started = true;
        survey.MaxAnswers = voters.Length;
        ((HomeFieldManager) session.Field!).SetHomeSurvey(survey);
        test.TakeSent();
        return survey;
    }

    private void Answer(long surveyId, byte index) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteByte(0);
            writer.WriteLong(session.CharacterId);
            writer.WriteLong(surveyId);
            writer.WriteByte(index);
        }));
    }

    private List<string> SentHex() => test.TakeSent().Select(p => Convert.ToHexString(p.ToArray())).ToList();

    [Test]
    public void Survey_Answer_KeptAndAnswered() {
        HomeSurvey survey = StartSurvey(session.PlayerName, "someone");

        Answer(SurveyId, 1);

        Assert.Multiple(() => {
            Assert.That(survey.Options["b"], Is.EqualTo(new[] { session.PlayerName }));
            Assert.That(survey.AvailableCharacters, Is.EqualTo(new[] { "someone" }));
            Assert.That(survey.Answers, Is.EqualTo(1));
            Assert.That(survey.Ended, Is.False);
            Assert.That(SentHex(), Is.EqualTo(new[] { Convert.ToHexString(HomeActionPacket.SurveyAnswer(session.PlayerName).ToArray()) }));
        });
    }

    [Test]
    public void Survey_LastAnswer_EndsTheSurveyWithTheResult() {
        HomeSurvey survey = StartSurvey(session.PlayerName);

        Answer(SurveyId, 0);

        // The end packet is built from the survey as it stood before End() emptied the question.
        Assert.Multiple(() => {
            Assert.That(survey.Ended, Is.True);
            Assert.That(survey.Started, Is.False);
            Assert.That(SentHex(), Has.Count.EqualTo(2));
        });
    }

    [TestCase(78L, (byte) 0, TestName = "Survey_OtherSurveyId_Ignored")]
    [TestCase(SurveyId, (byte) 5, TestName = "Survey_OptionOutOfRange_Ignored")]
    public void Survey_Refused_KeepsTheSurvey(long surveyId, byte index) {
        HomeSurvey survey = StartSurvey(session.PlayerName);

        Answer(surveyId, index);

        Assert.Multiple(() => {
            Assert.That(survey.Answers, Is.EqualTo(0));
            Assert.That(survey.AvailableCharacters, Is.EqualTo(new[] { session.PlayerName }));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void Survey_NotInvited_Ignored() {
        HomeSurvey survey = StartSurvey("someone");

        Answer(SurveyId, 0);

        Assert.That(survey.Options["a"], Is.Empty);
    }

    [Test]
    public void Survey_SecondAnswer_Ignored() {
        HomeSurvey survey = StartSurvey(session.PlayerName, "someone");
        Answer(SurveyId, 0);
        test.TakeSent();

        Answer(SurveyId, 0);

        Assert.Multiple(() => {
            Assert.That(survey.Answers, Is.EqualTo(1));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void Survey_NotStarted_Ignored() {
        HomeSurvey survey = StartSurvey(session.PlayerName);
        survey.Started = false;

        Answer(SurveyId, 0);

        Assert.That(survey.Answers, Is.EqualTo(0));
    }

    // ---- ball (command 7): the owner's moves go to the others; a hit goes to the ball's owner.

    private const int BallId = 4242;
    private static readonly Vector3 Coord = new(10, 20, 30);
    private static readonly Vector3 Velocity = new(1, 2, 3);
    private static readonly Vector3 Angular = new(4, 5, 6);

    private FieldGuideObject GiveBall() {
        var ball = new FieldGuideObject(session.Field!, BallId, new BallGuideObject(1f)) { CharacterId = session.CharacterId };
        session.GuideObject = ball;
        session.Field!.Players[session.Player.ObjectId] = session.Player;
        test.TakeSent();
        return ball;
    }

    private void BallPacket(byte mode, int objectId, Vector3 a, Vector3 b, Vector3? c = null) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(7);
            writer.WriteByte(mode);
            writer.WriteInt(objectId);
            writer.Write<Vector3>(a);
            writer.Write<Vector3>(b);
            if (c.HasValue) {
                writer.Write<Vector3>(c.Value);
            }
        }));
    }

    [Test]
    public void Ball_Move_UpdatesThePosition() {
        FieldGuideObject ball = GiveBall();

        BallPacket(2, BallId, Coord, Velocity, Angular);

        Assert.That(ball.Position, Is.EqualTo(Coord));
    }

    [TestCase(9999, TestName = "Ball_Move_OtherObjectId_Ignored")]
    public void Ball_Move_NotTheOwnersBall_Ignored(int objectId) {
        FieldGuideObject ball = GiveBall();
        Vector3 before = ball.Position;

        BallPacket(2, objectId, Coord, Velocity, Angular);

        Assert.That(ball.Position, Is.EqualTo(before));
    }

    [Test]
    public void Ball_Move_WithoutABall_Ignored() {
        BallPacket(2, BallId, Coord, Velocity, Angular);

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Ball_Hit_GoesToTheBallsOwner() {
        FieldGuideObject ball = GiveBall();

        var direction = new Vector3(0.6f, -0.8f, 0);
        var force = new Vector3(900, -1200, 1125);

        BallPacket(3, BallId, force, direction);

        Assert.That(SentHex(), Does.Contain(Convert.ToHexString(HomeActionPacket.HitBall(ball, force, direction).ToArray())));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void Ball_Move_NonFinite_Dropped(int which) {
        FieldGuideObject ball = GiveBall();
        Vector3 before = ball.Position;
        var bad = new Vector3(0, float.NaN, 0);

        BallPacket(2, BallId, which == 0 ? bad : Coord, which == 1 ? bad : Velocity, which == 2 ? bad : Angular);

        Assert.That(ball.Position, Is.EqualTo(before));
    }

    [Test]
    public void Ball_Hit_NonFiniteForce_Dropped() {
        GiveBall();

        BallPacket(3, BallId, new Vector3(float.NaN, 0, 0), Angular);

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Ball_Move_OutOfTheHome_Dropped() {
        FieldGuideObject ball = GiveBall();
        Vector3 before = ball.Position;

        BallPacket(2, BallId, new Vector3(1e6f, 0, 0), Velocity, Angular);

        Assert.That(ball.Position, Is.EqualTo(before));
    }

    [Test]
    public void Ball_Hit_StrongerThanAKick_Dropped() {
        GiveBall();

        BallPacket(3, BallId, new Vector3(1e6f, 0, 0), new Vector3(1, 0, 0));

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Ball_Hit_UnknownBall_Dropped() {
        GiveBall();

        BallPacket(3, 9999, Velocity, Angular);

        Assert.That(test.TakeSent(), Is.Empty);
    }

    // ---- visitor menu (commands 1, 2, 3): the owner's entries on a visitor, with UGCMapFun on.

    private TestGameSession visitorTest = null!;
    private GameSession visitor => visitorTest.Session;

    private void AddVisitor() {
        visitorTest = new TestGameSession(test.Options);
        visitorTest.Start();
        visitor.Player.Value.Character.MapId = Constant.DefaultHomeMapId;
        visitor.Field = session.Field;
        session.Field!.Players[session.Player.ObjectId] = session.Player;
        session.Field.Players[visitor.Player.ObjectId + 1000] = visitor.Player;
        test.TakeSent();
        visitorTest.TakeSent();
    }

    private void Visitor(byte command, string name) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteUnicodeString(name);
        }));
    }

    private void Die(GameSession target) {
        typeof(Maple2.Server.Game.Manager.ConfigManager).GetField("session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(target.Config, target);
        typeof(FieldPlayer).GetProperty("IsDead")!.GetSetMethod(true)!.Invoke(target.Player, [true]);
    }

    [Test]
    public void Visitor_FeatureOff_Ignored() {
        test.SetFeaturesOff("UGCMapFun");
        AddVisitor();
        Die(visitor);

        Visitor(3, visitor.PlayerName);

        Assert.That(visitor.Player.IsDead, Is.True);
    }

    [Test]
    public void Visitor_ReviveOnTheLiving_Ignored() {
        AddVisitor();

        Visitor(3, visitor.PlayerName);

        Assert.That(visitorTest.TakeSent(), Is.Empty);
    }

    [Test]
    public void Visitor_OnTheOwnName_Ignored() {
        AddVisitor();
        Die(session);

        Visitor(3, session.PlayerName);

        Assert.That(session.Player.IsDead, Is.True);
    }

    [Test]
    public void Visitor_UnknownName_Ignored() {
        AddVisitor();

        Visitor(1, "nobody");

        Assert.That(visitor.Player.IsDead, Is.False);
    }
}
