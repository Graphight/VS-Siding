using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VSSiding;

// Nx x + Ny y + Nz z <= D, in block units: the side of a plane a roof-hosted wall keeps.
internal readonly record struct HalfSpace(double Nx, double Ny, double Nz, double D)
{
    // An upright half-space, the split between a valley's two cells, bounds where a cell stands rather than how high it reaches.
    internal double HeightAt(double x, double z) => Ny != 0 ? (D - Nx * x - Nz * z) / Ny
        : Nx * x + Nz * z <= D + RoofCut.Epsilon ? double.PositiveInfinity : double.NegativeInfinity;

    // The same half-space in the coordinates of the cell (dx, dy, dz) blocks from this one's.
    internal HalfSpace SeenFrom(int dx, int dy, int dz) => this with { D = D - Nx * dx - Ny * dy - Nz * dz };
}

// A Roofing roof spans the cell of the wall it hosts, so the wall keeps only the part under the roof's slope. The slope comes
// from the roof's own boxes, a staircase whose step corners lie on it, and the part kept is a union of convex cells, each the
// half-spaces it lies inside.
internal static class RoofCut
{
    internal const double Epsilon = 1e-4;

    // A quarter voxel off the line still counts as on it: the probe prints a step's thirds of a block to a tenth of a voxel.
    private const double OnTheLine = 1.0 / 64;

    internal const int Strips = 8;

    internal static readonly IEqualityComparer<HalfSpace[][]> CellsComparer = new ByValue();

    // The one slope rising toward side that every box steps up, or null. A box spanning the run is no step of it (a ridge's slab,
    // a corner's).
    internal static HalfSpace? PlaneFrom(Cuboidf[]? boxes, string? side)
    {
        if (boxes == null || side == null || BlockFacing.FromCode(side) is not { IsHorizontal: true } facing) return null;
        return boxes.Any(box => Spans(box, facing)) ? null : Slope(boxes, facing);
    }

    // The slope through the lowest step's low corner and the highest step's high corner, rising toward facing; null unless every
    // step's corners lie on it.
    private static HalfSpace? Slope(IReadOnlyCollection<Cuboidf> steps, BlockFacing facing)
    {
        bool alongX = facing.Axis == EnumAxis.X;
        bool risesPositive = facing.Normali.X + facing.Normali.Z > 0;

        (double u, double y)? low = null, high = null;
        foreach (var box in steps)
        {
            var (boxLow, boxHigh) = Corners(box, alongX, risesPositive);
            if (low == null || boxLow.y < low.Value.y) low = boxLow;
            if (high == null || boxHigh.y > high.Value.y) high = boxHigh;
        }

        if (low is not { } l || high is not { } h || Math.Abs(h.u - l.u) < Epsilon) return null;
        double rise = (h.y - l.y) / (h.u - l.u), at = l.y - rise * l.u, scale = Math.Sqrt(1 + rise * rise);
        bool OnLine((double u, double y) corner) => Math.Abs(at + rise * corner.u - corner.y) / scale <= OnTheLine;

        foreach (var box in steps)
        {
            var (boxLow, boxHigh) = Corners(box, alongX, risesPositive);
            if (!OnLine(boxLow) || !OnLine(boxHigh)) return null;
        }

        return alongX ? new HalfSpace(-rise, 1, 0, at) : new HalfSpace(0, 1, -rise, at);
    }

    // A corner piece's boxes are two slopes' steps, one rising toward side and one across it, each step kept where its slope is
    // the lower (an outer corner, a hip) or the higher (an inner corner, a valley), so a step spanning one slope's run is the
    // other's. Only a valley's boxes reach the higher plane everywhere. A hip keeps the one cell under both planes, a valley two,
    // split upright where the planes cross.
    private static HalfSpace[][]? CornerFrom(Cuboidf[]? boxes, string? side)
    {
        if (boxes == null || side == null || BlockFacing.FromCode(side) is not { IsHorizontal: true } facing) return null;
        if (boxes.Any(box => Spans(box, facing) && Spans(box, facing.GetCW()))
            || Slope(boxes.Where(box => !Spans(box, facing)).ToArray(), facing) is not { } rising) return null;

        foreach (var across in new[] { facing.GetCW(), facing.GetCCW() })
        {
            if (Slope(boxes.Where(box => !Spans(box, across)).ToArray(), across) is not { } other) continue;
            if (Reaches(boxes, (x, z) => Math.Max(rising.HeightAt(x, z), other.HeightAt(x, z))))
                return [[rising, Over(rising, other)], [other, Over(other, rising)]];
            if (Reaches(boxes, (x, z) => Math.Min(rising.HeightAt(x, z), other.HeightAt(x, z)))) return [[rising, other]];
        }

        return null;
    }

    // Whether the boxes' tops reach the height over every strip's middle both ways across the cell.
    private static bool Reaches(Cuboidf[] steps, System.Func<double, double, double> height)
    {
        for (int i = 0; i < Strips; i++)
        {
            for (int j = 0; j < Strips; j++)
            {
                double x = (i + 0.5) / Strips, z = (j + 0.5) / Strips;
                if (!steps.Any(box => box.X1 < x && x < box.X2 && box.Z1 < z && z < box.Z2 && box.Y2 >= height(x, z) - OnTheLine)) return false;
            }
        }

        return true;
    }

    // Where a's plane is at or over b's, both planes as Slope makes them.
    private static HalfSpace Over(HalfSpace a, HalfSpace b) => new(a.Nx - b.Nx, 0, a.Nz - b.Nz, a.D - b.D);

    // The convex cells a wall in the roof's cell keeps, or null where the roof's boxes name no slope Siding reads. A ridge is a
    // flat slab one level over the slopes either side, and the cell under it holds no roof, so under a ridge the wall keeps the
    // one cell under every slope a step down and over that rises toward it, slopeBelow answering that roof's boxes and side.
    internal static HalfSpace[][]? CellsAt(Cuboidf[]? boxes, string? side, System.Func<BlockFacing, (Cuboidf[]? boxes, string? side)>? slopeBelow = null)
    {
        if (PlaneFrom(boxes, side) is { } plane) return [[plane]];
        if (CornerFrom(boxes, side) is { } corner) return corner;
        if (slopeBelow == null || boxes is not { Length: > 0 } || !boxes.All(IsSlab)) return null;

        var planes = new List<HalfSpace>();
        foreach (var facing in BlockFacing.HORIZONTALS)
        {
            var (belowBoxes, belowSide) = slopeBelow(facing);
            if (belowSide == facing.Opposite.Code && PlaneFrom(belowBoxes, belowSide) is { } below)
                planes.Add(below.SeenFrom(-facing.Normali.X, 1, -facing.Normali.Z));
        }

        return planes.Count > 0 ? [[.. planes]] : null;
    }

    // Each box cut into Strips strips along the way the cut falls further across it (the slope's run, or under a corner either),
    // each as high as the cut at its middle, so its cut end lies either side of the slope by half a strip's rise, as decision
    // 0067's deck strips straddle the panel's line. A box wholly under the cut is kept as it is, and a strip wholly over it is
    // dropped. shortcut: a strip is read at the box's middle across it, so under a corner a thick box's top is off by the cut's
    // fall across it; cut such a box both ways if that shows in game. With above, each box keeps the part over the cut instead.
    internal static Cuboidf[] ClipBoxes(Cuboidf[] boxes, HalfSpace[][] cells, bool above = false)
    {
        var clipped = new List<Cuboidf>();
        foreach (var box in boxes)
        {
            float[] byX = Tops(box, cells, alongX: true), byZ = Tops(box, cells, alongX: false);
            bool alongX = byX.Max() - byX.Min() > byZ.Max() - byZ.Min();
            float[] tops = alongX ? byX : byZ;
            double lo = alongX ? box.X1 : box.Z1, hi = alongX ? box.X2 : box.Z2;

            if (tops.All(top => above ? top <= box.Y1 : top >= box.Y2))
            {
                clipped.Add(box);
                continue;
            }

            for (int k = 0; k < Strips; k++)
            {
                float y1 = above ? Math.Max(box.Y1, tops[k]) : box.Y1, y2 = above ? box.Y2 : tops[k];
                if (y2 <= y1 + Epsilon) continue;
                float u1 = (float)(lo + (hi - lo) * k / Strips), u2 = (float)(lo + (hi - lo) * (k + 1) / Strips);
                clipped.Add(alongX
                    ? new Cuboidf(u1, y1, box.Z1, u2, y2, box.Z2)
                    : new Cuboidf(box.X1, y1, u1, box.X2, y2, u2));
            }
        }

        return clipped.ToArray();
    }

    // The box's top in each of Strips strips along one way, read at their middles and at the box's middle the other way.
    private static float[] Tops(Cuboidf box, HalfSpace[][] cells, bool alongX)
    {
        double lo = alongX ? box.X1 : box.Z1, hi = alongX ? box.X2 : box.Z2;
        double across = alongX ? (box.Z1 + box.Z2) / 2.0 : (box.X1 + box.X2) / 2.0;
        var tops = new float[Strips];
        for (int k = 0; k < Strips; k++)
        {
            double middle = lo + (hi - lo) * (k + 0.5) / Strips;
            tops[k] = (float)Math.Min(box.Y2, alongX ? Height(cells, middle, across) : Height(cells, across, middle));
        }

        return tops;
    }

    // The cut's height over (x, z): the highest of its cells, each as high as the lowest of its planes.
    internal static double Height(HalfSpace[][] cells, double x, double z)
        => cells.Max(cell => cell.Min(half => half.HeightAt(x, z)));

    // The lowest the cut reaches along a side face's edge of the cell, between from and to along the face, held to the cell:
    // as high as the face dams liquid. shortcut: reads the span's ends only. A cell's cut, the lowest of its planes, is lowest at
    // an end; a valley's, the higher of two, is too while one of the two is level along the face, as on every side face of a
    // Roofing valley; read the planes' crossings too if a cut ever dips mid-span.
    internal static double FaceHeight(HalfSpace[][] cells, BlockFacing face, double from = 0, double to = 1)
    {
        double edge = face.Normali.X + face.Normali.Z > 0 ? 1 : 0;
        double At(double along) => face.Axis == EnumAxis.Z ? Height(cells, along, edge) : Height(cells, edge, along);
        double height = Math.Min(At(from), At(to));
        return height >= 1 - Epsilon ? 1 : Math.Max(0, height);
    }

    // Whether an attachment area on a side face, in inclusive voxels as vanilla passes one (the face's own axis unused), lies
    // under the cut. No area is the whole face.
    internal static bool Holds(HalfSpace[][] cells, BlockFacing face, Cuboidi? area)
    {
        if (area == null) return FaceHeight(cells, face) >= 1;
        var (from, to) = face.Axis == EnumAxis.Z ? (area.X1, area.X2) : (area.Z1, area.Z2);
        return FaceHeight(cells, face, from / 16.0, (to + 1) / 16.0) >= Math.Min(1, (area.Y2 + 1) / 16.0) - Epsilon;
    }

    // Every mesh built under one roof is cached under the cut's value as well as the wall's state.
    internal static string Key(HalfSpace[][] cells)
        => string.Join("/", cells.Select(cell => string.Join(";", cell.Select(half
            => string.Create(CultureInfo.InvariantCulture, $"{half.Nx:R},{half.Ny:R},{half.Nz:R},{half.D:R}")))));

    // A copy of the shape in which each selected element the cut crosses is cut at every voxel along each way the cut falls across
    // it (StairsOf), each piece as high as the cut at its middle, so the tesselator draws the cut as a staircase of rectangles with
    // their own uvs. With SSBOs on, the chunk shader rebuilds every quad's fourth corner from the other three and
    // its uvs from two corners, so it draws any face that is no rectangle as a parallelogram (decision 0107). A strip wholly over
    // the cut is dropped, an element wholly under it kept, and the cached shape is never written. A turned element, a diagonal's,
    // is kept whole: a diagonal hosts nothing.
    internal static Shape Staircase(Shape shape, string[] selectiveElements, Vec3f rotation, HalfSpace[][] cells)
    {
        var selected = selectiveElements.ToHashSet();
        var matrix = new float[16];
        Mat4f.RotateXYZ(matrix, rotation.X * GameMath.DEG2RAD, rotation.Y * GameMath.DEG2RAD, rotation.Z * GameMath.DEG2RAD);
        var center = new Vec3f(0.5f, 0.5f, 0.5f);
        var point = new float[3];

        // The cut's height in voxels over a point in the shape's voxels, the point turned as TesselateShape turns the mesh.
        double HeightAt(double x, double y, double z)
        {
            (point[0], point[1], point[2]) = ((float)(x / 16), (float)(y / 16), (float)(z / 16));
            Mat4f.MulWithVec3_Position_WithOrigin(matrix, point, point, 0, center);
            return 16 * Height(cells, point[0], point[2]);
        }

        var elements = new List<ShapeElement>(shape.Elements.Length);
        foreach (var element in shape.Elements)
        {
            if (!selected.Contains(element.Name ?? "") || element.From is not { Length: 3 } || element.To is not { Length: 3 }
                || element.RotationX != 0 || element.RotationY != 0 || element.RotationZ != 0) elements.Add(element);
            else elements.AddRange(StairsOf(element, HeightAt));
        }

        return new Shape
        {
            Elements = [.. elements], Textures = shape.Textures, TextureWidth = shape.TextureWidth, TextureHeight = shape.TextureHeight,
            TextureSizes = shape.TextureSizes,
        };
    }

    // The element's columns, in voxels: cut at every voxel along each way the cut falls across it, so strips under a slope and
    // columns under a hip or valley where it falls both ways, each as high as the cut at its middle. A column's cut top and each
    // side facing a lower neighbour or the element's own end are open to view, so a face the element leaves out there, one another
    // element covered before the cut, is filled in (Filled). Between two columns of the element only the taller one's side is
    // drawn, so a glazed pane shows no seam where they meet.
    private static IEnumerable<ShapeElement> StairsOf(ShapeElement element, System.Func<double, double, double, double> heightAt)
    {
        double[] from = element.From!, to = element.To!;
        double middleY = (from[1] + to[1]) / 2;
        double[] voxelsX = VoxelBounds(from[0], to[0]), voxelsZ = VoxelBounds(from[2], to[2]);
        double[,] heights = Tops(voxelsX, voxelsZ);
        bool alongX = false, alongZ = false;
        for (int i = 0; i < heights.GetLength(0); i++)
        {
            for (int j = 0; j < heights.GetLength(1); j++)
            {
                alongX |= Math.Abs(heights[i, j] - heights[0, j]) > Epsilon;
                alongZ |= Math.Abs(heights[i, j] - heights[i, 0]) > Epsilon;
            }
        }

        double[] byX = alongX ? voxelsX : [from[0], to[0]], byZ = alongZ ? voxelsZ : [from[2], to[2]];
        double[,] tops = Tops(byX, byZ);
        if (tops.Cast<double>().All(top => top >= to[1] - Epsilon)) return [element];

        int up = BlockFacing.UP.Index, west = BlockFacing.WEST.Index, east = BlockFacing.EAST.Index;
        int north = BlockFacing.NORTH.Index, south = BlockFacing.SOUTH.Index;
        var fill = new List<int> { up };
        if (alongX) fill.AddRange([west, east]);
        if (alongZ) fill.AddRange([north, south]);
        ShapeElement filled = Filled(element, [.. fill]);
        int countX = byX.Length - 1, countZ = byZ.Length - 1;
        double Neighbour(int i, int j) => i < 0 || i >= countX || j < 0 || j >= countZ ? double.NegativeInfinity : Math.Max(from[1], tops[i, j]);

        var columns = new List<ShapeElement>(tops.Length);
        for (int i = 0; i < countX; i++)
        {
            for (int j = 0; j < countZ; j++)
            {
                double top = tops[i, j];
                if (top <= from[1] + Epsilon) continue;
                ShapeElement column = SubBox(filled, [byX[i], from[1], byZ[j]], [byX[i + 1], top, byZ[j + 1]]);
                ShapeElementFace[] faces = column.FacesResolved!;
                if (top >= to[1] - Epsilon && element.FacesResolved?[up] == null) faces[up] = null!;
                if (Neighbour(i - 1, j) >= top - Epsilon) faces[west] = null!;
                if (Neighbour(i + 1, j) >= top - Epsilon) faces[east] = null!;
                if (Neighbour(i, j - 1) >= top - Epsilon) faces[north] = null!;
                if (Neighbour(i, j + 1) >= top - Epsilon) faces[south] = null!;
                columns.Add(column);
            }
        }

        return columns;

        // The cut's height over each column's middle, at the element's middle height, held to its top.
        double[,] Tops(double[] xs, double[] zs)
        {
            var result = new double[xs.Length - 1, zs.Length - 1];
            for (int i = 0; i < xs.Length - 1; i++)
            {
                for (int j = 0; j < zs.Length - 1; j++) result[i, j] = Math.Min(to[1], heightAt((xs[i] + xs[i + 1]) / 2, middleY, (zs[j] + zs[j + 1]) / 2));
            }

            return result;
        }
    }

    // The element with each named face it leaves out filled in from its opposite face's texture, or its up face's, or any it has,
    // the uvs the face's own voxels as UvLayout lays them, so a strip of it samples a matching slice.
    private static ShapeElement Filled(ShapeElement element, params int[] fill)
    {
        var filled = element.Clone();
        ShapeElementFace?[] faces = element.FacesResolved ?? new ShapeElementFace[6];
        filled.FacesResolved = (ShapeElementFace[])faces.Clone();
        foreach (int i in fill)
        {
            if (faces[i] != null || (faces[BlockFacing.ALLFACES[i].Opposite.Index] ?? faces[BlockFacing.UP.Index] ?? faces.FirstOrDefault(face => face != null))
                is not { } source) continue;
            var (uAxis, _, vAxis, _) = UvLayout(BlockFacing.ALLFACES[i].Code, 0);
            filled.FacesResolved[i] = new ShapeElementFace
            {
                Texture = source.Texture,
                Uv = [(float)element.From![uAxis], (float)element.From[vAxis], (float)element.To![uAxis], (float)element.To[vAxis]],
            };
        }

        return filled;
    }

    // lo, every whole voxel strictly between, and hi.
    private static double[] VoxelBounds(double lo, double hi)
    {
        var bounds = new List<double> { lo };
        for (double voxel = Math.Floor(lo) + 1; voxel < hi - Epsilon; voxel++)
        {
            if (voxel > lo + Epsilon) bounds.Add(voxel);
        }

        bounds.Add(hi);
        return [.. bounds];
    }

    // Whether the box runs the cell's whole width along facing's axis.
    private static bool Spans(Cuboidf box, BlockFacing facing)
    {
        var (u1, u2) = facing.Axis == EnumAxis.X ? (box.X1, box.X2) : (box.Z1, box.Z2);
        return u1 <= Epsilon && u2 >= 1 - Epsilon;
    }

    // A box over the cell's whole floor, from its bottom up.
    private static bool IsSlab(Cuboidf box)
        => box.X1 <= Epsilon && box.Y1 <= Epsilon && box.Z1 <= Epsilon && box.X2 >= 1 - Epsilon && box.Z2 >= 1 - Epsilon;

    // A step's foot on its downhill edge and its top on its uphill edge, as (along the run, height).
    private static ((double u, double y) low, (double u, double y) high) Corners(Cuboidf box, bool alongX, bool risesPositive)
    {
        var (u1, u2) = alongX ? (box.X1, box.X2) : (box.Z1, box.Z2);
        return risesPositive ? ((u1, box.Y1), (u2, box.Y2)) : ((u2, box.Y1), (u1, box.Y2));
    }

    // The part of element inside the box from..to, a sub-box of it in shape voxels, each face sampling the texels the whole face
    // drew there, in proportion to its uv rect, so a face cut into strips reads as the uncut one. Ported from WallShapeGen.ClippedUv;
    // the element carries no children or rotation of its own.
    internal static ShapeElement SubBox(ShapeElement element, double[] from, double[] to)
    {
        var cut = element.Clone();
        cut.From = from;
        cut.To = to;
        cut.FacesResolved = new ShapeElementFace[6];
        for (int i = 0; i < 6; i++)
        {
            if (element.FacesResolved?[i] is not { } whole) continue;
            var (uAxis, uSign, vAxis, vSign) = UvLayout(BlockFacing.ALLFACES[i].Code, whole.Rotation);
            var (u0, u1) = Sub(whole.Uv[0], whole.Uv[2], uAxis, uSign);
            var (v0, v1) = Sub(whole.Uv[1], whole.Uv[3], vAxis, vSign);
            cut.FacesResolved[i] = new ShapeElementFace
            {
                Texture = whole.Texture, Uv = [u0, v0, u1, v1], Rotation = whole.Rotation, ReflectiveMode = whole.ReflectiveMode,
                WindMode = whole.WindMode, WindData = whole.WindData, Glow = whole.Glow, Enabled = whole.Enabled,
            };
        }

        return cut;

        (float, float) Sub(float s0, float s1, int axis, int sign)
        {
            double length = element.To![axis] - element.From![axis];
            if (length == 0) return (s0, s1);
            double perVoxel = (s1 - s0) / length;
            float a = (float)((from[axis] - element.From[axis]) * perVoxel), b = (float)((to[axis] - element.From[axis]) * perVoxel);
            return sign > 0 ? (s0 + a, s0 + b) : (s1 - b, s1 - a);
        }
    }

    // How the game lays a face's uv rect over the face (ModelCubeUtilExt.AddFace): the axis u and v run along, 0 to 2 for x to z,
    // and whether they grow with it. A quarter turn, 90 on up and down and 270 on a side, lays the rect across; any other turn adds
    // a half turn to that, which runs both axes against the face's own. Ported from WallShapeGen.UvLayout.
    private static (int UAxis, int USign, int VAxis, int VSign) UvLayout(string face, float rotation)
    {
        int turn = ((int)Math.Round(rotation / 90) % 4 + 4) % 4;
        bool across = turn % 2 == 1;
        var layout = (face, across) switch
        {
            ("east", true) => (1, 1, 2, -1),
            ("west", true) => (1, 1, 2, 1),
            ("north", true) => (1, 1, 0, -1),
            ("south", true) => (1, 1, 0, 1),
            ("north", _) => (0, -1, 1, -1),
            ("east", _) => (2, -1, 1, -1),
            ("south", _) => (0, 1, 1, -1),
            ("west", _) => (2, 1, 1, -1),
            ("up", false) => (0, 1, 2, 1),
            ("up", true) => (2, 1, 0, -1),
            ("down", false) => (0, -1, 2, 1),
            ("down", true) => (2, 1, 0, 1),
            _ => throw new ArgumentException(face),
        };
        bool halfTurn = across ? turn != (face is "up" or "down" ? 1 : 3) : turn == 2;
        return halfTurn ? (layout.Item1, -layout.Item2, layout.Item3, -layout.Item4) : layout;
    }

    // Two cuts built from the same boxes are equal arrays, not the same one.
    private sealed class ByValue : IEqualityComparer<HalfSpace[][]>
    {
        public bool Equals(HalfSpace[][]? a, HalfSpace[][]? b)
        {
            if (a == null || b == null || a.Length != b.Length) return a == b;
            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].AsSpan().SequenceEqual(b[i])) return false;
            }

            return true;
        }

        public int GetHashCode(HalfSpace[][] cells)
        {
            var hash = new HashCode();
            foreach (var cell in cells)
            {
                foreach (var half in cell) hash.Add(half);
            }

            return hash.ToHashCode();
        }
    }
}
