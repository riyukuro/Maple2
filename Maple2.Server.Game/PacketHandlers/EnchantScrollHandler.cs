using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using static Maple2.Model.Error.EnchantScrollError;

namespace Maple2.Server.Game.PacketHandlers;

public class EnchantScrollHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.EnchantScroll;

    private enum Command : byte {
        Preview = 1,
        Enchant = 2,
        Manufacture = 4,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public TableMetadataStorage TableMetadata { private get; init; } = null!;
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Preview:
                HandlePreview(session, packet);
                return;
            case Command.Enchant:
                HandleEnchant(session, packet);
                return;
            case Command.Manufacture:
                HandleManufacture(session, packet);
                return;
        }
    }

    private void HandlePreview(GameSession session, IByteReader packet) {
        long scrollUid = packet.ReadLong();
        long itemUid = packet.ReadLong();

        if (!TryGetMetadata(session, scrollUid, out EnchantScrollMetadata? metadata)) {
            session.Send(EnchantScrollPacket.Error(s_enchantscroll_invalid_scroll));
            return;
        }

        Item? item = session.Item.Inventory.Get(itemUid);
        if (item == null) {
            session.Send(EnchantScrollPacket.Error(s_enchantscroll_invalid_item));
            return;
        }

        EnchantScrollError error = IsCompatibleScroll(item, metadata);
        if (error != s_enchantscroll_ok) {
            session.Send(EnchantScrollPacket.Error(error));
            return;
        }

        Dictionary<BasicAttribute, BasicOption> minOptions;
        Dictionary<BasicAttribute, BasicOption> maxOptions;
        if (metadata.Type == EnchantScrollType.Random) {
            int minRoll = Math.Max(metadata.Enchants.Min(), item.Enchant?.Enchants ?? 0);
            minOptions = GetCumulativeEnchant(session, item, minRoll).BasicOptions;
            maxOptions = GetCumulativeEnchant(session, item, metadata.Enchants.Max()).BasicOptions;
        } else {
            minOptions = GetCumulativeEnchant(session, item, metadata.Enchants.Max()).BasicOptions;
            maxOptions = minOptions;
        }

        session.Send(EnchantScrollPacket.Preview(item, metadata.Type, minOptions, maxOptions));
    }

    private void HandleEnchant(GameSession session, IByteReader packet) {
        long scrollUid = packet.ReadLong();
        long itemUid = packet.ReadLong();

        Item? item;
        ItemEnchant enchant;
        bool disableBreak;
        lock (session.Item) {
            if (!TryGetMetadata(session, scrollUid, out EnchantScrollMetadata? metadata)) {
                session.Send(EnchantScrollPacket.Error(s_enchantscroll_invalid_scroll));
                return;
            }

            item = session.Item.Inventory.Get(itemUid);
            if (item == null) {
                session.Send(EnchantScrollPacket.Error(s_enchantscroll_invalid_item));
                return;
            }

            EnchantScrollError error = IsCompatibleScroll(item, metadata);
            if (error != s_enchantscroll_ok) {
                session.Send(EnchantScrollPacket.Error(error));
                return;
            }

            // An expired scroll is not taken.
            if (session.Item.Inventory.Get(scrollUid)?.IsExpired() != false) {
                session.Send(EnchantScrollPacket.Error(s_enchantscroll_invalid_scroll));
                return;
            }

            // The scroll says so before it is used (s_enchantscroll_desc_disable_break): the item can no longer be
            // dismantled. The flag is part of the transfer, which the answer's item carries.
            disableBreak = metadata.DisableBreak;
            enchant = item.Enchant?.Clone() ?? new ItemEnchant();
            int enchantLevel = RollEnchant(metadata, Random.Shared);
            // Ensure that you cannot randomize an enchant lower than current item.
            if (enchantLevel > enchant.Enchants) {
                ItemEnchant computed = GetCumulativeEnchant(session, item, enchantLevel);
                enchant.Enchants = computed.Enchants;
                // A grade change starts the Peachy exp toward the next grade over: the client's level change clears
                // it (CItemEnchantInfo::IncreaseLevel, ClearCharge; itemenchantinfo.cpp:70).
                enchant.EnchantExp = 0;
                enchant.BasicOptions.Clear();
                foreach ((BasicAttribute attribute, BasicOption option) in computed.BasicOptions) {
                    enchant.BasicOptions[attribute] = option;
                }
            }
        }

        // The scroll's take, the item's new grade and its mark are stored in one transaction, or none of them. Before,
        // they waited for the next session save.
        if (!StoredGift.Give(session, [], [(scrollUid, 1)],
                alsoSave: db => SaveEnchanted(session, db, item, enchant, disableBreak),
                afterCommit: () => {
                    item.Enchant = enchant;
                    if (disableBreak && item.Transfer != null) {
                        item.Transfer.DisableBreak = true;
                    }
                }, writeBack: db => StoredGift.WriteItemBack(session, db, item))) {
            session.Send(EnchantScrollPacket.Error(s_enchantscroll_invalid_scroll));
            return;
        }

        session.Send(EnchantScrollPacket.Enchant(item));
    }

    // Writes the item with its new enchant and, for such a scroll, the mark against dismantling; memory follows at the
    // commit.
    private static bool SaveEnchanted(GameSession session, GameStorage.Request db, Item item, ItemEnchant enchant, bool disableBreak) {
        lock (session.Item) {
            if (session.Item.Inventory.Get(item.Uid) != item) {
                return false;
            }
            ItemEnchant? before = item.Enchant;
            ItemTransfer? transfer = item.Transfer;
            bool marked = transfer?.DisableBreak ?? false;
            item.Enchant = enchant;
            if (transfer != null) {
                transfer.DisableBreak = marked || disableBreak;
            }
            try {
                return db.SaveItems(session.CharacterId, item);
            } finally {
                item.Enchant = before;
                if (transfer != null) {
                    transfer.DisableBreak = marked;
                }
            }
        }
    }

    // The grade an enchant gives: weighted by the server table's successProp (one weight per grade; the random
    // scrolls' weights, e.g. 4970,3600,1000,500,90,40 for +6..+11), or equally likely when the data has no weights.
    public static int RollEnchant(EnchantScrollMetadata metadata, Random random) {
        int[] enchants = metadata.Enchants;
        int[]? rates = metadata.Rates;
        if (rates == null || rates.Length != enchants.Length || rates.Any(rate => rate < 0)) {
            return enchants[random.Next(enchants.Length)];
        }
        long total = rates.Sum(rate => (long) rate);
        if (total <= 0) {
            return enchants[random.Next(enchants.Length)];
        }
        long roll = random.NextInt64(total);
        for (int i = 0; i < enchants.Length; i++) {
            roll -= rates[i];
            if (roll < 0) {
                return enchants[i];
            }
        }
        return enchants[^1];
    }

    private static EnchantScrollError IsCompatibleScroll(Item item, EnchantScrollMetadata metadata) {
        if (item.Metadata.Limit.Level < metadata.MinLevel || item.Metadata.Limit.Level > metadata.MaxLevel) {
            return s_enchantscroll_invalid_level;
        }
        if (!metadata.ItemTypes.Contains(item.Type.Type)) {
            return s_enchantscroll_invalid_slot;
        }
        if (!metadata.Rarities.Contains(item.Rarity)) {
            return s_enchantscroll_invalid_rank;
        }
        // A scroll that only sets grade 0 gets its own answer (string 2937, uienchantscrolldialog.cpp:299 maps result 8).
        // It is tested before the grade check, which every item meets for a grade-0 scroll.
        if (metadata.Enchants is [0]) {
            return s_enchantscroll_not_breaking_item;
        }
        if ((item.Enchant?.Enchants ?? 0) >= metadata.Enchants.Max()) {
            return s_enchantscroll_invalid_grade;
        }

        return s_enchantscroll_ok;
    }

    private static ItemEnchant GetCumulativeEnchant(GameSession session, Item item, int targetLevel) {
        var cumulative = new ItemEnchant();
        for (int i = 1; i <= targetLevel; i++) {
            ItemEnchant levelEnchant = ItemEnchantManager.GetEnchant(session, item, i);
            foreach ((BasicAttribute attribute, BasicOption option) in levelEnchant.BasicOptions) {
                if (cumulative.BasicOptions.TryGetValue(attribute, out BasicOption existing)) {
                    cumulative.BasicOptions[attribute] = existing + option;
                } else {
                    cumulative.BasicOptions[attribute] = option;
                }
            }
        }
        cumulative.Enchants = targetLevel;
        return cumulative;
    }

    private bool TryGetMetadata(GameSession session, long scrollUid, [NotNullWhen(true)] out EnchantScrollMetadata? metadata) {
        Item? scroll = session.Item.Inventory.Get(scrollUid);
        if (scroll == null) {
            metadata = null;
            return false;
        }

        if (scroll.Metadata.Function?.Type != ItemFunction.EnchantScroll) {
            metadata = null;
            return false;
        }
        if (!int.TryParse(scroll.Metadata.Function.Parameters, out int enchantId)) {
            metadata = null;
            return false;
        }
        if (!TableMetadata.EnchantScrollTable.Entries.TryGetValue(enchantId, out metadata)) {
            return false;
        }

        // Extra sanity check on enchant scroll data.
        return metadata.Enchants.Length > 0 && metadata.ItemTypes.Length > 0 && metadata.Rarities.Length > 0;
    }

    // Client UIMasteryDialog::OnCastingFinished: a magic scroll recipe (craft kind 1, CEnchantScrollRecipe) of
    // the mastery window's scroll tab finished casting; a mastery recipe (kind 0) goes through Mastery 2. The
    // client sends one of these per craft of a repeat and checks the meso and the ingredients itself first
    // (CraftMagicScroll, GetMaxCraftCount kind 1), so a refusal here gets no answer.
    // The scroll tab is there only with MagicScroll01 on, and each of its sub-tabs (the recipe's recipeType 1-4,
    // CEnchantScrollTable::FindRecipes) only with its own feature (UIMasteryDialog::FUN_140eb86b0, :1844-1853).
    public const string MagicScrollFeature = "MagicScroll01";
    // The scroll tab has slots 1-10 with EnchantExpansion01 on and 1-6 with it off (UIMasteryDialog ctor, :365, and
    // GetSelectedMagicScrollSlot, :1763, which caps the slot); the list shows only the selected slot's recipes.
    public const string ExpansionFeature = "EnchantExpansion01";
    public const int SlotsWithoutExpansion = 6;

    public static string? TabFeature(int recipeType) => recipeType switch {
        1 => "EnchantScrollTab01",
        2 => "RestoreScrollTab01",
        3 => "FractoScrollTab01",
        4 => "ProtectedScrollTab01",
        _ => null,
    };

    private void HandleManufacture(GameSession session, IByteReader packet) {
        int recipeId = packet.ReadInt();
        if (!TableMetadata.EnchantScrollRecipeTable.Entries.TryGetValue(recipeId, out EnchantScrollRecipeTable.Entry? recipe)) {
            return;
        }
        FeatureTable features = session.ServerTableMetadata.FeatureTable;
        if (!features.IsOn(MagicScrollFeature) || TabFeature(recipe.RecipeType) is { } tab && !features.IsOn(tab)
            || recipe.Slot > SlotsWithoutExpansion && !features.IsOn(ExpansionFeature)) {
            return;
        }

        // The rewards are made by the field; nothing is taken without one.
        if (session.Field == null) {
            return;
        }

        // The meso is taken first and given back when the ingredients are short, so a meso change on another
        // thread cannot leave the ingredients taken and the meso not.
        if (!session.Currency.TryTakeMeso(recipe.RequiredMeso, notify: false)) {
            return;
        }

        // The ingredients are counted as the client counts them (a tag by any item of the tag, an id at any rank);
        // locked and expired items are not taken. The meso, the ingredients and the rewards' rows are stored in one
        // transaction (StoredGift). Before, the rewards were written after the take's own save, so a crash or a failed
        // write in between lost them with the price paid.
        Dictionary<long, int>? ingredients = session.Item.Inventory.PickCraftIngredients(recipe.RequiredItems);
        List<ItemComponent> rewards = (recipe.RewardScroll == null ? recipe.RewardItems : recipe.RewardItems.Prepend(recipe.RewardScroll)).ToList();
        List<Item> items = rewards
            .Select(reward => session.Field.ItemDrop.CreateItem(reward.ItemId, reward.Rarity, reward.Amount))
            .OfType<Item>()
            .ToList();
        // Nothing is taken when the ingredients are not there or a reward cannot be made: the price is for all of them.
        if (ingredients == null || items.Count == 0 || items.Count < rewards.Count) {
            session.Currency.ReturnMeso(recipe.RequiredMeso);
            return;
        }
        List<(int, short)> given = items.Select(item => (item.Id, (short) item.Rarity)).ToList();
        StoredGift? gift = StoredGift.Store(session, items, ingredients.Select(pair => (pair.Key, pair.Value)).ToList(),
            undo: () => session.Currency.ReturnMeso(recipe.RequiredMeso));
        if (gift == null) {
            return;
        }
        session.Currency.NotifyMeso();
        gift.Hand();

        // Client OnEnchantScroll mode 4: the notice of the items made, then the mastery window is refreshed.
        session.Send(EnchantScrollPacket.Reward(given));
    }
}
