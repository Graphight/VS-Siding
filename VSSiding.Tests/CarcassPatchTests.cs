using System;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Xunit;

namespace VSSiding.Tests;

// Butchering is not referenced here, so a block entity making the same break and set as its table stands in (#208).
public class CarcassPatchTests
{
    private class TableLike : BlockEntity
    {
        public void ProcessItem(IPlayer byPlayer, int carcassId)
        {
            Api.World.BlockAccessor.BreakBlock(Pos.UpCopy(), byPlayer);
            Api.World.BlockAccessor.SetBlock(carcassId, Pos.UpCopy());
        }
    }

    private class BreakOnly : BlockEntity
    {
        public void ProcessItem(IPlayer byPlayer) => Api.World.BlockAccessor.BreakBlock(Pos.UpCopy(), byPlayer);
    }

    [Fact]
    public void TheCarcassBreakAndSetAskTheSidingCellRule()
    {
        var original = AccessTools.Method(typeof(TableLike), nameof(TableLike.ProcessItem));
        var patched = SidingModSystem.CarcassTranspiler(PatchProcessor.GetOriginalInstructions(original)).ToList();

        var breakBlock = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.BreakBlock));
        var setBlock = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.SetBlock), new[] { typeof(int), typeof(BlockPos) });
        var carcassBreak = AccessTools.Method(typeof(SidingModSystem), nameof(SidingModSystem.CarcassBreak));
        var carcassSet = AccessTools.Method(typeof(SidingModSystem), nameof(SidingModSystem.CarcassSet));
        Assert.Equal((0, 0, 1, 1), (patched.Count(i => i.Calls(breakBlock)), patched.Count(i => i.Calls(setBlock)), patched.Count(i => i.Calls(carcassBreak)), patched.Count(i => i.Calls(carcassSet))));

        // Each replacement takes the table as its last argument, loaded from processItem's this.
        var loads = patched.Select((instruction, n) => (instruction, n))
            .Where(p => p.instruction.Calls(carcassBreak) || p.instruction.Calls(carcassSet))
            .Select(p => patched[p.n - 1].opcode).ToList();
        Assert.Equal(new[] { OpCodes.Ldarg_0, OpCodes.Ldarg_0 }, loads);

        // Applying it for real checks Harmony builds the patched method; nothing runs it, so the loads above stand in for its arguments.
        var harmony = new Harmony("vssiding.tests.carcass");
        try { harmony.Patch(original, transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(SidingModSystem.CarcassTranspiler))); }
        finally { harmony.UnpatchAll("vssiding.tests.carcass"); }
    }

    // A Butchering update that drops either call leaves the patch refused at load, not half applied.
    [Fact]
    public void AMethodWithoutBothCallsIsRefused()
    {
        var original = AccessTools.Method(typeof(BreakOnly), nameof(BreakOnly.ProcessItem));
        Assert.Throws<InvalidOperationException>(() => SidingModSystem.CarcassTranspiler(PatchProcessor.GetOriginalInstructions(original)).ToList());
    }
}
