using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The balance tables for the client (the extension BalanceTables): what the set holds, that the same tables name the same
// set, and who gets it.
[NonParallelizable]
public class BalanceTablesTests {
    internal static BalanceRows Small(ConstantsTable? constants = null, long expOfLevelOne = 300) => new(
        constants ?? new ConstantsTable(TradeMaxMeso: 5000),
        new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long> { [2] = 700, [1] = expOfLevelOne }),
        new PetExpTable(new Dictionary<int, long[]> { [1] = [10, 20, 30, 40, 50, 60] }),
        new PetEvolutionTable(new Dictionary<int, PetEvolutionTable.Entry> { [50] = new(50, [1, 2, 3, 4]) }),
        new GemstoneUpgradeTable(new Dictionary<int, GemstoneUpgradeTable.Entry> {
            [40000001] = new(1, 40000002, [new GemstoneUpgradeTable.Ingredient(ItemTag.None, 7, 40100001)]),
        }),
        new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [41000001] = new(1, 1, 41000002, 3, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 25)], 90000),
        }),
        new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [10] = new(10, default, false, 4, 1200, [], 15, 0, 6, 8, 9, [new ItemComponent(1, 1, 11, ItemTag.None), new ItemComponent(2, 1, 12, ItemTag.None)],
                [], [new ItemComponent(3, 1, 13, ItemTag.None)]),
        }),
        new AutoActionTable(new Dictionary<string, IReadOnlyDictionary<int, AutoActionMetaData>> {
            ["fishing"] = new Dictionary<int, AutoActionMetaData> { [1] = new("fishing", 1, 60, 45, 100000) },
        }),
        new PremiumClubTable(new Dictionary<int, PremiumClubTable.Buff>(), new Dictionary<int, PremiumClubTable.Item>(),
            new Dictionary<int, PremiumClubTable.Package> {
                [1] = new(false, 0, 0, 720, 990, 890, true, null, default, []),
                [2] = new(true, 0, 0, 24, 100, 90, false, 5, default, []),
                [3] = new(false, 0, 0, 24, 100, 90, false, 5, default, []),
            }),
        new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [23000001] = Room() }),
        new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>> {
                [10000] = new Dictionary<short, GuildTable.Buff> { [2] = new(10000, 2, 3, 500, 6000, 30, 60) },
            },
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>> {
                [1] = new Dictionary<int, GuildTable.House> { [4] = new(2000000, 5, 70000, 8000, []) },
            },
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>> {
                [GuildNpcType.Gemstone] = new Dictionary<short, GuildTable.Npc> { [1] = new(GuildNpcType.Gemstone, 1, 2, 3, 40000) },
            },
            new Dictionary<short, GuildTable.Property> {
                [1] = new(1, 100, 60, 5000000, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            }));

    private static DungeonRoomMetadata Room() => new(23000001, 1, default, default, default, 4, 600000, 0, [],
        new DungeonRoomRewardMetadata(false, 3, 2, 1000, 1.5f, 2000, [], [], 0, 0, 0),
        new DungeonRoomLimitMetadata(1, 4, 800, 50, 0, false, [], [], [], false, false, false, false, false, 5),
        0, 0, 0, false, 0, 0, false, [], [], false, default, false);

    private sealed record Set(byte Version, Dictionary<string, string> Texts, Dictionary<byte, Dictionary<long, long[]>> Sections);

    private static byte[] Inflate(byte[] deflated) {
        using var output = new MemoryStream();
        using (var inflate = new DeflateStream(new MemoryStream(deflated), CompressionMode.Decompress)) {
            inflate.CopyTo(output);
        }
        return output.ToArray();
    }

    private static Set Read(BalanceTables tables) {
        byte[] raw = Inflate(tables.Deflated);
        int at = 0;
        ulong Varint() {
            ulong value = 0;
            for (int shift = 0; ; shift += 7) {
                byte next = raw[at++];
                value |= (ulong) (next & 0x7F) << shift;
                if (next < 0x80) {
                    return value;
                }
            }
        }
        long Number() {
            ulong value = Varint();
            return (long) (value >> 1) ^ -(long) (value & 1);
        }
        string Text() {
            int size = (int) Varint();
            at += size;
            return Encoding.UTF8.GetString(raw, at - size, size);
        }

        byte version = raw[at++];
        var texts = new Dictionary<string, string>();
        for (ulong n = Varint(); n > 0; n--) {
            string key = Text();
            texts.Add(key, Text());
        }
        var sections = new Dictionary<byte, Dictionary<long, long[]>>();
        for (ulong n = Varint(); n > 0; n--) {
            byte id = raw[at++];
            var rows = new Dictionary<long, long[]>();
            for (ulong row = Varint(); row > 0; row--) {
                long key = Number();
                var fields = new long[Varint()];
                for (int i = 0; i < fields.Length; i++) {
                    fields[i] = Number();
                }
                rows.Add(key, fields);
            }
            sections.Add(id, rows);
        }
        Assert.That(at, Is.EqualTo(raw.Length));
        return new Set(version, texts, sections);
    }

    [Test]
    public void TheSetHoldsTheServersNumbers() {
        BalanceTables tables = BalanceTables.Of(Small());
        Set set = Read(tables);

        void Row(BalanceTables.Section section, long key, params long[] fields) =>
            Assert.That(set.Sections[(byte) section].GetValueOrDefault(key), Is.EqualTo(fields), section.ToString());
        Assert.Multiple(() => {
            Assert.That(set.Version, Is.EqualTo(1));
            Assert.That(set.Texts["TradeMaxMeso"], Is.EqualTo("5000"));
            Assert.That(set.Texts["autoaction/fishing/1"], Is.EqualTo("60,45,100000"));
            Row(BalanceTables.Section.NextExp, 1, 300);
            Row(BalanceTables.Section.NextExp, 2, 700);
            Row(BalanceTables.Section.PetExp, 1, 10, 20, 30, 40, 50, 60);
            Row(BalanceTables.Section.PetEvolution, 50, 1, 2, 3, 4);
            Row(BalanceTables.Section.Gemstone, 40000001, 40000002, 7);
            Row(BalanceTables.Section.Lapenshard, 41000001, 3, 90000, ClientVersion.IsGms2 ? 97 : 93, 25); // the tag has the client's number
            Row(BalanceTables.Section.Recipe, 10, 15, 4, 1200, 6, 8, 9, 2, 11, 12, 1, 13);
            Row(BalanceTables.Section.VipGoods, 1, 720, 990, 890, 1, -1);
            Row(BalanceTables.Section.VipGoods, 3, 24, 100, 90, 0, 5);
            Assert.That(set.Sections[(byte) BalanceTables.Section.VipGoods], Has.Count.EqualTo(2), "a disabled package is not sold");
            Row(BalanceTables.Section.Dungeon, 23000001, 3, 2, 1000, BitConverter.SingleToInt32Bits(1.5f), 2000, 600, 1, 4, 800, 50, 5, 4);
            Row(BalanceTables.Section.GuildBuff, 10000002, 3, 500, 6000, 30, 60);
            Row(BalanceTables.Section.GuildHouse, 1004, 5, 70000, 8000);
            Row(BalanceTables.Section.GuildNpc, 3001, 2, 3, 40000);
            Row(BalanceTables.Section.GuildProperty, 1, 100, 5000000, 7);
        });
    }

    [Test]
    public void TheHashNamesTheRawSet() {
        BalanceTables tables = BalanceTables.Of(Small());
        byte[] raw = Inflate(tables.Deflated);

        Assert.Multiple(() => {
            Assert.That(tables.RawSize, Is.EqualTo(raw.Length));
            Assert.That(tables.Hash, Is.EqualTo(SHA256.HashData(raw)));
            Assert.That(BalanceTables.Of(Small()).Hash, Is.EqualTo(tables.Hash), "the same tables");
            Assert.That(BalanceTables.Of(Small(expOfLevelOne: 301)).Hash, Is.Not.EqualTo(tables.Hash), "another row");
            Assert.That(BalanceTables.Of(Small(new ConstantsTable(TradeMaxMeso: 5001))).Hash, Is.Not.EqualTo(tables.Hash), "another constant");
        });
    }

    // Every key names a constant of the server (a renamed one would throw), a time goes out in seconds, and a constant without
    // a row goes out as the 0 the server's rules read, but for those where 0 means that there is none.
    [Test]
    public void ConstantsGoOutAsTheServerReadsThem() {
        Dictionary<string, string> texts = BalanceTables.Constants(new ConstantsTable(TradeFeePercent: 7)).ToDictionary(text => text.Key, text => text.Value);
        string[] unset = BalanceTables.ConstantKeys.Except(texts.Keys).ToArray();

        Assert.Multiple(() => {
            Assert.That(texts["TradeFeePercent"], Is.EqualTo("7"));
            Assert.That(texts["TradeMaxMeso"], Is.EqualTo("0"));
            Assert.That(texts["MeratAirTaxiPrice"], Is.EqualTo("390"), "the server's own fallback");
            Assert.That(unset.Where(key => !key.StartsWith("MesoMarketProductUnit")), Is.EquivalentTo(new[] { "BothHandGearScorePenaltyDiv", "MaxChatLength" }));
            Assert.That(BalanceTables.ConstantKeys, Is.Unique);
            Assert.That(texts.Values, Has.All.Matches<string>(text => decimal.TryParse(text, out _)));
        });
    }

    // The limits the server takes from the client's table outside KR and CN (ClientPriceConstants.ClientLimits) are numbers the
    // client shows or stops at, so a client on another data set needs them too. The outfit tab's size is a pair, no number;
    // the easy dungeon level is a rule of the global client only (DungeonRoomRules.IsGlobalVeteran).
    [Test]
    public void EveryClientLimitGoesOut() {
        string[] limits = typeof(ConstantsTable).GetProperties().Select(property => property.Name).Where(ClientPriceConstants.IsClientLimit).ToArray();
        Dictionary<string, string> texts = BalanceTables.Constants(new ConstantsTable(MaxChatLength: 100, RestExpAcquireRate: 10000))
            .ToDictionary(text => text.Key, text => text.Value);

        Assert.Multiple(() => {
            Assert.That(limits, Has.Length.EqualTo(16));
            Assert.That(limits.Except(BalanceTables.ConstantKeys), Is.EquivalentTo(new[] { "bagSlotTabSkinCount", "FindDungeonHelpEasyDungeonLevel" }));
            Assert.That(texts.GetValueOrDefault("MaxChatLength"), Is.EqualTo("100"));
            Assert.That(texts.GetValueOrDefault("RestExpAcquireRate"), Is.EqualTo("10000"));
        });
    }

    // The client offers its own meso amounts up to the first key that is missing, so a server with fewer says how many it has.
    [Test]
    public void TheMesoMarketAmountsComeWithTheirCount() {
        Dictionary<string, string> Texts(ConstantsTable constants) => BalanceTables.Constants(constants)
            .Where(text => text.Key.Contains("MesoMarketProductUnit")).ToDictionary(text => text.Key, text => text.Value);

        Assert.Multiple(() => {
            Assert.That(Texts(new ConstantsTable(MesoMarketProductUnit0: 5, MesoMarketProductUnit1: 7)), Is.EquivalentTo(new Dictionary<string, string> {
                ["MesoMarketProductUnit0"] = "5", ["MesoMarketProductUnit1"] = "7", ["count/MesoMarketProductUnit"] = "2",
            }));
            Assert.That(Texts(new ConstantsTable(MesoMarketProductUnit0: 0)), Is.EquivalentTo(new Dictionary<string, string> {
                ["count/MesoMarketProductUnit"] = "0",
            }));
        });
    }

    // What equipment sells for and what a quest pays: a factor of this server, and 1 for one it does not have.
    [Test]
    public void EveryShownFactorGoesOut() {
        var constants = new ConstantsTable(SellPriceEliteMax: 900) {
            EquipmentSellPriceFactors = new Dictionary<int, float> { [3] = 0.25f },
            QuestRewardMesoFactors = new Dictionary<int, float> { [4] = 0f },
        };
        Set set = Read(BalanceTables.Of(Small(constants)));
        Dictionary<long, float> factors = set.Sections[(byte) BalanceTables.Section.Factor]
            .ToDictionary(row => row.Key, row => BitConverter.Int32BitsToSingle((int) row.Value.Single()));

        Assert.Multiple(() => {
            Assert.That(set.Texts["SellPriceEliteMax"], Is.EqualTo("900"));
            Assert.That(factors, Has.Count.EqualTo(6 + Enum.GetValues<QuestType>().Length));
            Assert.That(factors.Where(row => row.Value != 1), Is.EquivalentTo(new Dictionary<long, float> { [3003] = 0.25f, [5004] = 0f }));
            Assert.That(Read(BalanceTables.Of(Small())).Sections[(byte) BalanceTables.Section.Factor].Values, Has.All.EqualTo(new long[] { BitConverter.SingleToInt32Bits(1f) }));
        });
    }

    internal static TestGameSession Start(ExtensionSet agreed) {
        var test = new TestGameSession();
        test.Start();
        BalanceRows tables = Small();
        test.SetServerTable(tables.Constants);
        test.SetTable(tables.Exp);
        test.SetTable(tables.PetExp);
        test.SetTable(tables.PetEvolution);
        test.SetTable(tables.Gemstone);
        test.SetTable(tables.Lapenshard);
        test.SetTable(tables.Recipes);
        test.SetTable(tables.AutoActions);
        test.SetTable(tables.PremiumClub);
        test.SetTable(tables.Dungeons);
        test.SetTable(tables.Guild);
        typeof(Session).GetProperty(nameof(Session.Extensions))!.SetValue(test.Session, agreed);
        test.TakeSent();
        return test;
    }

    internal static void Ask(TestGameSession test) =>
        new ExtensionHandler().Handle(test.Session, TestGameSession.Packet(writer => writer.WriteByte((byte) ExtensionCommand.BalanceTables)));

    internal static List<byte[]> Sent(TestGameSession test) => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Extension).ToList();

    [Test]
    public void AClientThatAgreedGetsTheHashAndTheSetOnce() {
        TestGameSession test = Start(ExtensionSet.Of(ServerExtension.BalanceTables));
        BalanceTables expected = BalanceTables.Of(Small());

        Ask(test);
        Assert.That(Sent(test), Is.Empty, "nothing before the hash went out");

        test.Session.SendBalanceHash();
        var hash = new ByteReader(Sent(test).Single(), 2);
        Assert.Multiple(() => {
            Assert.That(hash.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.BalanceTables));
            Assert.That(hash.ReadByte(), Is.Zero);
            Assert.That(hash.ReadBytes(32), Is.EqualTo(expected.Hash));
            Assert.That(hash.Available, Is.Zero);
        });

        Ask(test);
        var set = new ByteReader(Sent(test).Single(), 2);
        Assert.Multiple(() => {
            Assert.That(set.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.BalanceTables));
            Assert.That(set.ReadByte(), Is.EqualTo(1));
            Assert.That(set.ReadInt(), Is.EqualTo(expected.RawSize));
            Assert.That(set.ReadInt(), Is.EqualTo(expected.Deflated.Length));
            Assert.That(set.ReadBytes(expected.Deflated.Length), Is.EqualTo(expected.Deflated));
            Assert.That(set.Available, Is.Zero);
        });

        // The next entry (the client came back into the game) names the set again, and a second ask gets nothing.
        test.Session.SendBalanceHash();
        Assert.That(Sent(test), Has.Count.EqualTo(1));
        Ask(test);
        Assert.That(Sent(test), Is.Empty);
    }

    [Test]
    public void AClientThatDidNotAgreeGetsNothing() {
        TestGameSession test = Start(ExtensionSet.Implemented);

        test.Session.SendBalanceHash();
        Ask(test);

        Assert.That(Sent(test), Is.Empty);
    }

    // A database without one of the tables: the entry goes on, and the client keeps its own numbers.
    [Test]
    public void TablesThatCannotBeReadSendNothing() {
        TestGameSession test = Start(ExtensionSet.Of(ServerExtension.BalanceTables));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), null!));

        test.Session.SendBalanceHash();
        Ask(test);

        Assert.That(Sent(test), Is.Empty);
    }

    // The bit is offered on a game connection and nowhere else.
    [Test]
    public void OnlyAGameConnectionOffersIt() {
        var offer = (ExtensionSet) typeof(Maple2.Server.Game.Session.GameSession)
            .GetField("GameOffer", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        Assert.Multiple(() => {
            Assert.That(offer.Has(ServerExtension.BalanceTables), Is.True);
            Assert.That(ExtensionSet.Implemented.Has(ServerExtension.BalanceTables), Is.False);
        });
    }
}
