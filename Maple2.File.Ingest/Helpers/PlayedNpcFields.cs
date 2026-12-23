using System.Xml;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

/// <summary>
/// The fields of an NPC that both the played client and the data pack have, taken from the played client's npcdata
/// row over the pack's npc/&lt;id&gt;.xml. Each one is read by the client's NPC loader (CNpcData::LoadXml,
/// commonfiles/npcdata.cpp): level (:1458), propertyTags (:1500), the skill ids, levels and probabilities
/// (:1564-1569), the additional effect codes and levels (:1571-1577) and the five drop box lists (:1694-1699).
/// The other fields the server reads that still differ in the data are taken too: kind (:1452), the model kfm
/// and its scale (:1519), the capsule (:1638-1643), the box an attack hits (&lt;collision&gt;), the dead extendRoomTime (:1650-1659), the normal actions and movearea
/// (:1668-1685).
/// The drop scatter (dropDistanceBase and dropDistanceRandom, :1703-1704) stays the pack's: the client scatters a drop at
/// base plus a random part of random (dropitem.cpp:441-448), the server reads only random, as a half-width around the
/// NPC (FieldNpc), so the client's pair would change the scatter in a way the client never shows. It waits on the server
/// taking the client's scatter rule.
/// The skill cooldown is the server's alone (the client reads no coolDown) and stays the pack's. The skill probs and
/// the normal movearea the client reads (:1569, :1683) but never uses (only CNpcData's compare, :272, :475), and the
/// skill levels it reads (:1568) only through Unk_NpcSkill::GetSkill (:286), which only the NPC preload calls
/// (unit_14108e1e0_npcactorandvibrate.cpp:2283), never the cast path.
/// The played rows leave them out unevenly (KR: 3,603 skill rows name probs and no levels, 2,205 levels and no
/// probs, 918 name levels that are all 1), so a missing one is no client value: the client's default (level 1,
/// prob 0, movearea 200) would replace the pack's server values (2,323 KR npcs would lose their skill weights, 32
/// would cast level 1 skills the pack gives at level 2 or more, and 2,701, mostly town npcs with movearea 0, would
/// wander). They are taken only where the played row names them: a skill whose level or prob the row does not list
/// keeps the pack's for the same skill (its n-th entry of that id for the row's n-th), and an npc whose row names no
/// movearea the pack's movearea.
/// A skill level the server has no skill data for (the server skill table lacks that id and level) would leave the
/// AI's skill slot empty (FieldNpc builds no skill for it, AiState.TryGetSkill finds none): such a level is not taken,
/// the pack's level of that skill stays when the server has it, else the highest level the server has below it.
/// The AI file is the server's alone too: the client reads no aiInfo, but its rows still name the AI the NPC was
/// shipped with. That path is taken only when the server pack has the file (AI/&lt;path&gt;), and with it the row's
/// summonNpcIDs, the list the file's summon nodes index (AiPathRules); a row that names none, or names a file the
/// server pack lacks, keeps the pack's path and list.
/// </summary>
public static class PlayedNpcFields {
    public class Counts {
        public int Npcs;
        public int Level;
        public int PropertyTags;
        public int Skills;
        public int Buffs;
        public int DropBoxes;
        public int Kind;
        public int Model;
        public int Capsule;
        public int Collision; // the hit box: <collision> or the model's scale it is multiplied by
        public int ExtendRoomTime;
        public int Actions;
        // The played row's AI path differs from the pack's and the server pack has the file: taken.
        public int AiTaken;
        // The played row's AI path differs from the pack's, but the server pack has no such file: the pack's is kept.
        public int AiMissing;
        // The played row names no AI: the pack's is kept.
        public int AiNone;
        // The summonNpcIDs taken with a played AI path that differ from the pack's.
        public int SummonIds;
        // The played row names a skill's prob (level) or the movearea not: the pack's is kept.
        public int ProbsKept;
        public int LevelsKept;
        public int MoveAreaKept;
        // The skill entries whose played (or default) level the server skill table lacks: another level taken, or
        // none resolves and the played one is kept.
        public int SkillLevelsNotOnServer;
        public int SkillLevelsUnresolved;
        public readonly List<string> SkillLevelFallbacks = [];
        public readonly List<string> AiMissingPaths = [];
    }

    /// <summary>The aiInfo path the played row itself names (no default filled in); empty when it names none.</summary>
    public static string RawAiPath(XmlElement environment) => environment["aiInfo"]?.GetAttribute("path").Trim() ?? string.Empty;

    /// <param name="pack">The NPC as built from the data pack.</param>
    /// <param name="client">The same NPC as built from the played client's row (PlayedNpcData.Read).</param>
    /// <param name="environment">The played row (the &lt;environment&gt; the client keeps).</param>
    /// <param name="aiExists">Whether the server pack has AI/&lt;path&gt;; null without the server pack, and then
    /// no path is taken.</param>
    /// <param name="skillLevels">The levels the server skill table has of each skill id, in ascending order
    /// (ServerSkillLevels); null without it, and then every played level is taken.</param>
    public static NpcMetadata Take(NpcMetadata pack, NpcMetadata client, XmlElement environment,
                                   Func<string, bool>? aiExists, Counts counts,
                                   IReadOnlyDictionary<int, short[]>? skillLevels = null) {
        counts.Npcs++;
        string playedAiPath = RawAiPath(environment);
        int[]? playedSummonIds = Mapper.NpcMapper.ParseSummonNpcIds(environment.OuterXml);
        NpcMetadataSkill.Entry[] skills = client.Skill.Entries;
        int levelsListed = Listed(environment["skill"], "levels"), probsListed = Listed(environment["skill"], "probs");
        if (skills.Length > levelsListed) {
            counts.LevelsKept++;
        }
        if (skills.Length > probsListed) {
            counts.ProbsKept++;
        }
        NpcMetadataSkill.Entry[] filled = skills.Select((entry, i) => {
            NpcMetadataSkill.Entry? packEntry = PackEntry(pack.Skill.Entries, skills, i);
            short level = i < levelsListed || packEntry == null ? entry.Level : packEntry.Level;
            if (skillLevels != null && (packEntry == null || level != packEntry.Level)) {
                level = ServerLevel(pack.Id, entry.Id, level, packEntry, skillLevels, counts);
            }
            return entry with {
                Level = level,
                Prob = i < probsListed ? entry.Prob : packEntry?.Prob ?? entry.Prob,
            };
        }).ToArray();
        if (!filled.SequenceEqual(skills)) {
            skills = filled;
        }
        int moveArea = client.Action.MoveArea;
        if (environment["normal"]?.HasAttribute("movearea") != true) {
            counts.MoveAreaKept++;
            moveArea = pack.Action.MoveArea;
        }
        NpcMetadataBasic basic = pack.Basic;
        if (basic.Level != client.Basic.Level) {
            counts.Level++;
        }
        if (!(basic.PropertyTags ?? []).SequenceEqual(client.Basic.PropertyTags ?? [])) {
            counts.PropertyTags++;
        }
        if (!SameSkills(pack.Skill.Entries, skills)) {
            counts.Skills++;
        }
        if (!pack.Property.Buffs.SequenceEqual(client.Property.Buffs)
            || !(pack.Property.RewardBuffs ?? []).SequenceEqual(client.Property.RewardBuffs ?? [])) {
            counts.Buffs++;
        }
        NpcMetadataDropInfo drop = pack.DropInfo;
        NpcMetadataDropInfo clientDrop = client.DropInfo;
        if (!drop.GlobalDropBoxIds.SequenceEqual(clientDrop.GlobalDropBoxIds)
            || !drop.DeadGlobalDropBoxIds.SequenceEqual(clientDrop.DeadGlobalDropBoxIds)
            || !drop.IndividualDropBoxIds.SequenceEqual(clientDrop.IndividualDropBoxIds)
            || !drop.GlobalHitDropBoxIds.SequenceEqual(clientDrop.GlobalHitDropBoxIds)
            || !drop.IndividualHitDropBoxIds.SequenceEqual(clientDrop.IndividualHitDropBoxIds)) {
            counts.DropBoxes++;
        }

        if (pack.Basic.Kind != client.Basic.Kind) {
            counts.Kind++;
        }
        if (pack.Model.Name != client.Model.Name) {
            counts.Model++;
        }
        if (pack.Property.Capsule != client.Property.Capsule) {
            counts.Capsule++;
        }
        if (pack.Property.Collision != client.Property.Collision || pack.Model.Scale != client.Model.Scale) {
            counts.Collision++;
        }
        if (pack.Dead.ExtendRoomTime != client.Dead.ExtendRoomTime) {
            counts.ExtendRoomTime++;
        }
        if (!pack.Action.Actions.SequenceEqual(client.Action.Actions) || pack.Action.MoveArea != moveArea) {
            counts.Actions++;
        }

        string aiPath = pack.AiPath;
        int[]? summonIds = basic.SummonNpcIds;
        if (string.IsNullOrEmpty(playedAiPath)) {
            counts.AiNone++;
        } else if (aiExists != null && aiExists(playedAiPath)) {
            if (playedAiPath != aiPath) {
                counts.AiTaken++;
            }
            if (!(summonIds ?? []).SequenceEqual(playedSummonIds ?? [])) {
                counts.SummonIds++;
                summonIds = playedSummonIds;
            }
            aiPath = playedAiPath;
        } else if (playedAiPath != aiPath) {
            counts.AiMissing++;
            counts.AiMissingPaths.Add(playedAiPath);
        }

        return pack with {
            AiPath = aiPath,
            Model = pack.Model with { Name = client.Model.Name, Scale = client.Model.Scale },
            Basic = basic with {
                Kind = client.Basic.Kind,
                Level = client.Basic.Level,
                PropertyTags = client.Basic.PropertyTags,
                SummonNpcIds = summonIds,
            },
            Skill = pack.Skill with { Entries = skills },
            Property = pack.Property with {
                Buffs = client.Property.Buffs,
                Capsule = client.Property.Capsule,
                Collision = client.Property.Collision,
                RewardBuffs = client.Property.RewardBuffs,
            },
            Dead = pack.Dead with { ExtendRoomTime = client.Dead.ExtendRoomTime },
            Action = pack.Action with { Actions = client.Action.Actions, MoveArea = moveArea },
            DropInfo = drop with {
                GlobalDropBoxIds = clientDrop.GlobalDropBoxIds,
                DeadGlobalDropBoxIds = clientDrop.DeadGlobalDropBoxIds,
                IndividualDropBoxIds = clientDrop.IndividualDropBoxIds,
                GlobalHitDropBoxIds = clientDrop.GlobalHitDropBoxIds,
                IndividualHitDropBoxIds = clientDrop.IndividualHitDropBoxIds,
            },
        };
    }

    // The pack's entry for the played list's entry i: for the n-th entry of that skill id in the played list, the
    // pack's n-th entry of it, else its last; null when the pack lists the skill not at all.
    public static NpcMetadataSkill.Entry? PackEntry(NpcMetadataSkill.Entry[] pack, NpcMetadataSkill.Entry[] played, int i) {
        int id = played[i].Id;
        int n = played.Take(i).Count(entry => entry.Id == id);
        NpcMetadataSkill.Entry[] same = pack.Where(entry => entry.Id == id).ToArray();
        return same.Length == 0 ? null : same[Math.Min(n, same.Length - 1)];
    }

    // The level of the skill the server has: the played one, else the pack's, else the highest server level below
    // the played one; the played one when none of them is in the server skill table.
    private static short ServerLevel(int npcId, int skillId, short level, NpcMetadataSkill.Entry? packEntry,
                                     IReadOnlyDictionary<int, short[]> skillLevels, Counts counts) {
        short[] levels = skillLevels.GetValueOrDefault(skillId, []);
        if (levels.Contains(level)) {
            return level;
        }
        counts.SkillLevelsNotOnServer++;
        short taken;
        if (packEntry != null && levels.Contains(packEntry.Level)) {
            taken = packEntry.Level;
        } else if (levels.Where(value => value < level).DefaultIfEmpty((short) 0).Max() is var below and > 0) {
            taken = below;
        } else {
            counts.SkillLevelsUnresolved++;
            counts.SkillLevelFallbacks.Add($"{npcId} {skillId} lv{level} (no server level)");
            return level;
        }
        counts.SkillLevelFallbacks.Add($"{npcId} {skillId} lv{level}->{taken}");
        return taken;
    }

    // The number of values a comma list attribute names (as the client splits it; 0 when it is missing).
    private static int Listed(XmlElement? element, string name) =>
        element?.GetAttribute(name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length ?? 0;

    private static bool SameSkills(NpcMetadataSkill.Entry[] a, NpcMetadataSkill.Entry[] b) =>
        a.Length == b.Length && a.Zip(b).All(pair => pair.First == pair.Second);
}
