using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Extensions;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

internal class Character {
    public long AccountId { get; set; }
    public long Id { get; set; }
    public required string Name { get; set; }
    public Gender Gender { get; set; }
    public Job Job { get; set; }
    public short Level { get; set; }
    public SkinColor SkinColor { get; set; }
    public int MapId { get; set; }
    public int ReturnMapId { get; set; }
    public short Channel { get; set; }
    public short ReturnChannel { get; set; }
    public MentorRole MentorRole { get; set; }
    public required Experience Experience { get; set; }
    public required Profile Profile { get; set; }
    public required Cooldown Cooldown { get; set; }
    public required CharacterCurrency Currency { get; set; }
    public required Mastery Mastery { get; set; }
    public DateTime DeleteTime { get; set; }
    public DateTime CreationTime { get; set; }
    public DateTime LastModified { get; init; }

    // The character's cooldowns and daily counts, as the row stores them (also written alone by SaveCooldown).
    public static Cooldown CooldownOf(Maple2.Model.Game.Character other) {
        return new Cooldown {
            Doctor = other.DoctorCooldown,
            Storage = other.StorageCooldown,
            AbilityReset = other.AbilityResetTime,
            PetFusionCount = other.PetFusionCount,
            PetFusionTime = other.PetFusionTime,
            MassiveExtraRewardCount = other.MassiveExtraRewardCount,
            MassiveExtraRewardTime = other.MassiveExtraRewardTime,
            ConstructExpCount = other.ConstructExpCount,
            ConstructExpTime = other.ConstructExpTime,
            GuildPvpRewardDay = other.GuildPvpRewardDay,
            GuildPvpRewardCount = other.GuildPvpRewardCount,
            MissionAttackCount = other.MissionAttackCount,
            MissionAttackTime = other.MissionAttackTime,
            FieldQuestGrant = other.FieldQuestGrantTime,
            MissionPointGrant = other.MissionPointGrantTime,
            DailyMissionGrant = other.DailyMissionGrantTime,
            WeddingMissionGrant = other.WeddingMissionGrantTime,
        };
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Character?(Maple2.Model.Game.Character? other) {
        return other == null ? null : new Character {
            LastModified = other.LastModified,
            AccountId = other.AccountId,
            Id = other.Id,
            Name = other.Name,
            Gender = other.Gender,
            Job = other.Job,
            Level = other.Level,
            SkinColor = other.SkinColor,
            MapId = other.MapId,
            ReturnMapId = other.ReturnMaps.Peek(),
            Experience = new Experience {
                Exp = other.Exp,
                RestExp = other.RestExp,
                Abilities = other.Abilities.ToArray(),
            },
            Profile = new Profile {
                Motto = other.Motto,
                Picture = other.Picture,
                Title = other.Title,
                Insignia = other.Insignia,
                SkinTabStart = other.SkinTabStart,
                SkinTabEnd = other.SkinTabEnd,
                ChampionSeasonId = other.ChampionSeasonId,
                ChampionGuildId = other.ChampionGuildId,
                ChampionGuildName = other.ChampionGuildName,
                ReturnX = other.ReturnPosition.X,
                ReturnY = other.ReturnPosition.Y,
                ReturnZ = other.ReturnPosition.Z,
                DispatchToMapId = other.Dispatch?.ToMapId ?? 0,
                DispatchFromMapId = other.Dispatch?.FromMapId ?? 0,
                DispatchX = other.Dispatch?.Position.X ?? 0,
                DispatchY = other.Dispatch?.Position.Y ?? 0,
                DispatchZ = other.Dispatch?.Position.Z ?? 0,
            },
            Cooldown = CooldownOf(other),
            Currency = new CharacterCurrency(),
            Mastery = new Mastery() {
                Alchemy = other.Mastery.Alchemy,
                Cooking = other.Mastery.Cooking,
                Farming = other.Mastery.Farming,
                Fishing = other.Mastery.Fishing,
                Foraging = other.Mastery.Foraging,
                Handicrafts = other.Mastery.Handicrafts,
                Smithing = other.Mastery.Smithing,
                Instrument = other.Mastery.Instrument,
                Mining = other.Mastery.Mining,
                PetTaming = other.Mastery.PetTaming,
                Ranching = other.Mastery.Ranching,
            },
            DeleteTime = other.DeleteTime.FromEpochSeconds(),
            Channel = other.Channel,
            ReturnChannel = other.ReturnChannel,
            MentorRole = other.MentorRole,
        };
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Maple2.Model.Game.Character?(Character? other) {
        return other == null ? null : new Maple2.Model.Game.Character {
            LastModified = other.LastModified,
            LastOnlineTime = other.LastModified.ToEpochSeconds(),
            AccountId = other.AccountId,
            Id = other.Id,
            Name = other.Name,
            CreationTime = other.CreationTime.ToEpochSeconds(),
            Gender = other.Gender,
            Job = other.Job,
            Level = other.Level,
            SkinColor = other.SkinColor,
            Exp = other.Experience.Exp,
            RestExp = other.Experience.RestExp,
            Abilities = other.Experience.Abilities?.ToList() ?? [],
            MapId = other.MapId,
            ReturnMaps = new LimitedStack<int>(3, other.ReturnMapId),
            Mastery = other.Mastery,
            Motto = other.Profile.Motto,
            Picture = other.Profile.Picture,
            Title = other.Profile.Title,
            Insignia = other.Profile.Insignia,
            SkinTabStart = other.Profile.SkinTabStart,
            SkinTabEnd = other.Profile.SkinTabEnd,
            ChampionSeasonId = other.Profile.ChampionSeasonId,
            ChampionGuildId = other.Profile.ChampionGuildId,
            ChampionGuildName = other.Profile.ChampionGuildName ?? string.Empty,
            ReturnPosition = new System.Numerics.Vector3(other.Profile.ReturnX, other.Profile.ReturnY, other.Profile.ReturnZ),
            Dispatch = other.Profile.DispatchToMapId == 0 ? null : new Maple2.Model.Game.DispatchOrigin(other.Profile.DispatchToMapId,
                other.Profile.DispatchFromMapId, new System.Numerics.Vector3(other.Profile.DispatchX, other.Profile.DispatchY, other.Profile.DispatchZ)),
            DoctorCooldown = other.Cooldown.Doctor,
            StorageCooldown = other.Cooldown.Storage,
            AbilityResetTime = other.Cooldown.AbilityReset,
            PetFusionCount = other.Cooldown.PetFusionCount,
            PetFusionTime = other.Cooldown.PetFusionTime,
            MassiveExtraRewardCount = other.Cooldown.MassiveExtraRewardCount,
            MassiveExtraRewardTime = other.Cooldown.MassiveExtraRewardTime,
            ConstructExpCount = other.Cooldown.ConstructExpCount,
            ConstructExpTime = other.Cooldown.ConstructExpTime,
            GuildPvpRewardDay = other.Cooldown.GuildPvpRewardDay,
            GuildPvpRewardCount = other.Cooldown.GuildPvpRewardCount,
            MissionAttackCount = other.Cooldown.MissionAttackCount,
            MissionAttackTime = other.Cooldown.MissionAttackTime,
            FieldQuestGrantTime = other.Cooldown.FieldQuestGrant,
            MissionPointGrantTime = other.Cooldown.MissionPointGrant,
            DailyMissionGrantTime = other.Cooldown.DailyMissionGrant,
            WeddingMissionGrantTime = other.Cooldown.WeddingMissionGrant,
            DeleteTime = other.DeleteTime.ToEpochSeconds(),
            Channel = other.Channel,
            ReturnChannel = other.ReturnChannel,
            MentorRole = other.MentorRole,
        };
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator CharacterInfo?(Character? other) {
        return other == null ? null : new CharacterInfo(other.AccountId, other.Id, other.Name, other.Profile.Motto, other.Profile.Picture, other.Gender, other.Job, other.Level) {
            MapId = other.MapId,
            Channel = other.Channel,
        };
    }

    public static void Configure(EntityTypeBuilder<Character> builder) {
        builder.ToTable("character");
        builder.HasKey(character => character.Id);
        builder.HasOne<Account>()
            .WithMany(account => account.Characters)
            .HasForeignKey(character => character.AccountId);
        builder.HasIndex(character => character.Name).IsUnique();
        builder.Property(character => character.Level)
            .HasDefaultValue(1);
        builder.Property(character => character.SkinColor).HasJsonConversion().IsRequired();
        builder.Property(character => character.Experience).HasJsonConversion().IsRequired();
        builder.Property(character => character.Profile).HasJsonConversion().IsRequired();
        builder.Property(character => character.Cooldown).HasJsonConversion().IsRequired();
        builder.Property(character => character.Currency).HasJsonConversion().IsRequired();
        builder.Property(character => character.Mastery).HasJsonConversion().IsRequired();

        builder.Property(character => character.LastModified).IsRowVersion();
        IMutableProperty creationTime = builder.Property(character => character.CreationTime)
            .ValueGeneratedOnAdd().Metadata;
        creationTime.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }
}

internal class Experience {
    public long Exp { get; set; }
    public long RestExp { get; set; }
    // Learned ability ids of the ability window; kept in this JSON column so that no migration is needed.
    public int[]? Abilities { get; set; }
}

internal class Profile {
    public required string Motto { get; set; }
    public required string Picture { get; set; }
    public int Title { get; set; }
    public short Insignia { get; set; }
    public long SkinTabStart { get; set; }
    public long SkinTabEnd { get; set; }
    // The guild championship's champion guild (Pvp 4); in this JSON column so that no migration is needed.
    public int ChampionSeasonId { get; set; }
    public long ChampionGuildId { get; set; }
    public string? ChampionGuildName { get; set; }
    // The spot on the return field to go back to (Character.ReturnPosition, kept when a dungeon hall or a match is
    // entered); also in this JSON column. A move to another server reloads the character, which lost it before.
    public float ReturnX { get; set; }
    public float ReturnY { get; set; }
    public float ReturnZ { get; set; }
    // Where a quest or guide move sent the character from (Character.Dispatch); also in this JSON column, so that a
    // relog in the dispatch field still leads back by its contents guide portal. 0 = none.
    public int DispatchToMapId { get; set; }
    public int DispatchFromMapId { get; set; }
    public float DispatchX { get; set; }
    public float DispatchY { get; set; }
    public float DispatchZ { get; set; }

    // A copy with another picture: every other value is kept, one added later too.
    public Profile WithPicture(string picture) {
        var copy = (Profile) MemberwiseClone();
        copy.Picture = picture;
        return copy;
    }
}

internal class Cooldown {
    public long Storage { get; set; }
    public long Doctor { get; set; }
    public long AbilityReset { get; set; }
    public int PetFusionCount { get; set; }
    public long PetFusionTime { get; set; }
    public int MassiveExtraRewardCount { get; set; }
    public long MassiveExtraRewardTime { get; set; }
    public int ConstructExpCount { get; set; }
    public long ConstructExpTime { get; set; }
    public int GuildPvpRewardDay { get; set; }
    public int GuildPvpRewardCount { get; set; }
    public int MissionAttackCount { get; set; }
    public long MissionAttackTime { get; set; }
    public long FieldQuestGrant { get; set; }
    public long MissionPointGrant { get; set; }
    public long DailyMissionGrant { get; set; }
    public long WeddingMissionGrant { get; set; }
}

internal class CharacterCurrency {
    public long Meso { get; set; }
    public long EventMeret { get; set; }
    public long ValorToken { get; set; }
    public long Treva { get; set; }
    public long Rue { get; set; }
    public long HaviFruit { get; set; }
    public long ReverseCoin { get; set; }
    public long MentorToken { get; set; }
    public long MenteeToken { get; set; }
    public long StarPoint { get; set; }
}
