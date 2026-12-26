using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Pvp;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.Pvp;

// The rank duel field glue (RankDuelField) in a test field that holds both duelists: the round and fight packets,
// the duelists as each other's hostile skill targets, and a result that moves both records (rating, tokens, exp).
public class RankDuelFieldTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly RankDuelGradeTable Grades = new(new Dictionary<int, RankDuelGradeTable.Grade> {
        [1] = new(1, 1000, 10, 10, 600, 30, -10),
        [2] = new(2, 1060, 20, 15, 1000, 30, -15),
    });

    private sealed class Duel {
        public required TestGameSession A;
        public required TestGameSession B;
        public required TestGameSession Bystander;
        public required FieldManager Field;
        public readonly List<int> Ended = [];
        public FieldPlayer PlayerA => A.Session.Player;
        public FieldPlayer PlayerB => B.Session.Player;
    }

    private static void Tables(TestGameSession test, int season) {
        var seasons = new Dictionary<int, SeasonDataTable.Entry> {
            [season] = new(season, DateTime.Now.AddDays(-1), DateTime.Now.AddDays(1), [1000, 1060, 1300, 1800, 2200, 2800, 3700]),
        };
        var none = new Dictionary<int, SeasonDataTable.Entry>();
        test.SetTable(new SeasonDataTable(none, none, none, none, none, none, seasons, none, none));
        test.SetTable(Grades);
        // The valor token cap the currency keeps to.
        test.SetServerTable(new ConstantsTable(HonorTokenMax: 30000));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> {
            [ExpType.rankDuelWin] = new(1, 6),
            [ExpType.rankDuelLose] = new(1, 2),
        }));
        test.SetTable(new ExpTable(
            new Dictionary<int, IReadOnlyDictionary<int, long>> { [1] = new Dictionary<int, long> { [1] = 100 } },
            new Dictionary<int, long> { [1] = 1_000_000 }));
    }

    // A, B and a bystander (C) in A's field, which is made a rank duel field for A and B.
    // beforeStart runs on A and B before their login (the events they are to see).
    private static Duel Start(int season = 90, Action<TestGameSession>? beforeStart = null, DbContextOptions? database = null) {
        var a = new TestGameSession(database);
        beforeStart?.Invoke(a);
        a.Start();
        var b = new TestGameSession(a.Options);
        beforeStart?.Invoke(b);
        b.Start();
        var c = new TestGameSession(a.Options);
        c.Start();
        foreach (TestGameSession test in new[] { a, b, c }) {
            Tables(test, season);
        }

        FieldManager field = a.Session.Field!;
        typeof(FieldManager).GetField("<GameStorage>k__BackingField", Any)!.SetValue(field, a.Storage);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldPlayerSpawnPoints", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldPlayerSpawnPoint>());
        int objectId = 2;
        foreach (TestGameSession other in new[] { b, c }) {
            typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, objectId);
            field.Players[objectId++] = other.Session.Player;
            other.Session.Field = field;
        }

        var duel = new Duel { A = a, B = b, Bystander = c, Field = field };
        field.StartRankDuel(7, a.CharacterId, b.CharacterId, duel.Ended.Add);
        return duel;
    }

    private static List<string> Pvp(TestGameSession test) {
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Pvp).Select(Convert.ToHexString).ToList();
    }

    private static void Fight(Duel duel) {
        duel.Field.RankDuel!.Enter(duel.PlayerA);
        duel.Field.RankDuel.Enter(duel.PlayerB);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.LoadMs);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.LoadMs + RankDuelMatchState.CountdownMs);
    }

    // The loser dies in round 1 of the best of 3; round 2's intro and fight follow, and what was sent is dropped.
    private static void WinRound(Duel duel, FieldPlayer loser) {
        duel.Field.RankDuel!.Death(loser);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.RoundBreakMs);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.RoundBreakMs + RankDuelMatchState.CountdownMs);
        Assert.That(duel.Field.RankDuel.Phase, Is.EqualTo(RankDuelPhase.Fighting));
        foreach (TestGameSession test in new[] { duel.A, duel.B, duel.Bystander }) {
            test.TakeSent();
        }
    }

    // The fight's Point packets carry the duelist's team byte: the first duelist 0, the second 1 (the entry of the
    // client's death and win/loss poses).
    [Test]
    public void Fight_PointPacketsCarryTheTeamByte() {
        Duel duel = Start();
        duel.A.TakeSent();
        duel.B.TakeSent();
        duel.Bystander.TakeSent();
        Fight(duel);

        List<string> points = Pvp(duel.Bystander).Where(hex => hex.StartsWith("B60064", StringComparison.Ordinal)).ToList();
        string Point(FieldPlayer fighter, int point, int team) =>
            "B60064" + Convert.ToHexString(BitConverter.GetBytes(fighter.ObjectId)) + Convert.ToHexString(BitConverter.GetBytes(point)) + team.ToString("X2") + "00";
        Assert.That(points, Is.EqualTo(new[] {
            Point(duel.PlayerA, PvpPoints.First, 0),
            Point(duel.PlayerB, PvpPoints.Second, 1),
        }));
    }

    // B dies in round 1: the round's win and lose intros (Pvp 28, 29), no result; after the break both are at full
    // health and get the round 2 intro with its number.
    [Test]
    public void FirstRound_RoundIntrosThenRoundTwo() {
        Duel duel = Start();
        Fight(duel);
        duel.A.TakeSent();
        duel.B.TakeSent();
        duel.PlayerA.Stats.Values[BasicAttribute.Health].Add(-10);

        duel.Field.RankDuel!.Death(duel.PlayerB);
        Assert.That(Pvp(duel.A), Is.EqualTo(new[] { "B600" + "1C" + "B80B0000" }));
        Assert.That(Pvp(duel.B), Is.EqualTo(new[] { "B600" + "1D" + "B80B0000" }));
        Assert.That(duel.Ended, Is.Empty);

        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.RoundBreakMs);
        Assert.That(Pvp(duel.A), Is.EqualTo(new[] { "B600" + "1B" + "C4090000" + "02000000" }));
        Assert.That(Pvp(duel.B), Is.EqualTo(new[] { "B600" + "1B" + "C4090000" + "02000000" }));
        Assert.That(duel.PlayerA.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(duel.PlayerA.Stats.Values[BasicAttribute.Health].Total));
    }

    // The hostile pool of a player caster around the origin (where the test players stand).
    private static List<IActor> Hostile(Duel duel, FieldPlayer caster) {
        var prisms = new[] { new Prism(new Circle(Vector2.Zero, 500), -100, 300) };
        MethodInfo pool = typeof(FieldManager).GetMethod("GetTargetPool", Any)!;
        var targets = (IEnumerable<IActor>) pool.Invoke(duel.Field, [caster, prisms, ApplyTargetType.Hostile, 10, new List<IActor> { caster }])!;
        return targets.ToList();
    }

    // The live duel: the round intro (B6 00 1B C4 09 00 00 01 00 00 00) went out 27 ms after the second duelist's field
    // enter answer, before its field showed. Round 1's intro now waits LoadMs (10 s) after the second came.
    [Test]
    public void BothIn_RoundThenFight_ToBothDuelists() {
        Duel duel = Start();
        duel.A.TakeSent();
        duel.B.TakeSent();
        duel.Bystander.TakeSent();
        duel.Field.RankDuel!.Enter(duel.PlayerA);
        Assert.That(Pvp(duel.A), Is.Empty);
        duel.Field.RankDuel.Enter(duel.PlayerB);
        Assert.That(Pvp(duel.A), Is.Empty);
        Assert.That(Pvp(duel.B), Is.Empty);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + 9_999);
        Assert.That(Pvp(duel.A), Is.Empty);
        Assert.That(duel.Field.RankDuel.Phase, Is.EqualTo(RankDuelPhase.Waiting));
        duel.Field.RankDuel.Update(duel.Field.FieldTick + 10_000);
        Assert.That(Pvp(duel.A), Is.EqualTo(new[] { "B600" + "1B" + "C4090000" + "01000000" }));
        Assert.That(Pvp(duel.B), Is.EqualTo(new[] { "B600" + "1B" + "C4090000" + "01000000" }));

        duel.Field.RankDuel.Update(duel.Field.FieldTick + 10_000 + RankDuelMatchState.CountdownMs);
        // The fight intro, then each duelist's PvP point (A 101, B 102: the client's enemies; 1 and 2 are its own teams), seen by the whole field.
        string points = "B600" + "64" + Int(duel.PlayerA.ObjectId) + "65000000" + "00" + "00" + "|" + "B600" + "64" + Int(duel.PlayerB.ObjectId) + "66000000" + "01" + "00";
        Assert.That(string.Join("|", Pvp(duel.A)), Is.EqualTo("B600" + "1A" + "DC050000" + "|" + points));
        Assert.That(string.Join("|", Pvp(duel.B)), Is.EqualTo("B600" + "1A" + "DC050000" + "|" + points));
        Assert.That(string.Join("|", Pvp(duel.Bystander)), Is.EqualTo(points));
    }

    // During the fight each duelist's hostile skills reach the other, never the bystander; before it, nobody.
    [Test]
    public void Fight_DuelistsAreEachOthersTargets() {
        Duel duel = Start();
        duel.Field.RankDuel!.Enter(duel.PlayerA);
        duel.Field.RankDuel.Enter(duel.PlayerB);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.LoadMs);
        Assert.That(Hostile(duel, duel.PlayerA), Is.Empty);

        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.LoadMs + RankDuelMatchState.CountdownMs);
        Assert.That(Hostile(duel, duel.PlayerA), Is.EqualTo(new IActor[] { duel.PlayerB }));
        Assert.That(Hostile(duel, duel.PlayerB), Is.EqualTo(new IActor[] { duel.PlayerA }));
        Assert.That(Hostile(duel, duel.Bystander.Session.Player), Is.Empty);
    }

    // B dies in round 2 too: A wins 2-0. Both records move by their grade (grade 1: +30 and -10, 10 tokens each), the tokens and the
    // exp reach both duelists, the result carries the new ratings, Pvp 15 and the new standing follow, and the
    // world is told the match ended.
    [Test]
    public void Death_WinnerAndLoserRecords() {
        Duel duel = Start();
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        long tokensA = duel.A.Session.Currency[CurrencyType.ValorToken];
        long tokensB = duel.B.Session.Currency[CurrencyType.ValorToken];
        long expA = duel.A.Session.Player.Value.Character.Exp;
        long expB = duel.B.Session.Player.Value.Character.Exp;
        int jobA = (int) duel.PlayerA.Value.Character.Job.Code();
        int jobB = (int) duel.PlayerB.Value.Character.Job.Code();

        // B took health from A first, so the win is no perfect one.
        duel.Field.RankDuel!.Damage(duel.PlayerB, duel.PlayerA);
        duel.Field.RankDuel!.Death(duel.PlayerB);

        using (GameStorage.Request db = duel.A.Storage.Context()) {
            RankDuelRecord a = db.GetRankDuelRecord(duel.A.CharacterId);
            RankDuelRecord b = db.GetRankDuelRecord(duel.B.CharacterId);
            Assert.That((a.Season, a.Rating, a.BestRating, a.WeeklyReward), Is.EqualTo((90, 1030, 1030, 10)));
            Assert.That((b.Season, b.Rating, b.BestRating, b.WeeklyReward), Is.EqualTo((90, 990, 1000, 10)));
            Assert.That((a.Jobs[jobB].Wins, a.Jobs[jobB].Losses), Is.EqualTo((1, 0)));
            Assert.That((b.Jobs[jobA].Wins, b.Jobs[jobA].Losses), Is.EqualTo((0, 1)));
        }
        Assert.That(duel.A.Session.Currency[CurrencyType.ValorToken], Is.EqualTo(tokensA + 10));
        Assert.That(duel.B.Session.Currency[CurrencyType.ValorToken], Is.EqualTo(tokensB + 10));
        // exp: the curve's 100 at level 1 times the factor (6 for a win, 2 for a loss).
        Assert.That(duel.A.Session.Player.Value.Character.Exp, Is.EqualTo(expA + 600));
        Assert.That(duel.B.Session.Player.Value.Character.Exp, Is.EqualTo(expB + 200));

        List<string> sentA = Pvp(duel.A);
        Assert.That(sentA[0], Is.EqualTo("B600" + "1C" + "B80B0000"));
        Assert.That(sentA[1], Does.StartWith("B600" + "12" + Long(duel.A.CharacterId)));
        Assert.That(sentA[1], Does.Contain(Long(duel.A.CharacterId) + "02000000" + "06040000" + "1E000000" + "0A000000"));
        Assert.That(sentA[1], Does.Contain(Long(duel.B.CharacterId) + "00000000" + "DE030000" + "F6FFFFFF" + "0A000000"));
        Assert.That(sentA.Skip(2), Is.EqualTo(new[] {
            "B600" + "16" + "5A000000" + "06040000" + "06040000" + "0A000000",
            "B600" + "17" + "01000000" + Int(jobB) + "01000000" + "00000000",
            "B600" + "64" + Int(duel.PlayerA.ObjectId) + "00000000" + "0000",
            "B600" + "64" + Int(duel.PlayerB.ObjectId) + "00000000" + "0000",
            "B600" + "0F",
        }));
        Assert.That(Pvp(duel.B)[0], Is.EqualTo("B600" + "1D" + "B80B0000"));

        System.Threading.SpinWait.SpinUntil(() => duel.Ended.Count > 0, 2000);
        Assert.That(duel.Ended, Is.EqualTo(new[] { 7 }));
    }

    // A running RankDuelReward event (KR: Sundays, value1 10000) doubles each duelist's grade reward (10 to 20) and
    // the week's count with it; an ended one adds nothing.
    [TestCase(false, 20)]
    [TestCase(true, 10)]
    public void Death_RankDuelRewardEvent_RaisesTheTokens(bool ended, int expected) {
        Duel duel = Start(beforeStart: test =>
            test.AddEvent(10071, GameEventType.RankDuelReward, new RankDuelRewardRate(10000), end: ended ? DateTime.Now.AddDays(-1) : null));
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        long tokensA = duel.A.Session.Currency[CurrencyType.ValorToken];
        long tokensB = duel.B.Session.Currency[CurrencyType.ValorToken];

        duel.Field.RankDuel!.Death(duel.PlayerB);

        using (GameStorage.Request db = duel.A.Storage.Context()) {
            Assert.That(db.GetRankDuelRecord(duel.A.CharacterId).WeeklyReward, Is.EqualTo(expected));
            Assert.That(db.GetRankDuelRecord(duel.B.CharacterId).WeeklyReward, Is.EqualTo(expected));
        }
        Assert.That(duel.A.Session.Currency[CurrencyType.ValorToken], Is.EqualTo(tokensA + expected));
        Assert.That(duel.B.Session.Currency[CurrencyType.ValorToken], Is.EqualTo(tokensB + expected));
        System.Threading.SpinWait.SpinUntil(() => duel.Ended.Count > 0, 2000);
    }

    // The honor token (107) and PvP exp (108) special attributes: B, the loser, holds +50% of each and gets 10 + 5
    // tokens and 200 + 100 exp; A holds none and gets the result's alone.
    [Test]
    public void Death_HonorTokenAndPvpExpRates() {
        Duel duel = Start();
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        duel.PlayerB.Stats.Values[SpecialAttribute.HonorToken].AddTotal(500);
        duel.PlayerB.Stats.Values[SpecialAttribute.PvpExp].AddTotal(500);
        long tokensA = duel.A.Session.Currency[CurrencyType.ValorToken];
        long tokensB = duel.B.Session.Currency[CurrencyType.ValorToken];
        long expA = duel.A.Session.Player.Value.Character.Exp;
        long expB = duel.B.Session.Player.Value.Character.Exp;

        duel.Field.RankDuel!.Death(duel.PlayerB);

        Assert.That(duel.A.Session.Currency[CurrencyType.ValorToken], Is.EqualTo(tokensA + 10));
        Assert.That(duel.B.Session.Currency[CurrencyType.ValorToken], Is.EqualTo(tokensB + 15));
        Assert.That(duel.A.Session.Player.Value.Character.Exp, Is.EqualTo(expA + 600));
        Assert.That(duel.B.Session.Player.Value.Character.Exp, Is.EqualTo(expB + 300));
    }

    // A win where the loser's hits took no health from the winner: the winner gets the perfect intro (Pvp 31) in
    // place of the win intro, the loser its lose intro; a hit of the winner on the loser does not matter.
    [Test]
    public void Death_UntouchedWinner_PerfectIntro() {
        Duel duel = Start();
        Fight(duel);
        WinRound(duel, duel.PlayerB);

        duel.Field.RankDuel!.Damage(duel.PlayerA, duel.PlayerB);
        duel.Field.RankDuel!.Death(duel.PlayerB);

        Assert.That(Pvp(duel.A)[0], Is.EqualTo("B600" + "1F" + "B80B0000"));
        Assert.That(Pvp(duel.B)[0], Is.EqualTo("B600" + "1D" + "B80B0000"));
    }

    // A hit from an earlier round is no kill credit: A hits B in round 1 and then dies; B falls in round 2 with no new
    // hit, within the 10 s window of the old hit. A gets no pvp_kill (90000001 counts it); B gets pvp_die for the fall.
    [Test]
    public void KillCredit_DoesNotCarryIntoTheNextRound() {
        Duel duel = Start();
        duel.A.AddAchievement(TestGameSession.Trophy(90000001, ConditionType.pvp_kill, [10]));
        duel.B.AddAchievement(TestGameSession.Trophy(90000002, ConditionType.pvp_die, [10]));
        Fight(duel);

        duel.Field.RankDuel!.Damage(duel.PlayerA, duel.PlayerB);
        WinRound(duel, duel.PlayerA);
        duel.Field.RankDuel.Death(duel.PlayerB);

        Assert.That(duel.A.TrophyCounter(90000001), Is.Null);
        Assert.That(duel.B.TrophyCounter(90000002), Is.EqualTo(1));
    }

    // As the database has a duelist: its record's rating, its valor tokens and its exp.
    private static (int Rating, long Tokens, long Exp) Stored(TestGameSession test) {
        using GameStorage.Request db = test.Storage.Context();
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Maple2.Database.Model.Character row = context.Character.AsNoTracking().Single(character => character.Id == test.CharacterId);
        return (db.GetRankDuelRecord(test.CharacterId).Rating, row.Currency.ValorToken, row.Experience.Exp);
    }

    private static (long Tokens, long Exp) InMemory(TestGameSession test) =>
        (test.Session.Currency[CurrencyType.ValorToken], test.Session.Player.Value.Character.Exp);

    // A crash as soon as the records are stored: both duelists' tokens and exp are there with them. Before, they came
    // with each one's next session save.
    [Test]
    public void Result_IsStoredWithBothPays() {
        Duel duel = Start();
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        ((int, long, long), (int, long, long))? crash = null;
        duel.A.World.OnRelease = duel.B.World.OnRelease = () => crash ??= (Stored(duel.A), Stored(duel.B));

        duel.Field.RankDuel!.Death(duel.PlayerB);

        Assert.That(crash, Is.EqualTo(((1030, 10L, 600L), (990, 10L, 200L))));
        Assert.That((InMemory(duel.A), InMemory(duel.B)), Is.EqualTo(((10L, 600L), (10L, 200L))), "given once");
    }

    // One duelist left: the other's pay is stored with the records.
    [Test]
    public void Result_IsStoredWithTheOnePay() {
        Duel duel = Start();
        Fight(duel);
        ((int, long, long), int)? crash = null;
        duel.A.World.OnRelease = () => crash ??= (Stored(duel.A), Stored(duel.B).Rating);
        duel.Field.Players.TryRemove(duel.PlayerB.ObjectId, out _);
        duel.Field.RankDuel!.Leave(duel.PlayerB);

        Assert.That(crash, Is.EqualTo(((1030, 10L, 600L), 990)));
        Assert.That((InMemory(duel.A), InMemory(duel.B)), Is.EqualTo(((10L, 600L), (0L, 0L))));
    }

    // The shared store refused (one account's lock is not given, as while a reset is stored): the result counts all the
    // same, and each is paid once.
    [Test]
    public void Result_WhoseSharedStoreIsRefused_CountsAndPaysOnce() {
        Duel duel = Start();
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        duel.B.World.OnAcquire = () => throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Internal, "test"));

        duel.Field.RankDuel!.Death(duel.PlayerB);

        Assert.That((Stored(duel.A).Rating, Stored(duel.B).Rating), Is.EqualTo((1030, 990)));
        Assert.That((InMemory(duel.A), InMemory(duel.B)), Is.EqualTo(((10L, 600L), (10L, 200L))));
        // The pay is in memory alone: it is saved soon, not with the next timed save.
        Assert.That(typeof(GameSession).GetField("saveSoonField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(duel.A.Session), Is.Not.Null, "no save asked for");
        Assert.That(typeof(GameSession).GetField("saveSoonField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(duel.B.Session), Is.Not.Null, "no save asked for");
    }

    // The shared store stopped at its commit. before: nothing of it is stored, so the records are saved alone and the
    // pay is in memory, for the next session save; after: all of it is stored, and paid once.
    [TestCase(false)]
    [TestCase(true)]
    public void Result_WhoseCommitIsStopped_CountsAndPaysOnce(bool kept) {
        Duel duel = Start(database: ScratchDatabase.Options());
        Fight(duel);
        WinRound(duel, duel.PlayerB);

        ScratchDatabase.WithCommitStopped(kept, () => duel.Field.RankDuel!.Death(duel.PlayerB));

        Assert.That((Stored(duel.A), Stored(duel.B)), Is.EqualTo(kept ? ((1030, 10L, 600L), (990, 10L, 200L)) : ((1030, 0L, 0L), (990, 0L, 0L))));
        Assert.That((InMemory(duel.A), InMemory(duel.B)), Is.EqualTo(((10L, 600L), (10L, 200L))));
    }

    // Records that cannot be saved at all change nothing and pay nobody.
    [Test]
    public void Result_NotSaved_PaysNobody() {
        Duel duel = Start();
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        Func<DbContext, bool> records = context => context.ChangeTracker.Entries().Any(entry =>
            entry.State is EntityState.Added or EntityState.Modified && entry.Metadata.ClrType.Name.Contains("RankDuel"));
        duel.A.FailSave = duel.B.FailSave = records;

        duel.Field.RankDuel!.Death(duel.PlayerB);
        duel.A.FailSave = duel.B.FailSave = null;

        Assert.That((InMemory(duel.A), InMemory(duel.B)), Is.EqualTo(((0L, 0L), (0L, 0L))));
        Assert.That((Stored(duel.A), Stored(duel.B)), Is.EqualTo(((1000, 0L, 0L), (1000, 0L, 0L))));
    }

    // A duelist who left before the result loses the rating but gets no tokens; the one in the field gets its own.
    [Test]
    public void Leaver_LosesRatingWithoutTokens() {
        Duel duel = Start();
        Fight(duel);
        duel.Field.Players.TryRemove(duel.PlayerB.ObjectId, out _);
        duel.Field.RankDuel!.Leave(duel.PlayerB);

        using GameStorage.Request db = duel.A.Storage.Context();
        RankDuelRecord b = db.GetRankDuelRecord(duel.B.CharacterId);
        Assert.That((b.Rating, b.WeeklyReward), Is.EqualTo((990, 0)));
        Assert.That(db.GetRankDuelRecord(duel.A.CharacterId).WeeklyReward, Is.EqualTo(10));
    }

    // A record of an earlier season starts over before the result moves it; the best rating stays.
    [Test]
    public void OldSeason_StartsOver() {
        Duel duel = Start(season: 91);
        using (GameStorage.Request db = duel.A.Storage.Context()) {
            var old = new RankDuelRecord { Season = 90, Rating = 2000, BestRating = 2100, WeeklyReward = 50 };
            old.Jobs[10] = new RankDuelJobRecord { Wins = 3 };
            db.SaveRankDuelRecord(duel.A.CharacterId, old);
        }
        Fight(duel);
        WinRound(duel, duel.PlayerB);
        duel.Field.RankDuel!.Death(duel.PlayerB);

        using GameStorage.Request check = duel.A.Storage.Context();
        RankDuelRecord a = check.GetRankDuelRecord(duel.A.CharacterId);
        Assert.That((a.Season, a.Rating, a.BestRating, a.WeeklyReward), Is.EqualTo((91, 1030, 2100, 60)));
        Assert.That(a.Jobs.ContainsKey(10), Is.False);
    }

    private static string Long(long value) => Convert.ToHexString(BitConverter.GetBytes(value));
    private static string Int(int value) => Convert.ToHexString(BitConverter.GetBytes(value));

    // Both duelists come after the result: each gets Pvp 15 once and one send-out (queued for the field's next
    // tick), and the exit leaves them alone (its own send-out would be a second one).
    [Test]
    public void LateArrivals_DismissedOnceAndSkippedByTheExit() {
        Duel duel = Start();
        long start = Environment.TickCount64;
        duel.Field.RankDuel!.Update(start + RankDuelMatchState.JoinMs * 100);
        Assert.That(duel.Field.RankDuel.Phase, Is.EqualTo(RankDuelPhase.Ended));
        duel.A.TakeSent();
        duel.B.TakeSent();
        int queued = duel.Field.Scheduler.Queued;

        duel.Field.RankDuel.Enter(duel.PlayerA);
        duel.Field.RankDuel.Enter(duel.PlayerB);
        duel.Field.RankDuel.Enter(duel.PlayerA);
        Assert.That(Pvp(duel.A), Is.EqualTo(new[] { "B600" + "0F" }));
        Assert.That(Pvp(duel.B), Is.EqualTo(new[] { "B600" + "0F" }));
        Assert.That(duel.Field.Scheduler.Queued, Is.EqualTo(queued + 2));

        duel.Field.RankDuel.Update(start + RankDuelMatchState.JoinMs * 100 + RankDuelMatchState.ResultMs);
        Assert.That(duel.Field.RankDuel.Phase, Is.EqualTo(RankDuelPhase.Closed));
        Assert.That(duel.Field.RankDuel.Runs, Is.False);
        Assert.That(duel.A.TakeSent(), Is.Empty);
        Assert.That(duel.B.TakeSent(), Is.Empty);
    }

    // Both records go in one save: a record of a character that is gone fails it, and the other is not written.
    [Test]
    public void Records_SavedTogetherOrNotAtAll() {
        Duel duel = Start();
        using GameStorage.Request db = duel.A.Storage.Context();
        var records = new Dictionary<long, RankDuelRecord> {
            [duel.A.CharacterId] = new() { Season = 90, Rating = 1500 },
            [987654321] = new() { Season = 90, Rating = 900 },
        };
        Assert.That(db.SaveRankDuelRecords(records), Is.False);
        Assert.That(db.GetRankDuelRecord(duel.A.CharacterId).Rating, Is.EqualTo(RankDuelRecord.StartRating));

        records.Remove(987654321);
        records[duel.B.CharacterId] = new RankDuelRecord { Season = 90, Rating = 900 };
        Assert.That(db.SaveRankDuelRecords(records), Is.True);
        Assert.That(db.GetRankDuelRecord(duel.A.CharacterId).Rating, Is.EqualTo(1500));
        Assert.That(db.GetRankDuelRecord(duel.B.CharacterId).Rating, Is.EqualTo(900));
    }

    // An onlooker (the observe offer's join) entering during the fight becomes an onlooker (Pvp 0x13 false) and gets the
    // duel's observer dialog (Trigger dialog kind 5) with both duelists; at the result the dialog closes and 0x13 true
    // ends it.
    [KmsClientOnly]
    [Test]
    public void Observer_DuringTheFight() {
        Duel duel = Start();
        Fight(duel);
        duel.Bystander.TakeSent();
        // A rating changed after the fight started: the dialog keeps the one read at its start.
        using (GameStorage.Request db = duel.A.Storage.Context()) {
            db.SaveRankDuelRecord(duel.B.CharacterId, new RankDuelRecord { Season = 90, Rating = 1500, BestRating = 1500 });
        }
        duel.Field.RankDuel!.Enter(duel.Bystander.Session.Player);
        List<byte[]> entered = duel.Bystander.TakeSent();
        Assert.That(Convert.ToHexString(entered[0]), Is.EqualTo("B600" + "13" + "00"));
        // The duelists' points, so the client follows their health into the dialog.
        Assert.That(Convert.ToHexString(entered[1]), Is.EqualTo("B600" + "64" + Int(duel.PlayerA.ObjectId) + "65000000" + "0000"));
        Assert.That(Convert.ToHexString(entered[2]), Is.EqualTo("B600" + "64" + Int(duel.PlayerB.ObjectId) + "66000000" + "0100"));
        string dialog = Convert.ToHexString(entered[3]);
        Assert.That(dialog, Does.Contain(Long(duel.B.CharacterId) + "00000000" + "00000000" + "00" + "E8030000"));
        Assert.That(dialog[..8], Is.EqualTo("4E00" + "0F" + "05"));
        Assert.That(dialog, Does.Contain(Long(duel.A.CharacterId)));
        Assert.That(dialog, Does.Contain(Long(duel.B.CharacterId)));

        WinRound(duel, duel.PlayerB);
        duel.Field.RankDuel.Death(duel.PlayerB);
        List<string> after = duel.Bystander.TakeSent().Select(Convert.ToHexString).ToList();
        Assert.That(after, Does.Contain("B600" + "13" + "01"));
        Assert.That(after.Any(packet => packet.StartsWith("4E000F05") && packet.EndsWith("01" + new string('0', 46 * 2))), Is.True);
    }

    // An onlooker takes no part: its friendly and hostile skills reach no player, and a duelist's friendly skills do
    // not reach it.
    [Test]
    public void Onlooker_IsNoTarget() {
        Duel duel = Start();
        Fight(duel);
        FieldPlayer onlooker = duel.Bystander.Session.Player;
        duel.Field.RankDuel!.Enter(onlooker);
        Assert.That(Pool(duel, onlooker, ApplyTargetType.Friendly), Is.Empty);
        Assert.That(Pool(duel, onlooker, ApplyTargetType.Hostile), Is.Empty);
        Assert.That(Pool(duel, duel.PlayerA, ApplyTargetType.Friendly), Does.Not.Contain(onlooker));
        Assert.That(Pool(duel, duel.PlayerA, ApplyTargetType.Friendly), Does.Contain(duel.PlayerB));
    }

    // The onlooker's client puts it at the zero point on Pvp 0x13 false (CPvpRankDuelComponent, SetPosition(Point3::ZERO)
    // with state flag 1). Outside the map's box that is where it watches from: no fall damage and no move back. Before,
    // every sync from there cost it health and moved it to its last ground. A bystander that is not an onlooker is
    // still returned and hurt.
    [Test]
    public void Onlooker_AtTheZeroPoint_IsNoFall() {
        Duel duel = Start();
        Fight(duel);
        FieldManager field = duel.Field;
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field, TriggerHallGameTests.FlatNavigation());
        var entities = (MapEntityMetadata) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        // A map box that does not hold the zero point (the arenas' duel points are far from it).
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", Any)!.SetValue(entities,
            new Prism(new BoundingBox(new Vector2(100, 1500), new Vector2(1500, -1500)), -1000, 3000));
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", Any)!.SetValue(entities, new[] {
            new Ms2SafeZone(new Vector3(200, 100, 0), Vector3.Zero, true),
        });
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(field, entities);
        var limit = (MapMetadataLimit) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapMetadataLimit));
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata))!.SetValue(field, field.Metadata with { Limit = limit with { FallDamage = true } });

        FieldPlayer player = duel.Bystander.Session.Player;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, field);
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new ConcurrentDictionary<int, DamageRecordTarget>());
        player.Stats.Values[BasicAttribute.Health].AddTotal(1000 - player.Stats.Values[BasicAttribute.Health].Total);
        player.Stats.Values[BasicAttribute.Health].Add(1000 - player.Stats.Values[BasicAttribute.Health].Current);
        player.LastGroundPosition = new Vector3(200, 100, 0);

        // Not an onlooker yet: the zero point is a fall, moved back above its last ground.
        player.Position = Vector3.Zero;
        field.EnsurePlayerPosition(player);
        Assert.That(player.Position, Is.Not.EqualTo(Vector3.Zero));
        Assert.That(player.Stats.Values[BasicAttribute.Health].Current, Is.LessThan(1000));

        field.RankDuel!.Enter(player);
        long hp = player.Stats.Values[BasicAttribute.Health].Current;
        for (int sync = 0; sync < 3; sync++) {
            player.Position = Vector3.Zero;
            field.EnsurePlayerPosition(player);
            Assert.That(player.Position, Is.EqualTo(Vector3.Zero));
        }
        Assert.That(player.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(hp));
    }

    // The duelists get the duel's observer dialog too (Trigger dialog kind 5): at the fight start with the fight's 180 s
    // (its timer) and both sides, after a round with the new win marks, and closed (character ids 0) at the result.
    // Before, only onlookers got it, and the live duelists saw no timer and no opponent's bar.
    [KmsClientOnly]
    [Test]
    public void Duelists_GetTheDuelDialog() {
        Duel duel = Start();
        duel.Field.RankDuel!.Enter(duel.PlayerA);
        duel.Field.RankDuel.Enter(duel.PlayerB);
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.LoadMs);
        duel.A.TakeSent();
        duel.B.TakeSent();
        duel.Field.RankDuel.Update(duel.Field.FieldTick + RankDuelMatchState.LoadMs + RankDuelMatchState.CountdownMs);
        foreach (TestGameSession test in new[] { duel.A, duel.B }) {
            List<string> dialogs = Dialogs(test);
            Assert.That(dialogs, Has.Count.EqualTo(1));
            // kind 5, the tick, 180000 ms, auto remove, then A and B with their health, 0 wins and rating 1000.
            Assert.That(dialogs[0][..8], Is.EqualTo("4E00" + "0F" + "05"));
            Assert.That(dialogs[0][16..26], Is.EqualTo("20BF0200" + "01"));
            Assert.That(dialogs[0], Does.Contain(Long(duel.A.CharacterId)));
            Assert.That(dialogs[0], Does.Contain(Long(duel.B.CharacterId) + Int((int) duel.PlayerB.Stats.Values[BasicAttribute.Health].Current)));
            Assert.That(dialogs[0], Does.EndWith("00" + "E8030000" + "00000000"));
        }

        duel.Field.RankDuel.Death(duel.PlayerB);
        // After the round: 0 ms and no auto remove, so the client keeps it open through the break.
        Assert.That(Dialogs(duel.A).Single()[16..26], Is.EqualTo("00000000" + "00"));
        Assert.That(Dialogs(duel.B).Single(), Does.Contain(Long(duel.A.CharacterId) + Int((int) duel.PlayerA.Stats.Values[BasicAttribute.Health].Current) + Int((int) duel.PlayerA.Stats.Values[BasicAttribute.Health].Total) + "01"));

        WinRound(duel, duel.PlayerB);
        duel.Field.RankDuel.Death(duel.PlayerB);
        foreach (TestGameSession test in new[] { duel.A, duel.B }) {
            Assert.That(Dialogs(test).Single(), Does.EndWith("01" + new string('0', 46 * 2)));
        }
    }

    private static List<string> Dialogs(TestGameSession test) {
        return test.TakeSent().Select(Convert.ToHexString).Where(packet => packet.StartsWith("4E000F05")).ToList();
    }

    private static List<IActor> Pool(Duel duel, FieldPlayer caster, ApplyTargetType type) {
        var prisms = new[] { new Prism(new Circle(Vector2.Zero, 500), -100, 300) };
        MethodInfo pool = typeof(FieldManager).GetMethod("GetTargetPool", Any)!;
        return ((IEnumerable<IActor>) pool.Invoke(duel.Field, [caster, prisms, type, 10, new List<IActor> { caster }])!).ToList();
    }

    // Every round runs out with no death: the match is a draw, both duelists get the draw's intro and the World is
    // told the match ended.
    [Test]
    public void EveryRoundRunningOut_IsADrawForBoth() {
        Duel duel = Start();
        Fight(duel);
        duel.A.TakeSent();
        duel.B.TakeSent();
        long tick = duel.Field.FieldTick + RankDuelMatchState.LoadMs + RankDuelMatchState.CountdownMs;
        for (int i = 0; i < 2000 && duel.Field.RankDuel!.Phase != RankDuelPhase.Ended; i++) {
            tick += 1000;
            duel.Field.RankDuel.Update(tick);
        }
        Assert.That(duel.Field.RankDuel!.Phase, Is.EqualTo(RankDuelPhase.Ended));
        string draw = "B600" + "1E";
        Assert.That(Pvp(duel.A).Any(packet => packet.StartsWith(draw)), Is.True);
        Assert.That(Pvp(duel.B).Any(packet => packet.StartsWith(draw)), Is.True);
    }

    // The instance types a rank duel's players cannot be moved out of by a duel request: the PvP, survival and
    // dungeon-lobby rooms refuse; open fields, homes and guild houses do not.
    [TestCase(InstanceType.solo, true)]
    [TestCase(InstanceType.GuildPvp, true)]
    [TestCase(InstanceType.RankingPvp, true)]
    [TestCase(InstanceType.MapleSurvival, true)]
    [TestCase(InstanceType.FieldWar, true)]
    [TestCase(InstanceType.none, false)]
    [TestCase(InstanceType.channelScale, false)]
    public void RefusesInstance_TheRoomsAreRefusedOpenFieldsAreNot(InstanceType type, bool refused) {
        Assert.That(RankDuelField.RefusesInstance(type), Is.EqualTo(refused));
    }
}
