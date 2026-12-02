using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VSSiding;

// A hosted block renders shifted off its guest wall's panel, so it collides and selects where it's
// drawn, and the panel beside it collides and selects too (decision 0035).
internal static class GapShiftCollisionPatches
{
    // An override calling base.GetCollisionBoxes runs the postfix twice; only the outermost shifts.
    [ThreadStatic] private static int depth;

    // Per original array, one shifted copy per exact (dx, dy, dz) - several hostable blocks can share
    // one static box array, but each shifts by its own inset, and a hanger rises to a thin floor's
    // underside. Concurrent because physics, render and main threads all query boxes and may add the
    // same entry at once.
    private static readonly ConditionalWeakTable<Cuboidf[], ConcurrentDictionary<(double dx, double dy, double dz), Cuboidf[]>> ShiftCache = new();

    // Per (host array, panel array) pair, one concatenated copy: this runs every physics tick.
    private static readonly ConditionalWeakTable<Cuboidf[], ConcurrentDictionary<Cuboidf[], Cuboidf[]>> CombineCache = new();

    // Per shifted array, one copy clipped to its cell.
    private static readonly ConditionalWeakTable<Cuboidf[], Cuboidf[]> ClampCache = new();

    // Per panel array, one PanelSelectionBox copy.
    private static readonly ConditionalWeakTable<Cuboidf[], Cuboidf[]> PanelSelectionCache = new();

    // Per panel array, one copy cut under each roof slope, keyed by the cut's value.
    private static readonly ConditionalWeakTable<Cuboidf[], ConcurrentDictionary<HalfSpace[][], Cuboidf[]>> RoofCutCache = new();

    // Per roof selection array, one copy cut to its part over each slope, keyed by the cut's value.
    private static readonly ConditionalWeakTable<Cuboidf[], ConcurrentDictionary<HalfSpace[][], Cuboidf[]>> RoofTopCache = new();

    internal static void PatchAll(Harmony harmony, ICoreAPI api)
    {
        var prefix = new HarmonyMethod(typeof(GapShiftCollisionPatches), nameof(Prefix));
        var finalizer = new HarmonyMethod(typeof(GapShiftCollisionPatches), nameof(Finalizer));
        var collisionPostfix = new HarmonyMethod(typeof(GapShiftCollisionPatches), nameof(PostfixCollision));
        var particlePostfix = new HarmonyMethod(typeof(GapShiftCollisionPatches), nameof(PostfixParticleCollision));
        var selectionPostfix = new HarmonyMethod(typeof(GapShiftCollisionPatches), nameof(PostfixSelection));
        var parameterTypes = new[] { typeof(IBlockAccessor), typeof(BlockPos) };

        EveryOverridePatches.PatchEveryOverride(harmony, api, nameof(Block.GetCollisionBoxes), parameterTypes, prefix, collisionPostfix, finalizer);
        EveryOverridePatches.PatchEveryOverride(harmony, api, nameof(Block.GetParticleCollisionBoxes), parameterTypes, prefix, particlePostfix, finalizer);
        EveryOverridePatches.PatchEveryOverride(harmony, api, nameof(Block.GetSelectionBoxes), parameterTypes, prefix, selectionPostfix, finalizer);
    }

    private static void Prefix() => depth++;

    // The boxes as the block itself answers, for a caller that moves them on its own (a floor or deck over a hanger).
    internal static Cuboidf[] UnshiftedSelectionBoxes(Block block, IBlockAccessor accessor, BlockPos pos)
    {
        depth++;
        try { return block.GetSelectionBoxes(accessor, pos); }
        finally { depth--; }
    }

    // The collision boxes as the block itself answers, with no panel appended: a roof's slope runs through them (RoofCut).
    internal static Cuboidf[] RawCollisionBoxes(Block block, IBlockAccessor accessor, BlockPos pos)
    {
        depth++;
        try { return block.GetCollisionBoxes(accessor, pos); }
        finally { depth--; }
    }

    private static void Finalizer() => depth--;

    // Positional __0, __1: an override may spell its parameters differently, and a typed binding builds no args array.
    // Each passes the full boxes the wall's own override would start from.
    // A hung block under a thin floor reaches head height in a low room, so it collides with nothing,
    // as vanilla's oil lamp has no collision box; it still selects (decision 0054).
    private static void PostfixCollision(Block __instance, ref Cuboidf[] __result, IBlockAccessor __0, BlockPos __1)
        => __result = ShiftAndAppendPanel(__instance, IsHung(__instance, __1) || IsHostedLadder(__instance, __0, __1) || IsOpenHatch(__instance, __0, __1) ? null! : __result, __0, __1, wall => wall.CollisionBoxes, clampToCell: true);

    // Outermost only, so an override reading base's boxes never sees null.
    private static bool IsHung(Block instance, BlockPos pos)
        => depth == 1 && pos != null && SidingModSystem.HangShiftAt(pos, instance) > 0;

    // A hosted ladder collides as the panel it hangs on, which vanilla's climb check accepts as the ladder's boxes: its own
    // 3/16 would hold a climber a cell's edge out, under the next cell's floor, where a hatch's 12/16 opening is (#138).
    private static bool IsHostedLadder(Block instance, IBlockAccessor accessor, BlockPos pos)
        => depth == 1 && SidingModSystem.IsLadderId(instance.BlockId) && accessor != null && pos != null && SidingWallBlock.WallAt(accessor, pos) != null;

    // An open hatch hangs inside the 12/16 a panel leaves open, and hinged on the panel's edge it left a climber 0.15/16 to
    // drop through; open, it collides with nothing, and the panel still does (#138).
    private static bool IsOpenHatch(Block instance, IBlockAccessor accessor, BlockPos pos)
        => depth == 1 && SidingModSystem.IsHatchId(instance.BlockId) && accessor != null && pos != null
           && accessor.GetBlockEntity(pos)?.GetBehavior<BEBehaviorTrapDoor>()?.Opened == true && SidingWallBlock.WallAt(accessor, pos) != null;

    private static void PostfixParticleCollision(Block __instance, ref Cuboidf[] __result, IBlockAccessor __0, BlockPos __1)
        => __result = ShiftAndAppendPanel(__instance, __result, __0, __1, wall => wall.ParticleCollisionBoxes ?? wall.CollisionBoxes, clampToCell: true);

    // The panel's boxes go after the host's, so the host's own indices (which shelves and ground
    // storage use to pick a slot) are unchanged, bar a roof's, cut to their part over its slope.
    private static void PostfixSelection(Block __instance, ref Cuboidf[] __result, IBlockAccessor __0, BlockPos __1)
        => __result = ShiftAndAppendPanel(__instance, __result, __0, __1, wall => wall.SelectionBoxes, MarkedForPanel, selection: true);

    private static Cuboidf[] ShiftAndAppendPanel(Block instance, Cuboidf[] result,
        IBlockAccessor blockAccessor, BlockPos pos, System.Func<SidingWallBlock, Cuboidf[]> fullBoxesOf, System.Func<Cuboidf[], Cuboidf[]>? markPanel = null, bool clampToCell = false, bool selection = false)
    {
        Shift(instance, result, pos, out var shifted);
        // Vanilla only asks the cells an entity's box already overlaps, so a box past its own cell is never met.
        if (clampToCell && !ReferenceEquals(shifted, result)) shifted = Clamped(shifted);
        // Hostable first: this runs on every collision query in the world. It also keeps a real
        // wall, reaching here through its own base call, from appending a copy of its own panel.
        if (!SidingModSystem.IsHostableId(instance.BlockId) || depth != 1
            || blockAccessor == null || pos == null) return shifted;

        if (SidingWallBlock.WallAt(blockAccessor, pos) is not { } found) return shifted;
        var (guestWall, guestEntity) = found;

        var fullBoxes = fullBoxesOf(guestWall);
        var panelBoxes = selection ? guestWall.PanelSelectionBoxes(guestEntity, fullBoxes) : guestWall.PanelCollisionBoxes(blockAccessor, pos, guestEntity, fullBoxes);
        if (RoofCutAt(instance, blockAccessor, pos) is { } cells)
        {
            panelBoxes = UnderRoof(panelBoxes, cells);
            // A ray picks the nearest box, and a roof's steps reach under its slope, in front of the wall either side (0106).
            if (selection) shifted = Cut(RoofTopCache, shifted, cells, above: true);
        }

        if (markPanel != null) panelBoxes = markPanel(panelBoxes);
        return Combined(shifted, panelBoxes);
    }

    // The cut a wall hosted by host keeps under its slope, under a corner piece its two slopes, or under a ridge the slopes beside
    // it, or null for a host that is no roof or names no slope.
    internal static HalfSpace[][]? RoofCutAt(Block host, IBlockAccessor accessor, BlockPos pos)
        => SidingModSystem.IsRoofId(host.BlockId) ? CutUnder(host, accessor, pos) : null;

    // Apart from RoofCutAt because the lambda's closure is built on entry to the method that holds it, roof or not.
    private static HalfSpace[][]? CutUnder(Block roof, IBlockAccessor accessor, BlockPos pos)
        => RoofCut.CellsAt(RawCollisionBoxes(roof, accessor, pos), roof.Variant["side"], facing => RoofAt(accessor, pos.AddCopy(facing.Normali.X, -1, facing.Normali.Z)));

    private static (Cuboidf[]?, string?) RoofAt(IBlockAccessor accessor, BlockPos pos)
        => accessor.GetBlock(pos) is { } block && SidingModSystem.IsRoofId(block.BlockId) ? (RawCollisionBoxes(block, accessor, pos), block.Variant["side"]) : (null, null);

    internal static Cuboidf[] UnderRoof(Cuboidf[] panelBoxes, HalfSpace[][] cells) => Cut(RoofCutCache, panelBoxes, cells, above: false);

    private static Cuboidf[] Cut(ConditionalWeakTable<Cuboidf[], ConcurrentDictionary<HalfSpace[][], Cuboidf[]>> cache, Cuboidf[] boxes, HalfSpace[][] cells, bool above)
        => cache.GetValue(boxes, static _ => new ConcurrentDictionary<HalfSpace[][], Cuboidf[]>(RoofCut.CellsComparer))
            .GetOrAdd(cells, static (cut, arg) => RoofCut.ClipBoxes(arg.boxes, cut, arg.above), (boxes, above));

    private static Cuboidf[] MarkedForPanel(Cuboidf[] panelBoxes)
        => PanelSelectionCache.GetValue(panelBoxes, boxes => boxes.Select(box => (Cuboidf)new PanelSelectionBox(box)).ToArray());

    private static void Shift(Block instance, Cuboidf[] result, BlockPos pos, out Cuboidf[] shifted)
    {
        shifted = result;
        if (depth != 1 || result is not { Length: > 0 } || pos == null) return;

        var (dx, dz) = SidingModSystem.GapShiftAt(pos, instance);
        var dy = SidingModSystem.HangShiftAt(pos, instance);
        if (dx == 0 && dy == 0 && dz == 0) return;

        shifted = Shifted(result, dx, dy, dz);
    }

    internal static Cuboidf[] Shifted(Cuboidf[] original, double dx, double dy, double dz)
    {
        return ShiftCache.GetValue(original, _ => new ConcurrentDictionary<(double, double, double), Cuboidf[]>())
            .GetOrAdd((dx, dy, dz), _ => original.Select(box => ShiftedBox(box, dx, dy, dz)).ToArray());
    }

    internal static Cuboidf[] Clamped(Cuboidf[] boxes)
        => ClampCache.GetValue(boxes, _ => boxes.Select(ClampedBox).ToArray());

    private static Cuboidf ClampedBox(Cuboidf box)
    {
        float x1 = Math.Clamp(box.X1, 0, 1), x2 = Math.Clamp(box.X2, 0, 1);
        float z1 = Math.Clamp(box.Z1, 0, 1), z2 = Math.Clamp(box.Z2, 0, 1);
        return box is CuboidfWithId withId
            ? new CuboidfWithId(x1, box.Y1, z1, x2, box.Y2, z2) { Id = withId.Id }
            : new Cuboidf(x1, box.Y1, z1, x2, box.Y2, z2);
    }

    // The raytrace reports a CuboidfWithId's Id as the selection's SelectionBoxId, and a cabinet's
    // shelves (BEBehaviorDisplay) pick their slot by it, so a shifted copy keeps it.
    private static Cuboidf ShiftedBox(Cuboidf box, double dx, double dy, double dz)
    {
        Cuboidf shifted = box.OffsetCopy((float)dx, (float)dy, (float)dz);
        if (box is not CuboidfWithId withId) return shifted;
        return new CuboidfWithId(shifted.X1, shifted.Y1, shifted.Z1, shifted.X2, shifted.Y2, shifted.Z2) { Id = withId.Id };
    }

    // A torch or sign collides with nothing and hands back null, so a hosted one still gets the panel.
    internal static Cuboidf[] Combined(Cuboidf[]? hostBoxes, Cuboidf[] panelBoxes)
    {
        if (panelBoxes.Length == 0) return hostBoxes!;
        if (hostBoxes is not { Length: > 0 }) return panelBoxes;
        return CombineCache.GetValue(hostBoxes, _ => new ConcurrentDictionary<Cuboidf[], Cuboidf[]>())
            .GetOrAdd(panelBoxes, _ => hostBoxes.Concat(panelBoxes).ToArray());
    }

    // True when the player's selection box index lands on the panel rather than the furniture.
    internal static bool IsPanelHit(Block host, IBlockAccessor accessor, BlockSelection sel)
    {
        Cuboidf[]? boxes = host.GetSelectionBoxes(accessor, sel.Position);
        return boxes != null && sel.SelectionBoxIndex >= 0 && sel.SelectionBoxIndex < boxes.Length
            && boxes[sel.SelectionBoxIndex] is PanelSelectionBox;
    }
}

// A selection box on the guest wall's panel, told apart from the host's own boxes by type.
internal sealed class PanelSelectionBox : Cuboidf
{
    internal PanelSelectionBox(Cuboidf box) : base(box.X1, box.Y1, box.Z1, box.X2, box.Y2, box.Z2)
    {
    }
}
