using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;

namespace Maple2.Model.Game.Field;

/// <summary>
/// The solid world of one map for npcs: where a floor or a wall is. Built once per map at ingest (MapCollisionBuilder)
/// and shared by every field of that map; queries allocate nothing.
/// </summary>
/// <remarks>
/// Two parts. A column grid over the 150-unit block cells: each column (x, y) holds its solid spans, runs of whole
/// cells in z, so a floor under a point is the top of a span. Everything that is not a whole cell on the grid (half
/// blocks, slopes, stairs, rotated or odd-sized boxes, mesh props) is in an AABB tree: oriented boxes and the up- and
/// side-facing triangles of the PhysX meshes. A query reads only the columns and tree nodes its bounds overlap.
/// Some boxes are floors only (a shape the map marks as not colliding, which still holds up what stands on it): they
/// count for <see cref="GroundAt"/> but not for <see cref="Blocked"/> or <see cref="Inside"/>.
/// </remarks>
public sealed class FieldCollision {
    public const float Block = Constant.BlockSize;
    private const float HalfBlock = 0.5f * Block;
    private const int LeafSize = 4;
    private const int StackSize = 64;

    /// <summary>An oriented box: its centre, its three unit axes and its half size along each.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Box(Vector3 Center, Vector3 AxisX, Vector3 AxisY, Vector3 AxisZ, Vector3 Half) {
        public Vector3 Extent => new(
            MathF.Abs(AxisX.X) * Half.X + MathF.Abs(AxisY.X) * Half.Y + MathF.Abs(AxisZ.X) * Half.Z,
            MathF.Abs(AxisX.Y) * Half.X + MathF.Abs(AxisY.Y) * Half.Y + MathF.Abs(AxisZ.Y) * Half.Z,
            MathF.Abs(AxisX.Z) * Half.X + MathF.Abs(AxisY.Z) * Half.Y + MathF.Abs(AxisZ.Z) * Half.Z);
    }

    /// <summary>A mesh triangle in world space; its front is (B - A) x (C - A).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C);

    // A tree node: its bounds, then either two children (Count == 0: left at Start, right at Start + 1) or a leaf of
    // Count primitives at refs[Start..]. A ref >= 0 is a triangle, ~ref a box.
    [StructLayout(LayoutKind.Sequential)]
    private struct Node {
        public Vector3 Min;
        public int Start;
        public Vector3 Max;
        public int Count;
    }

    // Columns: originX/Y is the cell index of column 0 (cell x covers x*150 - 75 .. x*150 + 75), columnStart has
    // width * height + 1 offsets into spans, spans are (bottom, top) cell z pairs (z*150 .. top*150), lowest first.
    private int originX, originY, width, height;
    private int[] columnStart = [0];
    private short[] spans = [];

    private Box[] boxes = [];
    // boxes[solidBoxes..] are floors only.
    private int solidBoxes;
    private Triangle[] triangles = [];
    private int[] refs = [];
    private Node[] nodes = [];

    public int ColumnCount => width * height;
    public int SpanCount => spans.Length / 2;
    public int BoxCount => boxes.Length;
    public int FloorOnlyBoxCount => boxes.Length - solidBoxes;
    public int TriangleCount => triangles.Length;
    public int NodeCount => nodes.Length;
    public bool IsEmpty => spans.Length == 0 && nodes.Length == 0;

    /// <summary>Bytes held by the arrays.</summary>
    public long Bytes => 4L * columnStart.Length + 2L * spans.Length + Unsafe.SizeOf<Box>() * (long) boxes.Length
                         + Unsafe.SizeOf<Triangle>() * (long) triangles.Length + 4L * refs.Length + Unsafe.SizeOf<Node>() * (long) nodes.Length;

    public FieldCollision() { }

    /// <summary>Makes the structure from whole solid cells (cell indices), the off-grid boxes and triangles, and the
    /// boxes that are floors only.</summary>
    public FieldCollision(IEnumerable<(int X, int Y, int Z)> cells, IReadOnlyList<Box> boxes, IReadOnlyList<Triangle> triangles,
            IReadOnlyList<Box>? floorBoxes = null) {
        BuildColumns(cells);
        this.boxes = floorBoxes is null ? boxes.ToArray() : boxes.Concat(floorBoxes).ToArray();
        solidBoxes = boxes.Count;
        this.triangles = triangles.ToArray();
        BuildTree();
    }

    /// <summary>The solid spans of the columns: cell x and y, and the cells bottom .. top - 1 (z*150 .. top*150).</summary>
    public IEnumerable<(int X, int Y, int Bottom, int Top)> Spans() {
        for (int column = 0; column < width * height; column++) {
            for (int s = columnStart[column]; s < columnStart[column + 1]; s++) {
                yield return (originX + column % width, originY + column / width, spans[2 * s], spans[2 * s + 1]);
            }
        }
    }

    /// <summary>The oriented boxes that are solid (walls and floors).</summary>
    public IEnumerable<Box> SolidBoxes() => boxes.Take(solidBoxes);

    /// <summary>The oriented boxes that are floors only.</summary>
    public IEnumerable<Box> FloorOnlyBoxes() => boxes.Skip(solidBoxes);

    /// <summary>The mesh triangles.</summary>
    public IReadOnlyList<Triangle> Triangles => triangles;

    /// <summary>A copy with more whole solid cells (a design lab room's cubes over its map's collision). The boxes,
    /// triangles and their tree are shared: nothing changes them after the structure is made.</summary>
    public FieldCollision WithCells(IEnumerable<(int X, int Y, int Z)> cells) {
        var copy = new FieldCollision {
            boxes = boxes,
            solidBoxes = solidBoxes,
            triangles = triangles,
            refs = refs,
            nodes = nodes,
        };
        IEnumerable<(int X, int Y, int Z)> own = Spans().SelectMany(span =>
            Enumerable.Range(span.Bottom, span.Top - span.Bottom).Select(z => (span.X, span.Y, z)));
        copy.BuildColumns(own.Concat(cells));
        return copy;
    }

    // Saturates far outside any map (and for NaN) so the cast and the origin offset cannot overflow.
    public static int CellOf(float coordinate) {
        float cell = MathF.Floor(coordinate / Block + 0.5f);
        if (cell > -CellLimit && cell < CellLimit) return (int) cell;
        return cell > 0 ? CellLimit : -CellLimit;
    }

    private const int CellLimit = 1 << 24;

    /// <summary>The bounds of everything solid; (0, 0) when empty.</summary>
    public (Vector3 Min, Vector3 Max) Extent() {
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        if (spans.Length > 0) {
            short low = short.MaxValue, high = short.MinValue;
            for (int i = 0; i < spans.Length; i += 2) {
                low = Math.Min(low, spans[i]);
                high = Math.Max(high, spans[i + 1]);
            }
            min = new Vector3((originX - 0.5f) * Block, (originY - 0.5f) * Block, low * Block);
            max = new Vector3((originX + width - 0.5f) * Block, (originY + height - 0.5f) * Block, high * Block);
        }
        if (nodes.Length > 0) {
            min = Vector3.Min(min, nodes[0].Min);
            max = Vector3.Max(max, nodes[0].Max);
        }
        return min.X > max.X ? (Vector3.Zero, Vector3.Zero) : (min, max);
    }

    #region Build
    private void BuildColumns(IEnumerable<(int X, int Y, int Z)> cells) {
        var byColumn = new Dictionary<(int, int), List<int>>();
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach ((int x, int y, int z) in cells) {
            if (!byColumn.TryGetValue((x, y), out List<int>? list)) {
                byColumn[(x, y)] = list = [];
            }
            list.Add(z);
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
        if (byColumn.Count == 0) {
            return;
        }

        originX = minX;
        originY = minY;
        width = maxX - minX + 1;
        height = maxY - minY + 1;
        columnStart = new int[width * height + 1];
        var spanList = new List<short>();
        for (int column = 0; column < width * height; column++) {
            columnStart[column] = spanList.Count / 2;
            if (!byColumn.TryGetValue((originX + column % width, originY + column / width), out List<int>? list)) {
                continue;
            }
            list.Sort();
            int bottom = list[0], top = list[0] + 1;
            for (int i = 1; i < list.Count; i++) {
                if (list[i] < top) {
                    continue; // the same cell twice
                }
                if (list[i] == top) {
                    top++;
                    continue;
                }
                spanList.Add((short) bottom);
                spanList.Add((short) top);
                bottom = list[i];
                top = bottom + 1;
            }
            spanList.Add((short) bottom);
            spanList.Add((short) top);
        }
        columnStart[width * height] = spanList.Count / 2;
        spans = spanList.ToArray();
    }

    private void BuildTree() {
        int count = boxes.Length + triangles.Length;
        if (count == 0) {
            return;
        }
        refs = new int[count];
        var mins = new Vector3[count];
        var maxs = new Vector3[count];
        var centers = new Vector3[count];
        for (int i = 0; i < triangles.Length; i++) {
            refs[i] = i;
            Triangle t = triangles[i];
            mins[i] = Vector3.Min(t.A, Vector3.Min(t.B, t.C));
            maxs[i] = Vector3.Max(t.A, Vector3.Max(t.B, t.C));
        }
        for (int i = 0; i < boxes.Length; i++) {
            int index = triangles.Length + i;
            refs[index] = ~i;
            Vector3 extent = boxes[i].Extent;
            mins[index] = boxes[i].Center - extent;
            maxs[index] = boxes[i].Center + extent;
        }
        for (int i = 0; i < count; i++) {
            centers[i] = 0.5f * (mins[i] + maxs[i]);
        }

        // Prim bounds are looked up through the order array so refs, mins and maxs stay in step while sorting.
        int[] order = Enumerable.Range(0, count).ToArray();
        var nodeList = new List<Node>(2 * count / LeafSize + 1) { default };
        var work = new Stack<(int Node, int Start, int Count)>();
        work.Push((0, 0, count));
        while (work.Count > 0) {
            (int nodeIndex, int start, int n) = work.Pop();
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            Vector3 cmin = new(float.MaxValue), cmax = new(float.MinValue);
            for (int i = start; i < start + n; i++) {
                min = Vector3.Min(min, mins[order[i]]);
                max = Vector3.Max(max, maxs[order[i]]);
                cmin = Vector3.Min(cmin, centers[order[i]]);
                cmax = Vector3.Max(cmax, centers[order[i]]);
            }
            Vector3 spread = cmax - cmin;
            if (n <= LeafSize || spread is { X: < 1e-3f, Y: < 1e-3f, Z: < 1e-3f }) {
                nodeList[nodeIndex] = new Node { Min = min, Max = max, Start = start, Count = n };
                continue;
            }
            // Median split on the widest axis of the centres.
            int axis = spread.X >= spread.Y && spread.X >= spread.Z ? 0 : spread.Y >= spread.Z ? 1 : 2;
            int half = n / 2;
            Span<int> slice = order.AsSpan(start, n);
            slice.Sort((a, b) => centers[a][axis].CompareTo(centers[b][axis]));
            int left = nodeList.Count;
            nodeList.Add(default);
            nodeList.Add(default);
            nodeList[nodeIndex] = new Node { Min = min, Max = max, Start = left, Count = 0 };
            work.Push((left, start, half));
            work.Push((left + 1, start + half, n - half));
        }

        int[] sortedRefs = new int[count];
        for (int i = 0; i < count; i++) {
            sortedRefs[i] = refs[order[i]];
        }
        refs = sortedRefs;
        nodes = nodeList.ToArray();
    }
    #endregion

    #region Queries
    /// <summary>
    /// The highest floor under (x, y) between z - down and z + up: the top of a solid span of the column, the top of a
    /// box met by a line going straight down, or an up-facing mesh triangle. Null when there is none in the window.
    /// </summary>
    public float? GroundAt(float x, float y, float z, float up, float down) {
        float top = z + up, bottom = z - down;
        float best = float.NegativeInfinity;

        int cx = CellOf(x) - originX, cy = CellOf(y) - originY;
        if (cx >= 0 && cx < width && cy >= 0 && cy < height) {
            int column = cy * width + cx;
            for (int i = columnStart[column]; i < columnStart[column + 1]; i++) {
                float spanTop = spans[2 * i + 1] * Block;
                if (spanTop >= bottom && spanTop <= top && spanTop > best) {
                    best = spanTop;
                }
            }
        }

        if (nodes.Length > 0) {
            var qmin = new Vector3(x - FloorBoxSeam, y - FloorBoxSeam, bottom);
            var qmax = new Vector3(x + FloorBoxSeam, y + FloorBoxSeam, top);
            Span<int> stack = stackalloc int[StackSize];
            int depth = 0;
            stack[depth++] = 0;
            while (depth > 0) {
                ref Node node = ref nodes[stack[--depth]];
                if (!Overlaps(node.Min, node.Max, qmin, qmax)) {
                    continue;
                }
                if (node.Count == 0) {
                    stack[depth++] = node.Start;
                    stack[depth++] = node.Start + 1;
                    continue;
                }
                for (int i = node.Start; i < node.Start + node.Count; i++) {
                    int r = refs[i];
                    float? hit = r >= 0 ? FloorOnTriangle(triangles[r], x, y) : FloorOnBox(boxes[~r], x, y, top, bottom);
                    if (hit is float h && h >= bottom && h <= top && h > best) {
                        best = h;
                    }
                }
            }
        }

        return best == float.NegativeInfinity ? null : best;
    }

    /// <summary>
    /// Whether a body moving straight from <paramref name="from"/> to <paramref name="to"/> runs into a wall: an upright
    /// box of half width <paramref name="radius"/> from <paramref name="step"/> over its z to <paramref name="bodyHeight"/>
    /// over it (so a rise lower than the step is walked onto). <paramref name="fraction"/> is how far along it gets
    /// (0..1). A solid the body already overlaps at the start is not counted, so a body inside one can move out.
    /// </summary>
    public bool Blocked(Vector3 from, Vector3 to, float radius, float bodyHeight, float step, out float fraction) {
        fraction = 1;
        float halfBody = 0.5f * (bodyHeight - step);
        if (halfBody <= 0) {
            return false;
        }
        var lift = new Vector3(0, 0, step + halfBody);
        Vector3 start = from + lift, end = to + lift;
        Vector3 delta = end - start;
        var grow = new Vector3(radius, radius, halfBody);
        Vector3 qmin = Vector3.Min(start, end) - grow, qmax = Vector3.Max(start, end) + grow;

        if (width > 0) {
            int x0 = Math.Max(CellOf(qmin.X - HalfBlock) - originX, 0), x1 = Math.Min(CellOf(qmax.X + HalfBlock) - originX, width - 1);
            int y0 = Math.Max(CellOf(qmin.Y - HalfBlock) - originY, 0), y1 = Math.Min(CellOf(qmax.Y + HalfBlock) - originY, height - 1);
            for (int cy = y0; cy <= y1; cy++) {
                for (int cx = x0; cx <= x1; cx++) {
                    int column = cy * width + cx;
                    float centerX = (originX + cx) * Block, centerY = (originY + cy) * Block;
                    for (int i = columnStart[column]; i < columnStart[column + 1]; i++) {
                        var min = new Vector3(centerX - HalfBlock, centerY - HalfBlock, spans[2 * i] * Block) - grow;
                        var max = new Vector3(centerX + HalfBlock, centerY + HalfBlock, spans[2 * i + 1] * Block) + grow;
                        if (SlabEnter(start, delta, min, max) is float t && t < fraction) {
                            fraction = t;
                        }
                    }
                }
            }
        }

        if (nodes.Length > 0) {
            Span<int> stack = stackalloc int[StackSize];
            int depth = 0;
            stack[depth++] = 0;
            while (depth > 0) {
                ref Node node = ref nodes[stack[--depth]];
                if (!Overlaps(node.Min, node.Max, qmin, qmax)) {
                    continue;
                }
                if (node.Count == 0) {
                    stack[depth++] = node.Start;
                    stack[depth++] = node.Start + 1;
                    continue;
                }
                for (int i = node.Start; i < node.Start + node.Count; i++) {
                    int r = refs[i];
                    float? hit = r >= 0
                        ? WallOnTriangle(triangles[r], from, delta, step, bodyHeight, radius)
                        : ~r < solidBoxes ? BoxEnter(boxes[~r], start, delta, grow) : null;
                    if (hit is float t && t < fraction) {
                        fraction = t;
                    }
                }
            }
        }

        return fraction < 1;
    }

    /// <summary>
    /// Whether a body of a character's height can stand on the floor at <paramref name="spot"/>: nothing solid in it, and
    /// no other floor in it that is higher than a step.
    /// </summary>
    public bool HasRoom(Vector3 spot) =>
        !Inside(spot with { Z = spot.Z + 0.5f * Block })
        && !Inside(spot with { Z = spot.Z + 0.8f * Block })
        && !(GroundAt(spot.X, spot.Y, spot.Z, StandHeight, 0) > spot.Z + ClimbHeight);

    // The height and the climb of the navmesh's agent.
    private const float StandHeight = 140;
    private const float ClimbHeight = 70;

    /// <summary>
    /// Whether a point lies inside a solid: a span of its column or a solid box (meshes have no inside), more than
    /// <paramref name="skin"/> under the solid's surface.
    /// </summary>
    public bool Inside(Vector3 point, float skin = 1) {
        int cx = CellOf(point.X) - originX, cy = CellOf(point.Y) - originY;
        if (cx >= 0 && cx < width && cy >= 0 && cy < height) {
            int column = cy * width + cx;
            float centerX = (originX + cx) * Block, centerY = (originY + cy) * Block;
            if (MathF.Abs(point.X - centerX) < HalfBlock - skin && MathF.Abs(point.Y - centerY) < HalfBlock - skin) {
                for (int i = columnStart[column]; i < columnStart[column + 1]; i++) {
                    if (point.Z > spans[2 * i] * Block + skin && point.Z < spans[2 * i + 1] * Block - skin) {
                        return true;
                    }
                }
            }
        }

        if (nodes.Length == 0) {
            return false;
        }
        Span<int> stack = stackalloc int[StackSize];
        int depth = 0;
        stack[depth++] = 0;
        while (depth > 0) {
            ref Node node = ref nodes[stack[--depth]];
            if (!Overlaps(node.Min, node.Max, point, point)) {
                continue;
            }
            if (node.Count == 0) {
                stack[depth++] = node.Start;
                stack[depth++] = node.Start + 1;
                continue;
            }
            for (int i = node.Start; i < node.Start + node.Count; i++) {
                int r = refs[i];
                if (r < 0 && ~r < solidBoxes && InsideBox(boxes[~r], point, skin)) {
                    return true;
                }
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Overlaps(Vector3 min, Vector3 max, Vector3 qmin, Vector3 qmax) {
        return min.X <= qmax.X && max.X >= qmin.X && min.Y <= qmax.Y && max.Y >= qmin.Y && min.Z <= qmax.Z && max.Z >= qmin.Z;
    }

    // The z where a vertical line through (x, y) meets the triangle, when the triangle faces up (its front seen from
    // above); none for a triangle facing down or on edge.
    private static float? FloorOnTriangle(in Triangle t, float x, float y) {
        Vector3 normal = Vector3.Cross(t.B - t.A, t.C - t.A);
        if (normal.Z <= 0) {
            return null;
        }
        if (Edge(t.A, t.B, x, y) < 0 || Edge(t.B, t.C, x, y) < 0 || Edge(t.C, t.A, x, y) < 0) {
            return null;
        }
        return t.A.Z - (normal.X * (x - t.A.X) + normal.Y * (y - t.A.Y)) / normal.Z;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Edge(Vector3 from, Vector3 to, float x, float y) {
        return (to.X - from.X) * (y - from.Y) - (to.Y - from.Y) * (x - from.X);
    }

    // Small seam tolerance on a box's horizontal local axes so a vertical floor query on the shared edge of rotated
    // adjacent tile slabs (e.g. 180-degree-rotated 75-half slabs where sin(pi) pushes the dot product to 75.0000065)
    // does not slip between them.
    private const float FloorBoxSeam = 1e-3f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalSeam(Vector3 axis) => MathF.Abs(axis.Z) < 1e-6f ? FloorBoxSeam : 0f;

    // The z where a line going straight down from `top` enters the box; none when the line starts inside it or misses.
    private static float? FloorOnBox(in Box box, float x, float y, float top, float bottom) {
        Vector3 origin = new Vector3(x, y, top) - box.Center;
        float length = top - bottom;
        float enter = float.NegativeInfinity, exit = float.PositiveInfinity;
        if (!Slab(Vector3.Dot(origin, box.AxisX), -length * box.AxisX.Z, box.Half.X + HorizontalSeam(box.AxisX), ref enter, ref exit)
            || !Slab(Vector3.Dot(origin, box.AxisY), -length * box.AxisY.Z, box.Half.Y + HorizontalSeam(box.AxisY), ref enter, ref exit)
            || !Slab(Vector3.Dot(origin, box.AxisZ), -length * box.AxisZ.Z, box.Half.Z + HorizontalSeam(box.AxisZ), ref enter, ref exit)) {
            return null;
        }
        if (enter < 0 || enter > 1 || enter > exit) {
            return null;
        }
        return top - enter * length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Slab(float origin, float direction, float half, ref float enter, ref float exit) {
        if (MathF.Abs(direction) < 1e-9f) {
            return origin >= -half && origin <= half;
        }
        float t0 = (-half - origin) / direction, t1 = (half - origin) / direction;
        if (t0 > t1) {
            (t0, t1) = (t1, t0);
        }
        enter = MathF.Max(enter, t0);
        exit = MathF.Min(exit, t1);
        return enter <= exit;
    }

    // Where a segment from `start` along `delta` enters the axis-aligned box, as a fraction; none when it misses it,
    // does not reach it or starts inside it.
    private static float? SlabEnter(Vector3 start, Vector3 delta, Vector3 min, Vector3 max) {
        float enter = float.NegativeInfinity, exit = float.PositiveInfinity;
        Vector3 half = 0.5f * (max - min), origin = start - 0.5f * (min + max);
        if (!Slab(origin.X, delta.X, half.X, ref enter, ref exit) || !Slab(origin.Y, delta.Y, half.Y, ref enter, ref exit)
            || !Slab(origin.Z, delta.Z, half.Z, ref enter, ref exit)) {
            return null;
        }
        return enter >= 0 && enter <= 1 && enter <= exit ? enter : null;
    }

    // The same against an oriented box grown by the body's half size along its own axes.
    private static float? BoxEnter(in Box box, Vector3 start, Vector3 delta, Vector3 grow) {
        Vector3 origin = start - box.Center;
        float enter = float.NegativeInfinity, exit = float.PositiveInfinity;
        if (!Slab(Vector3.Dot(origin, box.AxisX), Vector3.Dot(delta, box.AxisX), box.Half.X + Grown(box.AxisX, grow), ref enter, ref exit)
            || !Slab(Vector3.Dot(origin, box.AxisY), Vector3.Dot(delta, box.AxisY), box.Half.Y + Grown(box.AxisY, grow), ref enter, ref exit)
            || !Slab(Vector3.Dot(origin, box.AxisZ), Vector3.Dot(delta, box.AxisZ), box.Half.Z + Grown(box.AxisZ, grow), ref enter, ref exit)) {
            return null;
        }
        return enter >= 0 && enter <= 1 && enter <= exit ? enter : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Grown(Vector3 axis, Vector3 grow) {
        return MathF.Abs(axis.X) * grow.X + MathF.Abs(axis.Y) * grow.Y + MathF.Abs(axis.Z) * grow.Z;
    }

    private static bool InsideBox(in Box box, Vector3 point, float skin) {
        Vector3 local = point - box.Center;
        return MathF.Abs(Vector3.Dot(local, box.AxisX)) < box.Half.X - skin
               && MathF.Abs(Vector3.Dot(local, box.AxisY)) < box.Half.Y - skin
               && MathF.Abs(Vector3.Dot(local, box.AxisZ)) < box.Half.Z - skin;
    }

    // A wall triangle (steeper than a walkable slope) met by the body: the body's bottom (step over its z), middle and
    // top lines are tested against it, and the hit is moved back by the radius along the move.
    private static float? WallOnTriangle(in Triangle t, Vector3 from, Vector3 delta, float step, float bodyHeight, float radius) {
        Vector3 normal = Vector3.Cross(t.B - t.A, t.C - t.A);
        float length = normal.Length();
        if (length < 1e-6f || MathF.Abs(normal.Z) > WalkableNormalZ * length) {
            return null;
        }
        float moved = new Vector2(delta.X, delta.Y).Length();
        if (moved < 1e-4f) {
            return null;
        }
        float best = float.PositiveInfinity;
        for (int line = 0; line < 3; line++) {
            float z = line switch { 0 => step, 1 => 0.5f * (step + bodyHeight), _ => bodyHeight };
            // The segment is lengthened by the radius so a wall within reach of the end stops the body short of it.
            Vector3 start = from + new Vector3(0, 0, z);
            Vector3 reach = delta * (1 + radius / moved);
            if (SegmentTriangle(start, reach, t) is float hit) {
                best = MathF.Min(best, hit * (1 + radius / moved) - radius / moved);
            }
        }
        if (best == float.PositiveInfinity) {
            return null;
        }
        return MathF.Max(best, 0);
    }

    // cos 47 degrees: the navmesh's steepest walkable slope (DotRecastHelper agentMaxSlope).
    private const float WalkableNormalZ = 0.682f;

    // Moller-Trumbore, both faces: the fraction along the segment where it crosses the triangle.
    private static float? SegmentTriangle(Vector3 start, Vector3 delta, in Triangle t) {
        Vector3 e1 = t.B - t.A, e2 = t.C - t.A;
        Vector3 p = Vector3.Cross(delta, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-9f) {
            return null;
        }
        float inv = 1 / det;
        Vector3 s = start - t.A;
        float u = Vector3.Dot(s, p) * inv;
        if (u < 0 || u > 1) {
            return null;
        }
        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(delta, q) * inv;
        if (v < 0 || u + v > 1) {
            return null;
        }
        float hit = Vector3.Dot(e2, q) * inv;
        return hit >= 0 && hit <= 1 ? hit : null;
    }
    #endregion

    #region Serialization
    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(originX);
        writer.WriteInt(originY);
        writer.WriteInt(width);
        writer.WriteInt(height);
        WriteArray(writer, columnStart);
        WriteArray(writer, spans);
        WriteArray(writer, boxes);
        writer.WriteInt(solidBoxes);
        WriteArray(writer, triangles);
        WriteArray(writer, refs);
        WriteArray(writer, nodes);
    }

    public void ReadFrom(IByteReader reader) {
        originX = reader.ReadInt();
        originY = reader.ReadInt();
        width = reader.ReadInt();
        height = reader.ReadInt();
        columnStart = ReadArray<int>(reader);
        spans = ReadArray<short>(reader);
        boxes = ReadArray<Box>(reader);
        solidBoxes = reader.ReadInt();
        triangles = ReadArray<Triangle>(reader);
        refs = ReadArray<int>(reader);
        nodes = ReadArray<Node>(reader);
        if (columnStart.Length != width * height + 1) {
            throw new InvalidDataException($"Collision columns {columnStart.Length} for a {width} x {height} grid");
        }
        if (solidBoxes < 0 || solidBoxes > boxes.Length) {
            throw new InvalidDataException($"Collision solid boxes {solidBoxes} of {boxes.Length}");
        }
        CheckRanges();
    }

    // Every index a query follows, checked once at load so a bad blob fails here and not in a field tick: the column
    // span ranges, each ref's triangle or box, each leaf's refs, and each inner node's children (after it, so the tree
    // has no cycle, and shallow enough for the traversal stack).
    private void CheckRanges() {
        if (width < 0 || height < 0 || spans.Length % 2 != 0 || columnStart[0] != 0 || columnStart[^1] != spans.Length / 2) {
            throw new InvalidDataException($"Collision columns of a {width} x {height} grid do not cover its {spans.Length / 2} spans");
        }
        for (int column = 0; column < columnStart.Length - 1; column++) {
            if (columnStart[column] > columnStart[column + 1]) {
                throw new InvalidDataException($"Collision column {column} starts after the next one");
            }
        }
        foreach (int r in refs) {
            if (r >= 0 ? r >= triangles.Length : ~r >= boxes.Length) {
                throw new InvalidDataException($"Collision ref {r} past {triangles.Length} triangles and {boxes.Length} boxes");
            }
        }
        if (nodes.Length == 0) {
            return;
        }
        var level = new int[nodes.Length];
        for (int i = 0; i < nodes.Length; i++) {
            Node node = nodes[i];
            bool inner = node.Count == 0;
            bool inRange = inner
                ? node.Start > i && node.Start < nodes.Length - 1 && level[i] <= StackSize - 2
                : node.Count > 0 && node.Start >= 0 && node.Start <= refs.Length - node.Count;
            if (!inRange) {
                throw new InvalidDataException($"Collision node {i} (start {node.Start}, count {node.Count}) out of range");
            }
            if (inner) {
                level[node.Start] = level[node.Start + 1] = level[i] + 1;
            }
        }
    }

    private static void WriteArray<T>(IByteWriter writer, T[] array) where T : unmanaged {
        writer.WriteInt(array.Length);
        if (array.Length > 0) {
            writer.WriteBytes(MemoryMarshal.AsBytes(array.AsSpan()).ToArray());
        }
    }

    private static T[] ReadArray<T>(IByteReader reader) where T : unmanaged {
        int count = reader.ReadInt();
        if (count == 0) {
            return [];
        }
        byte[] bytes = reader.ReadBytes(count * Unsafe.SizeOf<T>());
        return MemoryMarshal.Cast<byte, T>(bytes).ToArray();
    }
    #endregion
}
