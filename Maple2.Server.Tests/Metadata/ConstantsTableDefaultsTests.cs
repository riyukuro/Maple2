using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Metadata;

public class ConstantsTableDefaultsTests {
    // A price whose row is filtered out for the server's locale must not fall back to 0 (a free action).
    // The fallbacks are the client's own built-in values.
    [Test]
    public void MeretPrices_DefaultToTheClientsBuiltInValues() {
        var constants = new ConstantsTable();

        Assert.That(constants.MeratAirTaxiPrice, Is.EqualTo(390));
        Assert.That(constants.InventoryExpandPrice1Row, Is.EqualTo(390));
        Assert.That(constants.MeratConsumeChannelChat, Is.EqualTo(2));
        Assert.That(constants.MeratConsumeWorldChat, Is.EqualTo(5));
        Assert.That(constants.PetChangeNameMerat, Is.EqualTo(100));
        Assert.That(constants.SkillBookTreeAddTabFeeMerat, Is.EqualTo(1000));
        Assert.That(constants.UGCShopAdFeeMerat, Is.EqualTo(100));
        Assert.That(constants.WeddingProposeItemID, Is.EqualTo(11600482));
        Assert.That(constants.PetNameLengthMin, Is.EqualTo(2));
        Assert.That(constants.PetNameLengthMax, Is.EqualTo(12));
        Assert.That(constants.RecallPortalKeepTime, Is.EqualTo(60));
        Assert.That(constants.RecallPartyPortalKeepTime, Is.EqualTo(180));
    }

    // The npc regen and combat abandon defaults are the retail values (NpcTargetRules).
    [Test]
    public void NpcRegenAndAbandon_DefaultToTheRetailValues() {
        var constants = new ConstantsTable();

        Assert.That(constants.NpcHpRegenStartTime, Is.EqualTo(3));
        Assert.That(constants.NpcBossHpRegenStartTime, Is.EqualTo(3));
        Assert.That(constants.NpcHpRegenPeriod, Is.EqualTo(1));
        Assert.That(constants.NpcHpRegenPercent, Is.EqualTo(1.6666f));
        Assert.That(constants.NpcBossHpRegenPercent, Is.EqualTo(1.6666f));
        Assert.That(constants.NpcCombatAbandon, Is.EqualTo(8000));
        Assert.That(constants.BossCombatAbandon, Is.EqualTo(15000));
    }
}
