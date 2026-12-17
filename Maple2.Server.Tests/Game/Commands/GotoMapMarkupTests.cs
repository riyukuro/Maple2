using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.Commands;

// GitHub issue #204: "/goto map <query>" built a "<b>N results for 'query':</b>" header and wrote it to
// GameConsole.Out, which runs WebUtility.HtmlEncode on every line before NoticePacket.Message(..., true).
// On the client (CSceneStateGame::OnNotice -> UIMessengerBrowser::FUN_141a247c0 -> Scaleform StyledText::ParseHtml,
// sfr_render_05i.cpp:155,526,791), "&lt;b&gt;" decodes to literal "<b>" text instead of bold. Sending the
// formatted list directly via NoticePacket.Message(..., htmlEncoded: true) keeps the header and map ids bold
// while HTML-encoding query and map names.
public class GotoMapMarkupTests {
    private static MapMetadataStorage StorageWith(params (int Id, string Name)[] maps) {
        var ctx = new MetadataContext(new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true);
        var drop = new MapMetadataDrop(0, 0, []);
        var cashCall = new MapMetadataCashCall(false, false, false, false, false);
        foreach (var (id, name) in maps) {
            ctx.MapMetadata.Add(TestGameSession.Map(id) with { Name = name, Limit = limit, Drop = drop, CashCall = cashCall });
        }
        ctx.SaveChanges();
        return new MapMetadataStorage(ctx);
    }

    private static string ReadSingleNoticeMessage(TestGameSession test) {
        List<byte[]> notices = test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Notice).ToList();
        Assert.That(notices, Has.Count.EqualTo(1));
        var reader = new ByteReader(notices[0]);
        reader.Skip(2); // opcode
        byte command = reader.ReadByte();
        short flags = reader.ReadShort();
        bool formatted = reader.ReadBool();
        int kind = reader.ReadInt();
        string text = reader.ReadUnicodeString();
        Assert.Multiple(() => {
            Assert.That(command, Is.EqualTo(4));
            Assert.That(flags, Is.EqualTo((short) NoticePacket.Flags.Message));
            Assert.That(formatted, Is.False);
            Assert.That(kind, Is.EqualTo(0));
        });
        return text;
    }

    [Test]
    public void GotoMap_MultipleResults_SendsBoldHeaderNotHtmlEncodedTags() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.TakeSent();
        MapMetadataStorage maps = StorageWith((2000001, "Tria"), (2000025, "Tria Palace"));

        var cmd = new GotoCommand(session, maps);
        int exit = cmd.Invoke(["map", "tria"], new GameConsole(session));

        Assert.That(exit, Is.EqualTo(0));
        string text = ReadSingleNoticeMessage(test);
        Assert.Multiple(() => {
            Assert.That(text, Does.StartWith("<b>2 results for 'tria':</b>"));
            Assert.That(text, Does.Not.Contain("&lt;b&gt;"));
            Assert.That(text, Does.Contain("<b>2000001:</b> Tria"));
            Assert.That(text, Does.Contain("<b>2000025:</b> Tria Palace"));
        });
    }

    [Test]
    public void GotoMap_HtmlCharactersInQueryAndMapName_AreEncoded() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.TakeSent();
        MapMetadataStorage maps = StorageWith((1001, "Area <b>One</b>"), (1002, "Area <b>Two</b>"));

        var cmd = new GotoCommand(session, maps);
        int exit = cmd.Invoke(["map", "<b>"], new GameConsole(session));

        Assert.That(exit, Is.EqualTo(0));
        string text = ReadSingleNoticeMessage(test);
        Assert.Multiple(() => {
            Assert.That(text, Does.StartWith("<b>2 results for '&lt;b&gt;':</b>"));
            Assert.That(text, Does.Contain("<b>1001:</b> Area &lt;b&gt;One&lt;/b&gt;"));
            Assert.That(text, Does.Contain("<b>1002:</b> Area &lt;b&gt;Two&lt;/b&gt;"));
        });
    }

    [Test]
    public void FindMap_MultipleResults_KeepsBoldHeaderAndEncodesQueryAndNames() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.TakeSent();
        MapMetadataStorage maps = StorageWith((1001, "Area <i>One</i>"), (1002, "Area <i>Two</i>"));

        var cmd = new FindCommand(session, null!, null!, maps, null!, null!, null!);
        int exit = cmd.Invoke(["map", "<i>"], new GameConsole(session));

        Assert.That(exit, Is.EqualTo(0));
        string text = ReadSingleNoticeMessage(test);
        Assert.Multiple(() => {
            Assert.That(text, Does.StartWith("<b>2 results for '&lt;i&gt;' (1/1):</b>"));
            Assert.That(text, Does.Contain("1001: Area &lt;i&gt;One&lt;/i&gt;"));
            Assert.That(text, Does.Contain("1002: Area &lt;i&gt;Two&lt;/i&gt;"));
        });
    }
}
