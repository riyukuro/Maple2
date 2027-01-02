using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

internal class Account {
    public long Id { get; set; }
    public required string Username { get; set; }
    public required string Password { get; set; }
    // TODO: Add list of MachineId and IP addresses used to login
    public Guid MachineId { get; set; }
    public int MaxCharacters { get; set; }
    public int PrestigeLevel { get; set; }
    public int PrestigeLevelsGained { get; set; }
    public long PrestigeExp { get; set; }
    public long PrestigeCurrentExp { get; set; }
    public IList<PrestigeMission> PrestigeMissions { get; set; } = [];
    public IList<int> PrestigeRewardsClaimed { get; set; } = [];
    public long PremiumTime { get; set; }
    public long Birthday { get; set; }
    public IList<int> PremiumRewardsClaimed { get; set; } = []; // TODO: clear list on daily reset
    // Null when the account bought no limited VIP goods.
    public IList<VipGoodsPurchase>? VipGoodsPurchases { get; set; }
    // Null when no payback month is counted.
    public PaybackMonth? Payback { get; set; }
    // Null when no PC bang day is counted.
    public PcBangDay? PcBang { get; set; }
    public required AccountCurrency Currency { get; set; }
    public required MarketLimits MarketLimits { get; set; }

    public int SurvivalLevel { get; set; }
    public long SurvivalExp { get; set; }
    public int SurvivalSilverLevelRewardClaimed { get; set; }
    public int SurvivalGoldLevelRewardClaimed { get; set; }
    public bool ActiveGoldPass { get; set; }
    public int SurvivalSeason { get; set; }
    public long UnitedRewardResetCharacterId { get; set; }
    public long UnitedRewardResetExpiry { get; set; }

    public DateTime CreationTime { get; set; }
    public DateTime LastModified { get; init; }

    public bool Online { get; set; }
    // The account's session generation: each entry adds one in its load (GameStorage.ClaimSession), and a session's
    // save writes only while it is still its own (HoldsSession). Not in the game model: only those two write it.
    public long SessionGen { get; set; }
    public string Permissions { get; set; } = string.Empty;

    public ICollection<Character>? Characters { get; set; }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Account?(Maple2.Model.Game.Account? other) {
        if (other == null) {
            return null;
        }

        return new Account {
            LastModified = other.LastModified,
            Id = other.Id,
            Username = other.Username,
            Password = string.Empty,
            MachineId = other.MachineId,
            MaxCharacters = other.MaxCharacters,
            PrestigeLevel = other.PrestigeLevel,
            PrestigeLevelsGained = other.PrestigeLevelsGained,
            PrestigeExp = other.PrestigeExp,
            PrestigeCurrentExp = other.PrestigeCurrentExp,
            PrestigeRewardsClaimed = other.PrestigeRewardsClaimed.ToList(),
            PrestigeMissions = other.PrestigeMissions.Select(mission => new PrestigeMission {
                Id = mission.Id,
                GainedLevels = mission.GainedLevels,
                Awarded = mission.Awarded,
            }).ToList(),
            PremiumTime = other.PremiumTime,
            Birthday = other.Birthday,
            PremiumRewardsClaimed = other.PremiumRewardsClaimed.ToList(),
            VipGoodsPurchases = other.VipGoodsPurchases.Count == 0 ? null : other.VipGoodsPurchases.Select(purchase => new VipGoodsPurchase {
                GoodsId = purchase.GoodsId,
                Count = purchase.Count,
                LastPurchase = purchase.LastPurchase,
            }).ToList(),
            Payback = other.Payback == null ? null : new PaybackMonth {
                Month = other.Payback.Month,
                Spent = other.Payback.Spent,
                StartLevel = other.Payback.StartLevel,
            },
            PcBang = other.PcBang == null ? null : new PcBangDay {
                Day = other.PcBang.Day,
                PlayMs = other.PcBang.PlayMs,
                Claimed = other.PcBang.Claimed,
                Gifts = other.PcBang.Gifts.ToList(),
            },
            Currency = new AccountCurrency(),
            MarketLimits = new MarketLimits {
                MesoListed = other.MesoMarketListed,
                MesoPurchased = other.MesoMarketPurchased,
            },
            SurvivalLevel = other.SurvivalLevel,
            SurvivalExp = other.SurvivalExp,
            SurvivalSilverLevelRewardClaimed = other.SurvivalSilverLevelRewardClaimed,
            SurvivalGoldLevelRewardClaimed = other.SurvivalGoldLevelRewardClaimed,
            ActiveGoldPass = other.ActiveGoldPass,
            SurvivalSeason = other.SurvivalSeason,
            UnitedRewardResetCharacterId = other.UnitedRewardResetCharacterId,
            UnitedRewardResetExpiry = other.UnitedRewardResetExpiry,
            Online = other.Online,
            Permissions = other.AdminPermissions.ToString(),
        };
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Maple2.Model.Game.Account?(Account? other) {
        if (other == null) {
            return null;
        }

        return new Maple2.Model.Game.Account {
            LastModified = other.LastModified,
            Id = other.Id,
            Username = other.Username,
            MachineId = other.MachineId,
            MaxCharacters = other.MaxCharacters,
            PrestigeLevel = other.PrestigeLevel,
            PrestigeLevelsGained = other.PrestigeLevelsGained,
            PrestigeExp = other.PrestigeExp,
            PrestigeCurrentExp = other.PrestigeCurrentExp,
            PrestigeRewardsClaimed = other.PrestigeRewardsClaimed,
            PrestigeMissions = other.PrestigeMissions.Select(mission => new Maple2.Model.Game.PrestigeMission(mission.Id) {
                GainedLevels = mission.GainedLevels,
                Awarded = mission.Awarded,
            }).ToList(),
            PremiumTime = other.PremiumTime,
            Birthday = other.Birthday,
            PremiumRewardsClaimed = other.PremiumRewardsClaimed,
            VipGoodsPurchases = other.VipGoodsPurchases?.Select(purchase => new Maple2.Model.Game.VipGoodsPurchase {
                GoodsId = purchase.GoodsId,
                Count = purchase.Count,
                LastPurchase = purchase.LastPurchase,
            }).ToList() ?? [],
            Payback = other.Payback == null ? null : new Maple2.Model.Game.PaybackRecord(other.Payback.Month, other.Payback.Spent, other.Payback.StartLevel),
            PcBang = other.PcBang == null ? null : new Maple2.Model.Game.PcBangRecord(other.PcBang.Day, other.PcBang.PlayMs, other.PcBang.Claimed, other.PcBang.Gifts?.ToList() ?? []),
            MesoMarketListed = other.MarketLimits.MesoListed,
            MesoMarketPurchased = other.MarketLimits.MesoPurchased,
            SurvivalLevel = other.SurvivalLevel,
            SurvivalExp = other.SurvivalExp,
            SurvivalSilverLevelRewardClaimed = other.SurvivalSilverLevelRewardClaimed,
            SurvivalGoldLevelRewardClaimed = other.SurvivalGoldLevelRewardClaimed,
            ActiveGoldPass = other.ActiveGoldPass,
            SurvivalSeason = other.SurvivalSeason,
            UnitedRewardResetCharacterId = other.UnitedRewardResetCharacterId,
            UnitedRewardResetExpiry = other.UnitedRewardResetExpiry,
            Online = other.Online,
            AdminPermissions = PermissionsOf(other.Permissions),
        };
    }

    // A row written by hand, or before the column existed, can have an empty value, or one that is no permission (any
    // more): that account has none, and its characters can still be played.
    // The parse also takes a number, with any bits: "-1" would be every permission there is. A value with a bit that is no
    // permission is not one of ours, so none of its bits count.
    public static AdminPermissions PermissionsOf(string? stored) {
        if (!Enum.TryParse(stored, true, out AdminPermissions permissions)) {
            return AdminPermissions.None;
        }
        return permissions == AdminPermissions.Admin || (permissions & ~SinglePermissions) == 0 ? permissions : AdminPermissions.None;
    }

    private static readonly AdminPermissions SinglePermissions = Enum.GetValues<AdminPermissions>()
        .Where(permission => permission != AdminPermissions.Admin)
        .Aggregate(AdminPermissions.None, (all, permission) => all | permission);

    public static void Configure(EntityTypeBuilder<Account> builder) {
        builder.ToTable("account");
        builder.HasKey(account => account.Id);
        builder.Property(account => account.Username).IsRequired();
        builder.HasIndex(account => account.Username).IsUnique();
        builder.Property(account => account.Password).IsRequired().HasMaxLength(255).HasColumnType("varchar(255)");
        builder.Property(account => account.MaxCharacters).HasDefaultValue(Constant.DefaultMaxCharacters);
        builder.HasMany(account => account.Characters);
        builder.Property(account => account.Currency).HasJsonConversion().IsRequired();
        builder.Property(account => account.MarketLimits).HasJsonConversion().IsRequired();
        builder.Property(account => account.PremiumRewardsClaimed).HasJsonConversion();
        builder.Property(account => account.VipGoodsPurchases).HasJsonConversion();
        builder.Property(account => account.Payback).HasJsonConversion();
        builder.Property(account => account.PcBang).HasJsonConversion();
        builder.Property(account => account.PrestigeMissions).HasJsonConversion();
        builder.Property(account => account.PrestigeRewardsClaimed).HasJsonConversion();

        builder.Property(account => account.LastModified).IsRowVersion();
        IMutableProperty creationTime = builder.Property(account => account.CreationTime)
            .ValueGeneratedOnAdd().Metadata;
        creationTime.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }
}

internal class AccountCurrency {
    public long Meret { get; set; }
    public long GameMeret { get; set; }
    public long MesoToken { get; set; }
}

internal class MarketLimits {
    public int MesoListed { get; set; }
    public int MesoPurchased { get; set; }
}

internal class VipGoodsPurchase {
    public int GoodsId { get; set; }
    public int Count { get; set; }
    public long LastPurchase { get; set; }
}

internal class PaybackMonth {
    public int Month { get; set; }
    public long Spent { get; set; }
    public int StartLevel { get; set; }
}

internal class PcBangDay {
    public int Day { get; set; }
    public long PlayMs { get; set; }
    public int Claimed { get; set; }
    public IList<int>? Gifts { get; set; }
}

internal class PrestigeMission {
    public long Id { get; set; }
    public long GainedLevels { get; set; }
    public bool Awarded { get; set; }
}
