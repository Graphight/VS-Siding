using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Xunit;

namespace VSSiding.Tests;

// Fixtures are rows of docs/compat/vsroofing-roofs.md: Roofing 2.1.1's boxes in sixteenths, printed to a tenth of a voxel.
public class RoofCutTests
{
    private const string ThatchedOneByOne = "(0,0,8)-(16,8,16) (0,8,0)-(16,16,8)";

    private static Cuboidf[] Boxes(string row) => Regex.Matches(row, @"\(([\d.]+),([\d.]+),([\d.]+)\)-\(([\d.]+),([\d.]+),([\d.]+)\)")
        .Select(match => match.Groups.Values.Skip(1).Select(group => float.Parse(group.Value, CultureInfo.InvariantCulture) / 16).ToArray())
        .Select(v => new Cuboidf(v[0], v[1], v[2], v[3], v[4], v[5]))
        .ToArray();

    private static Cuboidf Voxels(double x1, double y1, double z1, double x2, double y2, double z2)
        => new((float)(x1 / 16), (float)(y1 / 16), (float)(z1 / 16), (float)(x2 / 16), (float)(y2 / 16), (float)(z2 / 16));

    private static HalfSpace[][] Cells(string row, string side) => RoofCut.CellsAt(Boxes(row), side)!;

    [Theory]
    [InlineData("north", "(0,0,8)-(2,8,16) (14,0,8)-(16,8,16) (0,8,0)-(2,16,8) (14,8,0)-(16,16,8)", 0, 16)] // pick 0, frame
    [InlineData("north", ThatchedOneByOne, 0, 16)] // pick 0, thatched
    [InlineData("north", "(0,0,8)-(16,2.7,16) (0,2.7,0)-(16,5.3,8)", 0, 5)] // pick 3 then 0
    [InlineData("north", "(0,5.3,8)-(16,8,16) (0,8,0)-(16,10.7,8)", 5, 11)] // pick 3 then 1
    [InlineData("north", "(0,0,13.3)-(16,8,16) (0,8,10.7)-(16,16,13.3)", 0, 48)] // pick 3 then 12
    [InlineData("north", "(0,8,0)-(16,16,8)", 0, 16)] // pick 4, eave
    [InlineData("north", "(0,2.7,0)-(16,5.3,8)", 0, 5)] // pick 7 then 0, eave
    [InlineData("east", "(0,0,0)-(8,8,2) (0,0,14)-(8,8,16) (8,8,0)-(16,16,2) (8,8,14)-(16,16,16)", 0, 16)] // pick 11, frame
    [InlineData("south", "(0,0,0)-(16,8,8) (0,8,8)-(16,16,16)", 0, 16)] // pick 12
    [InlineData("west", "(8,0,0)-(16,8,16) (0,8,0)-(8,16,16)", 0, 16)] // pick 13
    [InlineData("south", "(14,5.3,0)-(16,8,8) (0,5.3,0)-(2,8,8) (14,8,8)-(16,10.7,16) (0,8,8)-(2,10.7,16)", 5, 11)] // 3x1 gable, (0,0,-2)
    public void ThePlaneRunsThroughEveryStepsCorners(string side, string boxes, double downhill, double uphill)
    {
        var plane = RoofCut.PlaneFrom(Boxes(boxes), side)!.Value;
        var up = BlockFacing.FromCode(side).Normalf;

        // In whole voxels at the cell's downhill and uphill edges, mid-cell across the run.
        double At(float toward) => Math.Round(16 * plane.HeightAt(0.5 + toward * up.X / 2, 0.5 + toward * up.Z / 2));
        Assert.Equal((downhill, uphill), (At(-1), At(1)));
    }

    [Theory]
    [InlineData("north", "(0,0,0)-(16,8,16)")] // pick 8, a ridge's slab
    [InlineData("north", "(0,0,0)-(16,16,16)")] // pick 9 then 3, a ridge's full cube
    [InlineData("north", "(0,0,8)-(16,8,16) (0,0,0)-(8,8,16) (8,8,0)-(16,16,8) (8,8,0)-(16,16,8)")] // an outer corner
    [InlineData("north", "(0,0,8)-(8,8,16) (0,0,8)-(8,8,16) (0,8,0)-(16,16,8) (8,8,0)-(16,16,16)")] // an inner corner
    [InlineData("south", ThatchedOneByOne)] // pick 0 read as rising south
    [InlineData("north", "(0,0,8)-(16,8,16) (0,8,0)-(16,10.7,8)")] // steps of two slopes, not a probe row
    public void BoxesThatAreNoStaircaseNameNoPlane(string side, string boxes)
    {
        Assert.Null(RoofCut.PlaneFrom(Boxes(boxes), side));
    }

    // A ridge's cut, a Gables row, with the roofs a step down and over to its north and south as the cells beside it.
    private static HalfSpace[][]? UnderRidge(string ridge, (string boxes, string side)? north, (string boxes, string side)? south)
        => RoofCut.CellsAt(Boxes(ridge), "north", facing => (facing == BlockFacing.NORTH ? north : facing == BlockFacing.SOUTH ? south : null) is { } roof
            ? (Boxes(roof.boxes), roof.side)
            : (null, null));

    private const string OneByOneRisingSouth = "(14,0,0)-(16,8,8) (0,0,0)-(2,8,8) (14,8,8)-(16,16,16) (0,8,8)-(2,16,16)";
    private const string OneByOneRisingNorth = "(0,0,8)-(2,8,16) (14,0,8)-(16,8,16) (0,8,0)-(2,16,8) (14,8,0)-(16,16,8)";

    // In whole voxels mid-cell across the run, at the ridge cell's north edge, a quarter in, the middle, three quarters in and
    // its south edge, not held to the cell.
    [Theory]
    [InlineData("(0,0,0)-(16,2.7,16)", "(14,10.7,0)-(16,13.3,8) (0,10.7,0)-(2,13.3,8) (14,13.3,8)-(16,16,16) (0,13.3,8)-(2,16,16)",
        "(0,10.7,8)-(2,13.3,16) (14,10.7,8)-(16,13.3,16) (0,13.3,0)-(2,16,8) (14,13.3,0)-(16,16,8)", 0, 1, 3, 1, 0)] // 3x1
    [InlineData("(0,0,0)-(16,8,16)", OneByOneRisingSouth, OneByOneRisingNorth, 0, 4, 8, 4, 0)] // 1x1
    [InlineData("(0,0,0)-(16,16,16)", "(14,0,10.7)-(16,8,13.3) (0,0,10.7)-(2,8,13.3) (14,8,13.3)-(16,16,16) (0,8,13.3)-(2,16,16)",
        "(0,0,2.7)-(2,8,5.3) (14,0,2.7)-(16,8,5.3) (0,8,0)-(2,16,2.7) (14,8,0)-(16,16,2.7)", 0, 12, 24, 12, 0)] // 1x3
    public void AWallUnderARidgeIsCutToThePeakOfTheSlopesEitherSide(string ridge, string north, string south,
        double edge, double quarter, double middle, double threeQuarters, double farEdge)
    {
        var cells = UnderRidge(ridge, (north, "south"), (south, "north"))!;

        Assert.Equal(new[] { edge, quarter, middle, threeQuarters, farEdge },
            new[] { 0, 0.25, 0.5, 0.75, 1 }.Select(z => Math.Round(16 * RoofCut.Height(cells, 0.5, z))));
    }

    // A gable end under the 1x1 ridge: 8 strips rising to the peak and falling again.
    [Fact]
    public void AGableWallUnderARidgeIsCutIntoStripsUpToItsPeak()
    {
        var expected = Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(0, 0, 2 * k, 4, k < 4 ? 2 * k + 1 : 15 - 2 * k, 2 * k + 2)).ToArray();

        Assert.Equal(expected, RoofCut.ClipBoxes([Voxels(0, 0, 0, 4, 16, 16)],
            UnderRidge("(0,0,0)-(16,8,16)", (OneByOneRisingSouth, "south"), (OneByOneRisingNorth, "north"))!));
    }

    // The 1x1 ridge's own box over that wall: each strip from the wall's top up to the box's, so the two never overlap.
    [Fact]
    public void ARidgesBoxIsCutToItsPartOverThePeak()
    {
        var expected = Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(0, k < 4 ? 2 * k + 1 : 15 - 2 * k, 2 * k, 16, 8, 2 * k + 2)).ToArray();

        Assert.Equal(expected, RoofCut.ClipBoxes([Voxels(0, 0, 0, 16, 8, 16)],
            UnderRidge("(0,0,0)-(16,8,16)", (OneByOneRisingSouth, "south"), (OneByOneRisingNorth, "north"))!, above: true));
    }

    // To the north a roof rising north, away from the ridge; to the south one rising toward it, y = 1 - z in the ridge's cell.
    [Fact]
    public void ARidgeIsCutOnlyBySlopesRisingTowardIt()
    {
        Assert.Equal(new HalfSpace[][] { [new HalfSpace(0, 1, 1, 1)] },
            UnderRidge("(0,0,0)-(16,8,16)", (ThatchedOneByOne, "north"), (OneByOneRisingNorth, "north"))!, RoofCut.CellsComparer);
    }

    [Fact]
    public void ARidgeWithNoSlopeBesideItIsNotCut()
    {
        Assert.Null(UnderRidge("(0,0,0)-(16,8,16)", null, null));
    }

    // The Corners rows' (0,0,0) cells, a roof rising north, y = 1 - z, met by one rising east, y = x.
    private const string OuterCorner = "(0,0,8)-(16,8,16) (0,0,0)-(8,8,16) (8,8,0)-(16,16,8) (8,8,0)-(16,16,8)";
    private const string InnerCorner = "(0,0,8)-(8,8,16) (0,0,8)-(8,8,16) (0,8,0)-(16,16,8) (8,8,0)-(16,16,16)";

    // A hip: the one cell under both slopes.
    [Fact]
    public void AnOuterCornerKeepsWhatLiesUnderBothSlopes()
    {
        Assert.Equal(new HalfSpace[][] { [new(0, 1, 1, 1), new(-1, 1, 0, 0)] }, Cells(OuterCorner, "north"), RoofCut.CellsComparer);
    }

    // A valley: under either slope, as two cells split upright along x + z = 1, where the slopes cross.
    [Fact]
    public void AnInnerCornerKeepsWhatLiesUnderEitherSlopeSplitWhereTheyCross()
    {
        Assert.Equal(new HalfSpace[][] { [new(0, 1, 1, 1), new(1, 0, 1, 1)], [new(-1, 1, 0, 0), new(-1, 0, -1, -1)] },
            Cells(InnerCorner, "north"), RoofCut.CellsComparer);
    }

    // A corner wall claiming its west and north faces, cornerout-west's two boxes. Under the hip both legs are stripped along x,
    // the west one rising x and the north one x up to 1 - z mid-leg; under the valley both along z, the west one falling 1 - z
    // down to x mid-leg and the north one 1 - z.
    [Fact]
    public void ACornerWallUnderAnOuterCornerIsCutToTheLowerSlope()
    {
        var expected = Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(k / 2.0, 0, 0, (k + 1) / 2.0, 0.25 + k / 2.0, 16))
            .Concat(Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(4 + 1.5 * k, 0, 0, 5.5 + 1.5 * k, Math.Min(14, 4.75 + 1.5 * k), 4)))
            .ToArray();

        Assert.Equal(expected, RoofCut.ClipBoxes([Voxels(0, 0, 0, 4, 16, 16), Voxels(4, 0, 0, 16, 16, 4)], Cells(OuterCorner, "north")));
    }

    [Fact]
    public void ACornerWallUnderAnInnerCornerIsCutToTheHigherSlope()
    {
        var expected = Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(0, 0, 2 * k, 4, Math.Max(15 - 2 * k, 2), 2 * k + 2))
            .Concat(Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(4, 0, k / 2.0, 16, 15.75 - k / 2.0, (k + 1) / 2.0)))
            .ToArray();

        Assert.Equal(expected, RoofCut.ClipBoxes([Voxels(0, 0, 0, 4, 16, 16), Voxels(4, 0, 0, 16, 16, 4)], Cells(InnerCorner, "north")));
    }

    // A wall claiming its west face, run along a slope rising north: a gable end.
    [Fact]
    public void AGableWallIsCutIntoStripsAsHighAsTheSlopeAtTheirMiddles()
    {
        var expected = Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(0, 0, 2 * k, 4, 15 - 2 * k, 2 * k + 2)).ToArray();

        Assert.Equal(expected, RoofCut.ClipBoxes([Voxels(0, 0, 0, 4, 16, 16)], Cells(ThatchedOneByOne, "north")));
    }

    // The same wall across a slope rising east: an eave.
    [Fact]
    public void AnEaveWallIsCutIntoStripsAcrossItsThickness()
    {
        var expected = Enumerable.Range(0, RoofCut.Strips).Select(k => Voxels(k / 2.0, 0, 0, (k + 1) / 2.0, 0.25 + k / 2.0, 16)).ToArray();

        Assert.Equal(expected, RoofCut.ClipBoxes([Voxels(0, 0, 0, 4, 16, 16)], Cells("(0,0,0)-(8,8,16) (8,8,0)-(16,16,16)", "east")));
    }

    [Fact]
    public void ABoxUnderTheSlopeIsKeptAndOneOverItDropped()
    {
        var sill = Voxels(0, 0, 0, 4, 1, 16);
        var plate = Voxels(0, 15, 0, 4, 16, 16);

        Assert.Same(sill, Assert.Single(RoofCut.ClipBoxes([sill, plate], Cells(ThatchedOneByOne, "north"))));
    }

    [Fact]
    public void ACutPanelIsCachedPerPanelArrayAndTheCutsValue()
    {
        Cuboidf[] panel = [Voxels(0, 0, 0, 4, 16, 16)];

        Assert.Same(GapShiftCollisionPatches.UnderRoof(panel, Cells(ThatchedOneByOne, "north")),
            GapShiftCollisionPatches.UnderRoof(panel, Cells(ThatchedOneByOne, "north")));
    }

    // In whole voxels, the lowest the cut reaches along the north, east, south and west faces.
    [Theory]
    [InlineData("north", ThatchedOneByOne, 16, 0, 0, 0)] // pick 0
    [InlineData("north", "(0,5.3,8)-(16,8,16) (0,8,0)-(16,10.7,8)", 11, 5, 5, 5)] // pick 3 then 1
    [InlineData("north", "(0,0,13.3)-(16,8,16) (0,8,10.7)-(16,16,13.3)", 16, 0, 0, 0)] // pick 3 then 12, held to the cell
    [InlineData("east", "(0,0,0)-(8,8,16) (8,8,0)-(16,16,16)", 0, 16, 0, 0)] // pick 11
    [InlineData("south", "(0,0,0)-(16,8,8) (0,8,8)-(16,16,16)", 0, 0, 16, 0)] // pick 12
    [InlineData("west", "(8,0,0)-(16,8,16) (0,8,0)-(8,16,16)", 0, 0, 0, 16)] // pick 13
    [InlineData("north", OuterCorner, 0, 0, 0, 0)]
    [InlineData("north", InnerCorner, 16, 16, 0, 0)]
    public void AFaceDamsAsHighAsTheCutsLowestPointAlongIt(string side, string boxes, double north, double east, double south, double west)
    {
        var cells = Cells(boxes, side);
        double Height(BlockFacing face) => Math.Round(16 * RoofCut.FaceHeight(cells, face));

        Assert.Equal((north, east, south, west), (Height(BlockFacing.NORTH), Height(BlockFacing.EAST), Height(BlockFacing.SOUTH), Height(BlockFacing.WEST)));
    }

    // On the east face under y = 1 - z, an area 7..8 voxels along it meets the cut 7 voxels up at its downhill end; no area
    // asks for the whole face.
    [Fact]
    public void AnAttachmentHoldsOnlyWhereItsAreaLiesWhollyUnderTheCut()
    {
        var cells = Cells(ThatchedOneByOne, "north");

        Assert.Equal((true, false, true, false), (
            RoofCut.Holds(cells, BlockFacing.EAST, new Cuboidi(15, 0, 7, 15, 6, 8)),
            RoofCut.Holds(cells, BlockFacing.EAST, new Cuboidi(15, 0, 7, 15, 7, 8)),
            RoofCut.Holds(cells, BlockFacing.NORTH, null),
            RoofCut.Holds(cells, BlockFacing.EAST, null)));
    }

    private const string RisingEast = "(0,0,0)-(8,8,16) (8,8,0)-(16,16,16)";

    // Every face of a box but the ones named left out, each uv its own voxels.
    private static ShapeElement Element(string name, double[] from, double[] to, params string[] leftOut)
    {
        var element = new ShapeElement { Name = name, From = from, To = to };
        foreach (var facing in BlockFacing.ALLFACES.Where(facing => !leftOut.Contains(facing.Code)))
            element.FacesResolved![facing.Index] = new ShapeElementFace { Texture = name, Uv = [0, 0, 1, 1] };
        return element;
    }

    private static Shape ShapeOf(params ShapeElement[] elements) => new() { Elements = elements };

    private static (string, string, string)[] Boxes(Shape shape) => [.. shape.Elements.Select(element
        => (element.Name ?? "", string.Join(",", element.From!.Select(n => n.ToString(CultureInfo.InvariantCulture))),
            string.Join(",", element.To!.Select(n => n.ToString(CultureInfo.InvariantCulture)))))];

    // Under y = 1 - z, sixteen voxels falling one a voxel: a post in sixteen strips, a plate over the cut down to the one strip
    // the cut still reaches, and an element the selection leaves out passed through as it is.
    [Fact]
    public void ASelectedElementIsCutIntoOneVoxelStripsAsHighAsTheCutAtTheirMiddles()
    {
        var infill = Element("infill", [0, 0, 0], [4, 16, 16]);
        var shape = ShapeOf(Element("framing", [0, 0, 0], [4, 16, 16]), Element("plate", [0, 15, 0], [4, 16, 16]), infill);

        var cut = RoofCut.Staircase(shape, ["framing", "plate"], new Vec3f(), Cells(ThatchedOneByOne, "north"));

        var expected = Enumerable.Range(0, 16).Select(k => ("framing", $"0,0,{k}", FormattableString.Invariant($"4,{15.5 - k},{k + 1}")))
            .Append(("plate", "0,15,0", "4,15.5,1")).Append(("infill", "0,0,0", "4,16,16"));
        Assert.Equal(expected, Boxes(cut));
        Assert.Same(infill, cut.Elements[^1]);
    }

    // A finish's board, drawn on its two broad faces only. Each strip's cut top is filled in, and the riser at its downhill end,
    // where the next strip is lower, but no face where it meets the higher strip uphill, except at the board's own end.
    [Fact]
    public void AStripsCutTopAndRiserAreFilledInWhereTheElementLeftThemOut()
    {
        var board = Element("front", [0, 0, 0], [1, 16, 16], "north", "south", "up", "down");

        var cut = RoofCut.Staircase(ShapeOf(board), ["front"], new Vec3f(), Cells(ThatchedOneByOne, "north"));

        var expected = Enumerable.Range(0, 16).Select(k => k == 0 ? "north,east,south,west,up" : "east,south,west,up");
        Assert.Equal(expected, cut.Elements.Select(strip => string.Join(",", BlockFacing.ALLFACES.Where(facing => strip.FacesResolved![facing.Index] != null)
            .Select(facing => facing.Code))));
    }

    private static readonly TextureAtlasPosition Texture = new() { atlasTextureId = 7, x1 = 0.25f, y1 = 0.25f, x2 = 0.3125f, y2 = 0.3125f };

    private sealed class OneTexture : ITexPositionSource
    {
        public TextureAtlasPosition this[string textureCode] => Texture;

        public Size2i AtlasSize => new(256, 256);
    }

    private static readonly string[] PlankWall = ["framing-top", "framing-bottom", "framing-left", "framing-right", "infill", "front-boards", "back-hboards"];

    // A wall shape turned to side and cut, laid out by the game's own tesselator through the mod's own call, with the given
    // elements, or every element the shape has: each post, frame and fill over one another, as no wall draws them, but each cut.
    private static MeshData StaircaseWall(string shapeName, string side, HalfSpace[][] cells, string[]? elements = null)
    {
        var shape = JsonConvert.DeserializeObject<Shape>(File.ReadAllText(Path.Combine(MaterialTextureOpacityTests.GetAssemblyMetadata("RepoRoot"),
            "VSSiding", "assets", "vssiding", "shapes", "block", "wall", shapeName + ".json")))!;
        return SidingWallEntity.Tesselate(new ShapeTesselator(null!, null!, null!, null!), shape, new OneTexture(),
            new Vec3f(0, SidingWallEntity.RotationYDeg(side), 0), elements ?? [.. shape.Elements.Select(element => element.Name).Distinct()], cells);
    }

    private static (float X, float Y, float Z, float U, float V) VertexOf(MeshData mesh, int i)
        => (mesh.xyz[i * 3], mesh.xyz[i * 3 + 1], mesh.xyz[i * 3 + 2], mesh.Uv[i * 2], mesh.Uv[i * 2 + 1]);

    // The quad's corners as the chunk shader draws them with SSBOs on. ClientPlatformWindows.UpdateSSBOMesh packs corner 0, half
    // its edges to corners 1 and 3, and the uv rectangle from corner 0 to corner 2 with a turn bit (FaceData's constructor);
    // chunkopaque.vsh puts corner 2 at corner 1 + corner 3 - corner 0, and UnpackUv in vertexflagbits.ash lays the rectangle over
    // the corners. Subpixel padding is left out.
    private static (float X, float Y, float Z, float U, float V)[] AsSsboDraws(MeshData mesh, int quad)
    {
        int i = quad * 4;
        float[] xyz = mesh.xyz, uv = mesh.Uv;
        float u1 = uv[i * 2], v1 = uv[i * 2 + 1], vOf1 = uv[i * 2 + 3], u2 = uv[i * 2 + 4], v2 = uv[i * 2 + 5];
        if (u1 < -1.5E-05f || u1 > 1.000015f || v1 < -1.5E-05f || v1 > 1.000015f) (u1, v1) = (0, 0);
        if (u2 < -1.5E-05f || u2 > 1.000015f || v2 < -1.5E-05f || v2 > 1.000015f) (u2, v2) = (0, 0);
        bool rotateUv = v1 == vOf1 && u2 == uv[i * 2 + 2];

        int o = i * 3;
        var origin = new Vec3f(xyz[o], xyz[o + 1], xyz[o + 2]);
        var a = new Vec3f((xyz[o + 3] - origin.X) / 2f, (xyz[o + 4] - origin.Y) / 2f, (xyz[o + 5] - origin.Z) / 2f);
        var b = new Vec3f((xyz[o + 9] - origin.X) / 2f, (xyz[o + 10] - origin.Y) / 2f, (xyz[o + 11] - origin.Z) / 2f);
        int packedUv = (int)(u1 * 32768f + 0.5f) + ((int)(v1 * 32768f + 0.5f) << 16);
        float du = u2 - u1, dv = v2 - v1;
        if (du < 0f) du++;
        if (dv < 0f) dv++;
        int uvSize = (int)(du * 32768f + 0.5f) + ((int)(dv * 32768f + 0.5f) << 16) + (rotateUv ? 32768 : 0);

        int turn = (uvSize & 0x8000) >> 15;
        return [.. Enumerable.Range(0, 4).Select(vIndex =>
        {
            int alongA = (vIndex + 1) & 2, alongB = vIndex & 2;
            float u = ((uvSize & 0x7FFF) - ((uvSize & 0x4000) << 1) - 0.00000001f) * ((vIndex + turn) % 4 / 2);
            float v = (((uvSize >> 16) & 0x7FFF) - ((uvSize & 0x40000000) >> 15) - 0.00000001f) * (((vIndex + 1 - turn) & 3) / 2);
            return (origin.X + alongA * a.X + alongB * b.X, origin.Y + alongA * a.Y + alongB * b.Y, origin.Z + alongA * a.Z + alongB * b.Z,
                ((packedUv & 0xFFFF) + u) / 32768f, (((packedUv >> 16) & 0xFFFF) + v) / 32768f);
        })];
    }

    // A sixteenth of a texel on this atlas: the packing rounds uvs to 1/32768.
    private sealed class Close : IEqualityComparer<(float X, float Y, float Z, float U, float V)>
    {
        public bool Equals((float X, float Y, float Z, float U, float V) a, (float X, float Y, float Z, float U, float V) b)
            => new[] { a.X - b.X, a.Y - b.Y, a.Z - b.Z, a.U - b.U, a.V - b.V }.All(d => Math.Abs(d) < 2.5e-4f);

        public int GetHashCode((float X, float Y, float Z, float U, float V) corner) => 0;
    }

    private static HalfSpace[][] Cut(string roof) => roof switch
    {
        "gable" => Cells(ThatchedOneByOne, "north"),
        "eave" => Cells(RisingEast, "east"),
        "hip" => Cells(OuterCorner, "north"),
        _ => Cells(InnerCorner, "north"),
    };

    // A wall along the slope (a gable end), across it (an eave) and under a corner's two slopes, turned each way, and a corner and
    // a post under a corner's. NoLevelFaceOfAStaircaseCutWallStandsOverTheCut checks that the cut is made at all.
    [Theory]
    [InlineData("wall", "west", "gable")]
    [InlineData("wall", "east", "gable")]
    [InlineData("wall", "north", "gable")]
    [InlineData("wall", "north", "eave")]
    [InlineData("wall", "south", "eave")]
    [InlineData("wall", "west", "hip")]
    [InlineData("wall", "west", "valley")]
    [InlineData("cornerout", "north", "hip")]
    [InlineData("cornerin", "east", "valley")]
    public void EveryFaceOfAStaircaseCutWallSurvivesTheSsboPacking(string shapeName, string side, string roof)
    {
        var mesh = StaircaseWall(shapeName, side, Cut(roof), shapeName == "wall" ? PlankWall : null);
        var quads = Enumerable.Range(0, mesh.VerticesCount / 4).ToArray();

        Assert.Equal(quads.SelectMany(quad => Enumerable.Range(quad * 4, 4).Select(i => VertexOf(mesh, i))), quads.SelectMany(quad => AsSsboDraws(mesh, quad)), new Close());
    }

    // Every level face lies under the cut at its middle, and at each corner stands over it by no more than half a voxel's fall
    // (these slopes rise a voxel a voxel): a staircase turned the wrong way or not cut, or a post under a hip cut one way only and
    // read at its middle across, would stand over it.
    [Theory]
    [InlineData("wall", "west", "gable")]
    [InlineData("wall", "north", "gable")]
    [InlineData("wall", "north", "eave")]
    [InlineData("wall", "south", "eave")]
    [InlineData("wall", "east", "hip")]
    [InlineData("wall", "south", "valley")]
    [InlineData("cornerout", "north", "hip")]
    [InlineData("cornerout", "east", "hip")]
    [InlineData("cornerout", "west", "valley")]
    [InlineData("cornerin", "south", "hip")]
    [InlineData("cornerin", "north", "valley")]
    public void NoLevelFaceOfAStaircaseCutWallStandsOverTheCut(string shapeName, string side, string roof)
    {
        var cells = Cut(roof);
        var mesh = StaircaseWall(shapeName, side, cells);

        var over = Enumerable.Range(0, mesh.VerticesCount / 4).Select(quad => Enumerable.Range(quad * 4, 4).Select(i => VertexOf(mesh, i)).ToArray())
            .Where(corners => corners.All(corner => Math.Abs(corner.Y - corners[0].Y) < 1e-5))
            .Where(corners => corners[0].Y > RoofCut.Height(cells, corners.Average(c => c.X), corners.Average(c => c.Z)) + 1e-4
                || corners.Any(corner => corner.Y > RoofCut.Height(cells, corner.X, corner.Z) + 1 / 32.0 + 1e-4))
            .Select(corners => string.Join(" ", corners.Select(c => FormattableString.Invariant($"({c.X * 16:0.##},{c.Y * 16:0.##},{c.Z * 16:0.##})"))));
        Assert.Empty(over);
    }

    // The packing check itself: a rectangle comes back as it was, and a trapezoid, as the exact cut drew, a parallelogram. The uvs
    // span a quarter of the atlas: the packing holds a span in 15 signed bits, so half or more reads back negative.
    [Fact]
    public void TheSsboPackingKeepsARectangleAndRedrawsATrapezoidAsAParallelogram()
    {
        MeshData Quad(float corner2Y) => new() { xyz = [0, 0, 0, 0, 1, 0, 1, corner2Y, 0, 1, 0, 0], Uv = [0, 0, 0, 0.25f, 0.25f, 0.25f, 0.25f, 0] };
        var (rectangle, trapezoid) = (Quad(1), Quad(0.5f));

        Assert.Equal(Enumerable.Range(0, 4).Select(i => VertexOf(rectangle, i)), AsSsboDraws(rectangle, 0), new Close());
        Assert.Equal(Enumerable.Range(0, 4).Select(i => i == 2 ? VertexOf(trapezoid, i) with { Y = 1 } : VertexOf(trapezoid, i)), AsSsboDraws(trapezoid, 0), new Close());
    }

    // Each wall.json element cut to a box smaller on every axis, by a different share at each end, so a uv axis laid the wrong way
    // or a turn misread moves the sampled texels.
    [Fact]
    public void ASubBoxSamplesTheTexelsTheGeneratorsClipDoes()
    {
        static (double X, double Y, double Z) Lerp((double X, double Y, double Z) from, (double X, double Y, double Z) to, double x, double y, double z)
            => (from.X + (to.X - from.X) * x, from.Y + (to.Y - from.Y) * y, from.Z + (to.Z - from.Z) * z);
        static double[] Numbers(JToken token) => token.Select(n => Math.Round((double)n!, 3)).ToArray();

        var expected = new List<string>();
        var actual = new List<string>();
        foreach (var source in WallShapeGen.WallShape)
        {
            var clipped = source with
            {
                From = Lerp(source.From, source.To, 0.2, 0.1, 0.3), To = Lerp(source.From, source.To, 0.7, 0.5, 0.9), ClippedFrom = source,
            };
            var emitted = WallShapeGen.EmitElement(clipped, [clipped]);
            foreach (var face in (JObject)emitted["faces"]!)
                expected.Add($"{source.Name} {face.Key} {string.Join(",", Numbers(face.Value!["uv"]!))} {(double?)face.Value["rotation"] ?? 0}");

            var whole = WallShapeGen.EmitElement(source, [source]).ToObject<ShapeElement>()!;
            whole.TrimTextureNamesAndResolveFaces();
            var cut = RoofCut.SubBox(whole, emitted["from"]!.ToObject<double[]>()!, emitted["to"]!.ToObject<double[]>()!);
            for (int i = 0; i < 6; i++)
            {
                if (cut.FacesResolved![i] is { } face)
                    actual.Add($"{source.Name} {BlockFacing.ALLFACES[i].Code} {string.Join(",", face.Uv.Select(n => Math.Round(n, 3)))} {face.Rotation}");
            }
        }

        Assert.Equal(expected.Order(), actual.Order());
    }
}
