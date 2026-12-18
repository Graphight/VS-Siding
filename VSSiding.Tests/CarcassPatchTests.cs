using System.Linq;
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

        // Applying it for real makes the runtime verify the rewritten IL, which the list above can't.
        var harmony = new Harmony("vssiding.tests.carcass");
        try { harmony.Patch(original, transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(SidingModSystem.CarcassTranspiler))); }
        finally { harmony.UnpatchAll("vssiding.tests.carcass"); }
    }
}
