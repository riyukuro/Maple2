using Maple2.Database.Context;
using Maple2.Model.Common;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

/// <summary>The tables with the numbers the clients show too (fees, limits, upgrade costs, experience, guild and dungeon
/// rows). They are the ones a running server can read again.</summary>
public sealed record BalanceRows(
    ConstantsTable Constants,
    ExpTable Exp,
    PetExpTable PetExp,
    PetEvolutionTable PetEvolution,
    GemstoneUpgradeTable Gemstone,
    LapenshardUpgradeTable Lapenshard,
    MasteryRecipeTable Recipes,
    AutoActionTable AutoActions,
    PremiumClubTable PremiumClub,
    DungeonRoomTable Dungeons,
    GuildTable Guild) {

    /// <summary>The rows as they are in the database now. Throws when one of them is not there or does not read; nothing
    /// is changed by it.</summary>
    public static BalanceRows Read(TableMetadataStorage tables, ServerTableMetadataStorage serverTables) =>
        tables.ReadBalance(serverTables.ReadConstants());

    /// <summary>From here on the storages give these tables. Whoever holds an older one goes on with it.</summary>
    public void Use(TableMetadataStorage tables, ServerTableMetadataStorage serverTables) {
        tables.UseBalance(this);
        serverTables.UseConstants(Constants);
    }
}

public partial class TableMetadataStorage {
    private readonly MetadataContext context;

    internal BalanceRows ReadBalance(ConstantsTable constants) => new(
        constants,
        Retrieve<ExpTable>(context, TableNames.EXP).Value,
        Retrieve<PetExpTable>(context, TableNames.PET_EXP).Value,
        Retrieve<PetEvolutionTable>(context, TableNames.PET_EVOLUTION).Value,
        Retrieve<GemstoneUpgradeTable>(context, TableNames.ITEM_GEMSTONE_UPGRADE).Value,
        Retrieve<LapenshardUpgradeTable>(context, TableNames.ITEM_LAPENSHARD_UPGRADE).Value,
        Retrieve<MasteryRecipeTable>(context, TableNames.MASTERY_RECIPE).Value,
        Retrieve<AutoActionTable>(context, TableNames.AUTO_ACTION).Value,
        Retrieve<PremiumClubTable>(context, TableNames.VIP).Value,
        Retrieve<DungeonRoomTable>(context, TableNames.DUNGEON_ROOM).Value,
        Retrieve<GuildTable>(context, TableNames.GUILD).Value);

    internal void UseBalance(BalanceRows rows) {
        expTable = new Lazy<ExpTable>(rows.Exp);
        petExpTable = new Lazy<PetExpTable>(rows.PetExp);
        petEvolutionTable = new Lazy<PetEvolutionTable>(rows.PetEvolution);
        gemstoneUpgradeTable = new Lazy<GemstoneUpgradeTable>(rows.Gemstone);
        lapenshardUpgradeTable = new Lazy<LapenshardUpgradeTable>(rows.Lapenshard);
        masteryRecipeTable = new Lazy<MasteryRecipeTable>(rows.Recipes);
        autoActionTable = new Lazy<AutoActionTable>(rows.AutoActions);
        premiumClubTable = new Lazy<PremiumClubTable>(rows.PremiumClub);
        dungeonRoomTable = new Lazy<DungeonRoomTable>(rows.Dungeons);
        guildTable = new Lazy<GuildTable>(rows.Guild);
    }
}

public partial class ServerTableMetadataStorage {
    private readonly MetadataContext context;

    internal ConstantsTable ReadConstants() => Retrieve<ConstantsTable>(context, ServerTableNames.CONSTANTS).Value;

    internal void UseConstants(ConstantsTable constants) => constantsTable = new Lazy<ConstantsTable>(constants);
}
