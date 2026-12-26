using System.Collections.Generic;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// A played riding/<id>.xml row is read as the client's LoadRiding reads it (PlayedRides): the last available row, the
// client's defaults for an attribute left out, the seats of <passengers>, and a ride both have takes the played fields.
[NonParallelizable]
public class PlayedRidesTests {
    private Dictionary<string, int> oldFeatures = null!;

    [SetUp]
    public void EnableOneFeature() {
        oldFeatures = FeatureLocaleFilter.Features;
        FeatureLocaleFilter.Features = new Dictionary<string, int> { ["MassiveHideAndSeek"] = 1 };
    }

    [TearDown]
    public void RestoreTheFeatures() {
        FeatureLocaleFilter.Features = oldFeatures;
    }

    private static XmlDocument Document(string inner) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{inner}</ms2>");
        return document;
    }

    private static PlayedRides.Ride Read(string riding, float summonDefault = 1f) {
        XmlElement? row = PlayedRides.Last(Document(riding));
        Assert.That(row, Is.Not.Null);
        return PlayedRides.Read(50600269, row!, summonDefault);
    }

    [Test]
    public void AnAttributeLeftOut_HoldsTheClientsDefault() {
        PlayedRides.Ride ride = Read("<riding><basic id=\"50600269\" kfm=\"50600269_R_Cloud\" /></riding>");
        RideMetadata metadata = ride.Metadata;
        Assert.Multiple(() => {
            Assert.That(metadata.Id, Is.EqualTo(50600269));
            Assert.That(metadata.Model, Is.EqualTo("50600269_R_Cloud"));
            Assert.That(metadata.Basic.Type, Is.EqualTo(RideOnType.Default));
            Assert.That(metadata.Basic.SkillSetId, Is.EqualTo(0));
            // RideeData::Basic::Basic: the SummonRideeDuration constant, walkSpeed 1, the other speeds 0.
            Assert.That(metadata.Basic.SummonTime, Is.EqualTo(1f));
            Assert.That(metadata.Speed, Is.EqualTo(new RideMetadataSpeed(1f, 0, 0, 0)));
            Assert.That(metadata.Basic.RunXStamina, Is.EqualTo(0));
            Assert.That(metadata.Basic.EnableSwim, Is.False);
            Assert.That(metadata.Basic.FallDamageDown, Is.EqualTo(0));
            Assert.That(metadata.Basic.DisablePickUp, Is.False);
            Assert.That(metadata.Basic.EnableRideOffUi, Is.False);
            Assert.That(metadata.Basic.Passengers, Is.EqualTo(0));
            Assert.That(metadata.Stats, Is.Empty);
            // RideeData::Collision::Collision: 100 by 100 by 100, no physic; RideeData::Basic scale 1.
            Assert.That(metadata.Collision, Is.EqualTo(new RideMetadataCollision(100f, 100f, 100f, false)));
            Assert.That(metadata.Collision!.Scale, Is.EqualTo(1f));
            Assert.That(ride.Nif, Is.Empty);
        });
    }

    [Test]
    public void NamedAttributes_AreTaken() {
        PlayedRides.Ride ride = Read("""
            <riding>
              <basic id="99910051" type="battle" nif="ride_nif" kfm="99910051_R_Golem" skillSetID="99910050" rideSummonCastTime="0.08"
                     walkSpeed="2" runSpeed="5.25" runXSpeed="7" swimSpeed="1.5" enableSwim="1" runXConsumeEp="15"
                     fallDamageDown="30" disablePickUp="1" enableRideOffUI="true" scale="2.3" />
              <collision width="160" height="350" physic="1" />
              <stat hp="5000" pap="120" />
              <passengers>
                <passenger passengerid="0" />
                <passenger passengerid="1" />
                <passenger passengerid="2" feature="NotOpen" />
              </passengers>
            </riding>
            """);
        RideMetadata metadata = ride.Metadata;
        Assert.Multiple(() => {
            Assert.That(metadata.Basic.Type, Is.EqualTo(RideOnType.Battle));
            Assert.That(metadata.Model, Is.EqualTo("99910051_R_Golem"));
            Assert.That(ride.Nif, Is.EqualTo("ride_nif"));
            Assert.That(metadata.Basic.SkillSetId, Is.EqualTo(99910050));
            Assert.That(metadata.Basic.SummonTime, Is.EqualTo(0.08f));
            Assert.That(metadata.Speed, Is.EqualTo(new RideMetadataSpeed(2f, 5.25f, 7f, 1.5f)));
            Assert.That(metadata.Basic.EnableSwim, Is.True);
            Assert.That(metadata.Basic.RunXStamina, Is.EqualTo(15));
            Assert.That(metadata.Basic.FallDamageDown, Is.EqualTo(30));
            Assert.That(metadata.Basic.DisablePickUp, Is.True);
            Assert.That(metadata.Basic.EnableRideOffUi, Is.True);
            // The seat of a feature that is not open is not read (FUN_140784010 checks each <passenger>).
            Assert.That(metadata.Basic.Passengers, Is.EqualTo(2));
            Assert.That(metadata.Stats, Is.EquivalentTo(new Dictionary<BasicAttribute, long> {
                [BasicAttribute.Health] = 5000,
                [BasicAttribute.PhysicalAtk] = 120,
            }));
            // Each box attribute the row leaves out is 100 (depth here).
            // The box is posed at the ride's <basic scale>.
            Assert.That(metadata.Collision, Is.EqualTo(new RideMetadataCollision(160f, 350f, 100f, true, 2.3f)));
        });
    }

    [Test]
    public void TheLastAvailableRow_IsTheRide() {
        Assert.Multiple(() => {
            // An object ride of an open feature; a later row of a closed feature is not available.
            PlayedRides.Ride ride = Read("""
                <riding><basic type="default" kfm="first" /></riding>
                <riding feature="MassiveHideAndSeek"><basic type="object" kfm="second" /></riding>
                <riding feature="NotOpen"><basic type="battle" kfm="third" /></riding>
                """);
            Assert.That(ride.Metadata.Model, Is.EqualTo("second"));
            Assert.That(ride.Metadata.Basic.Type, Is.EqualTo(RideOnType.Object));
            Assert.That(PlayedRides.Last(Document("<riding feature=\"NotOpen\"><basic /></riding>")), Is.Null);
        });
    }

    private static float SummonRideeDuration(string rows) => PlayedRides.SummonRideeDuration(Document(rows));

    [Test]
    public void SummonRideeDuration_IsTheConstantsRow_Or5Seconds() {
        Assert.Multiple(() => {
            // The client's built-in 5000 ms (constantsblocks.cpp:880) without a row, without constants.xml, or with only
            // a row of a feature that is not open.
            Assert.That(SummonRideeDuration("<v key=\"Other\" value=\"1\" />"), Is.EqualTo(5f));
            Assert.That(PlayedRides.SummonRideeDuration((XmlDocument?) null), Is.EqualTo(5f));
            Assert.That(SummonRideeDuration("<v key=\"SummonRideeDuration\" value=\"1000\" feature=\"NotOpen\" />"), Is.EqualTo(5f));
            // The last available row, ms to s.
            Assert.That(SummonRideeDuration("""
                <v key="SummonRideeDuration" value="2000" />
                <v key="SummonRideeDuration" value="1000" feature="MassiveHideAndSeek" />
                <v key="SummonRideeDuration" value="3000" feature="NotOpen" />
                """), Is.EqualTo(1f));
        });

        // A row that names no cast time takes it, over the pack's.
        RideMetadata pack = Read("<riding><basic kfm=\"pack\" rideSummonCastTime=\"0.1\" walkSpeed=\"1\" /></riding>").Metadata;
        var counts = new PlayedRides.Counts();
        RideMetadata merged = PlayedRides.Merge(pack, Read("<riding><basic kfm=\"pack\" /></riding>", SummonRideeDuration("")), counts);
        Assert.Multiple(() => {
            Assert.That(merged.Basic.SummonTime, Is.EqualTo(5f));
            Assert.That(counts.SummonTime, Is.EqualTo(1));
            Assert.That(counts.Model, Is.EqualTo(0));
        });
    }

    [Test]
    public void ARideBothHave_CountsEachChangedField() {
        RideMetadata pack = Read("""
            <riding><basic kfm="k" walkSpeed="1" /><passengers /></riding>
            """).Metadata;
        PlayedRides.Ride played = Read("""
            <riding><basic kfm="k" runSpeed="5" scale="1.5" /><stat hp="10" /><passengers><passenger passengerid="0" /></passengers></riding>
            """);
        var counts = new PlayedRides.Counts();
        RideMetadata merged = PlayedRides.Merge(pack, played, counts);
        Assert.Multiple(() => {
            Assert.That(merged, Is.SameAs(played.Metadata));
            // The box's size is the same; only its scale changed.
            Assert.That(counts.Collision, Is.EqualTo(0));
            Assert.That(counts.Scale, Is.EqualTo(1));
            Assert.That(counts.Passengers, Is.EqualTo(1));
            Assert.That(counts.Speed, Is.EqualTo(1));
            Assert.That(counts.Stats, Is.EqualTo(1));
            Assert.That(counts.Model + counts.Type + counts.SkillSetId + counts.SummonTime + counts.RunXStamina + counts.EnableSwim
                + counts.FallDamageDown + counts.DisablePickUp + counts.EnableRideOffUi, Is.EqualTo(0));
        });
    }

    // The global client's seats are in riding/passenger/<id>.xml, not in the ride's own file: they stay as the pack has them.
    [Test]
    public void SeatsInTheirOwnFiles_StayThePacks() {
        RideMetadata pack = Read("<riding><basic kfm=\"k\" /><passengers><passenger passengerid=\"0\" /></passengers></riding>").Metadata;
        PlayedRides.Ride played = Read("<riding><basic kfm=\"k\" runSpeed=\"5\" /></riding>");
        Assert.Multiple(() => {
            Assert.That(PlayedRides.Merge(pack, played, new PlayedRides.Counts(), passengerFiles: true).Basic.Passengers, Is.EqualTo(1));
            Assert.That(PlayedRides.Merge(pack, played, new PlayedRides.Counts(), passengerFiles: true).Speed.RunSpeed, Is.EqualTo(5f));
            Assert.That(PlayedRides.Merge(pack, played, new PlayedRides.Counts()).Basic.Passengers, Is.EqualTo(0));
        });
    }
}
