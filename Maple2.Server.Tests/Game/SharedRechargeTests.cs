using System;
using System.Collections.Generic;
using System.Xml;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// Skills that share their recharge uses (rechargeOriginSkillID, or rechargeShareOrigin with originID) count them on one
// skill and run one timer there, as the client does (SkillData::GetRechargeId, CSkillSystem::OnRechargeSkillUsed).
// The played GMS2 data has 10700271 to 10700274: 8 uses between them, 10 s for one to come back, given by 10700271
// alone. Before, 10700271 and 10700273 each counted their own 8 and the other two were not checked. The ids here are made up.
public class SharedRechargeTests : TriggerTestBase {
    private const int Origin = 10900921;
    private const int MaxUses = 8;
    private const long RechargeMs = 10_000;
    private const long StepMs = 400;
    private static readonly int[] Four = [Origin, Origin + 1, Origin + 2, Origin + 3];

    private readonly Dictionary<int, SkillMetadata> skills = [];
    private long tick;

    private void SetUp(bool named = true) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001));
        skills.Clear();
        foreach (int id in Four) {
            SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
            skills[id] = skill with {
                State = skill.State with {
                    RechargeMaxCount = MaxUses,
                    RechargeShared = id != Origin,
                    RechargeOriginId = named && id != Origin ? Origin : 0,
                },
                Data = skill.Data with { Condition = skill.Data.Condition with { CooldownTime = id == Origin ? RechargeMs / 1000f : 0 } },
            };
        }
        QuestConditionWiringTests.SetSkills(test, [.. skills.Values]);
        tick = Environment.TickCount64;
        test.TakeSent();
    }

    // Why the server refuses a cast sent and received now, null when it takes it (it is then counted).
    private string? Cast(int id) {
        string? refusal = test.Session.Config.CastTimingRefusal(skills[id], cooldown: true, unchecked((int) tick), tick, out _);
        if (refusal == null) {
            test.Session.Config.SaveSkillCooldown(skills[id], tick, unchecked((int) tick));
        }
        return refusal;
    }

    private int UsesOut(int id) => test.Session.Config.GetSkillCooldown(id)?.Charges ?? 0;

    [Test]
    public void EightCastsOfAnyOfThem_TakeTheSharedUses() {
        SetUp();
        Assert.Multiple(() => {
            for (int i = 0; i < MaxUses; i++) {
                Assert.That(Cast(Four[i % 4]), Is.Null, $"cast {i + 1}");
                Assert.That(UsesOut(Origin), Is.EqualTo(i + 1), $"uses out after cast {i + 1}");
                tick += StepMs;
            }
            foreach (int id in Four) {
                Assert.That(UsesOut(id), Is.EqualTo(MaxUses), $"{id} shows the shared count");
                Assert.That(Cast(id), Does.StartWith("recharge"), $"no use left for {id}");
            }
        });
    }

    // One use comes back every 10 s, whichever of them takes it.
    [Test]
    public void AUseComesBackForAllOfThem() {
        SetUp();
        long first = tick;
        for (int i = 0; i < MaxUses; i++) {
            Assume.That(Cast(Four[3 - i % 4]), Is.Null);
            tick += StepMs;
        }
        Assert.Multiple(() => {
            tick = first + RechargeMs;
            Assert.That(Cast(Four[1]), Is.Null, "one came back");
            tick += StepMs;
            Assert.That(Cast(Four[2]), Is.Not.Null, "only one");
            tick = first + 3 * RechargeMs;
            Assert.That(Cast(Four[3]), Is.Null, "the second");
            tick += StepMs;
            Assert.That(Cast(Four[0]), Is.Null, "the third");
            tick += StepMs;
            Assert.That(Cast(Four[0]), Is.Not.Null, "no fourth");
        });
    }

    // The three that name another skill have no cooldown of their own: the first cast of one starts the origin's timer.
    [Test]
    public void ACastWithoutACooldown_StartsTheSharedTimer([Values(1, 2, 3)] int index) {
        SetUp();
        Assert.That(Cast(Four[index]), Is.Null);
        SkillCooldownState(Origin, out long end, out long length);
        Assert.That((end - tick, length), Is.EqualTo((RechargeMs, RechargeMs)));
    }

    private void SkillCooldownState(int id, out long end, out long length) {
        Maple2.Model.Game.SkillCooldown? cooldown = test.Session.Config.GetSkillCooldown(id);
        Assert.That(cooldown, Is.Not.Null);
        Assert.That(cooldown!.SkillId, Is.EqualTo(Origin), "kept on the origin");
        end = cooldown.EndTick;
        length = cooldown.RechargeMs;
    }

    // Honest play: a client that counts as CSkillSystem does and casts one of the four at any time it has a use. None is
    // refused, and both sides count the same.
    [Test]
    public void ACastTheClientAllows_IsNeverRefused([Values(1, 2, 3, 4, 5)] int seed) {
        SetUp();
        var random = new Random(seed);
        int usesOut = 0;
        long end = 0;
        int casts = 0;
        int waits = 0;
        for (long stop = tick + 600_000; tick < stop; tick += random.Next(50, seed * 4000)) {
            while (usesOut > 0 && end <= tick) {
                usesOut--;
                end += RechargeMs;
            }
            if (usesOut == MaxUses) {
                waits++;
                tick = end;
                usesOut--;
                end += RechargeMs;
            }
            if (usesOut == 0) {
                end = tick + RechargeMs;
            }
            usesOut++;
            casts++;
            int id = Four[random.Next(4)];
            Assert.That(Cast(id), Is.Null, $"cast {casts}, {id} with {usesOut} uses out");
            Assert.That(UsesOut(id), Is.EqualTo(usesOut), $"uses out after cast {casts}");
        }
        Assert.That(casts, Is.GreaterThan(40));
        if (seed <= 2) {
            Assert.That(waits, Is.GreaterThan(0), "the client ran out of uses at times");
        }
    }

    // Uses given back, by any of the four ids, go to the shared count.
    [Test]
    public void UsesGivenBack_AreTheSharedOnes() {
        SetUp();
        for (int i = 0; i < 4; i++) {
            Assume.That(Cast(Four[i]), Is.Null);
        }
        test.Session.Config.GiveBackRecharge(Four[2], 3);
        Assert.That(UsesOut(Origin), Is.EqualTo(1));
        test.Session.Config.GiveBackRecharge(Four[1], 3);
        Assert.That(test.Session.Config.GetSkillCooldown(Origin), Is.Null, "none out ends the timer");
    }

    // A server whose metadata does not name the origin yet leaves the three unchecked, as before.
    [Test]
    public void WithoutTheOriginInTheMetadata_TheyAreNotChecked() {
        SetUp(named: false);
        Assert.Multiple(() => {
            for (int i = 0; i < 3 * MaxUses; i++) {
                Assert.That(Cast(Four[1 + i % 3]), Is.Null);
                tick += StepMs;
            }
            Assert.That(SkillCastRules.RechargeId(skills[Four[1]]), Is.EqualTo(Four[1]));
        });
    }

    // The answer to a refused cast sets the client's timer and count; a skill without a cooldown sends the shared
    // timer's (length 0 would tell the client that none runs).
    [Test]
    public void ARefusedCast_SendsTheSharedTimer() {
        SetUp();
        for (int i = 0; i < MaxUses; i++) {
            Assume.That(Cast(Four[i % 4]), Is.Null);
        }
        Maple2.Model.Game.SkillCooldown? cooldown = test.Session.Config.GetSkillCooldown(Four[3]);
        ByteWriter packet = SkillUseFailedPacket.Fail(7, Four[3], cooldownSeconds: 0, cooldown, tick);
        var reader = new ByteReader(packet.Buffer[..packet.Length], 2);
        reader.ReadByte();
        reader.ReadLong();
        Assert.Multiple(() => {
            Assert.That(reader.ReadInt(), Is.EqualTo(Four[3]));
            reader.ReadByte();
            Assert.That(reader.ReadInt(), Is.EqualTo(unchecked((int) tick)), "started at the first cast");
            Assert.That(reader.ReadShort(), Is.EqualTo((short) (RechargeMs / 100)));
            Assert.That(reader.ReadInt(), Is.EqualTo(MaxUses));
        });
    }

    // The ingest reads the skill the uses are counted on from the played client (made-up rows, as the GMS2 and the KMS2 data
    // write it), whole files and single levels alike.
    [Test]
    public void TheIngestReadsTheOrigin() {
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
              <skill id="201"><basic><stateAttr rechargeMaxCount="8" rechargeOriginSkillID="201" /></basic></skill>
              <skill id="202"><basic><stateAttr rechargeMaxCount="8" rechargeOriginSkillID="201" /></basic></skill>
              <skill id="203" originID="201"><basic><stateAttr rechargeMaxCount="8" rechargeShareOrigin="1" /></basic></skill>
              <skill id="204" originID="201"><basic><stateAttr rechargeMaxCount="8" /></basic></skill>
              <skill id="205"><basic><stateAttr rechargeMaxCount="8" rechargeShareOrigin="1" /></basic></skill>
            </ms2>
            """);
        Dictionary<int, PlayedClientSkills.Entry> read = PlayedClientSkills.Read([document]);
        Assert.Multiple(() => {
            Assert.That(read[201].RechargeOriginId, Is.EqualTo(0), "its own uses");
            Assert.That(read[202].RechargeOriginId, Is.EqualTo(201));
            Assert.That(read[203].RechargeOriginId, Is.EqualTo(201));
            Assert.That(read[204].RechargeOriginId, Is.EqualTo(0), "an origin alone shares nothing");
            Assert.That(read[205].RechargeOriginId, Is.EqualTo(0), "no origin");
        });
    }
}
