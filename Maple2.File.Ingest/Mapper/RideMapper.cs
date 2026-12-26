using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Riding;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Tools;

namespace Maple2.File.Ingest.Mapper;

// The rides of the data folder's pack, with the played client's riding/ data over them (PlayedRides): a ride both
// have takes the played client's fields, a ride only the played client has is added (the items and additional
// effects that name it summon it), and a ride only the pack has stays as the pack has it. Without a played client
// the pack's rides as they are.
public class RideMapper : TypeMapper<RideMetadata> {
    private readonly RidingParser parser;
    private readonly M2dReader xmlReader;
    private readonly M2dReader? playedReader;

    public RideMapper(M2dReader xmlReader, M2dReader? playedReader = null) {
        parser = new RidingParser(xmlReader);
        this.xmlReader = xmlReader;
        this.playedReader = playedReader;
    }

    protected override IEnumerable<RideMetadata> Map() {
        Dictionary<int, PlayedRides.Ride> played = PlayedRides.Read(playedReader);
        var counts = new PlayedRides.Counts();
        int playedOnly = 0;
        var packIds = new HashSet<int>();
        IEnumerable<RideMetadata> rides = QuestMapper.PlayedOverPack(Pack(packIds), playedReader == null ? null : () => played.OrderBy(entry => entry.Key).Select(entry => entry.Value.Metadata),
            ride => ride.Id, playedReader == null ? null : played.Keys.ToHashSet(),
            (pack, ride) => PlayedRides.Merge(pack, played[ride.Id], counts, ClientVersion.IsGms2), () => playedOnly++);
        foreach (RideMetadata ride in rides) {
            yield return ride;
        }
        if (playedReader != null) {
            int packOnly = packIds.Count(id => !played.ContainsKey(id));
            Console.WriteLine($"rides: {counts.Rides} both have take the played client's fields; changed: model {counts.Model}, type {counts.Type}, "
                + $"skill set {counts.SkillSetId}, summon time {counts.SummonTime}, dash stamina {counts.RunXStamina}, swim {counts.EnableSwim}, "
                + $"fall damage down {counts.FallDamageDown}, passengers {counts.Passengers}, pick up {counts.DisablePickUp}, get-off button {counts.EnableRideOffUi}, speeds {counts.Speed}, "
                + $"stats {counts.Stats}, collision {counts.Collision}, scale {counts.Scale}");
            Console.WriteLine($"rides: {playedOnly} only in the played client's riding data, read from it; {packOnly} only in the pack, kept from it"
                + (packOnly > 0 ? ": " + string.Join(", ", packIds.Where(id => !played.ContainsKey(id)).Order().Take(10)) : ""));
        }
    }

    // The pack's rides (riding/<id>.xml, the passengers in riding/passenger/<id>.xml); packIds collects their ids.
    private IEnumerable<RideMetadata> Pack(HashSet<int> packIds) {
        var passengers = new Dictionary<int, int>();
        foreach ((int id, IList<PassengerRiding> data) in parser.ParsePassenger()) {
            passengers[id] = data.Count;
        }

        Dictionary<int, (float Scale, bool RideOffUi)> unparsed = PlayedRides.Unparsed(xmlReader);
        foreach ((int id, Riding data) in parser.Parse()) {
            packIds.Add(id);
            (float scale, bool rideOffUi) = unparsed.GetValueOrDefault(id, (1f, false));
            yield return new RideMetadata(
                Id: id,
                Model: data.basic.kfm,
                Basic: new RideMetadataBasic(
                    Type: Enum.TryParse(data.basic.type.ToString(), true, out RideOnType type) ? type : RideOnType.Default,
                    SkillSetId: data.basic.skillSetID,
                    SummonTime: data.basic.rideSummonCastTime,
                    RunXStamina: data.basic.runXConsumeEp,
                    EnableSwim: data.basic.enableSwim,
                    FallDamageDown: data.basic.fallDamageDown,
                    Passengers: passengers.GetValueOrDefault(id),
                    DisablePickUp: data.basic.disablePickUp,
                    EnableRideOffUi: rideOffUi),
                Speed: new RideMetadataSpeed(
                    WalkSpeed: data.basic.walkSpeed,
                    RunSpeed: data.basic.runSpeed,
                    RunXSpeed: data.basic.runXSpeed,
                    SwimSpeed: data.basic.swimSpeed),
                Stats: data.stat.ToDictionary(),
                // Every pack row names width, height and depth (the parser cannot tell one left out from 0), and physic
                // where it is true, so these are the values the client reads (RideeData::Collision, ridingtable.cpp:422-434).
                // The scale is the row's <basic scale>, read from the file as enableRideOffUI is (the parser has no field for them).
                Collision: new RideMetadataCollision(data.collision.width, data.collision.height, data.collision.depth, data.collision.physic,
                    scale)
            );
        }
    }
}
