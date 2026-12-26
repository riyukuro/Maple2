using System.Collections.Generic;
using Maple2.Model.Enum;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model.Widget;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The Trigger packet's widget update (command 9) for the guide widget, a type the server has no handler for, and
// the cube script commands that read their arguments and do nothing.
public class TriggerHandlerWidgetTests {
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        typeof(FieldManager).GetField(nameof(FieldManager.Widgets))!.SetValue(test.Session.Field, new Dictionary<string, Widget>());
        test.TakeSent();
    }

    private void Send(params byte[] bytes) =>
        new TriggerHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteTriggerMode(bytes[0]);
            foreach (byte b in bytes[1..]) {
                writer.WriteByte(b);
            }
        }));

    private void SendWidget(byte type, int arg) =>
        new TriggerHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteTriggerMode(9);
            writer.WriteByte(type);
            writer.WriteInt(arg);
        }));

    [Test]
    public void TheGuideWidget_TakesTheTriggerEventFlag() {
        var guide = new Widget(test.Session.Field!);
        test.Session.Field!.Widgets["Guide"] = guide;

        SendWidget((byte) WidgetType.Guide, 1);

        Assert.That(guide.Conditions["IsTriggerEvent"], Is.EqualTo(1));
    }

    [Test]
    public void TheGuideWithoutAWidget_ChangesNothing() {
        SendWidget((byte) WidgetType.Guide, 1);

        Assert.That(test.Session.Field!.Widgets, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    private SceneMovieWidget Movie() {
        var movie = new SceneMovieWidget(test.Session.Field!);
        test.Session.Field!.Widgets["SceneMovie"] = movie;
        return movie;
    }

    // The client sends the id its movie was started with, once for each start.
    [Test]
    public void AStartedMovie_TakesOneAnswer() {
        SceneMovieWidget movie = Movie();
        test.Session.Field!.MovieStarts.Start(2);

        SendWidget((byte) WidgetType.SceneMovie, 2);
        Assert.That(movie.Check("IsStop", "2"), Is.True);
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1), "the answer that closes the movie");

        movie.Action("Clear", 0, "");
        SendWidget((byte) WidgetType.SceneMovie, 2);
        Assert.That(movie.Conditions, Is.Empty, "a second answer to one start does not count");
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1), "and is answered all the same");

        test.Session.Field.MovieStarts.Start(2);
        SendWidget((byte) WidgetType.SceneMovie, 2);
        Assert.That(movie.Check("IsStop", "2"), Is.True, "started again");
    }

    // The field starts the movie again while the answer to the first start is on its way: both answers count.
    [Test]
    public void AMovieStartedAgainBeforeTheAnswer_TakesBothAnswers() {
        SceneMovieWidget movie = Movie();
        test.Session.Field!.MovieStarts.Start(2);
        test.Session.Field.MovieStarts.Start(2);

        SendWidget((byte) WidgetType.SceneMovie, 2);
        movie.Action("Clear", 0, "");
        SendWidget((byte) WidgetType.SceneMovie, 2);
        Assert.That(movie.Check("IsStop", "2"), Is.True, "the answer to the second start");

        movie.Action("Clear", 0, "");
        SendWidget((byte) WidgetType.SceneMovie, 2);
        Assert.That(movie.Conditions, Is.Empty, "a third answer to two starts does not count");
    }

    [Test]
    public void AMovieNotStarted_DoesNotCount_ButIsAnswered() {
        SceneMovieWidget movie = Movie();
        test.Session.Field!.MovieStarts.Start(1);

        SendWidget((byte) WidgetType.SceneMovie, 2);

        Assert.That(movie.Conditions, Is.Empty);
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
    }

    // Several maps create the widget anew after a movie was started.
    [Test]
    public void AWidgetMadeAfterTheStart_TakesTheAnswer() {
        Movie();
        test.Session.Field!.MovieStarts.Start(1);
        SceneMovieWidget movie = Movie();

        SendWidget((byte) WidgetType.SceneMovie, 1);

        Assert.That(movie.Check("IsStop", "1"), Is.True);
    }

    [Test]
    public void AMovieNotStarted_CountsUnderLogOnly() {
        SceneMovieWidget movie = Movie();
        ProgressCheckMode mode = ProgressCheckSetting.Mode;
        ProgressCheckSetting.Mode = ProgressCheckMode.LogOnly;
        try {
            SendWidget((byte) WidgetType.SceneMovie, 1);
        } finally {
            ProgressCheckSetting.Mode = mode;
        }

        Assert.That(movie.Check("IsStop", "1"), Is.True);
    }

    [Test]
    public void AnUnhandledWidgetType_IsDropped() {
        Assert.DoesNotThrow(() => SendWidget(99, 5));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void TheCubeScriptCommands_DoNothing() {
        // Load (11), save (13) and discard (22) read a cube id (and the save an xml string) and send nothing.
        Assert.DoesNotThrow(() => Send(11, 1, 0, 0, 0));
        Assert.DoesNotThrow(() => Send(22, 1, 0, 0, 0));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The trigger editor's save (13) as UITriggerEditorDialog writes it: the cube id, then the script as an A-string
    // (under 10000 characters). It is read whole and answered with nothing; the server keeps no cube scripts.
    [Test]
    public void TheCubeScriptSave_IsReadWhole() {
        var packet = TestGameSession.Packet(writer => {
            writer.WriteTriggerMode(13);
            writer.WriteInt(1048577);
            writer.WriteString("<ms2><state name=\"a\" /></ms2>");
        });

        Assert.DoesNotThrow(() => new TriggerHandler().Handle(test.Session, packet));
        Assert.That(packet.Available, Is.EqualTo(0));
        Assert.That(test.TakeSent(), Is.Empty);
    }
}
