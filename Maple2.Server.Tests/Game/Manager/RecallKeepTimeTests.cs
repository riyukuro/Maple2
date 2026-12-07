using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using GuildManager = Maple2.Server.Game.Manager.GuildManager;
using PartyManager = Maple2.Server.Game.Manager.PartyManager;
using PartyRequest = Maple2.Server.World.Service.PartyRequest;
using PartyResponse = Maple2.Server.World.Service.PartyResponse;

namespace Maple2.Server.Tests.Game.Manager;

// Client: CSceneStateGame::OnRecallScroll (scenestategame.cpp:8038-8066) reads EndTime from RecallScroll mode 1
// and passes it to UIRecallScrollNotifyDialog::OpenNotify. Server.m2d table/Server/constants.xml defines
// RecallPortalKeepTime (60) for guild/wedding recalls and RecallPartyPortalKeepTime (180) for party recalls.
public class RecallKeepTimeTests {
    private static MapMetadata RecallField() => TestGameSession.Map(2000062) with {
        CashCall = new MapMetadataCashCall(false, false, false, false, true),
        Limit = new MapMetadataLimit(0, 0, 0, 0, [], false, false, false, false, false, false, false),
    };

    private static PlayerInfo Info(long characterId, short channel) =>
        new(new CharacterInfo(1, characterId, $"m{characterId}", "", "", Gender.Male, Job.Newbie, 20), "", new AchievementInfo(), []) {
            Channel = channel,
            MapId = 2000062,
        };

    private static (TestGameSession Test, GameSession Session) CreateSession() {
        var test = new TestGameSession();
        test.AddMap(TestGameSession.Map(2000062));
        test.Start();
        test.EnterMap(RecallField());
        return (test, test.Session);
    }

    private static void AssertKeepSeconds(long before, long after, long endTime, long expectedSeconds) {
        Assert.That(endTime, Is.InRange(before + expectedSeconds, after + expectedSeconds));
    }

    [TestCase(60, 60)]
    [TestCase(95, 95)]
    [TestCase(0, 60)]
    public void GuildRecall_UsesConstantsTableRecallPortalKeepTime(int configured, long expected) {
        (TestGameSession test, GameSession session) = CreateSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { RecallPortalKeepTime = configured });

        var guild = new Guild(9, "g", test.AccountId, test.CharacterId, session.PlayerName);
        guild.Members[test.CharacterId] = new GuildMember { GuildId = 9, Info = Info(test.CharacterId, 1) };
        guild.Members[77] = new GuildMember { GuildId = 9, Info = Info(77, 2) };
        typeof(GuildManager).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Guild, session);
        typeof(GuildManager).GetField("logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Guild, Serilog.Log.Logger);
        typeof(GuildManager).GetField("<Guild>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Guild, guild);

        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool ok = session.Guild.Recall();
        long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.That(ok, Is.True);
        AssertKeepSeconds(before, after, test.World.GuildRequests.Single().Recall.EndTime, expected);
    }

    [TestCase(60, 60)]
    [TestCase(95, 95)]
    [TestCase(0, 60)]
    public void MarriageRecall_UsesConstantsTableRecallPortalKeepTime(int configured, long expected) {
        (TestGameSession test, GameSession session) = CreateSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { RecallPortalKeepTime = configured });

        test.World.AddPlayer(2, 77, "m77");
        test.World.Players[77].Channel = 2;
        session.Marriage.Marriage = new Marriage {
            Id = 1,
            Status = MaritalStatus.Married,
            Partner1 = new MarriagePartner { Info = Info(test.CharacterId, 1) },
            Partner2 = new MarriagePartner { Info = Info(77, 2) },
        };

        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool ok = session.Marriage.Recall();
        long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.That(ok, Is.True);
        AssertKeepSeconds(before, after, test.World.MarriageRequests.Single().Recall.EndTime, expected);
    }

    [TestCase(180, 180)]
    [TestCase(240, 240)]
    [TestCase(0, 180)]
    public void PartyRecall_UsesConstantsTableRecallPartyPortalKeepTime(int configured, long expected) {
        (TestGameSession test, GameSession session) = CreateSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { RecallPartyPortalKeepTime = configured });

        var party = new Maple2.Model.Game.Party.Party(5, new PartyMember { PartyId = 5, Info = Info(test.CharacterId, 1) });
        party.Members[test.CharacterId] = new PartyMember { PartyId = 5, Info = Info(test.CharacterId, 1) };
        party.Members[77] = new PartyMember { PartyId = 5, Info = Info(77, 2) };
        session.Party = new PartyManager(test.World, session);
        typeof(PartyManager).GetField("<Party>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Party, party);

        var asked = new List<PartyRequest>();
        test.World.PartyWorld = request => {
            asked.Add(request);
            return new PartyResponse();
        };

        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool ok = session.Party.Recall();
        long after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.That(ok, Is.True);
        AssertKeepSeconds(before, after, asked.Single().Recall.EndTime, expected);
    }

    // Real data-pack ingest check: Server.m2d table/Server/constants.xml loads RecallPortalKeepTime = 60
    // and RecallPartyPortalKeepTime = 180 into ConstantsTable. Skips when MS2_DATA_FOLDER is not set.
    [Test]
    public void ParseConstants_ReadsRecallPortalKeepTimes() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root)
            || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))
            || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d and Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        string? played = ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
        using var serverReader = new M2dReader(Path.Combine(root!, "Server.m2d"));
        using var clientReader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? playedReader = played is { } playedPath && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;

        Filter.Load(clientReader, locale, env);
        FeatureLevels.Apply();
        if (playedReader != null && FeatureLevels.PlayedEnabled(playedReader, locale, env, out int playedLevel) is { } playedFeatures && playedLevel > 0) {
            FeatureLocaleFilter.Features = playedFeatures;
        }

        ConstantsTable constants = new ServerTableMapper(serverReader, clientReader, playedReader).ParseConstants();
        Assert.Multiple(() => {
            Assert.That(constants.RecallPortalKeepTime, Is.EqualTo(60));
            Assert.That(constants.RecallPartyPortalKeepTime, Is.EqualTo(180));
        });
    }
}
