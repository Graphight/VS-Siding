using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.MathTools;
using System;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Datastructures;
using Xunit;

namespace VSSiding.Tests;

// Shares SidingModSystem.Hostable with GapShiftRendererPatchTests, so the two never restore each other's.
[Collection("SidingModSystem statics")]
public class SidingWallBlockCollisionTests
{
    // Cuboidf.Equals compares floats exactly, but RotatedCopy goes through trig, so a
    // tolerant comparer is needed for the rotated cases.
    private class ApproximatelyEqual : IEqualityComparer<Cuboidf>
    {
        public bool Equals(Cuboidf? x, Cuboidf? y)
        {
            if (x == null || y == null) return x == y;
            return Close(x.X1, y.X1) && Close(x.Y1, y.Y1) && Close(x.Z1, y.Z1)
                && Close(x.X2, y.X2) && Close(x.Y2, y.Y2) && Close(x.Z2, y.Z2);
        }

        public int GetHashCode(Cuboidf obj) => 0;

        private static bool Close(float a, float b) => System.Math.Abs(a - b) < 0.0001f;
    }

    private static readonly ApproximatelyEqual Comparer = new();

    private static readonly Cuboidf[] FullBoxes = { new(0, 0, 0, 1, 1, 1) };

    [Fact]
    public void RotationDirectionMatchesTheJsonSlabConvention()
    {
        // wall.json's static slab, x 0..0.25, must land on z 0.75..1 when rotated for "south".
        var slab = new Cuboidf(0, 0, 0, 0.25f, 1, 1);
        var rotated = slab.RotatedCopy(0, SidingWallEntity.RotationYDeg("south"), 0, new Vec3d(0.5, 0.5, 0.5));

        Assert.Equal(new Cuboidf(0, 0, 0.75f, 1, 1, 1), rotated, Comparer);
    }

    [Fact]
    public void WallWestPostBoxesAreUnrotated()
    {
        var expected = new[]
        {
            new Cuboidf(1f / 16, 0, 0, 3f / 16, 1, 1f / 16),
            new Cuboidf(1f / 16, 0, 15f / 16, 3f / 16, 1, 1),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("wall", "west", "oak", null, true, FullBoxes), Comparer);
    }

    [Fact]
    public void WallSouthPostBoxesAreRotated()
    {
        var expected = new[]
        {
            new Cuboidf(0, 0, 13f / 16, 1f / 16, 1, 15f / 16),
            new Cuboidf(15f / 16, 0, 13f / 16, 1, 1, 15f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("wall", "south", "oak", null, true, FullBoxes), Comparer);
    }

    [Fact]
    public void CorneroutWestPostBoxesAreUnrotated()
    {
        var expected = new[]
        {
            new Cuboidf(1f / 16, 0, 1f / 16, 3f / 16, 1, 3f / 16),
            new Cuboidf(1f / 16, 0, 15f / 16, 3f / 16, 1, 1),
            new Cuboidf(15f / 16, 0, 1f / 16, 1, 1, 3f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("cornerout", "west", "oak", null, true, FullBoxes), Comparer);
    }

    [Fact]
    public void CorneroutSouthPostBoxesAreRotated()
    {
        var expected = new[]
        {
            new Cuboidf(1f / 16, 0, 13f / 16, 3f / 16, 1, 15f / 16),
            new Cuboidf(15f / 16, 0, 13f / 16, 1, 1, 15f / 16),
            new Cuboidf(1f / 16, 0, 0, 3f / 16, 1, 1f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("cornerout", "south", "oak", null, true, FullBoxes), Comparer);
    }

    [Fact]
    public void ACornerinWestBareFrameCollidesOnItsWholePostAndNeverOnAPlate()
    {
        var expected = new[] { new Cuboidf(0, 0, 0, 4f / 16, 1, 4f / 16) };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("cornerin", "west", "oak", null, false, FullBoxes), Comparer);
        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("cornerin", "west", "oak", null, true, FullBoxes), Comparer);
    }

    [Fact]
    public void DiagonalWestPostBoxesAreUnrotated()
    {
        var expected = new[]
        {
            new Cuboidf(0, 0, 12f / 16, 4f / 16, 1, 1),
            new Cuboidf(12f / 16, 0, 0, 1, 1, 4f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("diagonal", "west", "oak", null, true, FullBoxes), Comparer);
    }

    [Fact]
    public void UnjoinedDiagonalWestAddsTheElevenMiddleStaircaseBoxesAtTheTop()
    {
        var expected = new[]
        {
            new Cuboidf(0, 0, 12f / 16, 4f / 16, 1, 1),
            new Cuboidf(12f / 16, 0, 0, 1, 1, 4f / 16),
            new Cuboidf(1f / 16, 15f / 16, 11f / 16, 5f / 16, 1, 15f / 16),
            new Cuboidf(2f / 16, 15f / 16, 10f / 16, 6f / 16, 1, 14f / 16),
            new Cuboidf(3f / 16, 15f / 16, 9f / 16, 7f / 16, 1, 13f / 16),
            new Cuboidf(4f / 16, 15f / 16, 8f / 16, 8f / 16, 1, 12f / 16),
            new Cuboidf(5f / 16, 15f / 16, 7f / 16, 9f / 16, 1, 11f / 16),
            new Cuboidf(6f / 16, 15f / 16, 6f / 16, 10f / 16, 1, 10f / 16),
            new Cuboidf(7f / 16, 15f / 16, 5f / 16, 11f / 16, 1, 9f / 16),
            new Cuboidf(8f / 16, 15f / 16, 4f / 16, 12f / 16, 1, 8f / 16),
            new Cuboidf(9f / 16, 15f / 16, 3f / 16, 13f / 16, 1, 7f / 16),
            new Cuboidf(10f / 16, 15f / 16, 2f / 16, 14f / 16, 1, 6f / 16),
            new Cuboidf(11f / 16, 15f / 16, 1f / 16, 15f / 16, 1, 5f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("diagonal", "west", "oak", null, false, FullBoxes), Comparer);
    }

    [Fact]
    public void UnjoinedWallWestCollidesOnItsTopPlateButNotItsBottomPlate()
    {
        var expected = new[]
        {
            new Cuboidf(1f / 16, 0, 0, 3f / 16, 1, 1f / 16),
            new Cuboidf(1f / 16, 0, 15f / 16, 3f / 16, 1, 1),
            new Cuboidf(1f / 16, 15f / 16, 1f / 16, 3f / 16, 1, 15f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("wall", "west", "oak", null, false, FullBoxes), Comparer);
    }

    [Fact]
    public void CrossBeamOnARotatedWallCollides()
    {
        var expected = new[]
        {
            new Cuboidf(0, 0, 13f / 16, 1f / 16, 1, 15f / 16),
            new Cuboidf(15f / 16, 0, 13f / 16, 1, 1, 15f / 16),
            new Cuboidf(1f / 16, 15f / 16, 13f / 16, 15f / 16, 1, 15f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.ComputeCollisionBoxes("wall", "south", "oak", null, false, FullBoxes), Comparer);
    }

    [Theory]
    [InlineData(null, "oak", null, true)]
    [InlineData("wattle", "pine", "wattle", true)]
    [InlineData(null, "oak", "wattle", false)]
    [InlineData("wattle", "oak", null, false)]
    [InlineData(null, null, null, false)]
    public void OnlyFramedNeighboursWithTheSameInfillStateShareAStack(string? infill, string? neighbourFraming, string? neighbourInfill, bool expected)
    {
        var neighbour = new SidingWallEntity { Framing = neighbourFraming, Infill = neighbourInfill };

        Assert.Equal(expected, SidingWallBlock.SharesStack(infill, neighbour));
    }

    [Fact]
    public void FilledFrameReturnsFullBoxesUnchanged()
    {
        Assert.Same(FullBoxes, SidingWallBlock.ComputeCollisionBoxes("wall", "west", "oak", "wattle", false, FullBoxes));
    }

    [Fact]
    public void MissingEntityFallsBackToFullBoxes()
    {
        Assert.Same(FullBoxes, SidingWallBlock.ComputeCollisionBoxes("wall", "west", null, null, false, FullBoxes));
    }

    [Fact]
    public void NoDeckOrStepLeavesTheBoxesUnchanged()
    {
        Assert.Same(FullBoxes, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", "west", null, null));
    }

    [Fact]
    public void OpenPartBoxesAreCachedPerSideDeckAndStep()
    {
        Cuboidf[] Boxes(string side, string? deck, string? step, string? outerDeck = null) => SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", side, deck, step, outerDeck);
        var deck = Boxes("west", "oak", null);
        var step = Boxes("west", null, "up-north");

        Assert.Same(deck, Boxes("west", "birch", null));
        Assert.Same(step, Boxes("west", null, "up-north"));
        Assert.NotSame(step, Boxes("west", null, "down-north"));
        Assert.NotSame(deck, Boxes("south", "oak", null));
        Assert.NotSame(deck, Boxes("west", "oak", "up-north"));
        Assert.NotSame(deck, Boxes("west", "oak", null, "oak"));
    }

    [Fact]
    public void WallWestDeckBoxIsUnrotated()
    {
        var expected = new[] { FullBoxes[0], new Cuboidf(4f / 16, 12f / 16, 0, 1, 1, 1) };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", "west", "oak", null), Comparer);
    }

    [Fact]
    public void DiagonalWestDeckBoxesAreEightStripsAcrossTheRoomSide()
    {
        var expected = new[] { FullBoxes[0] }
            .Concat(Enumerable.Range(0, 8).Select(k => new Cuboidf((15f - 2 * k) / 16, 12f / 16, 2f * k / 16, 1, 1, (2f * k + 2) / 16)))
            .ToArray();

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "diagonal", "west", "oak", null), Comparer);
    }

    [Fact]
    public void DiagonalWestOuterDeckBoxesAreTheInnerStripsTurnedHalfWayRound()
    {
        var inner = Enumerable.Range(0, 8).Select(k => new Cuboidf((15f - 2 * k) / 16, 12f / 16, 2f * k / 16, 1, 1, (2f * k + 2) / 16));
        var turned = inner.Select(box => new Cuboidf(1 - box.X2, box.Y1, 1 - box.Z2, 1 - box.X1, box.Y2, 1 - box.Z1));

        Assert.Equal([FullBoxes[0], .. turned], SidingWallBlock.AddOpenPartBoxes(FullBoxes, "diagonal", "west", null, null, "oak"), Comparer);
    }

    [Fact]
    public void OuterDeckBoxesFollowTheInners()
    {
        var inner = SidingWallBlock.AddOpenPartBoxes(FullBoxes, "diagonal", "west", "oak", null);
        var outer = SidingWallBlock.AddOpenPartBoxes([], "diagonal", "west", null, null, "oak");

        Assert.Equal([.. inner, .. outer], SidingWallBlock.AddOpenPartBoxes(FullBoxes, "diagonal", "west", "oak", null, "oak"), Comparer);
    }

    [Fact]
    public void CornerinWestDeckBoxesAreTwoStripsAroundThePost()
    {
        var expected = new[]
        {
            FullBoxes[0],
            new Cuboidf(4f / 16, 12f / 16, 0, 1, 1, 1),
            new Cuboidf(0, 12f / 16, 4f / 16, 4f / 16, 1, 1),
        };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "cornerin", "west", "oak", null), Comparer);
    }

    [Fact]
    public void CorneroutWestDeckBoxIsUnrotated()
    {
        var expected = new[] { FullBoxes[0], new Cuboidf(4f / 16, 12f / 16, 4f / 16, 1, 1, 1) };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "cornerout", "west", "oak", null), Comparer);
    }

    [Fact]
    public void WallSouthDeckBoxIsRotated()
    {
        var origin = new Vec3d(0.5, 0.5, 0.5);
        var unrotated = new Cuboidf(4f / 16, 12f / 16, 0, 1, 1, 1);
        var expected = new[] { FullBoxes[0], unrotated.RotatedCopy(0, SidingWallEntity.RotationYDeg("south"), 0, origin) };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", "south", "oak", null), Comparer);
    }

    [Fact]
    public void DeckJoinsFramingBoxesOnAFrameOnlyWall()
    {
        var framingBoxes = SidingWallBlock.ComputeCollisionBoxes("wall", "west", "oak", null, true, FullBoxes);
        var expected = framingBoxes.Append(new Cuboidf(4f / 16, 12f / 16, 0, 1, 1, 1)).ToArray();

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(framingBoxes, "wall", "west", "oak", null), Comparer);
    }

    [Fact]
    public void WallWestUpNorthStepBoxesAreUnrotated()
    {
        var expected = new[]
        {
            FullBoxes[0],
            new Cuboidf(4f / 16, 0, 0, 1, 8f / 16, 1),
            new Cuboidf(4f / 16, 8f / 16, 0, 1, 1, 8f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", "west", null, "up-north"), Comparer);
    }

    [Fact]
    public void WallSouthDownEastStepBoxesAreRotated()
    {
        var origin = new Vec3d(0.5, 0.5, 0.5);
        var rotationYDeg = SidingWallEntity.RotationYDeg("south");
        var expected = new[]
        {
            FullBoxes[0],
            new Cuboidf(4f / 16, 8f / 16, 0, 1, 1, 1).RotatedCopy(0, rotationYDeg, 0, origin),
            new Cuboidf(4f / 16, 0, 8f / 16, 1, 8f / 16, 1).RotatedCopy(0, rotationYDeg, 0, origin),
        };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", "south", null, "down-east"), Comparer);
    }

    [Fact]
    public void DeckAndStepBothAddOnAWall()
    {
        var expected = new[]
        {
            FullBoxes[0],
            new Cuboidf(4f / 16, 12f / 16, 0, 1, 1, 1),
            new Cuboidf(4f / 16, 0, 0, 1, 8f / 16, 1),
            new Cuboidf(4f / 16, 8f / 16, 0, 1, 1, 8f / 16),
        };

        Assert.Equal(expected, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "wall", "west", "oak", "up-north"), Comparer);
    }

    [Fact]
    public void DiagonalIgnoresAStep()
    {
        Assert.Same(FullBoxes, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "diagonal", "west", null, "up-north"));
    }

    // Each row is hand-derived in the stair's frame (x 4..16 left / 0..12 right, z 4..16 front / 0..12 back, the
    // upper half cut at z 8), then turned by the facing: 90 maps (x, z) to (z, 1 - x), 180 to (1 - x, 1 - z),
    // 270 to (1 - z, x). The base box comes first, then the half on the side the stair rises toward.
    public static TheoryData<string, Cuboidf[]> CorneroutWestStepRows => new()
    {
        { "up-east", [new Cuboidf(0.25f, 0, 0.25f, 1, 0.5f, 1), new Cuboidf(0.5f, 0.5f, 0.25f, 1, 1, 1)] },
        { "down-north", [new Cuboidf(0.25f, 0.5f, 0.25f, 1, 1, 1), new Cuboidf(0.25f, 0, 0.25f, 1, 0.5f, 0.5f)] },
        { "up-south", [new Cuboidf(0.25f, 0, 0.25f, 1, 0.5f, 1), new Cuboidf(0.25f, 0.5f, 0.5f, 1, 1, 1)] },
        { "down-west", [new Cuboidf(0.25f, 0.5f, 0.25f, 1, 1, 1), new Cuboidf(0.25f, 0, 0.25f, 0.5f, 0.5f, 1)] },
    };

    [Theory]
    [MemberData(nameof(CorneroutWestStepRows))]
    public void ACornerStepIsCutInTheStairsFrameThenTurned(string orientation, Cuboidf[] step)
    {
        Assert.Equal([FullBoxes[0], .. step], SidingWallBlock.AddOpenPartBoxes(FullBoxes, "cornerout", "west", null, orientation), Comparer);
    }

    [Fact]
    public void CorneroutIgnoresAnUnknownFacing()
    {
        Assert.Same(FullBoxes, SidingWallBlock.AddOpenPartBoxes(FullBoxes, "cornerout", "west", null, "up-nowhere"));
    }

    // RunNeighbours reuses cornerout's table on the claim that the face counter-clockwise from
    // `side` is where the unrotated shape's z = 0 end lands once rotated. That is the whole basis
    // for which neighbour glazing merges with, so it gets checked against the rotation itself
    // rather than left to a comment - get it backwards and a sheet merges with the wrong cell.
    [Fact]
    public void GlazingRunLeftIsWhereTheUnrotatedZeroZEndPoints()
    {
        var origin = new Vec3d(0.5, 0.5, 0.5);
        var zeroZEnd = new Cuboidf(0, 0, 0, 1, 1, 1f / 16);

        var rotated = new[] { "west", "south", "east", "north" }.ToDictionary(side => side, side =>
        {
            Cuboidf box = zeroZEnd.RotatedCopy(0, SidingWallEntity.RotationYDeg(side), 0, origin);
            int dx = Math.Sign((box.X1 + box.X2) / 2 - 0.5f), dz = Math.Sign((box.Z1 + box.Z2) / 2 - 0.5f);
            return BlockFacing.HORIZONTALS.First(f => f.Normali.X == dx && f.Normali.Z == dz).Code;
        });

        Assert.Equal(
            rotated,
            new[] { "west", "south", "east", "north" }.ToDictionary(side => side, side => SidingWallBlock.RunNeighbours(side).left.Code));
    }

    // The unrotated ("west") ends of each layout, written as the slabs they lie on and point to, then
    // turned by the entity's rotation, so Ends is pinned to the geometry and not to its own tables.
    [Fact]
    public void EndsAreTheUnrotatedWestEndsTurnedBySide()
    {
        BlockFacing Turn(BlockFacing unrotated, string side) => WallShapeGenTests.TurnFacing(unrotated, side);

        var west = new Dictionary<string, (BlockFacing face, BlockFacing points)[]>
        {
            ["wall"] = [(BlockFacing.WEST, BlockFacing.NORTH), (BlockFacing.WEST, BlockFacing.SOUTH)],
            ["cornerout"] =
            [
                (BlockFacing.NORTH, BlockFacing.EAST), (BlockFacing.WEST, BlockFacing.SOUTH),
                (BlockFacing.WEST, BlockFacing.NORTH), (BlockFacing.NORTH, BlockFacing.WEST),
            ],
            ["diagonal"] = [(BlockFacing.NORTH, BlockFacing.EAST), (BlockFacing.WEST, BlockFacing.SOUTH)],
        };

        var expected = new[] { "west", "south", "east", "north" }.SelectMany(side => west.Select(layout =>
            (key: $"{layout.Key}-{side}", ends: layout.Value.Select(e => new SidingWallBlock.End(Turn(e.face, side), Turn(e.points, side))).ToArray())))
            .ToDictionary(e => e.key, e => e.ends);
        var actual = new[] { "west", "south", "east", "north" }.SelectMany(side => west.Keys.Select(layout =>
            (key: $"{layout}-{side}", ends: SidingWallBlock.Ends(layout, side))))
            .ToDictionary(e => e.key, e => e.ends);

        Assert.Equal(expected, actual);
    }

    // Which cells each of a west wall's and a west corner's joining ends meets, and whether that cell drops its own
    // end post in turn: a wall's stile or a corner's leg end post does, a corner post and a diagonal's mitre filler never
    // do. So a wall and a corner leg, or two corner legs, agree, a post is met by a dropped stile or end post alone,
    // and a diagonal is met by a dropped post alone.
    [Fact]
    public void AGlazedCellsEndAndTheCellItMeetsAgreeOnWhichDropsItsPost()
    {
        string[] sides = ["west", "south", "east", "north"];
        string[] Meets(SidingWallBlock.End end) => [.. from layout in new[] { "wall", "cornerout", "diagonal" } from side in sides
            where SidingWallBlock.JoinsAtEnd(end, layout, side)
            let joining = SidingWallBlock.LeftRightEnds(layout, side)
            select $"{layout}-{side}" + (layout != "diagonal" && (SidingWallBlock.EndsMeet(end, joining.left) || SidingWallBlock.EndsMeet(end, joining.right))
                ? " drops" : " keeps")];

        var (wallLeft, wallRight) = SidingWallBlock.LeftRightEnds("wall", "west");
        var (cornerLeft, cornerRight) = SidingWallBlock.LeftRightEnds("cornerout", "west");

        Assert.Equal(
            new Dictionary<string, string[]>
            {
                ["wall-west left"] = ["wall-west drops", "cornerout-west drops", "cornerout-south keeps", "diagonal-west keeps"],
                ["wall-west right"] = ["wall-west drops", "cornerout-west keeps", "cornerout-south drops", "diagonal-south keeps"],
                ["cornerout-west left"] = ["wall-north drops", "cornerout-west keeps", "cornerout-north drops", "diagonal-north keeps"],
                ["cornerout-west right"] = ["wall-west drops", "cornerout-west keeps", "cornerout-south drops", "diagonal-south keeps"],
            },
            new Dictionary<string, string[]>
            {
                ["wall-west left"] = Meets(wallLeft),
                ["wall-west right"] = Meets(wallRight),
                ["cornerout-west left"] = Meets(cornerLeft),
                ["cornerout-west right"] = Meets(cornerRight),
            });
    }

    // The rule that stops a glass sheet swallowing the post where it meets a solid wall. Only the
    // block-level half of ContinuesGlazing (ends that meet sideways, the same layout and side up and
    // down) needs a world, which the test below gives it; this is the half that decides, given two
    // cells already joined.
    [Theory]
    [InlineData("glass", "oak", "glass", true)]      // glazing into glazing: the post goes
    [InlineData("glass", "oak", "wattle", false)]    // glazing into opaque fill: the post stays
    [InlineData("glass", "oak", null, false)]        // glazing into a bare frame: not the same wall
    [InlineData("glass", null, "glass", false)]      // no framing next door at all
    [InlineData("glass", "oak", "uninstalled", false)] // a key no longer in the dictionary
    [InlineData("louvres", "oak", "louvres", true)]  // a vent into a vent: one louvred opening
    [InlineData("louvres", "oak", "glass", false)]   // a vent beside glass: the post stays
    [InlineData("glass", "oak", "louvres", false)]   // and glass beside a vent
    [InlineData("louvres", "oak", "wattle", false)]  // a vent into opaque fill
    public void ASheetMergesOnlyIntoItsOwnKind(string? infill, string? neighbourFraming, string? neighbourInfill, bool expected)
    {
        var infills = new JsonObject(JToken.Parse("""
        {
            "wattle": { "BlockMaterial": "Wood" },
            "glass": { "BlockMaterial": "Glass", "Transparent": true },
            "louvres": { "BlockMaterial": "Wood", "Vent": true }
        }
        """));
        var neighbour = new SidingWallEntity { Framing = neighbourFraming, Infill = neighbourInfill };

        Assert.Equal(expected, SidingWallBlock.ContinuesGlazing(infill, neighbour, infills, null, "updown"));
    }

    // Two sheets join only where both cells allow the axis, so either one's switch off frames the edge.
    [Theory]
    [InlineData(null, null, "updown", true)]
    [InlineData("leftright", null, "updown", true)]
    [InlineData("updown", null, "updown", false)]
    [InlineData(null, "updown", "updown", false)]
    [InlineData("updown", "updown", "leftright", true)]
    [InlineData(null, "leftright", "leftright", false)]
    [InlineData("updown,leftright", null, "leftright", false)]
    public void ASheetJoinsOnlyWhereBothCellsAllowTheAxis(string? unmerged, string? neighbourUnmerged, string axis, bool expected)
    {
        var infills = new JsonObject(JToken.Parse("""{ "glass": { "Transparent": true } }"""));
        var neighbour = new SidingWallEntity { Framing = "oak", Infill = "glass", InfillUnmerged = neighbourUnmerged };

        Assert.Equal(expected, SidingWallBlock.ContinuesGlazing("glass", neighbour, infills, unmerged, axis));
    }

    // Answers GetBlock and GetBlockEntity from the cells it is given and air everywhere else, so a cell's joins read a world.
    private class CellsAccessor : DispatchProxy
    {
        internal Dictionary<BlockPos, (Block Block, SidingWallEntity Entity)> Cells = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is not [BlockPos pos]) throw new NotSupportedException($"{targetMethod?.Name} is not stubbed");
            bool found = Cells.TryGetValue(pos, out var cell);
            return targetMethod?.Name switch
            {
                nameof(IBlockAccessor.GetBlock) => found ? cell.Block : new Block(),
                nameof(IBlockAccessor.GetBlockEntity) => found ? cell.Entity : null,
                _ => throw new NotSupportedException($"{targetMethod?.Name} is not stubbed"),
            };
        }
    }

    // A glazed corner under another, whose left leg runs on into a glazed wall with nothing over it and whose right leg runs on into
    // one with glass over it too, turns the sheet's inside corner at its top left only. So does a glazed diagonal under another between
    // two glazed diagonals, of which only the right one has glass over it; a glazed wall over the left one carries no diagonal's glass on.
    // A wattle wall at the corner's post makes a T there all the same.
    [Fact]
    public void AGlazedCellsJoinsAndInsideCornersAreReadOffTheCellsAtItsEnds()
    {
        var attributes = new JsonObject(JToken.Parse("""{ "Infills": { "glass": { "Transparent": true } } }"""));
        (Block Block, SidingWallEntity Entity) Glazed(string layout, string side, string infill = "glass")
        {
            var block = new SidingWallBlock { Attributes = attributes };
            block.VariantStrict["layout"] = layout;
            block.VariantStrict["side"] = side;
            return (block, new SidingWallEntity { Framing = "oak", Infill = infill });
        }

        var corner = new BlockPos(10, 60, 10, 0);
        var diagonal = new BlockPos(30, 60, 30, 0);
        var (leftStep, rightStep) = SidingWallBlock.DiagonalRunNeighbours("west");
        var accessor = DispatchProxy.Create<IBlockAccessor, CellsAccessor>();
        var cells = ((CellsAccessor)(object)accessor).Cells = new()
        {
            [corner] = Glazed("cornerout", "west"),
            [corner.UpCopy()] = Glazed("cornerout", "west"),
            // Leg 2, the corner's left, ends against a north wall to the east; leg 1, its right, against a west wall to the south.
            [corner.EastCopy()] = Glazed("wall", "north"),
            [corner.SouthCopy()] = Glazed("wall", "west"),
            [corner.SouthCopy().Up()] = Glazed("wall", "west"),
            // A west wall to the north carries leg 1's line on past the corner post, a T at the post's left end.
            [corner.NorthCopy()] = Glazed("wall", "west", "wattle"),
            [diagonal] = Glazed("diagonal", "west"),
            [diagonal.UpCopy()] = Glazed("diagonal", "west"),
            [diagonal.AddCopy(leftStep)] = Glazed("diagonal", "west"),
            [diagonal.AddCopy(leftStep).Up()] = Glazed("wall", "west"),
            [diagonal.AddCopy(rightStep)] = Glazed("diagonal", "west"),
            [diagonal.AddCopy(rightStep).Up()] = Glazed("diagonal", "west"),
        };

        ((bool, bool, bool, bool) Joins, string InnerCorners, (bool, bool) GlassRunsOn, (bool, bool) Tees) Read(BlockPos pos)
        {
            var wall = (SidingWallBlock)cells[pos].Block;
            var joins = wall.NeighbourJoins(accessor, pos, "glass");
            return (joins, string.Join(" ", wall.InnerCorners(accessor, pos, "glass", joins)), wall.GlassRunsOn(accessor, pos, "glass", joins), wall.Tees(accessor, pos));
        }

        Assert.Equal(
            new Dictionary<string, ((bool, bool, bool, bool), string, (bool, bool), (bool, bool))>
            {
                ["cornerout"] = ((true, false, true, true), "-top-left", (false, false), (true, false)),
                ["diagonal"] = ((true, false, true, true), "-top-left", (true, true), (false, false)),
            },
            new Dictionary<string, ((bool, bool, bool, bool), string, (bool, bool), (bool, bool))> { ["cornerout"] = Read(corner), ["diagonal"] = Read(diagonal) });
    }

    // A glazed wall boxed in by glass, and a glazed diagonal between two, join up and down only while updown is on,
    // and at their ends, the diagonal's glass included, only while leftright is on.
    [Fact]
    public void AGlazedCellsSwitchesPickWhichOfItsNeighboursItJoins()
    {
        var attributes = new JsonObject(JToken.Parse("""{ "Infills": { "glass": { "Transparent": true } } }"""));
        (Block Block, SidingWallEntity Entity) Glazed(string layout)
        {
            var block = new SidingWallBlock { Attributes = attributes };
            block.VariantStrict["layout"] = layout;
            block.VariantStrict["side"] = "west";
            return (block, new SidingWallEntity { Framing = "oak", Infill = "glass" });
        }

        var wall = new BlockPos(10, 60, 10, 0);
        var diagonal = new BlockPos(30, 60, 30, 0);
        var (leftEnd, rightEnd) = SidingWallBlock.LeftRightEnds("wall", "west");
        var (leftStep, rightStep) = SidingWallBlock.DiagonalRunNeighbours("west");
        var accessor = DispatchProxy.Create<IBlockAccessor, CellsAccessor>();
        var cells = ((CellsAccessor)(object)accessor).Cells = new()
        {
            [wall] = Glazed("wall"),
            [wall.UpCopy()] = Glazed("wall"),
            [wall.DownCopy()] = Glazed("wall"),
            [wall.AddCopy(leftEnd.Points)] = Glazed("wall"),
            [wall.AddCopy(rightEnd.Points)] = Glazed("wall"),
            [diagonal] = Glazed("diagonal"),
            [diagonal.AddCopy(leftStep)] = Glazed("diagonal"),
            [diagonal.AddCopy(rightStep)] = Glazed("diagonal"),
        };

        ((bool, bool, bool, bool) Wall, (bool, bool) DiagonalGlass) Read(string? unmerged)
        {
            var wallBlock = (SidingWallBlock)cells[wall].Block;
            var diagonalBlock = (SidingWallBlock)cells[diagonal].Block;
            var diagonalJoins = diagonalBlock.NeighbourJoins(accessor, diagonal, "glass", unmerged);
            return (wallBlock.NeighbourJoins(accessor, wall, "glass", unmerged), diagonalBlock.GlassRunsOn(accessor, diagonal, "glass", diagonalJoins, unmerged));
        }

        Assert.Equal(
            new[] { ((true, true, true, true), (true, true)), ((false, false, true, true), (true, true)), ((true, true, false, false), (false, false)) },
            new[] { Read(null), Read("updown"), Read("leftright") });
    }

    // Two vents side by side drop the post between them as glazing does; a vent beside glass keeps it.
    [Fact]
    public void AVentMergesWithTheVentBesideItButNotWithGlass()
    {
        var attributes = new JsonObject(JToken.Parse("""{ "Infills": { "glass": { "Transparent": true }, "louvres": { "Vent": true } } }"""));
        (Block Block, SidingWallEntity Entity) Cell(string infill)
        {
            var block = new SidingWallBlock { Attributes = attributes };
            block.VariantStrict["layout"] = "wall";
            block.VariantStrict["side"] = "west";
            return (block, new SidingWallEntity { Framing = "oak", Infill = infill });
        }

        var pos = new BlockPos(10, 60, 10, 0);
        var accessor = DispatchProxy.Create<IBlockAccessor, CellsAccessor>();
        var (leftEnd, _) = SidingWallBlock.LeftRightEnds("wall", "west");
        var cells = ((CellsAccessor)(object)accessor).Cells = new() { [pos] = Cell("louvres"), [pos.AddCopy(leftEnd.Points)] = Cell("louvres") };
        var wall = (SidingWallBlock)cells[pos].Block;
        Assert.True(wall.NeighbourJoins(accessor, pos, "louvres").left);

        cells[pos.AddCopy(leftEnd.Points)] = Cell("glass");
        Assert.False(wall.NeighbourJoins(accessor, pos, "louvres").left);
    }

    // Stands for a hostable block, a chest in the wall's cell: the guest patches answer its boxes as the game patches them.
    private class HostBlock : Block
    {
        internal static readonly Cuboidf[] Boxes = { new(0.0625f, 0, 0.0625f, 0.9375f, 0.875f, 0.9375f) };

        public override Cuboidf[] GetSelectionBoxes(IBlockAccessor blockAccessor, BlockPos pos) => Boxes;

        public override Cuboidf[] GetCollisionBoxes(IBlockAccessor blockAccessor, BlockPos pos) => Boxes;
    }

    // A bare frame hosted in a cell selects on its whole panel after the host's boxes, so a click lands on it rather than passing
    // between its members, and still collides on its posts and plate alone (#198). The accessor answers the wall at the host's
    // cell, in place of GuestWalls.
    [Fact]
    public void AHostedBareFrameSelectsOnItsWholePanelAndCollidesOnItsMembers()
    {
        var harmony = new Harmony("vssiding.tests.hostedbareframe");
        HarmonyMethod Patch(string name) => new(AccessTools.Method(typeof(GapShiftCollisionPatches), name));
        harmony.Patch(AccessTools.Method(typeof(HostBlock), nameof(Block.GetSelectionBoxes)), Patch("Prefix"), Patch("PostfixSelection"), finalizer: Patch("Finalizer"));
        harmony.Patch(AccessTools.Method(typeof(HostBlock), nameof(Block.GetCollisionBoxes)), Patch("Prefix"), Patch("PostfixCollision"), finalizer: Patch("Finalizer"));
        var host = new HostBlock { BlockId = 4093 };
        var wall = new SidingWallBlock { Attributes = new JsonObject(JToken.Parse("""{ "Infills": {} }""")), SelectionBoxes = FullBoxes, CollisionBoxes = FullBoxes };
        wall.VariantStrict["layout"] = "wall";
        wall.VariantStrict["side"] = "west";
        var pos = new BlockPos(10, 60, 10, 0);
        var accessor = DispatchProxy.Create<IBlockAccessor, CellsAccessor>();
        ((CellsAccessor)(object)accessor).Cells = new() { [pos] = (wall, new SidingWallEntity { Framing = "oak" }) };
        static string Read(Cuboidf[] boxes) => string.Join("; ", boxes.Select(box => $"{box.GetType().Name} {box.X1} {box.Y1} {box.Z1} {box.X2} {box.Y2} {box.Z2}"));

        bool[]? hostable = SidingModSystem.Hostable;
        var marked = new bool[host.BlockId + 1];
        marked[host.BlockId] = true;
        SidingModSystem.Hostable = marked;
        try
        {
            Assert.Equal(
                (Read([.. HostBlock.Boxes, new PanelSelectionBox(FullBoxes[0])]),
                    Read([.. HostBlock.Boxes, .. SidingWallBlock.ComputeCollisionBoxes("wall", "west", "oak", null, false, FullBoxes)])),
                (Read(host.GetSelectionBoxes(accessor, pos)), Read(host.GetCollisionBoxes(accessor, pos))));
        }
        finally
        {
            SidingModSystem.Hostable = hostable;
            harmony.UnpatchAll(harmony.Id);
        }
    }
}
