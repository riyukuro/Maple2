using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager.Config;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Ingest;

// The played client's job.xml sub skills (JobSkillData::Load) beside the data pack's job table. The rows are KR ones
// (table/job.xml, jobGroupID 100 and 110) and the pack's Striker and SoulBinder rows.
public class JobSubSkillsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static XmlDocument PlayedJobs() {
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
                <job jobGroupID="100">
                    <skills>
                        <v skillID="11000081" jobLevel="1" isLearn="1" subSkillIDs="11000082" uiPosition="2,0" quickSlotPriority="2" />
                        <v skillID="11000141" jobLevel="1" subSkillIDs="11000144,11000145,11000146" uiPosition="0,2" maxLevel="10" />
                        <v skillID="11000131" jobLevel="1" subSkillIDs="11000132,11000133,11000134" uiPosition="2,5" maxLevel="10" />
                        <v skillID="11000191" jobLevel="2" subSkillIDs="11000192,11000193" uiPosition="0,1" maxLevel="5" />
                        <v skillID="11000011" jobLevel="1" subSkillIDs="11000012" uiPosition="0,1" maxLevel="10" />
                    </skills>
                </job>
                <job jobGroupID="110">
                    <skills>
                        <v skillID="11100061" jobLevel="1" isLearn="1" subSkillIDs="11100001" uiPosition="2,0" />
                    </skills>
                </job>
                <job jobGroupID="120" feature="Off">
                    <skills>
                        <v skillID="11200011" subSkillIDs="11200012" />
                    </skills>
                </job>
            </ms2>
            """);
        return document;
    }

    // The pack's Striker rows (JobChange_02) for the same mains: no sub skill for 11000081, the first sub of the others.
    // 11000082 is a main skill of the pack's job, so the book holds it once, as a main skill.
    private static readonly (int Main, int[] Sub, SkillRank Rank)[] PackStriker = [
        (11000081, [], SkillRank.Basic),
        (11000082, [], SkillRank.Basic),
        (11000141, [11000144], SkillRank.Basic),
        (11000131, [11000132], SkillRank.Basic),
        (11000011, [11000012], SkillRank.Basic),
        (11000191, [11000192], SkillRank.Awakening),
    ];

    private static readonly int[] KmsOnlyStriker = [11000133, 11000134, 11000145, 11000146, 11000193];

    // As TableMapper.ParseJobTable builds a job's rows.
    private static JobTable.Skill[] Merged(Dictionary<int, int[]> played, SkillRank rank) {
        HashSet<int> taken = JobSubSkills.Taken(PackStriker.Select(row => (row.Main, row.Sub)));
        return PackStriker.Where(row => row.Rank == rank)
            .Select(row => new JobTable.Skill(row.Main, JobSubSkills.Merge(row.Sub, played.GetValueOrDefault(row.Main), taken), 10, 1))
            .ToArray();
    }

    [Test]
    public void Played_ReadsEachMainsSubSkills() {
        Dictionary<int, Dictionary<int, int[]>> played = JobSubSkills.Played(PlayedJobs(), row => row.GetAttribute("feature") != "Off");
        Assert.Multiple(() => {
            Assert.That(played.Keys, Is.EquivalentTo(new[] { 100, 110 }));
            Assert.That(played[100][11000141], Is.EqualTo(new[] { 11000144, 11000145, 11000146 }));
            Assert.That(played[100][11000081], Is.EqualTo(new[] { 11000082 }));
            Assert.That(played[110][11100061], Is.EqualTo(new[] { 11100001 }));
        });
    }

    [Test]
    public void Merge_AddsThePlayedSubSkillsTheJobLacks() {
        Assert.Multiple(() => {
            Assert.That(JobSubSkills.Merge([11000144], [11000144, 11000145, 11000146], new HashSet<int> { 11000141, 11000144 }),
                Is.EqualTo(new[] { 11000144, 11000145, 11000146 }));
            int[] pack = [11000012];
            Assert.That(JobSubSkills.Merge(pack, null, new HashSet<int>()), Is.SameAs(pack));
            Assert.That(JobSubSkills.Merge(pack, [11000012], new HashSet<int> { 11000012 }), Is.SameAs(pack));
            // Job 110: 11100001 is a main skill of the pack's job, so it is not added as a sub skill of 11100061 too.
            Assert.That(JobSubSkills.Merge([], [11100001], JobSubSkills.Taken([(11100001, []), (11100061, [])])), Is.Empty);
            // A sub skill another main already has stays with that one, so the book holds it once.
            var taken = new HashSet<int> { 1, 2, 7 };
            Assert.That(JobSubSkills.Merge([], [7, 8], taken), Is.EqualTo(new[] { 8 }));
            Assert.That(JobSubSkills.Merge([], [8], taken), Is.Empty);
        });
    }

    // The job 100 book (SkillInfo.WriteTo, sent with the job packet) holds the sub skills only the played client lists.
    [KmsClientOnly]
    [Test]
    public void StrikerBook_HoldsThePlayedClientsSubSkills() {
        Dictionary<int, int[]> played = JobSubSkills.Played(PlayedJobs(), _ => true)[100];
        var jobTable = new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Striker] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = Merged(played, SkillRank.Basic),
                [SkillRank.Awakening] = Merged(played, SkillRank.Awakening),
            }, []),
        });
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(skills)!;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with { MaxLevel = 10 };
        foreach (int id in PackStriker.SelectMany(row => row.Sub.Append(row.Main)).Concat(KmsOnlyStriker)) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, (short) 1), new SkillMetadata(id, 1, null, property, null!, null!)]);
        }

        var info = new SkillInfo(jobTable, skills, Job.StrikerII, null);
        var writer = new ByteWriter();
        info.WriteTo(writer);
        var reader = new ByteReader(writer.Buffer, 0);
        reader.ReadInt();
        reader.ReadInt();
        var written = new List<int>();
        for (int count = reader.ReadByte(); count > 0; count--) {
            written.Add(reader.ReadInt());
            reader.ReadInt();
            reader.ReadBool();
            reader.ReadBool();
            reader.ReadBool();
        }
        Assert.Multiple(() => {
            Assert.That(written, Is.SupersetOf(KmsOnlyStriker));
            Assert.That(written, Is.SupersetOf(new[] { 11000144, 11000132, 11000012, 11000192, 11000082 }));
            Assert.That(written, Is.Unique);
        });
    }
}
