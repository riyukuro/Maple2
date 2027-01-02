using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Item;
using Maple2.File.Parser.Xml.Table;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.Tools;
using System.Numerics;
using System.Xml;
using Slot = Maple2.File.Parser.Xml.Item.Slot;

namespace Maple2.File.Ingest.Mapper;

public class ItemMapper : TypeMapper<ItemMetadata> {
    private readonly ItemParser parser;
    private readonly M2dReader xmlReader;
    private readonly M2dReader? serverReader;
    private readonly TableParser tableParser;
    private readonly bool newXml;
    private readonly M2dReader? playedReader;
    // The server pack's global drop box ids (globalDropItemBox), for the played client's item boxes (ClientItemBoxes).
    private readonly IReadOnlySet<int> globalBoxes;
    private readonly string language;

    // What the later mappers take from the items (ImportFacts reads it back from the table when this mapper does not run).
    public static Dictionary<int, ItemFacts> ItemFactsById { get; } = new();

    // Off: the played client's item values are not taken over the pack's (PlayedItemValues), as before they were;
    // nor the played client's extraction table's glamour forge counts: the rows the saved-item migration tests compare
    // against (ItemValuesDataTests).
    internal bool PlayedValues { get; init; } = true;

    // What a server pack changed of the data folder's item files: that stays when the played client's values are taken.
    public PackItemChanges? PackChanges { get; init; }

    // serverReader: the server pack (Server.m2d), for the TermTag table's term ends; none without it.
    public ItemMapper(M2dReader xmlReader, string language, bool newXml, M2dReader? playedReader = null, IReadOnlySet<int>? globalBoxes = null,
                      M2dReader? serverReader = null) {
        parser = new ItemParser(xmlReader, language);
        this.xmlReader = xmlReader;
        this.serverReader = serverReader;
        tableParser = PackTables.NewParser(xmlReader, language);
        this.newXml = newXml;
        this.playedReader = playedReader;
        this.globalBoxes = globalBoxes ?? new HashSet<int>();
        this.language = language;
    }

    protected override IEnumerable<ItemMetadata> Map() {
        // The items the played client has item data for (PlayedClientItems); null without a played client or when
        // its pack has no item data, and then no item is marked.
        HashSet<int>? known = null;
        Dictionary<int, string>? playedTags = null;
        Dictionary<int, (int Type, int SubType)>? playedTypes = null;
        Dictionary<int, int>? playedRanks = null;
        Dictionary<int, int>? playedGemIds = null;
        Dictionary<int, ClientItemBoxes.Box>? playedBoxes = null;
        Dictionary<int, int[]>? playedRepackScrolls = null;
        Func<XmlElement, bool> available = node =>
            FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        if (playedReader != null) {
            List<XmlDocument> itemFiles = playedReader.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))
                .Select(file => playedReader.GetXmlDocument(file)).ToList();
            known = PlayedClientItems.Ids(itemFiles, available);
            if (known.Count == 0) {
                known = null;
            } else {
                // The option-lock tags the played client tests (PlayedClientItems.LockTag).
                playedTags = PlayedClientItems.Tags(itemFiles, available);
                // The types that decide the client's bag tab (PlayedClientItems.ClientType).
                playedTypes = PlayedClientItems.Types(itemFiles, available);
                // The ranks the client takes as the rarity of every copy (ItemMetadataProperty.ClientRank).
                playedRanks = PlayedClientItems.Ranks(itemFiles, available);
                // The gem data ids the client creates its badges' gems with (ItemMetadataProperty.GemId).
                playedGemIds = PlayedClientItems.GemIds(itemFiles, available);
                // The boxes the played client's item boxes open (ClientItemBoxes).
                playedBoxes = ClientItemBoxes.Read(itemFiles, available);
                // The repack scroll ids the client checks (ItemRepacking).
                playedRepackScrolls = ItemRepacking.Played(itemFiles, available, FeatureLocaleFilter.FeatureEnabled("GlobalTransferType"));
            }
        }
        // The option fields the client reads of each item (ClientItemOptions): the played client's item data, else the
        // data pack's.
        Dictionary<int, ItemMetadataClientOption> clientOptions = ClientItemOptions.Read(playedReader ?? xmlReader, available);
        Console.WriteLine($"client item options: {clientOptions.Count} items ({(playedReader != null ? "the played client's" : "the data pack's")})");
        int clientBoxesGlobal = 0, clientBoxesIndividual = 0, clientFields = 0, repackScrollsTaken = 0;
        // The items whose box the played client names (ClientItemBoxes): the release client reuses some of those
        // ids for another item (20301431 is a weapon box there, a mini-game ticket in the pack), so the fields the
        // server reads of them are taken from the played client's item data (ClientItemBoxes.ClientFields).
        HashSet<int> clientBoxItems = [];
        Dictionary<int, string>? playedNames = null;
        Dictionary<int, XmlElement?>? clientBoxEnvironments = null;
        if (playedReader != null && known != null && playedBoxes != null) {
            playedNames = new ItemParser(playedReader, PackTables.PlayedStringFolder(PackTables.PlayedNames(playedReader), language, "itemname.xml")).ItemNames();
            clientBoxEnvironments = PlayedEnvironments(playedBoxes.ContainsKey, available).ToDictionary(entry => entry.Id, entry => entry.Environment);
        }
        // The played client's row of every item both it and the pack have, whose values replace the pack's
        // (PlayedItemValues).
        Dictionary<int, XmlElement?>? playedValueEnvironments = PlayedValues && playedReader != null && known != null
            ? PlayedEnvironments(known.Contains, available).ToDictionary(entry => entry.Id, entry => entry.Environment)
            : null;
        var playedValues = new PlayedItemValues.Counts();
        int notInPlayed = 0, inPlayed = 0, lockTagsChanged = 0, typesChanged = 0, clientRanks = 0, clientRanksDiffer = 0, playedUnknown = 0;
        int gemIds = 0, gemIdsDiffer = 0;

        // An item's glamour forge count is its extraction row's try count: with a played client, of the row the server's
        // extraction table keeps (the client's table, TableMapper.PlayedItemExtraction). With PlayedValues off the
        // pack's, as before (the old glamour forge counts the saved-item migration tests compare against).
        Dictionary<int, int> itemExtractionTryCount = playedReader != null && PlayedValues
            ? TableMapper.PlayedItemExtraction(playedReader, xmlReader, out _).ToDictionary(entry => entry.Key, entry => entry.Value.TryCount)
            : tableParser.ParseItemExtraction().ToDictionary(entry => entry.Id, entry => entry.Extraction.TryCount);

        // The sets that list each item: the played client's set table (the one TableMapper keeps) when there is one,
        // else the data pack's.
        SetItemTable? clientSets = ClientSetItems.Read(playedReader, language, out _);
        Dictionary<int, List<int>> itemSetBonuses;
        // The origin id the client looks each item's sets up by (CItemData::GetOriginOrItemId, itemdata.cpp:477, on its
        // own item data: CSetItemManager::AddItemCount, setiteminfo_2.cpp:63-73): the played row's basic originID, 0 (the
        // item id) without one, for every item the played client keeps a row of. The pack's origin only for the others.
        Dictionary<int, int>? playedOrigins = null;
        int originsDiffer = 0;
        if (clientSets != null) {
            itemSetBonuses = ClientSetItems.ByItem(clientSets);
            Dictionary<int, XmlElement?>? originEnvironments = playedValueEnvironments
                ?? (known != null ? PlayedEnvironments(known.Contains, available).ToDictionary(entry => entry.Id, entry => entry.Environment) : null);
            playedOrigins = originEnvironments?
                .Where(entry => entry.Value != null)
                .ToDictionary(entry => entry.Key, entry => int.TryParse(entry.Value!["basic"]?.GetAttribute("originID"), out int origin) ? origin : 0);
        } else {
            itemSetBonuses = new Dictionary<int, List<int>>();
            foreach ((int id, _, SetItemInfo info) in tableParser.ParseSetItemInfo()) {
                foreach (int itemId in info.itemIDs) {
                    itemSetBonuses.TryAdd(itemId, []);
                    itemSetBonuses[itemId].Add(id);
                }
            }
        }

        bool skinSocketEnabled = FeatureLocaleFilter.FeatureEnabled("SkinSocket");
        bool moveDisableEnabled = FeatureLocaleFilter.FeatureEnabled("ItemStoreMoveDisable01");
        HashSet<int> packIds = [];
        // The terms the pack's items last to (life termTag), which ItemData lacks.
        Dictionary<int, string> packTermTags = ItemTermTags.Pack(xmlReader, available);
        // The terms' ends, from the server pack's TermTag table (the one the servers load).
        TermTagTable terms = serverReader != null ? ServerTableMapper.ReadTermTag(serverReader) : new TermTagTable(new Dictionary<int, TermTagTable.Entry>());
        Dictionary<int, XmlElement> models = playedReader != null && known != null ? PlayedModels() : [];
        int looks = 0;
        int withoutRank = 0;
        int packKept = 0;
        Dictionary<int, PackFileEntry> rankFiles = ClientVersion.IsGms2 ? PackItems.Files(xmlReader.Files) : [];
        foreach ((int id, string name, ItemData data) in parser.Parse()) {
            packIds.Add(id);
            if (SetOrigin(id, data) != data.basic.originID) originsDiffer++;
            ItemMetadata itemMetadata = Build(id, name, data, false, packTermTags.GetValueOrDefault(id, string.Empty));
            // The parser gives an item without a rank rank 1. The global client reads such an item's rank as 0, none
            // (PackItems.HasNoRank), and then counts copies of any rarity as a shop's price.
            if (rankFiles.TryGetValue(id, out PackFileEntry? rankFile) && data.property.rank == 1
                && PackItems.HasNoRank(xmlReader.GetXmlDocument(rankFile), available)) {
                itemMetadata = itemMetadata with { Property = itemMetadata.Property with { Rank = 0 } };
                withoutRank++;
            }
            if (clientBoxItems.Contains(id) && clientBoxEnvironments?.GetValueOrDefault(id) is { } clientEnvironment) {
                // Built as a played-only item would be, for its fields alone; its counts are not the ingest's.
                var counts = (playedUnknown, lockTagsChanged, typesChanged, clientRanks, clientRanksDiffer, gemIds, gemIdsDiffer);
                ItemMetadata client = Build(id, playedNames!.GetValueOrDefault(id, string.Empty), PlayedItemData.Read(clientEnvironment, null), true,
                    ItemTermTags.Read(clientEnvironment));
                (playedUnknown, lockTagsChanged, typesChanged, clientRanks, clientRanksDiffer, gemIds, gemIdsDiffer) = counts;
                ItemMetadata taken = ClientItemBoxes.ClientFields(itemMetadata, client);
                if (taken != itemMetadata) clientFields++;
                itemMetadata = taken;
            }
            if (playedValueEnvironments?.GetValueOrDefault(id) is { } valueEnvironment) {
                // Built as a played-only item would be, for its values alone; its counts are not the ingest's.
                var counts = (playedUnknown, lockTagsChanged, typesChanged, clientRanks, clientRanksDiffer, gemIds, gemIdsDiffer);
                ItemMetadata client = Build(id, name, PlayedItemData.Read(valueEnvironment, null), true, ItemTermTags.Read(valueEnvironment));
                (playedUnknown, lockTagsChanged, typesChanged, clientRanks, clientRanksDiffer, gemIds, gemIdsDiffer) = counts;
                itemMetadata = PlayedItemValues.Take(itemMetadata, client, playedValues);
                if (PackChanges?.Of(id) is { } change && PackEnvironment(change.Now) is { } changed) {
                    ItemMetadata now = Build(id, name, PlayedItemData.Read(changed, null), true, ItemTermTags.Read(changed));
                    ItemMetadata stock = change.Stock != null && PackEnvironment(change.Stock) is { } own
                        ? Build(id, name, PlayedItemData.Read(own, null), true, ItemTermTags.Read(own))
                        : client;
                    (playedUnknown, lockTagsChanged, typesChanged, clientRanks, clientRanksDiffer, gemIds, gemIdsDiffer) = counts;
                    ItemMetadata kept = PackItemChanges.Keep(itemMetadata, stock, now);
                    if (kept != itemMetadata) packKept++;
                    itemMetadata = kept;
                }
                // What a player may set on it: the played client's own model of the item.
                if (PlayedModel(valueEnvironment) is { } lookModel) {
                    itemMetadata = WithLook(itemMetadata, PlayedItemData.Read(valueEnvironment, lookModel));
                }
            } else if (PlayedTables.PackIsClients) {
                itemMetadata = WithLook(itemMetadata, data);
            }
            ItemFactsById[id] = ItemFacts.Of(itemMetadata);
            if (known != null) {
                if (itemMetadata.Property.NotInPlayedClient) notInPlayed++;
                else inPlayed++;
            }

            yield return itemMetadata;
        }

        // The items only the played client has: the data folder's pack (a development pack) lacks them, and the
        // client shows them when the server sends them (boxes, gear, furniture and scrolls added after the pack).
        // They are read from the played client's itemdata; an item both have keeps the pack's row.
        int playedOnly = 0, playedNoEnvironment = 0, playedOptions = 0, playedNoModel = 0, playedHousing = 0;
        int playedSetRows = 0, playedExtractionRows = 0;
        var playedByRange = new SortedDictionary<int, int>();
        if (playedReader != null && known != null) {
            playedNames ??= new ItemParser(playedReader, PackTables.PlayedStringFolder(PackTables.PlayedNames(playedReader), language, "itemname.xml")).ItemNames();
            HashSet<int> playedSetItems = PlayedTableIds("setiteminfo.xml", "set", "itemIDs", available);
            HashSet<int> playedExtractionItems = PlayedTableIds("itemextraction.xml", "key", "TargetItemID", available);
            foreach ((int id, XmlElement? environment) in PlayedEnvironments(id => !packIds.Contains(id), available)) {
                if (environment == null) {
                    playedNoEnvironment++;
                    continue;
                }
                XmlElement? model = null;
                if (int.TryParse(environment["tool"]?.GetAttribute("itemPreset"), out int preset) && preset != 0
                    && !models.TryGetValue(preset, out model) && environment["slots"] == null) {
                    playedNoModel++;
                }
                if (PlayedItemData.HasClientOption(environment)) playedOptions++;
                ItemData data = PlayedItemData.Read(environment, model);
                ItemMetadata itemMetadata = Build(id, playedNames.GetValueOrDefault(id, string.Empty), data, true, ItemTermTags.Read(environment));
                if (model != null || environment["slots"] != null) itemMetadata = WithLook(itemMetadata, data);
                if (itemMetadata.Housing != null) playedHousing++;
                if (playedSetItems.Contains(id) && itemMetadata.Property.SetOptionIds.Length == 0) playedSetRows++;
                if (playedExtractionItems.Contains(id) && !itemExtractionTryCount.ContainsKey(id)) playedExtractionRows++;
                ItemFactsById[id] = ItemFacts.Of(itemMetadata);
                playedOnly++;
                playedByRange[id / 1000000] = playedByRange.GetValueOrDefault(id / 1000000) + 1;
                yield return itemMetadata;
            }
        }

        if (playedOrigins != null) {
            Console.WriteLine($"items: sets looked up by the played client's origin id for {playedOrigins.Count} items "
                + $"({originsDiffer} of the data pack's items have another origin id there)");
        }
        if (known != null) {
            Console.WriteLine($"items: {notInPlayed} not in the played client's item data (the server creates none of them), {inPlayed} in it");
            Console.WriteLine($"items: {lockTagsChanged} option-lock tags taken from the played client's item data");
            Console.WriteLine($"items: {typesChanged} types taken from the played client's item data (another bag tab)");
            Console.WriteLine($"items: {clientBoxesGlobal + clientBoxesIndividual} item boxes open the played client's box instead of the pack's function ({clientBoxesGlobal} global, {clientBoxesIndividual} individual)");
            Console.WriteLine($"items: {repackScrollsTaken} repack scroll lists taken from the played client's item data (another list than the pack's)");
            Console.WriteLine($"items: {clientFields} of those item boxes take the played client's name, stack, category, sell prices, life or limits");
            Console.WriteLine($"items: {playedValues.Items} items both have take the played client's values; changed: "
                + $"sell prices {playedValues.SellPrices}, custom sell prices cleared {playedValues.CustomSellPricesCleared} "
                + $"(sell price at some rarity {playedValues.EffectiveSellPrices}), transfer type {playedValues.TransferType} (pack black-market-only or pet type kept {playedValues.TransferTypeKept}), "
                + $"enable break {playedValues.EnableBreak}, gear score {playedValues.GearScore}, repack count {playedValues.RepackCount}, "
                + $"repack consume count {playedValues.RepackConsumeCount}, socket id {playedValues.SocketId}, level limit {playedValues.Level}, "
                + $"category {playedValues.Category}, gender {playedValues.Gender}, job limits {playedValues.JobLimits}, "
                + $"disabled job limits {playedValues.DisableJobLimits}, recommended jobs {playedValues.JobRecommends}, "
                + $"shop sell {playedValues.ShopSell}, slot max {playedValues.SlotMax}, remake disable {playedValues.RemakeDisable}");
            Console.WriteLine($"items: {clientRanks} client ranks from the played client's item data ({clientRanksDiffer} differ from the server pack's rank)");
            Console.WriteLine($"items: {gemIds} badge gem data ids from the played client's item data ({gemIdsDiffer} are not the item id)");
            Console.WriteLine($"items: {playedOnly} only in the played client's item data, read from it (by id / 1000000: "
                + string.Join(", ", playedByRange.Select(entry => $"{entry.Key}: {entry.Value}")) + ")");
            Console.WriteLine($"items: {playedNoEnvironment} only in the played client's item data skipped (no environment the client keeps)");
            Console.WriteLine($"items: of those read, {playedOptions} name client option rows (left out: no options), "
                + $"{playedNoModel} name a model the played client lacks (no slots), {playedUnknown} name a function, slot or tag the server lacks (left out), "
                + $"{playedHousing} are furniture with no housing row (defaults), {playedSetRows} are in the played client's set table "
                + $"but in no server set, {playedExtractionRows} are in its extraction table but not the server's");
        }

        if (ClientVersion.IsGms2) {
            Console.WriteLine($"items: {withoutRank} without a rank in the data pack, imported as rank 0 (none)");
        }
        if (PackChanges != null) {
            Console.WriteLine($"items: {PackChanges.Count} item files of the data folder are not the game's own; {packKept} items keep what was changed there before the played client's values");
        }
        Console.WriteLine($"items: {looks} with the colors, sizes and places the client lets a player set");

        ItemMetadata WithLook(ItemMetadata item, ItemData data) {
            if (ItemLooks.Of(data) is not { } look) {
                return item;
            }
            looks++;
            return item with { Customize = item.Customize with { Look = look } };
        }

        XmlElement? PackEnvironment(XmlElement item) => PlayedNpcStats.SelectEnvironment(item, available,
            feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);

        XmlElement? PlayedModel(XmlElement environment) =>
            int.TryParse(environment["tool"]?.GetAttribute("itemPreset"), out int preset) ? models.GetValueOrDefault(preset) : null;

        // The played client's origin of an item it keeps a row of, else the read row's (the pack's, or the played
        // row's for an item only the played client has).
        int SetOrigin(int id, ItemData data) => playedOrigins != null && playedOrigins.TryGetValue(id, out int origin) ? origin : data.basic.originID;

        ItemMetadata Build(int id, string name, ItemData data, bool played, string termTag) {
            int transferType = data.limit.transferType;
            int tradableCount = data.property.tradableCount;
            // As ItemProperty::Load reads them (itemdatastruct.cpp:1122): tradableCountDeduction alone (the client reads no
            // global one), and the repack scroll ids of ItemRepacking.ScrollIds; under the GlobalTransferType feature
            // (0x84) the global repack counts and transfer type replace the item's own.
            int tradableCountDeduction = data.property.tradableCountDeduction;
            int repackingLimitCount = data.property.rePackingLimitCount;
            int repackingItemConsumeCount = data.property.rePackingItemConsumeCount;
            bool globalTransferType = FeatureLocaleFilter.FeatureEnabled("GlobalTransferType");
            int[] repackingScrollIds = ItemRepacking.ScrollIds(data.property.rePackingScrollID, data.property.globalRePackingScrollID, globalTransferType);
            if (!played && playedRepackScrolls != null && playedRepackScrolls.TryGetValue(id, out int[]? clientScrollIds)
                && !clientScrollIds.SequenceEqual(repackingScrollIds)) {
                repackingScrollIds = clientScrollIds;
                repackScrollsTaken++;
            }
            if (globalTransferType) {
                transferType = data.limit.globalTransferType ?? transferType;
                tradableCount = data.property.globalTradableCount ?? tradableCount;
                repackingLimitCount = data.property.globalRePackingLimitCount ?? repackingLimitCount;
                repackingItemConsumeCount = data.property.globalRePackingItemConsumeCount ?? repackingItemConsumeCount;
            }
            if (FeatureLocaleFilter.FeatureEnabled("GlobalTransferTypeNA")) {
                transferType = data.limit.globalTransferTypeNA ?? transferType;
                tradableCount = data.property.globalTradableCountNA ?? tradableCount;
            }

            long expirationTimestamp = 0;
            if (data.life.expirationPeriod.Length > 0) {
                expirationTimestamp = new DateTime(data.life.expirationPeriod[0], data.life.expirationPeriod[1], data.life.expirationPeriod[2], data.life.expirationPeriod[3], data.life.expirationPeriod[4],
                    data.life.expirationPeriod[5]).ToEpochSeconds();
            }

            // A weeks or months item ends on the calendar (Item.CalendarExpiry, from the type and count kept below); the
            // duration only marks it as timed. A count of 0 is 1, as the client's tooltip counts it.
            long expirationDuration = 0;
            int weeksMonths = Math.Max(data.life.numberOfWeeksMonths, 1);
            if (data.life.expirationType > 0) {
                expirationDuration = data.life.expirationType switch {
                    1 => // Week
                        DateTime.UnixEpoch.AddDays(7 * weeksMonths).ToEpochSeconds(),
                    2 => // Month
                        DateTime.UnixEpoch.AddMonths(1 * weeksMonths).ToEpochSeconds(),
                    _ => 0,
                };
            } else if (data.life.usePeriod > 0) {
                expirationDuration = (long) TimeSpan.FromMinutes(data.life.usePeriod).TotalSeconds;
            }

            var hairList = new List<DefaultHairMetadata>();
            // parse default hair positions
            foreach (Slot slot in data.slots.slot.Where(dataSlots => dataSlots.name == "HR")) {

                // not sure what the difference/significance is within the multiple scale entries. Currently just using the first one
                float minScale = slot.scale.ElementAtOrDefault(0)?.min ?? 0f;
                float maxScale = slot.scale.ElementAtOrDefault(0)?.max ?? 0f;
                switch (slot.asset.Count) {
                    case 3: // Hair has front and back positionable hair section
                        for (int index = 0; index < slot.asset[1].custom.Count; index++) {
                            hairList.Add(new DefaultHairMetadata(
                                BackPosition: slot.asset[1].custom[index].position,
                                BackRotation: slot.asset[1].custom[index].rotation,
                                FrontPosition: slot.asset[2].custom[index].position,
                                FrontRotation: slot.asset[2].custom[index].rotation,
                                MinScale: minScale,
                                MaxScale: maxScale));
                        }
                        break;
                    case 2: // Hair has one positionable hair section
                        foreach (Slot.Custom custom in slot.asset[1].custom) {
                            hairList.Add(new DefaultHairMetadata(
                                BackPosition: custom.position,
                                BackRotation: custom.rotation,
                                MinScale: minScale,
                                MaxScale: maxScale));
                        }
                        break;
                    default: // No positionable hair section
                        hairList.Add(new DefaultHairMetadata());
                        break;
                }
            }

            // The client keeps the decal block of the last FD slot (ItemModelData::Load, itemdatastruct.cpp:2000-2016)
            // and takes a new decal's scale from the first slot's first <scale> (ModelGroup::GetRandomScale(0)).
            ItemMetadataDecal? decal = null;
            if (data.slots.slot.LastOrDefault(dataSlot => dataSlot.name == "FD") is { } decalSlot) {
                decal = new ItemMetadataDecal(
                    Customs: decalSlot.decal.custom.Select(custom => new DecalCustomMetadata(custom.position.X, custom.position.Y, custom.rotation.Z)).ToArray(),
                    Scales: data.slots.slot[0].scale.FirstOrDefault()?.value ?? []);
            }

            // A new cap takes its values from the model's first slot and that slot's first asset (CCapExtraData::vfunc_4
            // @0x14059b580, itemextradata.cpp:735-761).
            ItemMetadataCap? cap = null;
            if (data.slots.slot.FirstOrDefault() is { name: "CP" } capSlot) {
                Slot.Asset? capAsset = capSlot.asset.FirstOrDefault();
                cap = new ItemMetadataCap(
                    Customs: capAsset?.custom.Select(custom => new CapCustomMetadata(custom.position, custom.rotation)).ToArray() ?? [],
                    Points: capAsset == null ? [] : CapPoints(capAsset.userrotation),
                    Scales: capSlot.scale.FirstOrDefault()?.value ?? []);
            }

            ItemMetadataSkill? skill = data.skill.skillID == 0 && data.objectWeaponSkill.skillID == 0 ? null : new ItemMetadataSkill(
                Id: data.skill.skillID,
                Level: data.skill.skillID != 0 ? data.skill.skillLevel : (short) 0,
                WeaponId: data.objectWeaponSkill.skillID,
                WeaponLevel: data.objectWeaponSkill.skillID != 0 ? data.objectWeaponSkill.skillLevel : (short) 0);
            ItemFunction functionType = ItemFunction.None;
            bool hasFunction = !string.IsNullOrWhiteSpace(data.function.name);
            if (hasFunction && played && !Enum.TryParse(data.function.name, out functionType)) {
                hasFunction = false;
                playedUnknown++;
            } else if (hasFunction && !played) {
                functionType = Enum.Parse<ItemFunction>(data.function.name);
            }
            ItemMetadataFunction? function = !hasFunction ? null : new ItemMetadataFunction(
                Type: functionType,
                Name: data.function.name, // Temp duplicate data makes it easier to read DB
                Parameters: data.function.parameter,
                OnlyShadowWorld: data.function.onlyShadowContinent == 1);
            if (!played && playedBoxes != null && playedBoxes.TryGetValue(id, out ClientItemBoxes.Box clientBox)
                && !ClientItemBoxes.Names(data.function.name, data.function.parameter, clientBox.Id)) {
                bool global = globalBoxes.Contains(clientBox.Id);
                function = new ItemMetadataFunction(ItemFunction.OpenItemBox, nameof(ItemFunction.OpenItemBox),
                    ClientItemBoxes.Parameter(clientBox, global), data.function.onlyShadowContinent == 1);
                clientBoxItems.Add(id);
                if (global) clientBoxesGlobal++;
                else clientBoxesIndividual++;
            }

            bool hasOption = data.option.@static > 0 || data.option.constant > 0 || data.option.random > 0 || data.option.optionID > 0;
            int levelFactor = (int) data.option.optionLevelFactor;
            if (FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd01") || FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd03") || FeatureLocaleFilter.FeatureEnabled("HiddenStatAdd04")) {
                levelFactor = (int) (data.option.globalOptionLevelFactor ?? levelFactor);
            }
            ItemMetadataOption? option = !hasOption ? null : new ItemMetadataOption(
                StaticId: data.option.@static,
                StaticType: (ItemOptionMakeType) data.option.staticMakeType,
                RandomId: data.option.random,
                ItemOptionType: (ItemOptionMakeType) data.option.randomMakeType,
                ConstantId: data.option.constant,
                ConstantType: (ItemOptionMakeType) data.option.constantMakeType,
                LevelFactor: levelFactor,
                PickId: data.option.optionID);
            ItemMetadataMusic? music = data.property.type != 12 ? null : new ItemMetadataMusic(
                PlayCount: data.MusicScore.playCount,
                MasteryValue: data.MusicScore.masteryValue,
                MasteryValueMax: data.MusicScore.masteryValueMax,
                IsCustomNote: data.MusicScore.isCustomNote,
                NoteLengthMax: data.MusicScore.noteLengthMax,
                FileName: data.MusicScore.fileName,
                PlayTime: data.MusicScore.playTime);
            var housingCategory = HousingCategory.None;
            if (!string.IsNullOrEmpty(data.housing.categoryTag)) {
                string[] tags = data.housing.categoryTag.Split(',');
                housingCategory = Enum.Parse<HousingCategory>(tags[0]);
            }
            ItemMetadataHousing? housing = data.property.type != 6 ? null : new ItemMetadataHousing(
                TrophyId: data.housing.trophyID,
                TrophyLevel: data.housing.trophyLevel,
                InteriorLevel: data.housing.interiorLevel,
                HousingCategory: housingCategory,
                IsNotAllowedInBlueprint: data.housing.doNotInstallBlueprint,
                MaidId: data.maid?.maidID ?? 0,
                Filter: data.housing.filter,
                CategoryIndex: data.housing.categoryIndex);
            ItemMetadataInstall? install = data.property.type != 6 ? null : new ItemMetadataInstall(
                IsSolidCube: data.install.cubeProp == 1,
                FunctionId: data.install.funcCode,
                ObjectCubeId: data.install.objCode,
                IndoorPortal: data.install.indoor != 0,
                MapAttribute: Enum.TryParse<MapAttribute>(data.install.mapAttribute, true, out MapAttribute mapAttribute) ? mapAttribute : MapAttribute.none);

            ItemTag serverTag = ItemTag.None;
            if (!string.IsNullOrWhiteSpace(data.basic.stringTag)) {
                if (!played) {
                    serverTag = Enum.Parse<ItemTag>(data.basic.stringTag);
                } else if (!Enum.TryParse(data.basic.stringTag, out serverTag)) {
                    playedUnknown++;
                }
            }
            ItemTag tag = playedTags == null ? serverTag : PlayedClientItems.LockTag(serverTag, playedTags.GetValueOrDefault(id));
            if (tag != serverTag) lockTagsChanged++;
            var itemMetadata = new ItemMetadata(
                Id: id,
                Name: name,
                SlotNames: SlotNames(data, played),
                Mesh: data.ucc.mesh,
                DefaultHairs: hairList.ToArray(),
                Life: new ItemMetadataLife(
                    ExpirationDuration: expirationDuration,
                    ExpirationTimestamp: expirationTimestamp,
                    ExpirationType: data.life.expirationType is 1 or 2 ? data.life.expirationType : 0,
                    WeeksMonths: data.life.expirationType is 1 or 2 ? data.life.numberOfWeeksMonths : 0,
                    TermTag: termTag,
                    TermEnd: ItemTermTags.End(terms, termTag)
                ),
                Property: new ItemMetadataProperty(
                    IsSkin: data.property.skin,
                    SkinType: data.property.skinType,
                    SlotMax: data.property.slotMax,
                    Type: data.property.type,
                    SubType: data.property.subtype,
                    Category: data.property.category,
                    BlackMarketCategory: data.property.blackMarketCategory,
                    Tag: tag,
                    Group: data.property.itemGroup,
                    Collection: data.property.collection,
                    GearScore: data.property.gearScore,
                    PetId: data.pet.petID,
                    Ride: data.ride.rideMonster,
                    TradableCount: tradableCount,
                    TradableCountDeduction: tradableCountDeduction,
                    RepackCount: repackingLimitCount,
                    RepackConsumeCount: repackingItemConsumeCount,
                    RepackScrollIds: repackingScrollIds,
                    DisableDrop: data.property.disableDrop,
                    SocketId: ItemSocketRules.SocketId(data.property.socketDataId, data.property.skinType, skinSocketEnabled),
                    IsFragment: data.property.functionTags == "piece",
                    // A set lists a piece under its origin id when it has one (SetItemRules.SetKey), the played client's.
                    SetOptionIds: itemSetBonuses.GetValueOrDefault(SetItemRules.SetKey(id, SetOrigin(id, data)))?.ToArray() ?? [],
                    SellPrices: data.property.sell.price,
                    CustomSellPrices: data.property.sell.priceCustom,
                    ShopId: data.Shop?.systemShopID ?? 0,
                    LimitBreakMaxLevel: data.property.unlimitedEnchantMaxGrade
                ) {
                    Fusionable = data.fusion.fusionable != 0,
                    MoveDisable = moveDisableEnabled && data.property.moveDisable,
                    IconCode = data.property.iconCode,
                    Rank = data.property.rank,
                    Survival = data.property.survival != 0,
                    RemakeDisable = data.property.remakeDisable,
                    NotInPlayedClient = known != null && !known.Contains(id),
                },
                Customize: new ItemMetadataCustomize(
                    ColorPalette: data.customize.colorPalette,
                    DefaultColorIndex: data.customize.defaultColorIndex
                ),
                Limit: new ItemMetadataLimit(
                    Gender: (Gender) data.limit.genderLimit,
                    Level: data.limit.levelLimit,
                    TransferType: (TransferType) transferType,
                    TradeMaxRarity: data.limit.tradeLimitRank,
                    ShopSell: data.limit.shopSell,
                    EnableBreak: data.limit.enableBreak,
                    EnableEnchant: !data.limit.exceptEnchant,
                    EnableMeretMarket: data.limit.enableRegisterMeratMarket,
                    EnableSocketTransfer: data.limit.enableSocketTransfer,
                    RequireVip: data.limit.vip,
                    RequireWedding: data.limit.wedding,
                    GlamorForgeCount: itemExtractionTryCount.GetValueOrDefault(id),
                    JobLimits: data.limit.jobLimit.Select(job => (JobCode) job).ToArray(),
                    JobRecommends: data.limit.recommendJobs.Select(job => (JobCode) job).ToArray(),
                    // CItemData reads <PCBang PCBang="..."/> as a bool (itemdata.cpp:375).
                    RequirePcBang: (data.PCBang?.PCBangValue ?? 0) != 0,
                    // ItemLimit::disableJobLimit, read by ItemLimit::IsJobAllowed (itemdatastruct.cpp:694); null when empty.
                    DisableJobLimits: data.limit.disableJobLimit.Length == 0 ? null : data.limit.disableJobLimit.Select(job => (JobCode) job).ToArray()
                ),
                Skill: skill,
                Function: function,
                AdditionalEffects: data.AdditionalEffect.id
                .Zip(data.AdditionalEffect.level, (skillId, level) => new ItemMetadataAdditionalEffect(skillId, level, data.AdditionalEffect.dropEffect))
                .ToArray(),
                Option: option,
                Music: music,
                Housing: housing,
                Install: install,
                Decal: decal,
                Cap: cap,
                ClientOption: clientOptions.GetValueOrDefault(id)
            );

            if (playedTypes != null && playedTypes.TryGetValue(id, out (int Type, int SubType) playedType)) {
                ItemMetadataProperty clientTyped = PlayedClientItems.ClientType(itemMetadata.Property, playedType);
                if (clientTyped != itemMetadata.Property) {
                    itemMetadata = itemMetadata with { Property = clientTyped };
                    typesChanged++;
                }
            }

            if (playedRanks != null && playedRanks.TryGetValue(id, out int clientRank)) {
                itemMetadata = itemMetadata with { Property = itemMetadata.Property with { ClientRank = clientRank } };
                clientRanks++;
                if (itemMetadata.Property.Rank != clientRank) clientRanksDiffer++;
            }

            // A badge's gem data id: the played client's when it is given (an item it names none for sends its id),
            // else the data pack's <gem property>.
            int gemId = playedGemIds != null ? playedGemIds.GetValueOrDefault(id)
                : int.TryParse(data.gem.property, out int packGemId) ? packGemId : 0;
            if (gemId > 0) {
                itemMetadata = itemMetadata with { Property = itemMetadata.Property with { GemId = gemId } };
                gemIds++;
                if (gemId != id) gemIdsDiffer++;
            }
            return itemMetadata;
        }

        EquipSlot[] SlotNames(ItemData data, bool played) {
            var slots = new List<EquipSlot>();
            foreach (Slot slot in data.slots.slot.Where(slot => !string.IsNullOrEmpty(slot.name))) {
                if (!played) {
                    slots.Add(Enum.Parse<EquipSlot>(slot.name, true));
                } else if (Enum.TryParse(slot.name, true, out EquipSlot equipSlot)) {
                    slots.Add(equipSlot);
                } else {
                    playedUnknown++;
                }
            }
            return slots.ToArray();
        }
    }

    // The <environment> the played client keeps of each item of its item data that include takes (the items the
    // data folder's pack lacks, or the client box items), null for one with no environment the client keeps. When
    // the files hold an id twice the first one kept stays, as CItemDataTable::LoadItemDataFile inserts into its item
    // map (itemdatatable.cpp:743).
    private IEnumerable<(int Id, XmlElement? Environment)> PlayedEnvironments(Func<int, bool> include, Func<XmlElement, bool> available) {
        var result = new SortedDictionary<int, XmlElement?>();
        foreach (PackFileEntry file in playedReader!.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
            XmlNodeList? items = playedReader.GetXmlDocument(file).DocumentElement?.SelectNodes("item");
            if (items == null) {
                continue;
            }
            foreach (XmlElement item in items.OfType<XmlElement>()) {
                if (!int.TryParse(item.GetAttribute("id"), out int id) || id == 0 || !include(id)
                    || result.GetValueOrDefault(id) != null) {
                    continue;
                }
                result[id] = PlayedNpcStats.SelectEnvironment(item, available,
                    feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
            }
        }
        return result.Select(entry => (entry.Key, entry.Value));
    }

    // The points of a model part's <userrotation> rows (ModelPart load, itemdatastruct.cpp:332-360): each row of axis
    // x, y or z resizes the list to the count of its comma separated defaults, the entries it keeps keeping their
    // values and new ones at 0, then sets that axis of each entry. A row of another axis is skipped.
    internal static Vector3[] CapPoints(IEnumerable<Slot.UserRotation> rotations) {
        var points = new List<Vector3>();
        foreach (Slot.UserRotation rotation in rotations) {
            int axis = rotation.axis?.ToLowerInvariant() switch { "x" => 0, "y" => 1, "z" => 2, _ => -1 };
            if (axis < 0) {
                continue;
            }
            float[] values = rotation.@default ?? [];
            if (points.Count > values.Length) {
                points.RemoveRange(values.Length, points.Count - values.Length);
            }
            while (points.Count < values.Length) {
                points.Add(Vector3.Zero);
            }
            for (int i = 0; i < values.Length; i++) {
                Vector3 point = points[i];
                point[axis] = values[i];
                points[i] = point;
            }
        }
        return points.ToArray();
    }

    // The played client's item models (itemmodel/<nnn>.xml) by id; when the files hold an id twice the later one
    // is kept.
    private Dictionary<int, XmlElement> PlayedModels() {
        var models = new Dictionary<int, XmlElement>();
        foreach (PackFileEntry file in playedReader!.Files.Where(file => file.Name.StartsWith(ItemModelFolder, StringComparison.OrdinalIgnoreCase))) {
            XmlNodeList? entries = playedReader.GetXmlDocument(file).DocumentElement?.SelectNodes("ItemModel");
            if (entries == null) {
                continue;
            }
            foreach (XmlElement model in entries.OfType<XmlElement>()) {
                if (int.TryParse(model.GetAttribute("id"), out int id)) {
                    models[id] = model;
                }
            }
        }
        return models;
    }

    private const string ItemModelFolder = "itemmodel/";

    // The item ids an attribute of a played client table's rows lists (comma separated), for the ingest's counts.
    private HashSet<int> PlayedTableIds(string fileName, string element, string attribute, Func<XmlElement, bool> available) {
        var ids = new HashSet<int>();
        XmlNodeList? rows = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, fileName)?.DocumentElement?.SelectNodes(element);
        if (rows == null) {
            return ids;
        }
        foreach (XmlElement row in rows.OfType<XmlElement>().Where(available)) {
            foreach (string value in row.GetAttribute(attribute).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
                if (int.TryParse(value, out int id)) {
                    ids.Add(id);
                }
            }
        }
        return ids;
    }
}
