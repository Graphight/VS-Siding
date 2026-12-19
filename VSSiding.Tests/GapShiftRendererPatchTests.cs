using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using Xunit;

namespace VSSiding.Tests;

// The renderers that draw a hosted block outside chunk tesselation. A game update that renames a
// field or drops the anchor call fails here rather than silently leaving the draw unshifted.
[Collection("SidingModSystem statics")]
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

    // One proxy type answers every interface the light paths reach, each instance from its own lambda.
    private class Fake : DispatchProxy
    {
        private System.Func<string, object?[], object?> answer = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => answer(targetMethod!.Name, args ?? Array.Empty<object?>());

        internal static T Of<T>(System.Func<string, object?[], object?> answer)
        {
            T proxy = DispatchProxy.Create<T, Fake>();
            ((Fake)(object)proxy!).answer = answer;
            return proxy;
        }
    }

    // A sealed west-panel guest: its own cell stores dark light, the cell behind its panel the brightest, the open side between.
    // Both light paths the sweep hands a renderer take the open side's, and PreparedStandardShader's seed is overwritten with it.
    [Fact]
    public void ARendererInASealedGuestsCellIsLitFromTheOpenSide()
    {
        var cell = new BlockPos(10, 60, 10, 0);
        var host = new Block { BlockId = 4092 };
        var wall = new SidingWallBlock
        {
            Code = new AssetLocation("vssiding", "wall-west"),
            Attributes = new JsonObject(JToken.Parse("""{ "Framings": { "oak": {} }, "Infills": { "daub": {} } }""")),
        };
        wall.VariantStrict["layout"] = "wall";
        wall.VariantStrict["side"] = "west";
        var guests = new Dictionary<int, GuestWalls.GuestRecord>
        {
            [MapUtil.Index3d(10, 60 % 32, 10, 32, 32)] = GuestWalls.Encode(new SidingWallEntity { Block = wall, Pos = cell, Framing = "oak", Infill = "daub" }),
        };
        var lights = new Dictionary<(int, int, int), (float, float, float, float)>
        {
            [(10, 60, 10)] = (0.25f, 0.25f, 0.25f, 0.25f),
            [(9, 60, 10)] = (1, 1, 1, 1),
            [(11, 60, 10)] = (0.5f, 0.75f, 0.5f, 0.5f),
        };
        Vec4f LightAt(int x, int y, int z) => lights.TryGetValue((x, y, z), out var l) ? new Vec4f(l.Item1, l.Item2, l.Item3, l.Item4) : new Vec4f(0, 0, 0, 0);
        static (float, float, float, float) Rgba(Vec4f v) => (v.R, v.G, v.B, v.A);

        var chunk = Fake.Of<IWorldChunk>((name, _) => name == "get_LiveModData" ? new Dictionary<string, object> { ["vssiding:guests"] = guests } : throw new NotSupportedException(name));
        var accessor = Fake.Of<IBlockAccessor>((name, args) => name switch
        {
            nameof(IBlockAccessor.GetBlockRaw) => (int)args[0]! == 10 && (int)args[1]! == 60 && (int)args[2]! == 10 ? host : new Block(),
            nameof(IBlockAccessor.GetLightRGBs) => args[0] is BlockPos p ? LightAt(p.X, p.InternalY, p.Z) : LightAt((int)args[0]!, (int)args[1]!, (int)args[2]!),
            nameof(IBlockAccessor.GetChunkAtBlockPos) => chunk,
            _ => throw new NotSupportedException(name),
        });
        var world = Fake.Of<IClientWorldAccessor>((name, _) => name switch
        {
            "get_BlockAccessor" => accessor,
            nameof(IWorldAccessor.GetBlock) => wall,
            "get_Side" => EnumAppSide.Server,
            _ => throw new NotSupportedException(name),
        });
        var api = Fake.Of<ICoreClientAPI>((name, _) => name switch { "get_World" => world, "get_Side" => EnumAppSide.Client, _ => throw new NotSupportedException(name) });
        Vec4f? shaderLight = null;
        var shader = Fake.Of<IStandardShaderProgram>((name, args) => name switch
        {
            "set_RgbaLightIn" => shaderLight = (Vec4f)args[0]!,
            _ => throw new NotSupportedException(name),
        });
        // Vanilla's RenderAPIGame seeds RgbaLightIn from the cell's own light, times colorMul.
        var render = Fake.Of<IRenderAPI>((name, args) => name == nameof(IRenderAPI.PreparedStandardShader)
            ? (shaderLight = LightAt((int)args[0]!, (int)args[1]!, (int)args[2]!).Mul((Vec4f)args[3]!)) is var _ ? shader : null
            : throw new NotSupportedException(name));
        SidingModSystem.ApiRef(host) = api;

        (bool[]? hostable, ICoreClientAPI? capi) = (SidingModSystem.Hostable, SidingModSystem.capi);
        var marked = new bool[host.BlockId + 1];
        marked[host.BlockId] = true;
        (SidingModSystem.Hostable, SidingModSystem.capi) = (marked, api);
        try
        {
            Vec4f open = SidingModSystem.HostedLightRGBsAt(accessor, cell);
            SidingModSystem.HostedStandardShader(render, 10, 60, 10, new Vec4f(0.5f, 0.5f, 0.5f, 1));

            Assert.Equal((Open: (0.5f, 0.75f, 0.5f, 0.5f), Shader: (0.25f, 0.375f, 0.25f, 0.5f)), (Open: Rgba(open), Shader: Rgba(shaderLight!)));
        }
        finally
        {
            (SidingModSystem.Hostable, SidingModSystem.capi) = (hostable, capi);
        }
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
