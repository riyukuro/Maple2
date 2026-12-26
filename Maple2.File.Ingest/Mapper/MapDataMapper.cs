using Maple2.Database.Context;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.physxmodellibrary;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Common;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools.Extensions;
using Maple2.Tools.VectorMath;
using System.IO.Compression;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata.FieldEntity;

namespace Maple2.File.Ingest.Mapper;

public class MapDataMapper : TypeMapper<MapDataMetadata> {
    private const float BLOCK_SIZE = (float) Constant.BlockSize;
    private const float HALF_BLOCK = 0.5f * BLOCK_SIZE;

    private readonly HashSet<string> xBlocks;
    private readonly XBlockParser parser;

    private readonly StatsTracker mapByteStats = new StatsTracker();
    private readonly StatsTracker mapGridByteStats = new StatsTracker();
    private readonly StatsTracker mapGridBytePercentStats = new StatsTracker();
    private readonly StatsTracker mapXStats = new StatsTracker();
    private readonly StatsTracker mapYStats = new StatsTracker();
    private readonly StatsTracker mapZStats = new StatsTracker();
    private readonly StatsTracker alignedStats = new StatsTracker();
    private readonly StatsTracker alignedTrimmedStats = new StatsTracker();
    private readonly StatsTracker unalignedStats = new StatsTracker();
    private readonly HashSet<string> invalidLlids = [];
    private readonly HashSet<uint> missingLlids = [];

    public MapDataMapper(MetadataContext db, XBlockParser parser) {
        xBlocks = db.MapMetadata.Select(metadata => metadata.XBlock).ToHashSet();

        this.parser = parser;
    }

    private class StatsTracker {

        public ulong MinValue = ulong.MaxValue;
        public ulong MaxValue;
        public ulong AvgValue {
            get {
                if (Entries == 0) return 0;
                return TotalValue / Entries;
            }
        }
        public ulong Entries;
        public ulong TotalValue;

        public StatsTracker() { }

        public void AddValue(ulong value) {
            ++Entries;
            TotalValue += value;
            MinValue = ulong.Min(MinValue, value);
            MaxValue = ulong.Max(MaxValue, value);
        }
    }

    private FieldAccelerationStructure ParseMapEntities(IReadOnlyList<IMapEntity> entities) => Colliders(entities, invalidLlids, missingLlids);

    // The colliders of a map's entities and its npc collision, as the field stores them. The sets take the NIF assets already told of.
    internal static FieldAccelerationStructure Colliders(IReadOnlyList<IMapEntity> entities, ISet<string>? invalidLlids = null, ISet<uint>? missingLlids = null) {
        var gridAlignedEntities = new Dictionary<Vector3S, List<FieldEntity>>();
        var unalignedEntities = new List<FieldEntity>();
        var minIndex = new Vector3S(short.MaxValue, short.MaxValue, short.MaxValue);
        var maxIndex = new Vector3S(short.MinValue, short.MinValue, short.MinValue);
        var transform = new Transform();

        int vibrateObjectId = 0;

        foreach (IMapEntity entity in entities) {

            if (entity is not IPlaceable placeable) {
                continue;
            }

            Matrix4x4 transformation = MapColliders.EntityTransform(placeable, transform);

            Vector3 position = (1 / BLOCK_SIZE) * (placeable.Position - new Vector3(0, 0, HALF_BLOCK)); // offset to round to nearest
            var nearestCubeIndex = new Vector3S((short) Math.Floor(position.X + 0.5f), (short) Math.Floor(position.Y + 0.5f), (short) Math.Floor(position.Z + 0.5f));
            Vector3 voxelPosition = BLOCK_SIZE * new Vector3(nearestCubeIndex.X, nearestCubeIndex.Y, nearestCubeIndex.Z);
            FieldEntity? fieldEntity = MapColliders.Create(entity, placeable, transformation, vibrateObjectId, invalidLlids, missingLlids);
            if (fieldEntity is null) {
                continue;
            }
            if (fieldEntity is FieldVibrateEntity) {
                vibrateObjectId++;
            }

            BoundingBox3 entityBounds = fieldEntity.Bounds;

            var cellBounds = new BoundingBox3(
                min: voxelPosition - new Vector3(HALF_BLOCK, HALF_BLOCK, 0),
                max: voxelPosition + new Vector3(HALF_BLOCK, HALF_BLOCK, BLOCK_SIZE));

            if (!cellBounds.Contains(entityBounds, 1e-5f)) {
                // put in list for aabb tree
                unalignedEntities.Add(fieldEntity);

                continue;
            }

            // grid aligned
            minIndex = new Vector3S(Math.Min(minIndex.X, nearestCubeIndex.X), Math.Min(minIndex.Y, nearestCubeIndex.Y), Math.Min(minIndex.Z, nearestCubeIndex.Z));
            maxIndex = new Vector3S(Math.Max(maxIndex.X, nearestCubeIndex.X), Math.Max(maxIndex.Y, nearestCubeIndex.Y), Math.Max(maxIndex.Z, nearestCubeIndex.Z));

            if (!gridAlignedEntities.TryGetValue(nearestCubeIndex, out List<FieldEntity>? cellEntities)) {
                cellEntities = new List<FieldEntity>();
                gridAlignedEntities.Add(nearestCubeIndex, cellEntities);
            }

            cellEntities.Add(fieldEntity);
        }

        maxIndex += new Vector3S(0, 0, 1); // make room for potential spawn tiles

        var fieldData = new FieldAccelerationStructure { Collision = MapCollisionBuilder.Build(entities) };

        fieldData.AddEntities(gridAlignedEntities, minIndex, maxIndex, unalignedEntities, vibrateObjectId);

        return fieldData;
    }

    private static byte[] GetEmptyMap() {
        var mapData = new FieldAccelerationStructure();

        var writer = new ByteWriter();

        writer.WriteClass(mapData);

        return writer.ToArray();
    }

    protected override IEnumerable<MapDataMetadata> Map() {
        return parser.Parallel().Select(ParseMap).OrderBy(x => x.XBlock).ThenBy(x => x.Data.Length);
    }

    private MapDataMetadata ParseMap((string xblock, IEnumerable<IMapEntity> entities) map) {
        string xblock = map.xblock.ToLower();
        if (!xBlocks.Contains(xblock)) {
            return new MapDataMetadata(xblock, GetEmptyMap());
        }

        List<IMapEntity> entities = map.entities.ToList();
        FieldAccelerationStructure mapData = ParseMapEntities(entities);

        var writer = new ByteWriter();

        writer.WriteClass(mapData);

        byte[] data = writer.ToArray();
        var dataStream = new MemoryStream();

        using (var dstream = new DeflateStream(dataStream, CompressionLevel.SmallestSize)) {
            dstream.Write(data, 0, data.Length);
        }

        data = dataStream.ToArray();

        lock (this) {
            mapByteStats.AddValue((ulong) data.LongLength);
            mapGridByteStats.AddValue(mapData.GridBytesWritten);
            mapGridBytePercentStats.AddValue((ulong) (10000 * (float) mapData.GridBytesWritten / data.LongLength));
            mapXStats.AddValue((ulong) mapData.GridSize.X);
            mapYStats.AddValue((ulong) mapData.GridSize.Y);
            mapZStats.AddValue((ulong) mapData.GridSize.Z);
            alignedStats.AddValue((ulong) mapData.AlignedEntities.Length);
            alignedTrimmedStats.AddValue((ulong) mapData.AlignedTrimmedEntities.Length);
            unalignedStats.AddValue((ulong) mapData.UnalignedEntities.Length);
        }

        return new MapDataMetadata(xblock, data);
    }

    public void ReportStats() {
        Console.WriteLine($"Total maps parsed: {mapByteStats.Entries.ToString().ColorBlue()}");
        Console.WriteLine($"Total bytes: {mapByteStats.TotalValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Average map bytes: {mapByteStats.AvgValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Largest map bytes: {mapByteStats.MaxValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Largest map dimensions: {$"< {mapXStats.MaxValue}, {mapYStats.MaxValue}, {mapZStats.MaxValue} >".ColorBlue()} ");
        Console.WriteLine($"Average map dimensions: {$"< {mapXStats.AvgValue}, {mapYStats.AvgValue}, {mapZStats.AvgValue} >".ColorBlue()} ");
        Console.WriteLine($"Largest aligned entities: {alignedStats.MaxValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Average aligned entities: {alignedStats.AvgValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Largest trimmed aligned entities: {alignedTrimmedStats.MaxValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Average trimmed aligned entities: {alignedTrimmedStats.AvgValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Largest unaligned entities: {unalignedStats.MaxValue.ToString().ColorBlue()} ");
        Console.WriteLine($"Average unaligned entities: {unalignedStats.AvgValue.ToString().ColorBlue()} ");
    }
}
