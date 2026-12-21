using System;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using ParserPopupType = Maple2.File.Parser.Enum.NodePopupType;

namespace Maple2.Server.Tests.Ingest;

// The AI xml's sidePopup type is talk (1) or cutin (2) (KR AI_Conder_FR_Lv1.xml type 1 with a voice and script text,
// AI_Schatten_FR_Lv2.xml type 2 with a Cutin_ illustration). The metadata keeps the client's side popup kind byte
// (CSceneStateGame::OnNpcNotice mode 3: 0 talk, 1 movie, 2 cutin, 3 talkbottom), so the xml number is mapped by name.
public class AiSidePopupKindTests {
    [Test]
    public void TheClientsKindBytes() {
        Assert.Multiple(() => {
            Assert.That((byte) NodePopupType.Talk, Is.EqualTo(0));
            Assert.That((byte) NodePopupType.Movie, Is.EqualTo(1));
            Assert.That((byte) NodePopupType.CutIn, Is.EqualTo(2));
            Assert.That((byte) NodePopupType.TalkBottom, Is.EqualTo(3));
        });
    }

    // Every type the xml parser knows, by name.
    [TestCase(ParserPopupType.talk, NodePopupType.Talk)]
    [TestCase(ParserPopupType.cutin, NodePopupType.CutIn)]
    public void AnXmlTypeMapsByName(ParserPopupType xml, NodePopupType kind) {
        Assert.That(AiMapper.PopupKind(xml), Is.EqualTo(kind));
    }

    [Test]
    public void EveryXmlTypeIsCovered() {
        foreach (ParserPopupType xml in Enum.GetValues<ParserPopupType>()) {
            string kind = AiMapper.PopupKind(xml).ToString();
            Assert.That(string.Equals(kind, xml.ToString(), StringComparison.OrdinalIgnoreCase), Is.True, $"{xml} -> {kind}");
        }
    }
}
