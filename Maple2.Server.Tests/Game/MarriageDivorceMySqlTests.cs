using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The divorce steps of an npc script function (MarriageManager.DivorceFunction): filing costs the fee and is stored
// at once with the state of the filer; a filing is refused (with the wedding error, nothing taken) short of mesos or
// for a marriage younger than the required days; the filer may cancel inside the cooling off. The writes are bulk
// updates the in-memory store cannot run: MySQL only (MS2_TEST_GAME_DB).
public class MarriageDivorceMySqlTests {
    private const int Fee = 1000;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private TestGameSession test = null!;
    private long marriageId;
    private StoreFaults faults = null!;

    private void Start(int marriedDaysAgo, bool engagedOnly = false) {
        if (Connection == null) {
            Assert.Ignore("the divorce's writes are bulk updates: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
        DbContextOptions options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection))
            .AddInterceptors(faults.Interceptors).Options;
        using (var context = new Ms2Context(options)) {
            context.Database.EnsureCreated();
        }
        test = new TestGameSession(options, Gender.Male);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { WeddingDivorceMeso = Fee, WeddingDivorceRequireMarriageDay = 30, WeddingCoolingOffDay = 7 });
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        using (GameStorage.Request db = test.Storage.Context()) {
            Account account = db.CreateAccount(new Account { Username = $"partner{test.AccountId}" }, "pw");
            var partner = new Character { AccountId = account.Id, Name = $"partner{test.AccountId}", Mastery = new Mastery() };
            partner.ReturnMaps.Push(2000062);
            long partnerId = db.CreateCharacter(partner)!.Id;
            marriageId = db.CreateMarriage(test.CharacterId, partnerId)!.Id;
            if (!engagedOnly) {
                Assume.That(db.SetMarried(marriageId, DateTime.UtcNow.AddDays(-marriedDaysAgo)), Is.True);
            }
            test.Session.Marriage.Marriage = db.GetMarriage(test.CharacterId)!;
        }
        test.Session.Currency.Meso = 5000;
        Assume.That(test.Session.SavePurchase(), Is.True, "the wallet stored before the divorce");
        test.TakeSent();
    }

    private MaritalStatus StoredStatus() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetMarriage(test.CharacterId)!.Status;
    }

    [Test]
    public void Filing_TakesTheFeeAndStoresTheFiledState() {
        Start(marriedDaysAgo: 40);

        bool filed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionFile);

        Assert.Multiple(() => {
            Assert.That(filed, Is.True);
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(5000 - Fee));
            Assert.That(DivorceRules.IsFiled(StoredStatus()), Is.True);
            Assert.That(DivorceRules.IsFiled(test.Session.Marriage.Marriage.Status), Is.True);
        });
    }

    // A filing whose store fails (here its last write) takes no fee and files nothing, in storage and in memory.
    [Test]
    public void Filing_NotStored_KeepsTheFee() {
        Start(marriedDaysAgo: 40);
        faults.Statement = "store-mark";

        bool filed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionFile);
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That(filed, Is.False);
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(test.StoredMeso(), Is.EqualTo(5000));
            Assert.That(StoredStatus(), Is.EqualTo(MaritalStatus.Married));
        });
    }

    // The filing is stored but the commit's answer is lost: it is filed and paid, in storage and in memory. Before, it
    // counted as failed, and the fee came back for a divorce that was filed.
    [Test]
    public void Filing_WhoseCommitAnswerIsLost_IsFiledAndPaid() {
        Start(marriedDaysAgo: 40);
        faults.LoseCommitAnswer = true;

        bool filed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionFile);

        Assert.Multiple(() => {
            Assert.That(faults.LoseCommitAnswer, Is.False, "the filing's commit lost its answer");
            Assert.That(filed, Is.True);
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(5000 - Fee));
            Assert.That(test.StoredMeso(), Is.EqualTo(5000 - Fee));
            Assert.That(DivorceRules.IsFiled(StoredStatus()), Is.True);
        });
    }

    // The filed divorce ends as the other partner agrees, and the filer gets the fee back by mail, both or nothing: a
    // refund that cannot be written keeps the divorce filed, and the next agreement refunds the fee once.
    [Test]
    public void Agreeing_RefundNotStored_StaysFiled_ThenRefundsOnce() {
        Start(marriedDaysAgo: 40);
        long filer = test.Session.Marriage.Partner.CharacterId;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assume.That(db.FileDivorce(marriageId, filer, DateTime.UtcNow), Is.True);
            test.Session.Marriage.Marriage = db.GetMarriage(test.CharacterId)!;
        }
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Mail>()
            .Any(entry => entry.State == EntityState.Added && entry.Entity.Currency.Meso > 0);

        bool failed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionAgree);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(failed, Is.False);
            Assert.That(DivorceRules.IsFiled(StoredStatus()), Is.True);
            Assert.That(Refunds(filer), Is.Empty);
        });

        bool agreed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionAgree);
        bool again = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionAgree);

        Assert.Multiple(() => {
            Assert.That((agreed, again), Is.EqualTo((true, false)));
            Assert.That(StoredStatus(), Is.EqualTo(MaritalStatus.Divorced));
            Assert.That(Refunds(filer), Is.EqualTo(new long[] { Fee }));
        });
    }

    private long[] Refunds(long characterId) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAllMail(characterId).Select(mail => mail.Meso).Where(meso => meso > 0).ToArray();
    }

    [Test]
    public void Filing_ShortOfMesos_IsRefusedWithTheLackError() {
        Start(marriedDaysAgo: 40);
        test.Session.Currency.Meso = Fee - 1;
        test.TakeSent();

        bool filed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionFile);

        Assert.Multiple(() => {
            Assert.That(filed, Is.False);
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(Fee - 1));
            Assert.That(StoredStatus(), Is.EqualTo(MaritalStatus.Married));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(
                WeddingPacket.Error(WeddingError.s_wedding_result_lack_meso_divorce).ToArray())));
        });
    }

    [Test]
    public void Filing_ForAMarriageYoungerThanTheRequiredDays_IsRefused() {
        Start(marriedDaysAgo: 5);

        bool filed = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionFile);

        Assert.Multiple(() => {
            Assert.That(filed, Is.False);
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(StoredStatus(), Is.EqualTo(MaritalStatus.Married));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Convert.ToHexString(
                WeddingPacket.Error(WeddingError.s_wedding_result_lack_marriage_date).ToArray())));
        });
    }

    [Test]
    public void TheFilerCancelsInsideTheCoolingOff_TheMarriageIsKept() {
        Start(marriedDaysAgo: 40);
        Assert.That(test.Session.Marriage.DivorceFunction(DivorceRules.FunctionFile), Is.True);

        bool cancelled = test.Session.Marriage.DivorceFunction(DivorceRules.FunctionCancel);

        Assert.Multiple(() => {
            Assert.That(cancelled, Is.True);
            Assert.That(StoredStatus(), Is.EqualTo(MaritalStatus.Married));
            Assert.That(test.Session.Marriage.Marriage.Id, Is.EqualTo(marriageId));
        });
    }

    // An engagement older than a week lapses: the stored marriage is deleted and the player's copy of it is dropped.
    [Test]
    public void AnEngagementOlderThanAWeek_LapsesAndIsDeleted() {
        Start(marriedDaysAgo: 0, engagedOnly: true);
        Assume.That(test.Session.Marriage.Marriage.Status, Is.EqualTo(MaritalStatus.Engaged));
        test.Session.Marriage.Marriage.CreationTime = DateTimeOffset.UtcNow.AddDays(-8).ToUnixTimeSeconds();

        typeof(Maple2.Server.Game.Manager.MarriageManager)
            .GetMethod("CheckEngagementExpiration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(test.Session.Marriage, null);

        using GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(db.GetMarriage(test.CharacterId), Is.Null);
            Assert.That(test.Session.Marriage.Marriage.Status, Is.EqualTo(MaritalStatus.Single));
        });
    }

    // Inside the week the engagement stays.
    [Test]
    public void AFreshEngagement_Stays() {
        Start(marriedDaysAgo: 0, engagedOnly: true);

        typeof(Maple2.Server.Game.Manager.MarriageManager)
            .GetMethod("CheckEngagementExpiration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(test.Session.Marriage, null);

        Assert.That(StoredStatus(), Is.EqualTo(MaritalStatus.Engaged));
    }

    private long NewCharacter(string tag) {
        using GameStorage.Request db = test.Storage.Context();
        Account account = db.CreateAccount(new Account { Username = $"{tag}{test.AccountId}" }, "pw");
        var character = new Character { AccountId = account.Id, Name = $"{tag}{test.AccountId}", Mastery = new Mastery() };
        character.ReturnMaps.Push(2000062);
        return db.CreateCharacter(character)!.Id;
    }

    private void ReserveHall() {
        using GameStorage.Request db = test.Storage.Context();
        WeddingHall? hall = db.CreateWeddingHall(new WeddingHall {
            Id = 0, MarriageId = marriageId, PackageId = 1, PackageHallId = 1,
            CeremonyTime = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds(),
            ReserverAccountId = test.AccountId, ReserverCharacterId = test.CharacterId,
            ReserverName = test.Session.PlayerName, PartnerName = test.Session.Marriage.Partner.Name,
        }, test.Session.Marriage.Marriage);
        Assume.That(hall, Is.Not.Null);
        test.Session.Marriage.WeddingHall = hall!;
    }

    // Wedding 0x1c: the guests are stored on the hall, the price is taken per new guest and the sender is answered; short of
    // mesos the invitation is refused with the wedding error, nothing stored and nothing taken.
    [Test]
    public void Invitations_StoreTheGuestsAndTakeThePrice_OrAreRefusedShortOfMesos() {
        Start(marriedDaysAgo: 40);
        ReserveHall();
        long first = NewCharacter("guestone");
        long second = NewCharacter("guesttwo");
        test.Session.Currency.Meso = 1500;

        WeddingError refused = test.Session.Marriage.SendInvitations([first, second]);

        Assert.Multiple(() => {
            Assert.That(refused, Is.EqualTo(WeddingError.s_wedding_result_lack_meso_invitation));
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(1500));
            Assert.That(test.Session.Marriage.WeddingHall.GuestList, Is.Empty);
        });

        test.Session.Currency.Meso = 5000;
        WeddingError sent = test.Session.Marriage.SendInvitations([first, second]);

        using GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(sent, Is.EqualTo(WeddingError.none));
            Assert.That(test.Session.Currency.Meso, Is.EqualTo(5000 - 2 * 1000));
            Assert.That(db.GetWeddingHall(test.Session.Marriage.Marriage)!.GuestList.Keys, Is.EquivalentTo(new[] { first, second }));
        });
    }

    // The guests and the price are one store: stopped at its last write, no guest is stored or mailed and nothing is
    // taken, and the same invitations can be sent again.
    [Test]
    public void Invitations_NotStored_InviteNobodyAndCostNothing() {
        Start(marriedDaysAgo: 40);
        ReserveHall();
        long guest = NewCharacter("guest");
        using GameStorage.Request db = test.Storage.Context();
        faults.Statement = "store-mark";

        WeddingError refused = test.Session.Marriage.SendInvitations([guest]);
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That(refused, Is.Not.EqualTo(WeddingError.none));
            Assert.That((test.Session.Currency.Meso, test.StoredMeso()), Is.EqualTo((5000L, 5000L)));
            Assert.That(test.Session.Marriage.WeddingHall.GuestList, Is.Empty);
            Assert.That(db.GetWeddingHall(test.Session.Marriage.Marriage)!.GuestList, Is.Empty);
            Assert.That(db.GetAllMail(guest), Is.Empty);
        });

        Assert.That(test.Session.Marriage.SendInvitations([guest]), Is.EqualTo(WeddingError.none));
        Assert.That((test.Session.Currency.Meso, test.StoredMeso()), Is.EqualTo((4000L, 4000L)));
    }
}
