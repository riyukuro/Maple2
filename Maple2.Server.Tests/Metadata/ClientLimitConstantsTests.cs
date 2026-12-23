using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Metadata;

// The limits and rates the client applies from its own table/constants.xml (ClientPriceConstants.ClientLimits): with the
// global data set the server follows them, on KR and CN it keeps the server pack's rows.
public class ClientLimitConstantsTests {
    // Constants the two tables disagree on outside KR and CN where the server pack's value stays, and why.
    private static readonly Dictionary<string, string> Kept = new(StringComparer.OrdinalIgnoreCase) {
        ["characterMaxLevel"] = "the pack has a row of its own for NA (99), and the level features up to 99 are on there",
        ["BeautyStyleMaxSlotCount"] = "the client's 0 closes the extension in its own window; the saved style list would shrink",
        ["BeautyStyleExpandSlotCount1time"] = "goes with BeautyStyleMaxSlotCount",
        ["AdditionalExpMaxRate"] = "no reader on the server",
        ["DailyMissionRequireLevel"] = "no reader on the server",
        ["LapenShardOpenQuestID"] = "no reader on the server",
        ["TooltipLabelMaxWidth"] = "no reader on the server",
        ["UGCInfoDetailViewPage"] = "no reader on the server",
        ["DiscordAppID"] = "no reader on the server",
        ["UserTriggerStateMax"] = "no reader on the server",
        ["UserTriggerEnterActionMax"] = "no reader on the server",
        ["UserTriggerConditionMax"] = "no reader on the server",
        ["UserTriggerConditionActionMax"] = "no reader on the server",
    };

    [TestCase("KR", false)]
    [TestCase("CN", false)]
    [TestCase("NA", true)]
    [TestCase("JP", true)]
    [TestCase("TH", true)]
    [TestCase("TW", true)]
    public void LimitsFromClient_OnlyWhereTheServerPackHasNoRows(string locale, bool expected) {
        Assert.That(ClientPriceConstants.LimitsFromClient(locale), Is.EqualTo(expected));
    }

    [Test]
    public void Differences_LimitsOnlyWhenAsked() {
        Dictionary<string, string> server = ClientPriceConstants.Select([("GuildNameLengthMax", "10"), ("characterMaxLevel", "99")]);
        Dictionary<string, string> client = ClientPriceConstants.Select([("GuildNameLengthMax", "25"), ("characterMaxLevel", "60")]);

        Assert.That(ClientPriceConstants.Differences(server, client), Is.Empty);
        Assert.That(ClientPriceConstants.Differences(server, client, limits: true).Select(entry => (entry.Key, entry.ClientValue)),
            Is.EqualTo(new[] { ("GuildNameLengthMax", "25") }));
    }

    // The whole table on KR and CN: what the client's table changes is a price, a cooltime, a cap or a reward, never a
    // limit of the new list, so every limit there is the server pack's row.
    [Test]
    public void ParseConstants_KrAndCnKeepTheServerPacksLimits() {
        Data data = Load();
        if (ClientPriceConstants.LimitsFromClient(data.Locale)) {
            Assert.Ignore($"LOCALE {data.Locale} takes the client's limits");
        }

        string[] changed = Changed(data);
        Assert.That(changed, Is.Not.Empty);
        Assert.That(changed.Where(key => !ClientPriceConstants.IsPrice(key) && !ClientPriceConstants.IsClientCooltime(key)
            && !ClientPriceConstants.IsClientCap(key) && !ClientPriceConstants.IsClientReward(key)), Is.Empty);
        Assert.That(changed.Where(ClientPriceConstants.IsClientLimit), Is.Empty);
    }

    // The whole table on every other locale: a constant both tables have, with another value in the client's, is the
    // client's on the server, or it is in Kept with its reason.
    [Test]
    public void ParseConstants_OtherLocalesTakeTheClientsLimits() {
        Data data = Load();
        if (!ClientPriceConstants.LimitsFromClient(data.Locale)) {
            Assert.Ignore($"LOCALE {data.Locale} keeps the server pack's limits");
        }

        string[] changed = Changed(data);
        string[] differ = Properties.Keys
            .Where(key => data.Server.TryGetValue(key, out string? server) && data.Client.TryGetValue(key, out string? client) && !Same(server, client))
            .ToArray();
        Assert.Multiple(() => {
            Assert.That(differ.Where(key => !changed.Contains(key) && !Kept.ContainsKey(key)), Is.Empty, "differs, not taken and no reason given");
            Assert.That(changed.Where(Kept.ContainsKey), Is.Empty, "kept, yet changed");
            foreach (string key in Properties.Keys.Where(key => ClientPriceConstants.IsClientLimit(key) && data.Client.ContainsKey(key))) {
                Assert.That(Text(Properties[key].GetValue(data.Constants)), Is.EqualTo(data.Client[key].Replace(" ", "")), key);
            }
        });
    }

    // A data folder whose client pack has no constants table (or that has no client pack): every limit is the server pack's
    // row, on every locale, as before the client's rows were read.
    [Test]
    public void ParseConstants_WithoutTheClientsTable_KeepsTheServerPacksLimits() {
        Data data = Load();

        Assert.Multiple(() => {
            foreach (string key in Properties.Keys.Where(key => ClientPriceConstants.IsClientLimit(key) && data.Server.ContainsKey(key))) {
                Assert.That(Text(Properties[key].GetValue(data.ServerOnly)), Is.EqualTo(data.Server[key].Replace(" ", "")), key);
                Assert.That(Text(Properties[key].GetValue(data.TableLess)), Is.EqualTo(data.Server[key].Replace(" ", "")), $"{key}, client pack without the table");
            }
        });
    }

    // The ingested limits reach the checks: what the client's window allows passes, one more is refused.
    [Test]
    public void ParseConstants_NaLimitsHoldInTheChecks() {
        Data data = Load();
        if (data.Locale != "NA") {
            Assert.Ignore("NA only");
        }

        ConstantsTable constants = data.Constants;
        int chat = int.Parse(data.Client["MaxChatLength"]);
        Assert.Multiple(() => {
            Assert.That(GuildRules.IsGuildName(new string('a', 25), constants.GuildNameLengthMin, constants.GuildNameLengthMax, "NA"), Is.True);
            Assert.That(GuildRules.IsGuildName(new string('a', 26), constants.GuildNameLengthMin, constants.GuildNameLengthMax, "NA"), Is.False);
            Assert.That(constants.ClubNameLengthMax, Is.EqualTo(25));
            Assert.That(UgcRules.DesignNameValid(new string('a', 25), constants.UgcNameLengthMax), Is.True);
            Assert.That(UgcRules.DesignNameValid(new string('a', 26), constants.UgcNameLengthMax), Is.False);
            string tag = new('a', 12);
            Assert.That(MeretMarketHandler.TagsAllowed($"{tag}, {tag}, {tag}", constants.UgcTagLengthMax), Is.True);
            Assert.That(MeretMarketHandler.TagsAllowed($"{tag}, {tag}, {tag}a", constants.UgcTagLengthMax), Is.False);
            Assert.That(MaidRules.ProfileTextsFit(new MaidProfile { Like = new string('a', 35) }, constants.MaidNameLengthMax, constants.MaidDescLengthMax), Is.True);
            Assert.That(MaidRules.ProfileTextsFit(new MaidProfile { Like = new string('a', 36) }, constants.MaidNameLengthMax, constants.MaidDescLengthMax), Is.False);
            Assert.That(ChatRestriction.TooLong(constants, new string('a', chat)), Is.False);
            Assert.That(ChatRestriction.TooLong(constants, new string('a', chat + 1)), Is.True);
            Assert.That(StorageRules.CanExpand(138, 6, constants.StoreExpandMaxSlotCount), Is.True);
            Assert.That(StorageRules.CanExpand(144, 6, constants.StoreExpandMaxSlotCount), Is.False);
            Assert.That(RestExpRules.Spend(100, 1000, kill: true, constants.RestExpAcquireRate), Is.EqualTo((200L, 800L)));
        });
    }

    private sealed record Data(string Locale, Dictionary<string, string> Server, Dictionary<string, string> Client, ConstantsTable ServerOnly, ConstantsTable TableLess, ConstantsTable Constants);

    private static readonly Dictionary<string, PropertyInfo> Properties = typeof(ConstantsTable).GetProperties()
        .Where(property => property.PropertyType.IsPrimitive || property.PropertyType.IsArray || property.PropertyType == typeof(string)
            || property.PropertyType == typeof(TimeSpan) || property.PropertyType == typeof(DateTime))
        .ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);

    // The constants that are another value than an ingest of the server pack alone gives.
    private static string[] Changed(Data data) => Properties
        .Where(entry => Text(entry.Value.GetValue(data.ServerOnly)) != Text(entry.Value.GetValue(data.Constants)))
        .Select(entry => entry.Key).ToArray();

    private static string Text(object? value) => value is Array array
        ? string.Join(",", ((IEnumerable) array).Cast<object>().Select(Text))
        : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool Same(string a, string b) =>
        ClientPriceConstants.Differences(ClientPriceConstants.Select([("Price", a)]), ClientPriceConstants.Select([("Price", b)])).Count == 0;

    private static Data Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d and Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string error), Is.True, error);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        string? played = ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
        using var serverReader = new M2dReader(Path.Combine(root!, "Server.m2d"));
        using var clientReader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? playedReader = played != null && System.IO.File.Exists(played) ? new M2dReader(played) : null;

        Filter.Load(clientReader, locale, env);
        FeatureLevels.Apply();
        if (playedReader != null && FeatureLevels.PlayedEnabled(playedReader, locale, env, out int level) is { } features && level > 0) {
            FeatureLocaleFilter.Features = features;
        }
        return new Data(locale, Rows(serverReader, "table/Server/constants.xml"), Rows(clientReader, "table/constants.xml"),
            new ServerTableMapper(serverReader).ParseConstants(),
            // The server pack has no table/constants.xml: it stands for a client pack without one.
            new ServerTableMapper(serverReader, serverReader).ParseConstants(),
            new ServerTableMapper(serverReader, clientReader, playedReader).ParseConstants());
    }

    private static Dictionary<string, string> Rows(M2dReader reader, string name) => ClientPriceConstants.Select(
        reader.GetXmlDocument(reader.Files.First(file => string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase)))
            .SelectNodes("ms2/v")!.OfType<XmlElement>()
            .Where(row => FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(row.GetAttribute("locale")))
            .Select(row => (row.GetAttribute("key"), row.GetAttribute("value"))));
}
