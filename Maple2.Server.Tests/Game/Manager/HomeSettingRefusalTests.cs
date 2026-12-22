using System;
using System.Linq;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// A home message that is too long or a passcode that is neither "private" nor six characters is refused with
// s_ugcmap_center and changes nothing; a refused database write answers s_ugcmap_db and keeps the old value, so the
// next save of the session does not store the refused one.
public class HomeSettingRefusalTests {
    private TestGameSession test = null!;

    private GameSession Start() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.TakeSent();
        return session;
    }

    private UgcMapError Refusal() {
        byte[][] sent = test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.ResponseCube).ToArray();
        Assert.That(sent, Has.Length.EqualTo(1));
        return (UgcMapError) sent[0][3];
    }

    [Test]
    public void Message_TooLong_IsRefused() {
        GameSession session = Start();
        string before = session.Player.Value.Home.Message;

        session.Housing.SetHomeMessage(new string('a', 101));

        Assert.That(Refusal(), Is.EqualTo(UgcMapError.s_ugcmap_center));
        Assert.That(session.Player.Value.Home.Message, Is.EqualTo(before));
    }

    [TestCase("abc")]
    [TestCase("1234567")]
    [TestCase("priv")]
    public void Passcode_OfAnotherShape_IsRefused(string passcode) {
        GameSession session = Start();
        string before = session.Player.Value.Home.Passcode;

        session.Housing.SetPasscode(passcode);

        Assert.That(Refusal(), Is.EqualTo(UgcMapError.s_ugcmap_center));
        Assert.That(session.Player.Value.Home.Passcode, Is.EqualTo(before));
    }

    [Test]
    public void Message_WhenTheWriteFails_AnswersADatabaseError() {
        GameSession session = Start();
        session.Housing.SetHomeMessage("before");
        test.TakeSent();
        test.FailSave = _ => true;

        session.Housing.SetHomeMessage("hello");

        Assert.That(Refusal(), Is.EqualTo(UgcMapError.s_ugcmap_db));
        Assert.That(session.Player.Value.Home.Message, Is.EqualTo("before"));
    }

    [Test]
    public void Passcode_WhenTheWriteFails_AnswersADatabaseError() {
        GameSession session = Start();
        string? before = session.Player.Value.Home.Passcode;
        test.FailSave = _ => true;

        session.Housing.SetPasscode("123456");

        Assert.That(Refusal(), Is.EqualTo(UgcMapError.s_ugcmap_db));
        Assert.That(session.Player.Value.Home.Passcode, Is.EqualTo(before));
    }

    // An unnamed home too: it kept the refused name, so it was no longer offered a first setup.
    [Test]
    public void Name_WhenTheWriteFails_KeepsTheOldOne([Values] bool withPlot, [Values("before", "")] string before) {
        GameSession session = Start();
        test.EnterHome();
        Home home = session.Player.Value.Home;
        home.Indoor.ClearName();
        home.Indoor.Name = before;
        home.Outdoor = withPlot ? new PlotInfo(home.Indoor.Metadata) { Id = 77, Name = before } : null;
        test.TakeSent();
        test.FailSave = _ => true;

        session.Housing.SetName("after");

        Assert.That(Refusal(), Is.EqualTo(UgcMapError.s_ugcmap_db));
        Assert.That((home.Indoor.Name, home.Name), Is.EqualTo((before, before)));
        Assert.That(home.Outdoor?.Name ?? before, Is.EqualTo(before));
    }
}
