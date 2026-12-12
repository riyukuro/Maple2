using System;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Packets;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game.Packets;

// LoadUgcMap's house info against CSceneStateGame::OnLoadUgcMap (client/ms2/scenestategame.cpp:2172-2250): after the
// two architect scores the client stores the third int as the plot number (f1b4) and the fourth as the plot's map
// (f1b8). Retail GMS2 sends e.g. plot 10 then map 2000064.
public class LoadUgcMapHomeTests {
    [Test]
    public void PlotNumberComesBeforeThePlotMap() {
        var home = new Home {
            AccountId = 7,
            Indoor = new PlotInfo(null!) { Name = "in" },
            Outdoor = new PlotInfo(null!) { Name = "out", Number = 10, MapId = 2000064 },
            CurrentArchitectScore = 3,
            ArchitectScore = 4,
        };
        ByteWriter packet = LoadUgcMapPacket.LoadHome(5, home, 8);
        var reader = new ByteReader(packet.Buffer, 2);
        Assert.That(reader.ReadInt(), Is.EqualTo(5));
        Assert.That(reader.ReadInt(), Is.EqualTo(0));
        Assert.That(reader.ReadBool(), Is.True);
        Assert.That(reader.ReadLong(), Is.EqualTo(7));
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("in"));
        reader.ReadUnicodeString();
        reader.ReadByte();
        Assert.That(reader.ReadInt(), Is.EqualTo(3));
        Assert.That(reader.ReadInt(), Is.EqualTo(4));
        Assert.That(reader.ReadInt(), Is.EqualTo(10), "third int: the plot number");
        Assert.That(reader.ReadInt(), Is.EqualTo(2000064), "fourth int: the plot's map");
    }
}
