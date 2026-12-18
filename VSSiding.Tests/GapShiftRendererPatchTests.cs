using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using Xunit;

namespace VSSiding.Tests;

// The renderers that draw a hosted block outside chunk tesselation. A game update that renames a
// field or drops the anchor call fails here rather than silently leaving the draw unshifted.
public class GapShiftRendererPatchTests
{
    [Fact]
    public void AnimatableRendererShiftsRightAfterItsModelMatrixIsResetAndTakesItsLightFromTheOpenSide()
    {
        var original = AccessTools.Method(typeof(AnimatableRenderer), nameof(AnimatableRenderer.OnRenderFrame));
        var patched = SidingModSystem.AnimatableRendererTranspiler(PatchProcessor.GetOriginalInstructions(original)).ToList();

        var identity = AccessTools.Method(typeof(Mat4f), nameof(Mat4f.Identity), new[] { typeof(float[]) });
        var shift = AccessTools.Method(typeof(SidingModSystem), nameof(SidingModSystem.ShiftAnimatable));
        var ownLight = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightRGBs), new[] { typeof(int), typeof(int), typeof(int) });
        var hostedLight = AccessTools.Method(typeof(SidingModSystem), nameof(SidingModSystem.HostedLightRGBs));
        var identityAt = patched.FindIndex(i => i.Calls(identity));

        Assert.Equal((identityAt + 2, 0, 1), (patched.FindIndex(i => i.Calls(shift)), patched.Count(i => i.Calls(ownLight)), patched.Count(i => i.Calls(hostedLight))));

        // Applying it for real makes the runtime verify the rewritten IL, which the list above can't.
        var harmony = new Harmony("vssiding.tests.animatable");
        try { harmony.Patch(original, transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(SidingModSystem.AnimatableRendererTranspiler))); }
        finally { harmony.UnpatchAll("vssiding.tests.animatable"); }
        Assert.NotNull(AccessTools.Field(typeof(AnimatableRenderer), "pos"));
        Assert.NotNull(AccessTools.Field(typeof(AnimatableRenderer), "capi"));
    }

    private class LightAccessor : DispatchProxy
    {
        internal Dictionary<(int, int, int), Vec4f> Light = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IBlockAccessor.GetLightRGBs) || args?.Length != 3)
                throw new NotSupportedException($"{targetMethod?.Name} is not stubbed");
            return Light.TryGetValue(((int)args[0]!, (int)args[1]!, (int)args[2]!), out var light) ? light : new Vec4f();
        }
    }

    // A north wall's panel claims its north face, so a hosted block there never takes the light past it.
    [Fact]
    public void HostedLightTakesEachChannelsBrightestOpenSideAndNotTheClaimedOne()
    {
        var accessor = DispatchProxy.Create<IBlockAccessor, LightAccessor>();
        ((LightAccessor)(object)accessor).Light = new()
        {
            [(5, 60, 4)] = new Vec4f(1, 1, 1, 1),
            [(5, 60, 6)] = new Vec4f(0.5f, 0.2f, 0.1f, 0.3f),
            [(5, 61, 5)] = new Vec4f(0.1f, 0.4f, 0.1f, 0.2f),
        };

        Vec4f light = SidingModSystem.OpenSideLight(accessor, "wall", "north", 5, 60, 5, new Vec4f(0, 0, 0.2f, 0));

        Assert.Equal((0.5f, 0.4f, 0.2f, 0.3f), (light.R, light.G, light.B, light.A));
    }

    // Every vanilla block renderer. A game update that adds, renames or reshapes one changes this set.
    private static readonly string[] Swept =
    {
        "AnvilPartRenderer", "AnvilWorkItemRenderer", "BlockEntitySignPostRenderer", "BlockEntitySignRenderer", "BloomeryContentsRenderer",
        "ChestLabelRenderer", "ClayFormRenderer", "FirepitContentsRenderer", "ForgeContentsRenderer", "FruitpressContentsRenderer",
        "GroundStorageRenderer", "HelveHammerRenderer", "IngotMoldRenderer", "KnappingRenderer", "PotInFirepitRenderer",
        "QuernTopRenderer", "ResonatorRenderer", "ToolMoldRenderer",
    };

    // Each one's OnRenderFrame, and the outline the anvil, knapping and clay form build in RenderRecipeOutLine.
    private static readonly string[] SweptMethods = Swept.Select(name => $"{name}.OnRenderFrame")
        .Concat(new[] { "AnvilWorkItemRenderer", "ClayFormRenderer", "KnappingRenderer" }.Select(name => $"{name}.RenderRecipeOutLine")).ToArray();

    public static IEnumerable<object[]> SweptMethodData => SweptMethods.Select(method => new object[] { method });

    private static IEnumerable<Type> VanillaTypes() =>
        new[] { typeof(IngotMoldRenderer).Assembly, typeof(EntityShapeRenderer).Assembly }.SelectMany(EveryOverridePatches.SafeGetTypes);

    [Fact]
    public void TheSweepTakesEveryVanillaBlockRendererAndNothingElse()
    {
        var swept = VanillaTypes().Where(t => SidingModSystem.BlockRendererMethods(t).Any()).Select(t => t.Name).Order();

        Assert.Equal(Swept.Order(), swept);
    }

    [Fact]
    public void TheSweepPatchesEachMethodThatStartsAMatrixAtTheRenderersPosition()
    {
        var patched = VanillaTypes().SelectMany(SidingModSystem.BlockRendererMethods).Select(m => $"{m.DeclaringType!.Name}.{m.Name}").Order();

        Assert.Equal(SweptMethods.Order(), patched);
    }

    [Theory]
    [MemberData(nameof(SweptMethodData))]
    public void EveryIdentityAndCameraSetIsFollowedByTheShift(string name)
    {
        var (typeName, methodName) = (name.Split('.')[0], name.Split('.')[1]);
        var original = SidingModSystem.BlockRendererMethods(VanillaTypes().Single(t => t.Name == typeName)).Single(m => m.Name == methodName);
        var patched = SidingModSystem.RendererMatrixTranspiler(PatchProcessor.GetOriginalInstructions(original), original).ToList();

        var identity = AccessTools.Method(typeof(Matrixf), nameof(Matrixf.Identity));
        var set = AccessTools.Method(typeof(Matrixf), nameof(Matrixf.Set), new[] { typeof(float[]) });
        var cameraMatrix = AccessTools.PropertyGetter(typeof(IRenderAPI), nameof(IRenderAPI.CameraMatrixOriginf));
        var shifts = new[] { nameof(SidingModSystem.ShiftMatrix), nameof(SidingModSystem.ShiftEntityMatrix) }
            .Select(m => AccessTools.Method(typeof(SidingModSystem), m)).ToList();
        // A BlockPos field goes to ShiftMatrix, a block entity field to ShiftEntityMatrix; the other would take the wrong argument type.
        var expected = SidingModSystem.RendererPosField(original.DeclaringType!)!.FieldType == typeof(BlockPos)
            ? nameof(SidingModSystem.ShiftMatrix) : nameof(SidingModSystem.ShiftEntityMatrix);
        var anchorAt = patched.Select((i, n) => (i, n))
            .Where(p => p.i.Calls(identity) || p.i.Calls(set) && patched[p.n - 1].Calls(cameraMatrix)).Select(p => (p.n + 3, expected)).ToList();
        var shiftAt = patched.Select((i, n) => (i, n)).Where(p => shifts.Any(p.i.Calls)).Select(p => (p.n, ((MethodInfo)p.i.operand).Name)).ToList();

        Assert.NotEmpty(anchorAt);
        Assert.Equal(anchorAt, shiftAt);

        // Applying it for real makes the runtime verify the rewritten IL, which the list above can't.
        var harmony = new Harmony($"vssiding.tests.{name}");
        try { harmony.Patch(original, transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(SidingModSystem.RendererMatrixTranspiler))); }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    // Every light read a swept renderer makes goes through the hosted answer, and none is left reading its own cell's alone.
    [Fact]
    public void EverySweptRendererTakesItsLightFromTheOpenSide()
    {
        var vanilla = new[]
        {
            AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightRGBs), new[] { typeof(int), typeof(int), typeof(int) }),
            AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightRGBs), new[] { typeof(BlockPos) }),
            AccessTools.Method(typeof(IRenderAPI), nameof(IRenderAPI.PreparedStandardShader)),
        };
        var hosted = new[] { nameof(SidingModSystem.HostedLightRGBs), nameof(SidingModSystem.HostedLightRGBsAt), nameof(SidingModSystem.HostedStandardShader) }
            .Select(m => AccessTools.Method(typeof(SidingModSystem), m)).ToList();

        var lit = new Dictionary<string, string>();
        foreach (var type in VanillaTypes().Where(t => Swept.Contains(t.Name)))
        {
            var patched = SidingModSystem.BlockRendererMethods(type).ToList();
            foreach (var method in AccessTools.GetDeclaredMethods(type).Where(m => m.GetMethodBody() != null))
            {
                var code = PatchProcessor.GetOriginalInstructions(method);
                if (patched.Contains(method)) code = SidingModSystem.RendererMatrixTranspiler(code, method).ToList();
                if (code.Any(i => vanilla.Any(i.Calls))) lit[$"{type.Name}.{method.Name}"] = "own cell";
                else if (code.Any(i => hosted.Any(i.Calls))) lit[$"{type.Name}.{method.Name}"] = "open side";
            }
        }

        Assert.Equal(Swept.ToDictionary(name => $"{name}.OnRenderFrame", _ => "open side"), lit);
    }

    [Theory]
    [InlineData(typeof(Block))]
    [InlineData(typeof(BlockOilLamp))]
    public void ParticleTickSpawnsThroughTheShift(Type particleBlock)
    {
        var original = AccessTools.Method(particleBlock, nameof(Block.OnAsyncClientParticleTick));
        var patched = SidingModSystem.ParticleSpawnTranspiler(PatchProcessor.GetOriginalInstructions(original)).ToList();

        var spawn = AccessTools.Method(typeof(IAsyncParticleManager), nameof(IAsyncParticleManager.Spawn));
        var spawnShifted = AccessTools.Method(typeof(SidingModSystem), nameof(SidingModSystem.SpawnShifted));
        Assert.DoesNotContain(patched, i => i.Calls(spawn));
        Assert.Single(patched, i => i.Calls(spawnShifted));
    }

    [Fact]
    public void DecalTesselationRunsThroughTheShift()
    {
        var original = AccessTools.Method(typeof(SystemRenderDecals), "UpdateDecal");
        var patched = SidingModSystem.DecalTesselationTranspiler(PatchProcessor.GetOriginalInstructions(original)).ToList();

        var onDecalTesselation = AccessTools.Method(typeof(Block), nameof(Block.OnDecalTesselation));
        var shifted = AccessTools.Method(typeof(SidingModSystem), nameof(SidingModSystem.DecalTesselationShifted));
        Assert.DoesNotContain(patched, i => i.Calls(onDecalTesselation));
        Assert.Single(patched, i => i.Calls(shifted));
    }
}
