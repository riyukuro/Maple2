using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Metadata;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The client hides an npc whose quest mask fails and sends no talk to it (QuestMaskRules.Visible), and it has no notice
// for a talk it never sent. A talk that reaches the server for such an npc gets no answer and is logged at Info with the
// mask's ranges and the player's state of each quest, so a hidden npc shows in a run's log apart from a talk never made.
// The npc and quest ids are made up.
public class NpcTalkMaskLogTests {
    private const int Npc = 11900006, StartQuest = 10900010, ObjectId = 71;

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add($"{logEvent.Level}: {logEvent.RenderMessage()}");
    }

    private static (List<string> Lines, GameSession Session) Talk(bool maskHides) {
        // Visible inside the range that starts at StartQuest's state 1; a player with no such quest is before it.
        var mask = new QuestMaskNpcTable.Mask(true, [new QuestMaskNpcTable.Range(StartQuest, 1, 0, 0)]);
        (TestGameSession test, GameSession session, _) = NpcTalkQuestKindTests.Start(Npc, 3, mask: mask);
        if (!maskHides) {
            NpcTalkQuestKindTests.Offer(test, session, TestGameSession.QuestData(StartQuest), Maple2.Model.Enum.QuestState.Started);
        }
        var lines = new List<string>();
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        ILogger logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Lines(lines)).CreateLogger();
        typeof(PacketHandler<GameSession>).GetField("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(handler, logger);
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteInt(ObjectId);
        }));
        return (lines, session);
    }

    [Test]
    public void ATalkToAnNpcTheMaskHides_IsLoggedAtInfoWithTheMask() {
        (List<string> lines, GameSession session) = Talk(maskHides: true);
        string line = lines.Single(l => l.Contains("quest mask hides it"));
        Assert.Multiple(() => {
            Assert.That(line, Does.StartWith("Information: "));
            Assert.That(line, Does.Contain(Npc.ToString()));
            Assert.That(line, Does.Contain($"start {StartQuest} (none) mode 1"));
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    [Test]
    public void ATalkToAnNpcTheMaskShows_IsNotLoggedAsHidden() {
        (List<string> lines, _) = Talk(maskHides: false);
        Assert.That(lines.Any(l => l.Contains("quest mask hides it")), Is.False);
    }
}
