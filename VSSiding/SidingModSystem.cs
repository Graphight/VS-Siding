using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Client.Tesselation;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Vintagestory.GameContent.Mechanics;

namespace VSSiding;

public class SidingModSystem : ModSystem
{
    // Static so the Harmony patches, which have no way back to this instance, can reach it.
    internal static ICoreClientAPI? capi;

    // Dispose's own copy: singleplayer disposes the server's instance too, on the server thread, and
    // the static above would hand it the client's api - freeing GL textures off the GL thread, which
    // segfaults the game on exit.
    private ICoreClientAPI? clientApi;

    // Tesselation runs off the main thread, so the shared ObjectCache dictionary is unsafe for these.
    // Mod assemblies are never unloaded, so this outlives a world: a mesh left in it carries the old world's atlas positions.
    internal static readonly ConcurrentDictionary<string, object> Cache = new();

    // A mesh entry measured about 23 KB, and a world built with every combination the mod makes held 1277 entries (#181).
    internal const int MaxEntries = 10_000;

    // Count takes every lock, so it is read only on a miss. The picker's icons stay: their GL textures are freed on the main thread only.
    internal static T Cached<T>(string key, System.Func<T> create) => (T)Cache.GetOrAdd(key, _ =>
    {
        if (Cache.Count >= MaxEntries)
            foreach (var entry in Cache)
                if (entry.Value is not SkillItem[]) Cache.TryRemove(entry.Key, out object? _);
        return create()!;
    });

    internal static int ForgetCache()
    {
        int count = Cache.Count;
        foreach (var value in Cache.Values)
            if (value is SkillItem[] items) foreach (var item in items) item.Dispose();
        Cache.Clear();
        return count;
    }

    internal static long MeshBytes() => Cache.Values
        .SelectMany(value => value switch { MeshData[] meshes => meshes, MeshData mesh => new[] { mesh }, _ => Array.Empty<MeshData>() })
        .Sum(mesh => (long)mesh.SizeInBytes());

    public override void StartClientSide(ICoreClientAPI api)
    {
        base.StartClientSide(api);
        // The last world's tesselation thread can still add a mesh after Dispose clears the cache: vanilla disposes mods before it stops tesselating.
        Cache.Clear();
        capi = api;
        clientApi = api;
        GuestWalls.StartClientSide(api);

        // Here, not in Start: renderers draw only on the client, and a source-code mod compiles a separate assembly for each
        // side, so in singleplayer the server's Start never sees the client's copy of its renderers. Dispose unpatches between sessions.
        var harmony = new Harmony("vssiding");
        // Every block renderer, vanilla or another mod's, builds its model matrix as ModelMat.Identity().Translate(pos - camera, ...)
        // with pos a whole-block BlockPos, so the fraction goes into the matrix instead, and its own cell's light takes the open side's (0109).
        foreach (var type in AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).SelectMany(EveryOverridePatches.SafeGetTypes))
        {
            try
            {
                foreach (var method in BlockRendererMethods(type))
                    harmony.Patch(method, transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(RendererMatrixTranspiler)));
            }
            catch (Exception e)
            {
                api.Logger.Error("vssiding: {0} shift patch skipped, it will draw unshifted, inside a hosted block's panel: {1}", type.FullName, e);
            }
        }
    }

    public override void Start(ICoreAPI api)
    {
        base.Start(api);

        api.RegisterBlockClass("SidingWallBlock", typeof(SidingWallBlock));
        api.RegisterBlockEntityClass("SidingWallEntity", typeof(SidingWallEntity));
        api.RegisterBlockClass("SidingFloorBlock", typeof(SidingFloorBlock));
        api.RegisterBlockEntityClass("SidingFloorEntity", typeof(SidingFloorEntity));
        api.RegisterCollectibleBehaviorClass("vssiding.PlaceWallFrame", typeof(PlaceWallFrame));
        api.RegisterCollectibleBehaviorClass("vssiding.TileFill", typeof(TileFill));
        GuestWalls.Start(api);
        SidingModePicker.Start(api);

        // Singleplayer runs client+server in one process, so patch once.
        if (Harmony.HasAnyPatches("vssiding")) return;
        var harmony = new Harmony("vssiding");
        try
        {
            harmony.Patch(AccessTools.Method(typeof(RoomRegistry), "FindRoomForPosition"),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(RoomSkylightTranspiler)));
        }
        catch (Exception e)
        {
            // RoomSkylightPatchTests catches a changed method at build time; players keep the mod, minus the fix.
            api.Logger.Error("vssiding: room skylight patch skipped, sealed walls will count as sky: {0}", e);
        }

        // One fix in two halves - the postfix picks the light, the prefix makes faces use it - so they stand or fall together.
        try
        {
            harmony.Patch(AccessTools.Method(typeof(ChunkTesselator), "BuildExtendedChunkData"),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(SealedCellLightPostfix)));
            harmony.Patch(AccessTools.Method(typeof(TCTCache), "CalcBlockFaceLight"),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(SealedCellFaceLightPrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: sealed cell light patch skipped, sealed rooms will glow at the wall base: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.GetDistanceToRainFall)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(RainFallFromOpenSidePrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: rain fall distance patch skipped, wind will sound outdoors inside a wall's dead space: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(ChunkTesselator), "TesselateBlock",
                    new[] { typeof(Block), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(GapShiftTranspiler)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: off-panel shift patch skipped, hosted furniture will render into its guest wall's panel: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(ChunkTesselator), "TesselateBlock",
                    new[] { typeof(Block), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(GuestPanelPostfix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: guest panel render patch skipped, a hosted block's wall will show no panel beside it: {0}", e);
        }

        try
        {
            GapShiftCollisionPatches.PatchAll(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: guest box patches skipped entirely, hosted furniture will not collide or select where it renders, and its guest wall's panel will not collide or select at all: {0}", e);
        }

        if (SidingFloorBlock.DecorSelectionBoxConstructor == null || SidingFloorBlock.PosAdjustField == null)
            api.Logger.Warning("vssiding: vanilla's DecorSelectionBox has moved, a lantern hung under a thin floor selects only from below");

        try
        {
            GuestTooltipPatches.PatchAll(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: guest tooltip patches skipped entirely, looking at hosted furniture will not mention its guest wall: {0}", e);
        }

        try
        {
            GuestSealingPatches.PatchAll(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: guest sealing patches skipped entirely, a hosted block's wall will stop sealing its room and damming water: {0}", e);
        }

        try
        {
            EveryOverridePatches.PatchEveryOverride(harmony, api, nameof(Block.CanPlaceBlock),
                new[] { typeof(IWorldAccessor), typeof(IPlayer), typeof(BlockSelection), typeof(string).MakeByRefType() },
                null, new HarmonyMethod(typeof(SidingModSystem), nameof(DeckedCellPostfix)), null);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: decked cell patch skipped, furniture placed into a decked wall's cell will knock its deck off: {0}", e);
        }

        try
        {
            GuestLightPatches.PatchAll(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: guest light patches skipped entirely, a hosted block's wall will stop absorbing light and casting side AO: {0}", e);
        }

        try
        {
            PanelInteractionPatches.PatchAll(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: panel interaction patches skipped entirely, clicking or mining a hosted block's panel will reach the furniture behind it: {0}", e);
        }

        // Renderers that draw a hosted block from a position of their own, outside chunk
        // tesselation, so GapShiftAt's shift has to be reapplied to each one by hand.
        try
        {
            harmony.Patch(AccessTools.Method(typeof(AnimatableRenderer), nameof(AnimatableRenderer.OnRenderFrame)),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(AnimatableRendererTranspiler)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: animated block shift patch skipped, a hosted chest will sink into its guest wall's panel while its lid moves: {0}", e);
        }

        // BlockOilLamp sets its own basePos instead of calling base, so its flame needs its own patch.
        // Oil Lamps Anywhere's ceiling lamp overrides it again without calling base.
        var particleBlocks = new[] { typeof(Block), typeof(BlockOilLamp), AccessTools.TypeByName("OilLampCeilingFix.BlockCeilingLamp") };
        foreach (var particleBlock in particleBlocks.Where(t => t != null))
        {
            try
            {
                harmony.Patch(AccessTools.Method(particleBlock, nameof(Block.OnAsyncClientParticleTick)),
                    transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(ParticleSpawnTranspiler)));
            }
            catch (Exception e)
            {
                api.Logger.Error("vssiding: {0} particle shift patch skipped, a hosted or hung flame will burn unshifted: {1}", particleBlock.Name, e);
            }
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(SystemRenderDecals), "UpdateDecal"),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(DecalTesselationTranspiler)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: mining crack decal shift patch skipped, the crack overlay will show unshifted on a hosted block: {0}", e);
        }

        // ExchangeBlock (firepit lit/unlit, torch burnout) never calls BreakAllDecorFast, so those
        // keep their guest with no code here (decision 0035).
        try
        {
            harmony.Patch(AccessTools.Method(typeof(WorldChunk), nameof(WorldChunk.BreakAllDecorFast)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(HostChangePrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: host change patch skipped, breaking hosted furniture will not restore or drop its guest wall: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(ServerMain), nameof(ServerMain.TriggerNeighbourBlocksUpdate), new[] { typeof(BlockPos) }),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(NeighbourUpdatePrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: neighbour update patch skipped, breaking hosted furniture will leave its cell empty for a tick and drop what hangs on the wall's far side: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(ClientMain), nameof(ClientMain.TriggerNeighbourBlocksUpdate), new[] { typeof(BlockPos) }),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(ClientNeighbourUpdatePrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: client neighbour update patch skipped, breaking hosted furniture will flash the wall away until the server restores it: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BEBehaviorBurning), nameof(BEBehaviorBurning.KillFire)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(BurnLayerPrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: fire patch skipped, a fire burning out against a wall will delete the whole wall instead of one layer: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(EntityBehaviorControlledPhysics), nameof(EntityBehaviorControlledPhysics.FindSteppableCollisionboxSmooth)),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(PlayerStepTranspiler)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: player step patch skipped, players cannot walk up a step built into a wall: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(CollectibleBehaviorGroundStorable), nameof(CollectibleBehaviorGroundStorable.Interact)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(GroundStorageIntoWallPrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: ground storage patch skipped, pots and other ground-stored items can't be set down in a wall's cell: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(SystemMouseInWorldInteractions), "OnBlockBuild"),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(BlockBuildTranspiler)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: block build patch skipped, a block clicked onto a wall's outer face or top will land in the wall's own cell instead: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockBed), nameof(BlockBed.TryPlaceBlock)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(BedFootprintPrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: bed footprint patch skipped, a bed may take a wall's cell in any footprint and sit misaligned with its panels: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockBehaviorOmniAttachable), nameof(BlockBehaviorOmniAttachable.TryPlaceBlock)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(OmniAttachableIntoWallPrefix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: omni attachable patch skipped, a lantern can't be placed into a wall's cell: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockBehaviorTrapDoor), nameof(BlockBehaviorTrapDoor.TryPlaceBlock)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(TrapdoorIntoWallPrefix)));
            harmony.Patch(AccessTools.Method(typeof(BEBehaviorTrapDoor), "getTfMatrix"),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(TrapdoorOpenPartPostfix)));
            harmony.Patch(AccessTools.Method(typeof(BlockBehaviorLadder), nameof(BlockBehaviorLadder.TryPlaceBlock)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(LadderIntoHatchPrefix)));
            harmony.Patch(AccessTools.Method(typeof(Block), nameof(Block.IsClimbable)),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(HatchClimbablePostfix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: trapdoor patches skipped, a trapdoor can't be placed into a wall's cell: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStart)),
                prefix: new HarmonyMethod(typeof(SidingModSystem), nameof(WallTopPrefix)),
                finalizer: new HarmonyMethod(typeof(SidingModSystem), nameof(WallTopFinalizer)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: wall top click patch skipped, a roof clicked onto a wall's top takes the wall's cell instead of the one above: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockBehaviorRightClickPickup), nameof(BlockBehaviorRightClickPickup.OnBlockInteractStart)),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(PickedUpHostPostfix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: pickup restore patch skipped, a wall will blink out when a lantern or oil lamp is picked off it: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockShapeMaterialFromAttributes), nameof(BlockShapeMaterialFromAttributes.DoPlaceBlock)),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(PlacedAnglePostfix)));
            harmony.Patch(AccessTools.Method(typeof(BEBehaviorShapeMaterialFromAttributes), nameof(BEBehaviorShapeMaterialFromAttributes.FromTreeAttributes)),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(LoadedAnglePostfix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: shape angle patch skipped, scroll racks hosted in a north-facing wall may not share slots: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.PropertyGetter(typeof(BlockEntityBed), nameof(BlockEntityBed.Position)),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(BedSeatPostfix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: bed seat patch skipped, a sleeper in a hosted bed lies 4/16 off the drawn bed: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockEntityBed), nameof(BlockEntityBed.DidUnmount)),
                transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(BedExitTranspiler)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: bed exit patch skipped, getting out of a bed beside a wall may put the sleeper on the wall's far side: {0}", e);
        }

        try
        {
            harmony.Patch(AccessTools.Method(typeof(BlockBehaviorMultiblock), nameof(BlockBehaviorMultiblock.CanPlaceBlock)),
                postfix: new HarmonyMethod(typeof(SidingModSystem), nameof(MultiblockFootprintPostfix)));
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: trunk footprint patch skipped, a trunk may straddle a corner, opposite wall faces, or a wall and an open cell, and sit misaligned with its panels: {0}", e);
        }

        try
        {
            PatchRunCellChecks(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: More Inventorys patch skipped, its racks, clothing rack, double crate and large cabinet will not go into a wall run: {0}", e);
        }

        try
        {
            PatchButcherTable(harmony, api);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: Butchering patch skipped, finishing a carcass on a butcher table under a wall will peel a layer off the wall: {0}", e);
        }

        try
        {
            SidingModePicker.PatchDialog(harmony);
        }
        catch (Exception e)
        {
            api.Logger.Error("vssiding: mode picker patch skipped, a saw in the off hand opens no siding mode picker: {0}", e);
        }
    }

    private static readonly AccessTools.FieldRef<AnimatableRenderer, Vec3d> AnimatablePos =
        AccessTools.FieldRefAccess<AnimatableRenderer, Vec3d>("pos");
    private static readonly AccessTools.FieldRef<AnimatableRenderer, ICoreClientAPI> AnimatableCapi =
        AccessTools.FieldRefAccess<AnimatableRenderer, ICoreClientAPI>("capi");

    // Read per frame, right after OnRenderFrame resets ModelMat: a chest builds its renderer once,
    // possibly before its guest record reaches the client, so a shift fixed at construction would
    // stay zero. Translations commute, so shifting first moves everything it then draws at pos.
    internal static float[] ShiftAnimatable(float[] modelMat, AnimatableRenderer renderer)
    {
        var accessor = AnimatableCapi(renderer).World.BlockAccessor;
        var blockPos = AnimatablePos(renderer).AsBlockPos;
        var (dx, dz) = GapShiftAt(blockPos, accessor.GetBlock(blockPos));
        return dx == 0 && dz == 0 ? modelMat : Mat4f.Translate(modelMat, modelMat, (float)dx, 0, (float)dz);
    }

    // The renderer lights the whole mesh from its own cell's stored light, which in playtest read dark in a sealed guest's
    // cell while the cells on its open side were lit, so an opened hatch drew black. It also takes the open side's light.
    internal static Vec4f HostedLightRGBs(IBlockAccessor accessor, int x, int y, int z) => OpenSideLightAt(accessor, x, y, z, accessor.GetLightRGBs(x, y, z));

    internal static Vec4f HostedLightRGBsAt(IBlockAccessor accessor, BlockPos pos) => OpenSideLightAt(accessor, pos.X, pos.InternalY, pos.Z, accessor.GetLightRGBs(pos));

    // Swept renderers ask this every frame, so the id check comes first and an unhosted cell allocates nothing.
    private static Vec4f OpenSideLightAt(IBlockAccessor accessor, int x, int y, int z, Vec4f light)
    {
        Block block = accessor.GetBlockRaw(x, y, z);
        if (!IsHostableId(block.BlockId)) return light;
        var pos = new BlockPos(x, y, z);
        if (ApiRef(block) is not { } api
            || GuestWalls.GuestAt(api, pos) is not { Block: SidingWallBlock wall } guest || GuestWalls.Absorption(guest) <= 0) return light;
        return OpenSideLight(accessor, wall.Variant["layout"], wall.Variant["side"], x, y, z, light);
    }

    // PreparedStandardShader seeds RgbaLightIn from the cell's own light, the only light some renderers set (the signpost,
    // the pot in a firepit), so a hosted cell's is overwritten from the open side, times colorMul as vanilla does.
    internal static IStandardShaderProgram HostedStandardShader(IRenderAPI render, int x, int y, int z, Vec4f? colorMul)
    {
        var shader = render.PreparedStandardShader(x, y, z, colorMul);
        if (capi?.World.BlockAccessor is not { } accessor || !IsHostableId(accessor.GetBlockRaw(x, y, z).BlockId)) return shader;
        Vec4f light = HostedLightRGBs(accessor, x, y, z);
        shader.RgbaLightIn = colorMul == null ? light : light.Mul(colorMul);
        return shader;
    }

    // Each channel's brightest value over light and the cells on faces the panel leaves open, never past the panel.
    internal static Vec4f OpenSideLight(IBlockAccessor accessor, string layout, string side, int x, int y, int z, Vec4f light)
    {
        foreach (BlockFacing facing in BlockFacing.ALLFACES)
        {
            if (SidingWallBlock.ClaimsFace(layout, side, facing.Code)) continue;
            Vec4f beside = accessor.GetLightRGBs(x + facing.Normali.X, y + facing.Normali.Y, z + facing.Normali.Z);
            light = new Vec4f(Math.Max(light.R, beside.R), Math.Max(light.G, beside.G), Math.Max(light.B, beside.B), Math.Max(light.A, beside.A));
        }
        return light;
    }

    internal static IEnumerable<CodeInstruction> AnimatableRendererTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var identity = AccessTools.Method(typeof(Mat4f), nameof(Mat4f.Identity), new[] { typeof(float[]) });
        var shift = AccessTools.Method(typeof(SidingModSystem), nameof(ShiftAnimatable));
        var lightRgbs = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightRGBs), new[] { typeof(int), typeof(int), typeof(int) });
        var hostedLight = AccessTools.Method(typeof(SidingModSystem), nameof(HostedLightRGBs));

        int inserted = 0, lit = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(lightRgbs))
            {
                lit++;
                instruction.opcode = OpCodes.Call;
                instruction.operand = hostedLight;
            }
            yield return instruction;
            if (!instruction.Calls(identity)) continue;
            inserted++;
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Call, shift);
        }

        if (inserted != 1 || lit != 1)
            throw new InvalidOperationException($"Expected one Mat4f.Identity and one GetLightRGBs call in AnimatableRenderer.OnRenderFrame, found {inserted} and {lit}.");
    }

    // The position a block renderer draws at: its one BlockPos field, inherited ones counted, or with none its one block entity's Pos.
    internal static FieldInfo? RendererPosField(Type type)
    {
        var fields = new List<FieldInfo>();
        for (var t = type; t != null; t = t.BaseType)
            fields.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        var positions = fields.Where(f => f.FieldType == typeof(BlockPos)).ToList();
        var entities = fields.Where(f => typeof(BlockEntity).IsAssignableFrom(f.FieldType)).ToList();
        return positions.Count == 1 ? positions[0] : positions.Count == 0 && entities.Count == 1 ? entities[0] : null;
    }

    // A block renderer is one with one position to draw at whose own OnRenderFrame resets a model matrix. The shift goes into
    // every method it declares that starts a matrix at that position, OnRenderFrame and any it calls, such as RenderRecipeOutLine.
    internal static IEnumerable<MethodInfo> BlockRendererMethods(Type type)
    {
        if (type.IsInterface || !typeof(IRenderer).IsAssignableFrom(type) || RendererPosField(type) == null
            || AccessTools.DeclaredMethod(type, nameof(IRenderer.OnRenderFrame), new[] { typeof(float), typeof(EnumRenderStage) }) is not { IsAbstract: false } frame
            || !PatchProcessor.GetOriginalInstructions(frame).Any(i => i.Calls(MatrixIdentity)))
            return Enumerable.Empty<MethodInfo>();
        return AccessTools.GetDeclaredMethods(type).Where(m => !m.IsStatic && m.GetMethodBody() != null)
            .Where(m => PatchProcessor.GetOriginalInstructions(m) is var code && code.Where((i, n) => IsShiftAnchor(i, n > 0 ? code[n - 1] : null)).Any())
            .ToList();
    }

    private static readonly MethodInfo MatrixIdentity = AccessTools.Method(typeof(Matrixf), nameof(Matrixf.Identity));
    private static readonly MethodInfo MatrixSet = AccessTools.Method(typeof(Matrixf), nameof(Matrixf.Set), new[] { typeof(float[]) });
    private static readonly MethodInfo CameraMatrixOriginf = AccessTools.PropertyGetter(typeof(IRenderAPI), nameof(IRenderAPI.CameraMatrixOriginf));

    // Only a Set from CameraMatrixOriginf starts a matrix from the renderer's position (the anvil's, knapping's and clay form's
    // outlines); the helve hammer's shadow Set multiplies in its already shifted model matrix, and would shift twice.
    internal static bool IsShiftAnchor(CodeInstruction instruction, CodeInstruction? previous) =>
        instruction.Calls(MatrixIdentity) || instruction.Calls(MatrixSet) && previous != null && previous.Calls(CameraMatrixOriginf);

    // Each light a block renderer reads for its cell, swapped for the hosted answer.
    private static readonly (MethodInfo Vanilla, MethodInfo Hosted)[] LightSwaps =
    {
        (AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightRGBs), new[] { typeof(int), typeof(int), typeof(int) }),
            AccessTools.Method(typeof(SidingModSystem), nameof(HostedLightRGBs))),
        (AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightRGBs), new[] { typeof(BlockPos) }),
            AccessTools.Method(typeof(SidingModSystem), nameof(HostedLightRGBsAt))),
        (AccessTools.Method(typeof(IRenderAPI), nameof(IRenderAPI.PreparedStandardShader)),
            AccessTools.Method(typeof(SidingModSystem), nameof(HostedStandardShader))),
    };

    // Inserted after every Matrixf.Identity() and Set(CameraMatrixOriginf) in a block renderer's methods.
    // Translations commute, so shifting first moves everything the renderer then draws at pos.
    internal static Matrixf ShiftMatrix(Matrixf matrix, BlockPos? pos)
    {
        if (pos == null || capi is not { } api) return matrix;
        var (dx, dz) = GapShiftAt(pos, api.World.BlockAccessor.GetBlock(pos));
        return dx == 0 && dz == 0 ? matrix : matrix.Translate(dx, 0, dz);
    }

    internal static Matrixf ShiftEntityMatrix(Matrixf matrix, BlockEntity? entity) => ShiftMatrix(matrix, entity?.Pos);

    internal static IEnumerable<CodeInstruction> RendererMatrixTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var posField = RendererPosField(original.DeclaringType!)!;
        var shift = posField.FieldType == typeof(BlockPos)
            ? AccessTools.Method(typeof(SidingModSystem), nameof(ShiftMatrix))
            : AccessTools.Method(typeof(SidingModSystem), nameof(ShiftEntityMatrix));

        int inserted = 0;
        CodeInstruction? previous = null;
        foreach (var instruction in instructions)
        {
            foreach (var (vanilla, hosted) in LightSwaps)
            {
                if (!instruction.Calls(vanilla)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = hosted;
            }
            yield return instruction;
            bool anchor = IsShiftAnchor(instruction, previous);
            previous = instruction;
            if (!anchor) continue;
            inserted++;
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldfld, posField);
            yield return new CodeInstruction(OpCodes.Call, shift);
        }

        if (inserted == 0)
            throw new InvalidOperationException($"{original.DeclaringType!.Name}.{original.Name} no longer calls Matrixf.Identity() or Set(CameraMatrixOriginf).");
    }

    // Block.OnAsyncClientParticleTick rewrites basePos from pos on every tick right before
    // spawning, so nudging it here holds for that one spawn and never accumulates.
    internal static int SpawnShifted(IAsyncParticleManager manager, IParticlePropertiesProvider particles, Block block, BlockPos pos)
    {
        if (particles is AdvancedParticleProperties advanced)
        {
            var (dx, dz) = GapShiftAt(pos, block);
            advanced.basePos.X += dx;
            advanced.basePos.Y += HangShiftAt(pos, block);
            advanced.basePos.Z += dz;
        }
        return manager.Spawn(particles);
    }

    internal static IEnumerable<CodeInstruction> ParticleSpawnTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var spawn = AccessTools.Method(typeof(IAsyncParticleManager), nameof(IAsyncParticleManager.Spawn));
        var spawnShifted = AccessTools.Method(typeof(SidingModSystem), nameof(SpawnShifted));

        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (!instruction.Calls(spawn))
            {
                yield return instruction;
                continue;
            }
            replaced++;
            yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
            yield return new CodeInstruction(OpCodes.Ldarg_2);
            yield return new CodeInstruction(OpCodes.Call, spawnShifted);
        }

        if (replaced != 1)
            throw new InvalidOperationException($"Expected exactly one IAsyncParticleManager.Spawn call in OnAsyncClientParticleTick, found {replaced}.");
    }

    // UpdateDecal calls this with the mesh still in block-local coordinates, then translates it by
    // decal.pos itself a few lines later. Shifting the mesh here, before that translation, lands the
    // crack overlay on the panel the same way the block itself was shifted at tesselation time.
    internal static void DecalTesselationShifted(Block block, IWorldAccessor world, MeshData decalMesh, BlockPos pos)
    {
        block.OnDecalTesselation(world, decalMesh, pos);
        var (dx, dz) = GapShiftAt(pos, block);
        var dy = HangShiftAt(pos, block);
        if (dx == 0 && dy == 0 && dz == 0) return;
        decalMesh.Translate((float)dx, (float)dy, (float)dz);
    }

    internal static IEnumerable<CodeInstruction> DecalTesselationTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var onDecalTesselation = AccessTools.Method(typeof(Block), nameof(Block.OnDecalTesselation));
        var shifted = AccessTools.Method(typeof(SidingModSystem), nameof(DecalTesselationShifted));

        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (!instruction.Calls(onDecalTesselation))
            {
                yield return instruction;
                continue;
            }
            replaced++;
            yield return new CodeInstruction(OpCodes.Call, shifted).MoveLabelsFrom(instruction);
        }

        if (replaced != 1)
            throw new InvalidOperationException($"Expected exactly one Block.OnDecalTesselation call in SystemRenderDecals.UpdateDecal, found {replaced}.");
    }

    // The search to open sky checks only the block it steps into, never the one it leaves, since
    // nobody stands inside a solid block. A siding wall's dead space is walkable, so from there the
    // first step goes out through the panel and the wind plays at full volume. Start from the cell
    // the dead space opens onto instead (decision 0034).
    internal static void RainFallFromOpenSidePrefix(IBlockAccessor __instance, ref BlockPos pos)
    {
        var found = SidingWallBlock.WallAt(__instance, pos);
        if (found == null) return;
        var (wall, entity) = found.Value;
        int retention = SidingWallBlock.TraitsOf(wall.Attributes, entity.Framing, entity.Infill).Retention;
        if (retention == 0) return;
        var (dx, dz) = SidingWallBlock.OpenSide(wall.Variant["layout"], wall.Variant["side"]);
        pos = pos.AddCopy(dx, 0, dz);
    }

    public override void Dispose()
    {
        new Harmony("vssiding").UnpatchAll("vssiding");
        EveryOverridePatches.Forget();
        if (clientApi != null)
        {
            long bytes = MeshBytes();
            int cached = ForgetCache();
            clientApi.Logger.Notification("[vssiding] mesh cache held {0} entries, {1:0.0} MB of mesh arrays, at close", cached, bytes / 1048576.0);
            capi = null;
        }
        base.Dispose();
    }

    // Swaps RoomRegistry's skylight sample for SidingWallBlock.RoomSunlight so sealed wall cells read dark (decision 0015).
    internal static IEnumerable<CodeInstruction> RoomSkylightTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var getLightLevel = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetLightLevel),
            new[] { typeof(BlockPos), typeof(EnumLightLevelType) });
        var roomSunlight = AccessTools.Method(typeof(SidingWallBlock), nameof(SidingWallBlock.RoomSunlight));

        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(getLightLevel))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, roomSunlight);
            }
            else
            {
                yield return instruction;
            }
        }

        if (replaced != 1)
            throw new InvalidOperationException($"Expected exactly one IBlockAccessor.GetLightLevel call to replace, found {replaced}.");
    }

    // Both halves of the fix run on the tessellation thread, one chunk at a time, so what a
    // chunk's postfix records is what its own face-light calls read back.
    // Per cell, the BlockFacing flags of the faces its panel covers; zero is not sealed.
    [ThreadStatic] private static byte[]? sealedCells;
    [ThreadStatic] private static int[]? sealedCellRgbs;
    // Per sealed cell, the index of the cell its open side looks into.
    [ThreadStatic] private static int[]? sealedSources;

    // A sealed wall's cell stores the sunlight flowing in from outside (decision 0015), and the
    // floor face under it samples that cell. Show the light of the cell the wall's dead space
    // opens onto instead - the room, or the outdoors if the panels face in. A sealed floor's
    // cell stores the room above's light, because vanilla subtracts a cell's absorption only as
    // light leaves it. Faces in its open lower part sample that, so it shows the cell below's
    // (decision 0055).
    internal static void SealedCellLightPostfix(ClientMain ___game, Block[] ___currentChunkBlocksExt, int[] ___currentChunkRgbsExt,
        int chunkX, int chunkY, int chunkZ)
    {
        const int size = 34;
        var mask = sealedCells ??= new byte[___currentChunkBlocksExt.Length];
        Array.Clear(mask);
        var source = sealedSources ??= new int[___currentChunkBlocksExt.Length];
        sealedCellRgbs = ___currentChunkRgbsExt;

        var pos = new BlockPos(chunkY / 1024);
        for (int i = 0; i < ___currentChunkBlocksExt.Length; i++)
        {
            var block = ___currentChunkBlocksExt[i];
            if (block is not (SidingWallBlock or SidingFloorBlock)) continue;

            int x = i % size, z = i / size % size, y = i / (size * size);
            // chunkY carries the dimension above the world's 32768 blocks (vanilla: dim = chunkY / 1024).
            pos.Set(chunkX * 32 + x - 1, chunkY * 32 % 32768 + y - 1, chunkZ * 32 + z - 1);

            if (block is SidingFloorBlock floor)
            {
                // A border cell on the bottom layer has its cell below in the neighbour chunk,
                // which has this cell in its own interior and lights it there.
                if (y == 0 || !floor.IsSealed(___game.BlockAccessor.GetBlockEntity(pos))) continue;

                source[i] = i - size * size;
                mask[i] = (byte)BlockFacing.UP.Flag;
                continue;
            }

            var wall = (SidingWallBlock)block;
            var (dx, dz) = SidingWallBlock.OpenSide(wall.Variant["layout"], wall.Variant["side"]);
            // A border cell whose open side leaves the array opens away from this chunk, so its
            // dead space - and the floor face that shows it - belongs to the neighbour, which
            // has the same cell in its own interior and darkens it there.
            if (x + dx is < 0 or >= size || z + dz is < 0 or >= size) continue;

            int sealedFlags = wall.SealedFlags(___game.BlockAccessor.GetBlockEntity(pos));
            if (sealedFlags == 0) continue;

            source[i] = i + dx + dz * size;
            mask[i] = (byte)sealedFlags;
        }

        // A hosted block's cell darkens like a sealed wall cell (decision 0035). The guests this
        // chunk and its 26 neighbours hold are enumerated rather than looked up per cell across
        // all 39,304 entries, and mapped into the extended array with the loop's own border rules.
        for (int ndy = -1; ndy <= 1; ndy++)
        for (int ndz = -1; ndz <= 1; ndz++)
        for (int ndx = -1; ndx <= 1; ndx++)
        {
            IWorldChunk? neighbourChunk = ___game.WorldMap.GetChunk(chunkX + ndx, chunkY + ndy, chunkZ + ndz);
            if (neighbourChunk == null) continue;

            foreach (var (guestPos, guest) in GuestWalls.GuestsIn(___game.Api, neighbourChunk, chunkX + ndx, chunkY + ndy, chunkZ + ndz))
            {
                if (guest.Block is not SidingWallBlock wall || !TryExtendedIndex(guestPos, chunkX, chunkY, chunkZ, out int extIndex)) continue;

                var (dx, dz) = SidingWallBlock.OpenSide(wall.Variant["layout"], wall.Variant["side"]);
                int x = extIndex % size, z = extIndex / size % size;
                if (x + dx is < 0 or >= size || z + dz is < 0 or >= size) continue;
                int sealedFlags = wall.SealedFlags(guest);
                if (sealedFlags == 0) continue;

                source[extIndex] = extIndex + dx + dz * size;
                mask[extIndex] = (byte)sealedFlags;
            }
        }

        ResolveSealedLight(mask, source, ___currentChunkRgbsExt);
    }

    // Each sealed cell shows the first unsealed cell along its open sides, so a wall opening onto a sealed
    // floor shows the room under the floor, not the daylight the floor's cell stores, whichever the scan
    // reached first. A loop of cells opening onto each other keeps its own light.
    internal static void ResolveSealedLight(byte[] mask, int[] source, int[] rgbs)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0) continue;
            int j = source[i];
            for (int hops = 0; mask[j] != 0 && hops < 8; hops++) j = source[j];
            if (mask[j] == 0) rgbs[i] = rgbs[j];
        }
    }

    // The extended array's index (BuildExtendedChunkData's 34-wide cube, one cell of each
    // neighbouring chunk on every side); false for a position outside that border.
    internal static bool TryExtendedIndex(BlockPos guestPos, int chunkX, int chunkY, int chunkZ, out int extIndex)
    {
        int localX = guestPos.X - chunkX * 32;
        int localY = guestPos.Y - chunkY * 32 % 32768;
        int localZ = guestPos.Z - chunkZ * 32;
        if (localX is < -1 or > 32 || localY is < -1 or > 32 || localZ is < -1 or > 32)
        {
            extIndex = -1;
            return false;
        }
        extIndex = MapUtil.Index3d(localX + 1, localY + 1, localZ + 1, 34, 34);
        return true;
    }

    // Smooth lighting averages a face's own sample with the cells ringing it, and for the floor
    // face under a thin wall one of those is the sunlit cell just outside - which is the daylight
    // that lit a sealed room's floor edges. Faces onto a sealed cell take the sealed cell's light
    // instead, each corner dimmed by vanilla's side-AO occlusion only where its vertex touches the
    // panel, or every corner when the panel faces the drawn face (decisions 0034, 0099). Where vanilla
    // already takes its own flat path it reads the rewritten light unaided, so those faces are left to it.
    internal static bool SealedCellFaceLightPrefix(TCTCache __instance, int tileSide, int extNeibIndex3d, ref long __result)
    {
        if (sealedCells is not { } mask || mask[extNeibIndex3d] == 0) return true;
        if (!__instance.aoAndSmoothShadows || !__instance.block.SideAo[tileSide]) return true;

        int claimed = mask[extNeibIndex3d];
        int rgb = sealedCellRgbs![extNeibIndex3d];
        int shadedRgb = Occlude(rgb, __instance.occ);
        bool facingPanel = (claimed & BlockFacing.ALLFACES[tileSide].Opposite.Flag) != 0;
        var corners = __instance.CurrentLightRGBByCorner;
        int total = 0;
        for (int k = 0; k < 4; k++)
            total += corners[k] = facingPanel || (claimed & CornerFaces(tileSide, k)) != 0 ? shadedRgb : rgb;
        __result = total;   // int arithmetic, as vanilla's flat path returns it
        return false;
    }

    // The faces of the cell in front of a drawn face that corner k's vertex lies on: the tangent
    // directions toward ring cell 4+k, which CalcBlockFaceLight reads into corner k.
    internal static int CornerFaces(int tileSide, int k)
    {
        var ring = CubeFaceVertices.blockFaceVerticesCentered[tileSide][4 + k];
        var normal = BlockFacing.ALLFACES[tileSide].Normali;
        int flags = 0;
        if (normal.X == 0 && ring.X != 0) flags |= (ring.X > 0 ? BlockFacing.EAST : BlockFacing.WEST).Flag;
        if (normal.Y == 0 && ring.Y != 0) flags |= (ring.Y > 0 ? BlockFacing.UP : BlockFacing.DOWN).Flag;
        if (normal.Z == 0 && ring.Z != 0) flags |= (ring.Z > 0 ? BlockFacing.SOUTH : BlockFacing.NORTH).Flag;
        return flags;
    }

    // Scales all four packed bytes, sunlight included, as TCTCache.CornerAoRGB does.
    internal static int Occlude(int rgb, float factor)
        => ((int)(((rgb >> 24) & 0xFF) * factor) << 24) | ((int)(((rgb >> 16) & 0xFF) * factor) << 16)
            | ((int)(((rgb >> 8) & 0xFF) * factor) << 8) | (int)((rgb & 0xFF) * factor);

    // Indexed by BlockId: whether the block can take a wall's cell (decision 0035). Built once after
    // blocks load, so every hot-path patch bails on one array read.
    internal static bool[]? Hostable;

    internal static bool IsHostableId(int blockId) => Hostable is { } hostable && blockId < hostable.Length && hostable[blockId];

    // Indexed by BlockId, like Hostable: whether the block is a trapdoor that can take a wall's cell, and so may carry a ladder layer (#138).
    internal static bool[]? Hatches;

    internal static bool IsHatchId(int blockId) => Hatches is { } hatches && blockId < hatches.Length && hatches[blockId];

    // Indexed by BlockId, like Hostable: whether the block is a ladder that can take a wall's cell.
    internal static bool[]? Ladders;

    internal static bool IsLadderId(int blockId) => Ladders is { } ladders && blockId < ladders.Length && ladders[blockId];

    // Indexed by BlockId, like Hostable: whether the block is a roof that can take a wall's cell (vssidingRoof, set on Roofing's roofs).
    internal static bool[]? Roofs;

    internal static bool IsRoofId(int blockId) => Roofs is { } roofs && blockId < roofs.Length && roofs[blockId];

    internal static bool IsRoof(Block block) => block.Attributes?["vssidingRoof"].AsBool() == true;

    // Set for the length of a held item's use on a siding wall's top, so a roof clicked there goes in the cell above, as it did
    // before roofs could take a wall's cell; a click on the block below or a side neighbour puts the roof in the wall's cell.
    [ThreadStatic] internal static bool OnWallTop;

    internal static void WallTopPrefix(EntityAgent byEntity, BlockSelection blockSel, out bool __state)
    {
        __state = OnWallTop;
        OnWallTop = blockSel?.Face == BlockFacing.UP && byEntity?.World.BlockAccessor.GetBlock(blockSel.Position) is SidingWallBlock;
    }

    internal static void WallTopFinalizer(bool __state) => OnWallTop = __state;

    // Indexed by BlockId, like Hostable: whether the block hangs from the face above it (decision 0054).
    internal static bool[]? Hangers;

    internal static bool IsHangerId(int blockId) => Hangers is { } hangers && blockId < hangers.Length && hangers[blockId];

    // Indexed by BlockId: how far a block hosted in a decked cell drops so its top meets the deck's underside,
    // null for one that does not fit there (decision 0094).
    internal static double?[]? UnderDeckDrop;

    internal static bool IsUnderDeckId(int blockId) => UnderDeckDrop is { } drops && blockId < drops.Length && drops[blockId] != null;

    // A hostable block fits under a deck when its boxes span no more than the 12/16 below it; vssidingUnderDeck
    // overrides that for a block whose boxes overstate its shape, such as Butchering's hooks.
    internal static double? UnderDeckDropFor(Block block)
    {
        if (!IsHostable(block) || block.HasBehavior<BlockBehaviorTrapDoor>() || IsRoof(block)) return null;

        const double room = 1 - PanelThickness;
        var boxes = block.SelectionBoxes ?? block.CollisionBoxes;
        double bottom = boxes is { Length: > 0 } ? boxes.Min(box => box.Y1) : 0;
        double top = boxes is { Length: > 0 } ? boxes.Max(box => box.Y2) : 1;
        bool fits = block.Attributes?["vssidingUnderDeck"] is { Exists: true } declared ? declared.AsBool() : top - bottom <= room + 1e-6;
        return fits ? Math.Max(0, top - room) : null;
    }

    // The variant a click on face places, which is the one a decked cell judges: a torch, lantern or oil lamp
    // is held standing, and first tries the variant for the clicked face.
    internal static Block PlacedVariant(IBlockAccessor accessor, Block held, BlockFacing face)
        => FacingKey(held) is { } key && accessor.GetBlock(held.CodeWithVariant(key, face.Code)) is { BlockId: not 0 } placed ? placed : held;

    private static string? FacingKey(Block block)
    {
        string? key = block is BlockGroundAndSideAttachable ? "orientation" : block.BlockBehaviors.OfType<BlockBehaviorOmniAttachable>().FirstOrDefault()?.facingCode;
        return key != null && block.Variant.ContainsKey(key) ? key : null;
    }

    // Hung on a wall's face: a torch, lantern or oil lamp in a side variant, or a horizontal attachable such as a torch holder.
    internal static bool HangsOnSide(Block block)
        => block.BlockBehaviors.OfType<BlockBehaviorHorizontalAttachable>().Any()
            || (FacingKey(block) is { } key && BlockFacing.FromCode(block.Variant[key])?.IsHorizontal == true);

    internal static readonly AccessTools.FieldRef<BlockBehaviorUnstableFalling, BlockFacing[]?> AttachableFacesRef =
        AccessTools.FieldRefAccess<BlockBehaviorUnstableFalling, BlockFacing[]?>("attachableFaces");

    // A lantern or oil lamp hangs as its "down" variant; a chandelier is unstable falling attached on UP.
    // Oil Lamps Anywhere adds its ceiling lamp from code after JSON patches run, so only its code names it.
    internal static bool IsHanger(Block block)
        => block.Attributes?["vssidingHanger"] is { Exists: true } declared ? declared.AsBool()
        : (block.Code is { Domain: "game" } code && code.Path.StartsWith("oillampceilingfix-"))
        || block.BlockBehaviors.Any(behavior => behavior switch
        {
            BlockBehaviorOmniAttachable omni => block.Variant[omni.facingCode] == "down",
            BlockBehaviorUnstableFalling falling => AttachableFacesRef(falling)?.Contains(BlockFacing.UP) == true,
            _ => false,
        });

    // How far the block at pos moves up: a hung block rises to the underside of the thin floor or deck above (0054),
    // a block hosted in a decked cell drops by its UnderDeckDrop, and one the floor above raised (SidingWallBlock.TryRaise)
    // rises a cell less that drop, as if under a deck in the floor's cell (0094). Zero for anything else.
    internal static double HangShiftAt(BlockPos pos, Block block)
    {
        bool hanger = IsHangerId(block.BlockId);
        double? drop = UnderDeckDrop is { } drops && block.BlockId < drops.Length ? drops[block.BlockId] : null;
        if (!hanger && drop == null) return 0;

        ICoreAPI? api = ApiRef(block);
        if (api == null) return 0;

        if (drop != null && GuestWalls.GuestAt(api, pos) is { Deck: not null }) return -drop.Value;
        if (drop != null && api.World.BlockAccessor.GetBlockEntity<SidingFloorEntity>(pos.UpCopy()) is { RaisedBelow: true }) return 1 - drop.Value;

        return hanger ? HangShift(api.World.BlockAccessor, pos, block) : 0;
    }

    // A chandelier attaches on DOWN as well as UP, so one the cell below holds up is standing, not hung.
    internal static double HangShift(IBlockAccessor accessor, BlockPos pos, Block block)
    {
        var up = pos.UpCopy();
        if (accessor.GetBlock(up) is not SidingFloorBlock
            && !(SidingWallBlock.WallAt(accessor, up) is var (wall, entity) && wall.CanAttachOf(entity, BlockFacing.DOWN))) return 0;

        if (block.BlockBehaviors.OfType<BlockBehaviorUnstableFalling>().FirstOrDefault() is { } falling &&AttachableFacesRef(falling)?.Contains(BlockFacing.DOWN) == true)
        {
            var belowPos = pos.DownCopy();
            if (accessor.GetBlock(belowPos).CanAttachBlockAt(accessor, block, belowPos, BlockFacing.UP)) return 0;
        }

        return 1 - PanelThickness;
    }

    // The four horizontal faces, in the order FaceShiftByBlock's per-block arrays are indexed.
    private static readonly string[] HorizontalFaces = { "north", "east", "south", "west" };
    private static readonly Dictionary<string, int> HorizontalFaceIndex =
        HorizontalFaces.Select((face, i) => (face, i)).ToDictionary(t => t.face, t => t.i);

    // A quarter block - the panel's own thickness (decision 0002).
    internal const double PanelThickness = 4.0 / 16;

    // Indexed by BlockId, then by HorizontalFaceIndex: how far a hosted block shifts away from that
    // face, built alongside Hostable.
    internal static double[][]? FaceShiftByBlock;

    // Excluded: our own walls and floors; anything the wall can replace (tall grass, loose stones: the restore
    // would take the cell back next tick, eating the item); Unplaceable blocks (a pot goes down as
    // ground storage, which is hostable itself); plants, which nobody hosts and every meadow would
    // pay a guest lookup for; anything with a solid side (a full cube, a slab, a metal sheet), except
    // a solid top on a block with a block entity (a cabinet you set things on); fluid-layer blocks;
    // anything not a plain JSON shape; any "part" block but a bed; doors (1.22's are BlockGeneric
    // with a "Door" BE behaviour); and mechanical power blocks, which network by position. Multiblocks
    // other than a trunk and its filler stay out (paintings, banners, mannequins, machines) unless they
    // declare vssidingHostable and carry a side variant: the footprint rule in the CanPlaceBlock
    // postfix is what makes a filler safe to host.
    private static void BuildHostableTable(ICoreAPI api)
    {
        int maxId = api.World.Blocks.Where(b => b != null).Max(b => b.BlockId);
        var hostable = new bool[maxId + 1];
        var faceShift = new double[maxId + 1][];
        var hangers = new bool[maxId + 1];
        var hatches = new bool[maxId + 1];
        var ladders = new bool[maxId + 1];
        var roofs = new bool[maxId + 1];
        var underDeckDrop = new double?[maxId + 1];
        var mainPos = new PropertyInfo?[maxId + 1];

        foreach (var block in api.World.Blocks)
        {
            if (block == null) continue;
            hostable[block.BlockId] = IsHostable(block);
            hangers[block.BlockId] = IsHanger(block);
            hatches[block.BlockId] = hostable[block.BlockId] && block.HasBehavior<BlockBehaviorTrapDoor>();
            ladders[block.BlockId] = hostable[block.BlockId] && block.HasBehavior<BlockBehaviorLadder>();
            roofs[block.BlockId] = hostable[block.BlockId] && IsRoof(block);
            underDeckDrop[block.BlockId] = UnderDeckDropFor(block);
            if (!hostable[block.BlockId]) continue;

            faceShift[block.BlockId] = FaceShifts(block);
            if (block.EntityClass != null)
                mainPos[block.BlockId] = api.ClassRegistry.GetBlockEntity(block.EntityClass)?.GetProperty("MainBlockPos", typeof(BlockPos));
        }

        Hostable = hostable;
        Hangers = hangers;
        Hatches = hatches;
        Ladders = ladders;
        Roofs = roofs;
        UnderDeckDrop = underDeckDrop;
        FaceShiftByBlock = faceShift;
        MainPosByBlock = mainPos;
    }

    // Indexed by BlockId: a filler's block entity property naming its main block's position, as More
    // Inventorys' fillers carry; null for every other block.
    internal static PropertyInfo?[]? MainPosByBlock;

    // A RotateablePlaceable block (a cabinet) and a shape-material block (an antler mount, a scroll
    // rack), each turning its boxes by its block entity's angle, have default boxes that don't say
    // which face meets the wall; each takes its largest shift on every face,
    // right unless its front is the side against the wall. A trapdoor is squashed to the open part instead, and a roof spans
    // the whole cell over the wall.
    internal static double[] FaceShifts(Block block)
    {
        if (block.HasBehavior<BlockBehaviorTrapDoor>() || IsRoof(block)) return new double[HorizontalFaces.Length];

        var boxes = block.SelectionBoxes ?? block.CollisionBoxes;
        var shifts = HorizontalFaces.Select(face => FaceShift(boxes, face)).ToArray();
        return block.HasBehavior<BlockBehaviorRotateablePlaceable>() || block is BlockShapeMaterialFromAttributes ? shifts.Select(_ => shifts.Max()).ToArray() : shifts;
    }

    // How far the panel thickness reaches past whatever inset the block's own default boxes already
    // give that face - never negative, since a box already standing clear of the face needs no shift.
    private static double FaceShift(Cuboidf[]? boxes, string faceCode) => Math.Max(0, PanelThickness - Inset(boxes, faceCode));

    // How far a block's boxes already stand off one face: the boxes' own extent inward from that
    // face's plane. No boxes (a null SelectionBoxes/CollisionBoxes pair) reads as a full cube - no
    // inset at all, so the block gets the full panel-thickness shift, same as a torch's thin box.
    private static double Inset(Cuboidf[]? boxes, string faceCode)
    {
        if (boxes is not { Length: > 0 }) return 0;
        return faceCode switch
        {
            "north" => boxes.Min(b => b.Z1),
            "south" => 1 - boxes.Max(b => b.Z2),
            "west" => boxes.Min(b => b.X1),
            "east" => 1 - boxes.Max(b => b.X2),
            _ => 0,
        };
    }

    // Sums the shift away from each claimed face: a straight wall claims one, a cornerout two.
    // GapShiftAt gets the same answer from FaceShiftByBlock instead of walking boxes every call.
    internal static (double dx, double dz) PanelOffset(Cuboidf[]? boxes, IEnumerable<string> claimedFaces)
        => Combine(claimedFaces, face => FaceShift(boxes, face));

    private static (double dx, double dz) Combine(IEnumerable<string> claimedFaces, System.Func<string, double> shiftOf)
    {
        double dx = 0, dz = 0;
        foreach (var faceCode in claimedFaces)
        {
            double shift = shiftOf(faceCode);
            var normal = BlockFacing.FromCode(faceCode).Opposite.Normali;
            dx += normal.X * shift;
            dz += normal.Z * shift;
        }
        return (dx, dz);
    }

    internal static bool IsHostable(Block block) => HostRefusal(block) == null;

    // The name of the rule keeping a block out of a wall's cell, or null when it hosts. A block's own
    // vssidingHostable attribute lifts the solid-side and Multiblock rules only, never a safety rule.
    internal static string? HostRefusal(Block block)
    {
        var declared = block.Attributes?["vssidingHostable"];
        bool? optIn = declared is { Exists: true } ? declared.AsBool() : null;
        if (optIn == false) return "vssidingHostable false";
        // A floor passes the cabinet rule below (solid top, block entity), and the wall's
        // IsReplacableBy would then let PlaceWallFrame put a floor inside the wall's own cell.
        if (block is SidingWallBlock or SidingFloorBlock) return "siding wall or floor";
        if (block.Replaceable >= 6000) return "replaceable";
        if (block.HasBehavior<BlockBehaviorUnplaceable>()) return "unplaceable";
        if (block.BlockMaterial is EnumBlockMaterial.Plant or EnumBlockMaterial.Leaves) return "plant";
        if (optIn != true && block.SideSolid.Any && !(block.SideSolid.Value() == BlockFacing.UP.Flag && block.EntityClass != null)) return "solid side";
        if (block.ForFluidsLayer) return "fluid";
        if (block.DrawType is not (EnumDrawType.JSON or EnumDrawType.JSONAndSnowLayer or EnumDrawType.JSONAndWater)) return "draw type";
        if (block is BlockMicroBlock) return "microblock";
        if (block.Variant.ContainsKey("part") && block is not BlockBed) return "part block";
        if (block is BlockBaseDoor || block.BlockEntityBehaviors.Any(b => b.Name == "Door")) return "door";
        if (block is not (BlockMultiblock or BlockGenericTypedContainerTrunk) && block.HasBehavior<BlockBehaviorMultiblock>())
        {
            if (optIn != true) return "multiblock";
            // The footprint rule takes the long axis from the side variant.
            if (!block.Variant.ContainsKey("side")) return "multiblock without side";
        }
        if (block is BlockMPBase) return "mechanical power";
        return null;
    }

    // A north or south trunk spans two cells along x, as a wall claiming the north or south face does.
    private static bool AlongX(string side) => side is "north" or "south";

    // Whether a trunk's footprint is safe to host: no wall in it, or every cell a straight wall (never
    // a cornerout) sharing one side along the trunk's long axis. A wall beside an open cell is refused
    // too, since the trunk's shift comes from its controller cell's guest alone.
    internal static bool FootprintHosts(string trunkSide, IReadOnlyList<Block> cells)
    {
        if (!cells.Any(c => c is SidingWallBlock)) return true;
        if (!cells.All(c => c is SidingWallBlock wall && wall.Variant["layout"] == "wall")) return false;

        var sides = cells.Cast<SidingWallBlock>().Select(wall => wall.Variant["side"]).Distinct().ToList();
        if (sides.Count != 1) return false;

        return AlongX(trunkSide) == AlongX(sides[0]);
    }

    // A cell a More Inventorys block needs beside or above its main cell, when the main cell is a
    // wall: free only as a straight wall of the same run, on the same side and in the same plane, with
    // no deck or step, so the block fits the run or not at all, as a trunk does.
    internal static bool RunCellFree(Block main, BlockPos mainPos, Block cell, BlockPos pos, bool openPartFilled)
        => main is SidingWallBlock mainWall && mainWall.Variant["layout"] == "wall"
            && cell is SidingWallBlock wall && wall.Variant["layout"] == "wall"
            && wall.Variant["side"] == mainWall.Variant["side"]
            && (AlongX(mainWall.Variant["side"]) ? pos.Z == mainPos.Z : pos.X == mainPos.X)
            && !openPartFilled;

    // A bed's side points from its head back toward its feet, so its headboard faces the opposite way.
    // Side-on is a trunk's footprint turned a quarter, since a bed runs along its side axis and a trunk
    // across it. Head-on is the head in a straight wall claiming the headboard face, feet on open floor.
    internal static bool BedFootprintHosts(string bedSide, Block head, Block feet)
    {
        var facing = BlockFacing.FromCode(bedSide);
        if (FootprintHosts(facing.GetCW().Code, new[] { head, feet })) return true;

        return head is SidingWallBlock wall && wall.Variant["layout"] == "wall"
            && wall.Variant["side"] == facing.Opposite.Code && feet is not SidingWallBlock;
    }

    // A double bed (Kevins Furniture's Celtic bed) has a filler beside each of its two cells, on one side.
    // Its headboard goes against a run, the head and the filler beside it in the wall and the feet row on
    // open floor; or a long side does, either row in the wall and the other open, the panel on the face
    // away from the open row.
    internal static bool DoubleBedFootprintHosts(string bedSide, string fillerSide, Block head, Block feet, Block headFiller, Block feetFiller)
    {
        if (!new[] { head, feet, headFiller, feetFiller }.Any(cell => cell is SidingWallBlock)) return true;

        string headboard = BlockFacing.FromCode(bedSide).Opposite.Code;
        string awayFromFillers = BlockFacing.FromCode(fillerSide).Opposite.Code;
        return (StraightRun(headboard, head, headFiller) && NoWall(feet, feetFiller))
            || (StraightRun(awayFromFillers, head, feet) && NoWall(headFiller, feetFiller))
            || (StraightRun(fillerSide, headFiller, feetFiller) && NoWall(head, feet));
    }

    private static bool StraightRun(string side, params Block[] cells)
        => cells.All(cell => cell is SidingWallBlock wall && wall.Variant["layout"] == "wall" && wall.Variant["side"] == side);

    private static bool NoWall(params Block[] cells) => cells.All(cell => cell is not SidingWallBlock);

    // The cells a Multiblock places around its controller, the controller's own left out.
    internal static List<BlockPos> MultiblockCells(Block block, BlockPos controllerPos)
    {
        var cells = new List<BlockPos>();
        (block.GetBehavior(typeof(BlockBehaviorMultiblock), false) as BlockBehaviorMultiblock)?.IterateOverEach(controllerPos, cell =>
        {
            if (cell != controllerPos) cells.Add(cell.Copy());
            return true;
        });
        return cells;
    }

    // The side a double bed's fillers stand on, one beside the head and one beside the feet; null for any other shape.
    internal static BlockFacing? FillerSide(BlockPos headPos, BlockPos feetPos, IReadOnlyList<BlockPos> fillers)
        => fillers.Count != 2 ? null
            : BlockFacing.HORIZONTALS.FirstOrDefault(side => fillers.Contains(headPos.AddCopy(side)) && fillers.Contains(feetPos.AddCopy(side)));

    // Every cell of the bed a block at pos is part of, head first; empty for anything not part of a bed.
    internal static IEnumerable<BlockPos> BedCells(IBlockAccessor accessor, BlockPos pos, Block block)
    {
        BlockPos? headPos = block switch
        {
            BlockMultiblock filler => pos.AddCopy(filler.OffsetInv),
            BlockBed => BedHeadPos(block, pos) ?? pos,
            _ => null,
        };
        if (headPos == null || accessor.GetBlock(headPos) is not BlockBed head || head.Variant["part"] != "head") return Array.Empty<BlockPos>();

        return new[] { headPos, headPos.AddCopy(BlockFacing.FromCode(head.Variant["side"])) }.Concat(MultiblockCells(head, headPos));
    }

    // A click on a wall's panel names the wall's own cell; stepping the feet back puts the head there.
    internal static BlockPos BedFeetPos(Block clicked, BlockFacing facing, BlockPos pos) =>
        clicked is SidingWallBlock && clicked.Variant["layout"] == "wall" && clicked.Variant["side"] == facing.Code
            ? pos.AddCopy(facing.Opposite)
            : pos;

    // Placement rounds atan2 of the player's offset to quarter turns, so one facing comes out as π or
    // -π by which side of the hit the player stands. A wall puts the player square in front of every
    // rack, and BlockEntityScrollRack.isRack compares angles exactly, so neighbours never join (#82).
    // Both writers keep it in [0, 2π); the load also mends racks placed before this.
    internal static float NormalizedAngle(float angle) => GameMath.Mod(angle, GameMath.TWOPI);

    internal static void PlacedAnglePostfix(bool __result, IWorldAccessor world, BlockSelection blockSel)
    {
        if (__result && world.BlockAccessor.GetBlockEntity(blockSel.Position)?.GetBehavior<BEBehaviorShapeMaterialFromAttributes>() is { } shape)
            shape.MeshAngleY = NormalizedAngle(shape.MeshAngleY);
    }

    internal static void LoadedAnglePostfix(BEBehaviorShapeMaterialFromAttributes __instance)
        => __instance.MeshAngleY = NormalizedAngle(__instance.MeshAngleY);

    // BlockBed is not a Multiblock, so each cell's CanPlaceBlock has no view of the other; the two
    // cells are worked out here the way vanilla's TryPlaceBlock does. Both panel-click paths arrive
    // with the wall's own cell as the feet, so the retarget sits here too. A double bed's fillers come
    // from the head it will place, which vanilla never checks.
    internal static bool BedFootprintPrefix(BlockBed __instance, IWorldAccessor world, IPlayer byPlayer, ref BlockSelection blockSel,
        ref bool __result, ref string failureCode)
    {
        var facing = Block.SuggestedHVOrientation(byPlayer, blockSel)[0];
        var feetPos = BedFeetPos(world.BlockAccessor.GetBlock(blockSel.Position), facing, blockSel.Position);
        if (feetPos != blockSel.Position) blockSel = Retargeted(blockSel, feetPos);

        var accessor = world.BlockAccessor;
        var headPos = blockSel.Position.AddCopy(facing);
        var (head, feet) = (accessor.GetBlock(headPos), accessor.GetBlock(blockSel.Position));
        string bedSide = facing.Opposite.Code;
        var fillers = MultiblockCells(world.GetBlock(__instance.CodeWithParts("head", bedSide)), headPos);
        bool hosts = fillers.Count == 0 ? BedFootprintHosts(bedSide, head, feet)
            : FillerSide(headPos, blockSel.Position, fillers) is { } fillerSide
                ? DoubleBedFootprintHosts(bedSide, fillerSide.Code, head, feet, accessor.GetBlock(headPos.AddCopy(fillerSide)), accessor.GetBlock(blockSel.Position.AddCopy(fillerSide)))
                : !fillers.Select(cell => accessor.GetBlock(cell)).Append(head).Append(feet).Any(cell => cell is SidingWallBlock);
        if (hosts) return true;

        __result = false;
        failureCode = "notenoughspace";
        return false;
    }

    internal static readonly AccessTools.FieldRef<BlockBehaviorOmniAttachable, Dictionary<string, Cuboidi>?> AttachmentAreasRef =
        AccessTools.FieldRefAccess<BlockBehaviorOmniAttachable, Dictionary<string, Cuboidi>?>("attachmentAreas");

    // Vanilla places an omni-attachable block (a lantern) only into a cell with Replaceable >= 6000, which a wall's never is (#91).
    internal static bool OmniAttachableIntoWallPrefix(BlockBehaviorOmniAttachable __instance, IWorldAccessor world, IPlayer byPlayer,
        ItemStack itemstack, BlockSelection blockSel, ref EnumHandling handling, ref string failureCode, ref bool __result)
    {
        if (world.BlockAccessor.GetBlock(blockSel.Position) is not SidingWallBlock) return true;

        handling = EnumHandling.PreventDefault;
        __result = false;
        if (!__instance.block.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode)) return false;

        var areas = AttachmentAreasRef(__instance);
        foreach (var face in new[] { blockSel.Face }.Concat(BlockFacing.ALLFACES))
        {
            var attachPos = blockSel.Position.AddCopy(face.Opposite);
            Cuboidi? area = null;
            areas?.TryGetValue(face.Code, out area);
            if (!world.BlockAccessor.GetBlock(attachPos).CanAttachBlockAt(world.BlockAccessor, __instance.block, attachPos, face, area)) continue;

            var variant = world.BlockAccessor.GetBlock(__instance.block.CodeWithVariant(__instance.facingCode, face.Code));
            variant.DoPlaceBlock(world, byPlayer, new BlockSelection { Position = blockSel.Position, HitPosition = blockSel.HitPosition, Face = face }, itemstack);
            __result = true;
            return false;
        }

        failureCode = "requireattachable";
        return false;
    }

    // Vanilla places a trapdoor only into a cell with nothing in its solid layer, which a wall's never is (#138). A straight
    // wall takes it as a guest, flush at the top whatever face was clicked, the hit point still picking the hinge edge.
    internal static bool TrapdoorIntoWallPrefix(BlockBehaviorTrapDoor __instance, IWorldAccessor world, IPlayer byPlayer,
        ItemStack itemstack, BlockSelection blockSel, ref EnumHandling handling, ref string failureCode, ref bool __result)
    {
        var accessor = world.BlockAccessor;
        BlockPos cell = blockSel.Position;
        Block host = accessor.GetBlock(cell);
        SidingWallEntity? entity = null, ladderGuest = null;
        if (host is SidingWallBlock) entity = accessor.GetBlockEntity<SidingWallEntity>(cell);
        else
        {
            // A ladder is not replaceable, so a click on a hosted one is offset into the cell beyond its face.
            if (blockSel.DidOffset) cell = cell.AddCopy(blockSel.Face.Opposite);
            if (!accessor.GetBlock(cell).HasBehavior<BlockBehaviorLadder>() || GuestWalls.GuestAt(world.Api, cell) is not { Ladder: null } guest) return true;
            host = guest.Block;
            entity = ladderGuest = guest;
        }

        handling = EnumHandling.PreventDefault;
        __result = false;
        if (host.Variant["layout"] != "wall") failureCode = "vssiding-hatch-straight";
        else if (SidingWallBlock.OpenPartRefusal(entity) is { } refusal) failureCode = refusal;
        else
        {
            var down = blockSel.Clone();
            down.Position = cell.Copy();
            down.DidOffset = false;
            down.Face = BlockFacing.DOWN;
            // A ladder's cell is never replaceable by a trapdoor, so CanPlaceBlock would refuse it; the claim is the one check left.
            bool free = ladderGuest == null ? __instance.block.CanPlaceBlock(world, byPlayer, down, ref failureCode) : !SidingWallBlock.ClaimRefuses(world, byPlayer, cell);
            if (!free && ladderGuest != null) failureCode = "claimed";
            if (free)
            {
                if (ladderGuest != null) SetLadderLayer(world, cell, ladderGuest, accessor.GetBlock(cell).Code.ToString());
                __result = __instance.placeDoor(world, byPlayer, itemstack, down, cell, accessor);
            }
        }

        return false;
    }

    // A ladder joins a hatch's cell as the guest wall's layer, from a click on that cell or from the top of a ladder stack
    // growing up into it, where vanilla would refuse the cell as not replaceable.
    internal static bool LadderIntoHatchPrefix(BlockBehaviorLadder __instance, IWorldAccessor world, IPlayer byPlayer,
        BlockSelection blockSel, ref EnumHandling handled, ref bool __result)
    {
        if (__instance.isFlexible && !byPlayer.Entity.Controls.ShiftKey) return true;

        var accessor = world.BlockAccessor;
        BlockPos clicked = blockSel.DidOffset ? blockSel.Position.AddCopy(blockSel.Face.Opposite) : blockSel.Position;
        BlockPos cell = clicked;
        if (!HatchWithoutLadder(accessor, world.Api, cell))
        {
            if (__instance.isFlexible || accessor.GetBlock(clicked).GetBehavior(typeof(BlockBehaviorLadder), false) is not BlockBehaviorLadder start
                || start.LadderType != __instance.LadderType) return true;

            cell = clicked.UpCopy();
            while (cell.Y < accessor.MapSizeY && accessor.GetBlock(cell).GetBehavior(typeof(BlockBehaviorLadder), false) is BlockBehaviorLadder up && up.LadderType == __instance.LadderType) cell.Up();
            if (!HatchWithoutLadder(accessor, world.Api, cell)) return true;
        }

        handled = EnumHandling.PreventDefault;
        __result = false;
        SidingWallEntity guest = GuestWalls.GuestAt(world.Api, cell)!;
        if (accessor.GetBlock(__instance.block.CodeWithParts(guest.Block.Variant["side"])) is not { BlockId: not 0 } ladder || SidingWallBlock.ClaimRefuses(world, byPlayer, cell)) return false;

        SetLadderLayer(world, cell, guest, ladder.Code.ToString());
        world.PlaySoundAt(ladder.Sounds.Place, cell, 0.5, byPlayer);
        __result = true;
        return false;
    }

    private static bool HatchWithoutLadder(IBlockAccessor accessor, ICoreAPI api, BlockPos cell)
        => accessor.GetBlock(cell).HasBehavior<BlockBehaviorTrapDoor>()
            && GuestWalls.GuestAt(api, cell) is { Ladder: null, Block: SidingWallBlock wall } && wall.Variant["layout"] == "wall";

    // The ladder a hatch goes over becomes the guest wall's layer, which the trapdoor replacing it as host would otherwise lose.
    // Server only: a client's guess would outlive a placement the server refuses, and draw two ladders in one cell.
    private static void SetLadderLayer(IWorldAccessor world, BlockPos cell, SidingWallEntity guest, string? ladder)
    {
        if (world.Side == EnumAppSide.Server && world.BlockAccessor.GetChunkAtBlockPos(cell) is { } chunk)
            GuestWalls.Set(world, chunk, cell, GuestWalls.WithLadder(guest, ladder));
    }

    [ThreadStatic] private static BlockPos? belowHatch;

    // A hatch holding a ladder layer, or open over a ladder, counts as a ladder for climbing: vanilla looks for a
    // climbable block only in the cells from a player's feet to head height, and the hatch's cell is one of them on the way through.
    // A closed one over a ladder does not: one on the top face of the block below keeps its slab at the bottom of its cell,
    // and a player standing on it would be held climbing.
    internal static void HatchClimbablePostfix(Block __instance, BlockPos pos, ref bool __result)
    {
        if (__result || !IsHatchId(__instance.BlockId) || ApiRef(__instance) is not { } api) return;
        IBlockAccessor accessor = api.World.BlockAccessor;
        BlockPos below = (belowHatch ??= new BlockPos(0)).Set(pos, pos.dimension).Down();
        __result = GuestWalls.GuestAt(api, pos)?.Ladder != null
            || IsLadderId(accessor.GetBlock(below).BlockId) && accessor.GetBlockEntity(pos)?.GetBehavior<BEBehaviorTrapDoor>()?.Opened == true;
    }

    // Squeezes a trapdoor's hinge matrix, which the mesh, the animation and the boxes all take, into the 12/16 of the
    // cell a straight wall's panel leaves open.
    internal static void TrapdoorOpenPartPostfix(BEBehaviorTrapDoor __instance, Matrixf __result)
    {
        if (__instance.Api is not { } api || GuestWalls.GuestAt(api, __instance.Pos)?.Block is not SidingWallBlock wall) return;
        if (OpenPartSquash(wall.Variant["layout"], wall.Variant["side"]) is { } squash) __result.ReverseMul(squash.Values);
    }

    // The matrix that maps a cell onto the part a straight wall on side leaves open; null for any other layout.
    internal static Matrixf? OpenPartSquash(string layout, string side)
    {
        if (layout != "wall" || BlockFacing.FromCode(side) is not { IsHorizontal: true } face) return null;

        const float open = (float)(1 - PanelThickness);
        float shift = (float)PanelThickness;
        return face.Axis == EnumAxis.X
            ? new Matrixf().Translate(face.Negative ? shift : 0, 0, 0).Scale(open, 1, 1)
            : new Matrixf().Translate(0, 0, face.Negative ? shift : 0).Scale(1, 1, open);
    }

    // Vanilla works out the bed's facing again from this selection, by the angle from the player's eye to
    // Position + HitPosition, so the hit point stays where it was or a player off to one side gets a
    // bed turned a quarter into cells the footprint check never saw.
    internal static BlockSelection Retargeted(BlockSelection sel, BlockPos pos)
    {
        var moved = sel.Clone();
        moved.Position = pos;
        moved.HitPosition = sel.HitPosition.AddCopy(sel.Position.X - pos.X, 0, sel.Position.Z - pos.Z);
        return moved;
    }

    // IsReplacableBy has no position, so each wall answers alone; only here is the whole footprint
    // in view. IsHostable admits no Multiblock block but a trunk or one declaring vssidingHostable with a
    // side variant, so ordinary multiblocks pass untouched.
    // IsReplacableBy lets any hostable block take a wall's cell but has no position to see a deck
    // or step, so the placement check refuses it here, unless the block fits under the deck (decision 0094).
    // Positional arguments, since overrides rename them.
    internal static void DeckedCellPostfix(Block __instance, IWorldAccessor __0, BlockSelection __2, ref string __3, ref bool __result)
    {
        if (!__result || __0.BlockAccessor.GetBlockEntity<SidingWallEntity>(__2.Position) is not { OpenPartFilled: true } entity) return;
        bool underDeck = IsUnderDeckId(PlacedVariant(__0.BlockAccessor, __instance, __2.Face).BlockId);
        if (SidingWallBlock.OpenPartRefusal(entity, underDeck) is not { } refusal) return;
        __result = false;
        __3 = refusal;
    }

    internal static void MultiblockFootprintPostfix(BlockBehaviorMultiblock __instance, IWorldAccessor world,
        BlockSelection blockSel, ref bool __result, ref EnumHandling handling, ref string failureCode)
    {
        // A bed's footprint is BedFootprintPrefix's: vanilla asks this with the held head's offsets, whichever way the bed faces.
        if (!__result || __instance.block is BlockBed || !IsHostableId(__instance.block.BlockId)) return;

        var cells = new List<Block>();
        string? openPart = null;
        __instance.IterateOverEach(blockSel.Position, mpos =>
        {
            cells.Add(world.BlockAccessor.GetBlock(mpos));
            openPart ??= SidingWallBlock.OpenPartRefusal(world.BlockAccessor.GetBlockEntity<SidingWallEntity>(mpos));
            return true;
        });

        bool hosts = FootprintHosts(__instance.block.Variant["side"], cells);
        if (hosts && openPart == null) return;
        __result = false;
        handling = EnumHandling.PreventDefault;
        failureCode = hosts ? openPart! : "notenoughspace";
    }

    // More Inventorys' multi-cell blocks (racks, the clothing rack, the double crate, the large cabinet)
    // test each extra cell for air with GetBlockId in their own TryPlaceBlock, then set a filler there.
    private static void PatchRunCellChecks(Harmony harmony, ICoreAPI api)
    {
        if (api.ModLoader.GetMod("moreinventorys")?.Systems.FirstOrDefault()?.GetType().Assembly is not { } assembly) return;

        var transpiler = new HarmonyMethod(typeof(SidingModSystem), nameof(RunCellTranspiler));
        var parameterTypes = new[] { typeof(IWorldAccessor), typeof(IPlayer), typeof(ItemStack), typeof(BlockSelection), typeof(string).MakeByRefType() };
        foreach (var type in AccessTools.GetTypesFromAssembly(assembly).Where(t => t.IsSubclassOf(typeof(Block))))
        {
            var method = type.GetMethod(nameof(Block.TryPlaceBlock), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, parameterTypes, null);
            if (method != null) harmony.Patch(method, transpiler: transpiler);
        }
    }

    // Each GetBlockId(pos) gets the selection too, from TryPlaceBlock's fourth argument.
    internal static IEnumerable<CodeInstruction> RunCellTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var getBlockId = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetBlockId), new[] { typeof(BlockPos) });
        var cellId = AccessTools.Method(typeof(SidingModSystem), nameof(RunCellId));

        foreach (var instruction in instructions)
        {
            if (!instruction.Calls(getBlockId))
            {
                yield return instruction;
                continue;
            }
            yield return CodeInstruction.LoadArgument(4).MoveLabelsFrom(instruction);
            yield return new CodeInstruction(OpCodes.Call, cellId);
        }
    }

    // Butchering's table, finishing a carcass, breaks the cell above its middle and sets the bone pile there (#208).
    private static void PatchButcherTable(Harmony harmony, ICoreAPI api)
    {
        if (api.ModLoader.GetMod("butchering")?.Systems.FirstOrDefault()?.GetType().Assembly is not { } assembly) return;

        var table = assembly.GetType("Butchering.src.common.blockentity.BlockEntityButcherTable", throwOnError: true)!;
        harmony.Patch(AccessTools.Method(table, "processItem"), transpiler: new HarmonyMethod(typeof(SidingModSystem), nameof(CarcassTranspiler)));
    }

    // The break and the set each get the table too, from processItem's this.
    internal static IEnumerable<CodeInstruction> CarcassTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var breakBlock = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.BreakBlock), new[] { typeof(BlockPos), typeof(IPlayer), typeof(float) });
        var setBlock = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.SetBlock), new[] { typeof(int), typeof(BlockPos) });
        var carcassBreak = AccessTools.Method(typeof(SidingModSystem), nameof(CarcassBreak));
        var carcassSet = AccessTools.Method(typeof(SidingModSystem), nameof(CarcassSet));

        int breaks = 0, sets = 0;
        foreach (var instruction in instructions)
        {
            MethodInfo? replacement = instruction.Calls(breakBlock) ? carcassBreak : instruction.Calls(setBlock) ? carcassSet : null;
            if (replacement == null)
            {
                yield return instruction;
                continue;
            }
            if (replacement == carcassBreak) breaks++;
            else sets++;
            yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
            yield return new CodeInstruction(OpCodes.Call, replacement);
        }

        if ((breaks, sets) != (1, 1))
            throw new InvalidOperationException($"Expected one BreakBlock and one SetBlock in the butcher table's processItem, found {breaks} and {sets}.");
    }

    internal static void CarcassBreak(IBlockAccessor accessor, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier, BlockEntity table)
    {
        if (!IsSidingCell(table.Api, accessor, pos)) accessor.BreakBlock(pos, byPlayer, dropQuantityMultiplier);
    }

    // On a siding cell the bone pile's own drops go where the rest of the loot fell, so the player loses nothing.
    internal static void CarcassSet(IBlockAccessor accessor, int blockId, BlockPos pos, BlockEntity table)
    {
        if (!IsSidingCell(table.Api, accessor, pos))
        {
            accessor.SetBlock(blockId, pos);
            return;
        }
        if (table.Api.Side != EnumAppSide.Server) return;

        IWorldAccessor world = table.Api.World;
        foreach (ItemStack stack in world.GetBlock(blockId).GetDrops(world, pos, null) ?? Array.Empty<ItemStack>())
            world.SpawnItemEntity(stack, pos);
    }

    internal static bool IsSidingCell(ICoreAPI api, IBlockAccessor accessor, BlockPos pos)
        => accessor.GetBlock(pos) is SidingWallBlock or SidingFloorBlock || GuestWalls.GuestAt(api, pos) != null;

    // The block places only where every extra cell reads 0, so a free cell of the run reads 0 and
    // every other cell beside a wall, open air too, reads taken.
    internal static int RunCellId(IBlockAccessor accessor, BlockPos pos, BlockSelection blockSel)
    {
        int id = accessor.GetBlockId(pos);
        Block main = accessor.GetBlock(blockSel.Position);
        if (main is not SidingWallBlock) return id;

        bool openPartFilled = accessor.GetBlockEntity<SidingWallEntity>(pos)?.OpenPartFilled == true;
        return RunCellFree(main, blockSel.Position, accessor.GetBlock(pos), pos, openPartFilled) ? 0 : Math.Max(id, 1);
    }

    // ChunkTesselator.vars isn't public; ShiftTowardWall is called from transpiled IL, so it can't
    // take ___vars from Harmony the way GuestPanelPostfix does.
    private static readonly AccessTools.FieldRef<ChunkTesselator, TCTCache> VarsRef =
        AccessTools.FieldRefAccess<ChunkTesselator, TCTCache>("vars");

    // Transpiled onto ChunkTesselator.TesselateBlock right after it stores vars.finalZ (see
    // GapShiftTranspiler), so both plain JSON meshes and block-entity OnTesselation meshes -
    // everything reading vars.finalX/finalZ downstream - land on the panel a hosted block shifts to.
    internal static void ShiftTowardWall(ChunkTesselator tesselator, Block block)
    {
        if (!IsHostableId(block.BlockId) && !IsHangerId(block.BlockId)) return;

        var vars = VarsRef(tesselator);
        var pos = new BlockPos(vars.posX, vars.posY, vars.posZ, vars.dimension);
        var (dx, dz) = GapShiftAt(pos, block);
        vars.finalX += (float)dx;
        vars.finalY += (float)HangShiftAt(pos, block);
        vars.finalZ += (float)dz;
    }

    // A guest wall gets no TesselateBlock call of its own (the chunk holds its host's id), so its
    // panel rides in after the host's, through the JSON tesselator's helper and the same TCTCache,
    // pointed briefly at the wall at the unshifted position and restored for the next block.
    internal static void GuestPanelPostfix(ChunkTesselator __instance, TCTCache ___vars, ClientMain ___game, Block block)
    {
        if (!IsHostableId(block.BlockId) || capi == null) return;

        var pos = new BlockPos(___vars.posX, ___vars.posY, ___vars.posZ, ___vars.dimension);
        SidingWallEntity? guest = GuestWalls.GuestAt(capi, pos);
        if (guest == null) return;

        Block hostBlock = ___vars.block;
        int hostBlockId = ___vars.blockId;
        float hostFinalX = ___vars.finalX, hostFinalY = ___vars.finalY, hostFinalZ = ___vars.finalZ;
        EnumChunkRenderPass hostRenderPass = ___vars.RenderPass;
        int hostVertexFlags = ___vars.VertexFlags;
        try
        {
            ___vars.block = guest.Block;
            ___vars.blockId = guest.Block.BlockId;
            ___vars.finalX = ___vars.lx;
            ___vars.finalY = ___vars.ly;
            ___vars.finalZ = ___vars.lz;
            ___vars.RenderPass = guest.Block.RenderPass;
            ___vars.VertexFlags = guest.Block.VertexFlags.All;
            guest.OnTesselation(__instance.jsonTesselator.helper, ___game.TesselatorManager.Tesselator);
        }
        finally
        {
            ___vars.block = hostBlock;
            ___vars.blockId = hostBlockId;
            ___vars.finalX = hostFinalX;
            ___vars.finalY = hostFinalY;
            ___vars.finalZ = hostFinalZ;
            ___vars.RenderPass = hostRenderPass;
            ___vars.VertexFlags = hostVertexFlags;
        }
    }

    // What HostChangePrefix does with a guest once it sees the new block written into the chunk.
    internal enum HostChange { Restore, Keep, Drop }

    internal static HostChange ClassifyHostChange(Block newBlock, Block guestWallBlock, bool[]? hostable)
    {
        if (newBlock.BlockId == 0 || newBlock.IsReplacableBy(guestWallBlock)) return HostChange.Restore;
        if (hostable != null && newBlock.BlockId < hostable.Length && hostable[newBlock.BlockId]) return HostChange.Keep;
        return HostChange.Drop;
    }

    // Only player physics steps through the smooth finder; creatures use FindSteppableCollisionBox,
    // which still reads canStep, so a wall stays a fence to animals (0044) and a step climbable (0047).
    internal static bool PlayerCanStep(Block block) => block.CanStep || block is SidingWallBlock;

    internal static IEnumerable<CodeInstruction> PlayerStepTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var canStep = AccessTools.Field(typeof(Block), nameof(Block.CanStep));
        var playerCanStep = AccessTools.Method(typeof(SidingModSystem), nameof(PlayerCanStep));

        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (!instruction.LoadsField(canStep))
            {
                yield return instruction;
                continue;
            }
            replaced++;
            yield return new CodeInstruction(OpCodes.Call, playerCanStep).MoveLabelsFrom(instruction);
        }

        if (replaced != 2)
            throw new InvalidOperationException($"Expected two Block.CanStep reads in FindSteppableCollisionboxSmooth, found {replaced}.");
    }

    // Vanilla's burnout deletes the fuel block outright; a wall or floor with a layer to lose keeps
    // the block and loses the layer, and the fire just goes out.
    internal static void BurnLayerPrefix(BEBehaviorBurning __instance, ref bool consumeFuel)
    {
        BlockPos? fuelPos = __instance.FuelPos;
        if (!consumeFuel || fuelPos == null || fuelPos == __instance.FirePos) return;

        var world = __instance.Api.World;
        bool burntLayer = world.BlockAccessor.GetBlock(fuelPos) switch
        {
            SidingWallBlock wall => wall.TryBurnLayer(world, fuelPos),
            SidingFloorBlock floor => floor.TryBurnLayer(world, fuelPos),
            _ => false,
        };
        if (burntLayer) consumeFuel = false;
    }

    // BreakAllDecorFast runs on every solid-block SetBlock (BlockAccessorBase.SetSolidBlockInternal,
    // plus the bulk and movable accessors), with the new id already written into the chunk and the
    // old block's OnBlockRemoved still to come - the one place that sees every way a hosted cell can
    // change, without having to patch every tool that can break or place over one.
    internal static void HostChangePrefix(WorldChunk __instance, IWorldAccessor world, BlockPos pos)
    {
        if (world.Api is ICoreClientAPI capi)
        {
            // The server's record is a mod channel packet, which a client handles after the host
            // block's own SetBlock, so until then it would draw the furniture with no panel beside
            // it (#65). The wall's entity is still here, so the client records the guest itself.
            if (GuestWalls.GuestAt(capi, __instance, pos) == null
                && __instance.GetLocalBlockEntityAtBlockPos(pos) is SidingWallEntity hosted
                && IsHostableId(world.BlockAccessor.GetBlock(pos, BlockLayersAccess.Solid).BlockId))
                GuestWalls.SetOnClient(capi, pos, GuestWalls.Encode(hosted));
            return;
        }
        var guest = GuestWalls.GuestAt(world.Api, __instance, pos);
        if (guest == null)
        {
            // A hostable block replacing a wall - from a click on the panel, on the floor in the
            // gap, a sneak-placement or ground storage alike (SidingWallBlock.IsReplacableBy lets
            // them all through). The wall's entity is still in place here, since its OnBlockRemoved
            // only runs after this prefix, so its state becomes the guest's.
            if (__instance.GetLocalBlockEntityAtBlockPos(pos) is SidingWallEntity wall
                && world.BlockAccessor.GetBlock(pos, BlockLayersAccess.Solid).BlockId is var hostId && IsHostableId(hostId))
            {
                // A step is never kept, nor a deck over a block that does not fit under it. TryHost and DeckedCellPostfix
                // refuse every placement path we know of; anything else that gets here drops it rather than losing it.
                if ((wall.Step != null || (wall.Deck != null && !IsUnderDeckId(hostId))) && wall.Block is SidingWallBlock decked)
                {
                    var openPartDrops = SidingWallBlock.ComputeDrops(
                        null, null, null, null, null, wall.Deck,
                        decked.Attributes["Framings"], decked.Attributes["Infills"], decked.Attributes["Finishes"], wall.Step,
                        wall.DeckInfill, wall.DeckFront, wall.DeckBack, decked.Variant["layout"],
                        tileLists: SidingWallBlock.TileStyles((wall.DeckFront, wall.DeckFrontStyle), (wall.DeckBack, wall.DeckBackStyle)));
                    foreach (var stack in decked.ResolveDrops(world, openPartDrops, 1f)) world.SpawnItemEntity(stack, pos);
                    wall.Deck = null;
                    wall.DeckInfill = null;
                    wall.DeckInfillUnmerged = null;
                    wall.DeckFront = null;
                    wall.DeckBack = null;
                    wall.DeckFrontStyle = null;
                    wall.DeckBackStyle = null;
                    wall.LegacyDeck = false;
                    wall.Step = null;
                    wall.StepOrientation = null;
                }
                GuestWalls.Set(world, __instance, pos, GuestWalls.Encode(wall));
            }
            return;
        }

        Block newBlock = world.BlockAccessor.GetBlock(pos, BlockLayersAccess.Solid);

        switch (ClassifyHostChange(newBlock, guest.Block, Hostable))
        {
            case HostChange.Restore:
                // Not here: the old host's OnBlockRemoved (a chest dropping its contents) runs right
                // after this prefix returns, and would otherwise fire against the wall. A player's
                // break restores in NeighbourUpdatePrefix, before any neighbour is told; this
                // callback covers every other way a host goes (explosions, other mods). It keeps its own
                // copy of pos: vanilla's Multiblock removal passes one BlockPos it moves on to each cell.
                var restorePos = pos.Copy();
                world.RegisterCallback(_ => RestoreGuestWall(world, restorePos), 0);
                break;
            case HostChange.Drop:
                DropGuest(world, __instance, pos, guest);
                break;
            case HostChange.Keep:
                break;
        }
    }

    // The guest's layers drop as items and its record goes, the host staying.
    internal static void DropGuest(IWorldAccessor world, IWorldChunk chunk, BlockPos pos, SidingWallEntity guest, float dropQuantityMultiplier = 1f)
    {
        if (guest.Block is SidingWallBlock guestWall)
        {
            foreach (var stack in guestWall.ResolveDrops(world, guestWall.DropsOf(guest), dropQuantityMultiplier)) world.SpawnItemEntity(stack, pos);
        }
        GuestWalls.Set(world, chunk, pos, null);
    }

    // The server runs TriggerNeighbourBlocksUpdate straight after a player's break completes, so
    // restoring here means no neighbour - a torch on the far side, the water beside it - ever sees
    // the cell as air, and the client gets the wall back in the same tick instead of flashing empty.
    internal static void NeighbourUpdatePrefix(ServerMain __instance, BlockPos pos) => RestoreGuestWall(__instance, pos);

    // The client predicts a break by setting air itself, then runs its own TriggerNeighbourBlocksUpdate
    // (ClientMain.OnPlayerTryDestroyBlock), so it predicts the restore too instead of drawing an empty
    // cell until the server's wall arrives (#58).
    internal static void ClientNeighbourUpdatePrefix(ClientMain __instance, BlockPos pos) => RestoreGuestWall(__instance, pos);

    // A lantern or oil lamp picked up by right-click leaves through RightClickPickup, which sets air
    // and only queues the neighbour update, so clients would be sent the empty cell a tick before the wall.
    internal static void PickedUpHostPostfix(IWorldAccessor world, BlockSelection blockSel) => RestoreGuestWall(world, blockSel.Position);

    // IsReplacableBy answers two questions for vanilla. CanPlaceBlock and the server's placement check
    // ask it of the cell a block is going into, and a wall says yes to anything hostable so it can
    // take the wall's cell. The client's OnBlockBuild asks it of the block the player clicked, to
    // decide whether the click places into that cell or the one beyond the face, and there a wall
    // says no except on its open side's inner face: a torch on a wall's outer face, a chest on its
    // top, belong past the face, while a torch on the inner face hangs in the wall's own cell.
    // TryHost takes that inner-face click too, but only with no saw in the off hand.
    internal static bool ClickedIsReplacableBy(Block clicked, Block placing, BlockSelection blockSel)
        => (clicked is not SidingWallBlock
                || SidingWallBlock.HostsClick(clicked.Variant["layout"], clicked.Variant["side"], blockSel.Face))
            && clicked.IsReplacableBy(placing);

    internal static IEnumerable<CodeInstruction> BlockBuildTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var isReplacableBy = AccessTools.Method(typeof(Block), nameof(Block.IsReplacableBy));
        var clicked = AccessTools.Method(typeof(SidingModSystem), nameof(ClickedIsReplacableBy));

        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (!instruction.Calls(isReplacableBy))
            {
                yield return instruction;
                continue;
            }
            replaced++;
            yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
            yield return new CodeInstruction(OpCodes.Call, clicked);
        }

        if (replaced != 1)
            throw new InvalidOperationException($"Expected exactly one Block.IsReplacableBy call in SystemMouseInWorldInteractions.OnBlockBuild, found {replaced}.");
    }

    // Sneak-clicking a floor's top face sets a pot, a crock or any other ground-storable item down as
    // a groundstorage block, but only into a cell whose block has Replaceable >= 6000 - never a wall.
    // Into a wall's cell it goes the same way, through BlockGroundStorage.CreateStorage, and
    // HostChangePrefix makes the wall its guest. Every other case is left to vanilla.
    internal static bool GroundStorageIntoWallPrefix(EntityAgent byEntity, BlockSelection blockSel,
        ref EnumHandHandling handHandling, ref EnumHandling handling)
    {
        IWorldAccessor? world = byEntity?.World;
        if (world == null || blockSel == null || !byEntity!.Controls.ShiftKey || blockSel.Face != BlockFacing.UP) return true;
        if (world.BlockAccessor.GetBlock(blockSel.Position.UpCopy()) is not SidingWallBlock wall || wall.Variant["layout"] == "diagonal") return true;
        if (world.BlockAccessor.GetBlockEntity<SidingWallEntity>(blockSel.Position.UpCopy())?.OpenPartFilled == true) return true;
        if (world.GetBlock(new AssetLocation("groundstorage")) is not BlockGroundStorage storage || !IsHostableId(storage.BlockId)) return true;
        if (byEntity is not EntityPlayer entityPlayer || world.PlayerByUid(entityPlayer.PlayerUID) is not { } player) return true;
        if (!world.BlockAccessor.GetBlock(blockSel.Position).CanAttachBlockAt(world.BlockAccessor, storage, blockSel.Position, BlockFacing.UP)) return true;
        if (!storage.CreateStorage(world, blockSel, player)) return true;

        handHandling = EnumHandHandling.PreventDefault;
        handling = EnumHandling.PreventSubsequent;
        return false;
    }

    // Re-checks the cell and the guest first: the cell may have taken another hostable block, and
    // the deferred callback may outlive the guest. Clears the guest before SetBlock, or
    // HostChangePrefix would see the restored wall's own SetBlock over a guest and drop its layers.
    // The client only predicts: it keeps its record, which the server's packet clears, or which a
    // refused break needs to draw the panel beside the host the server sends back. The server tells
    // clients of the cleared record only after its SetBlock has gone out, so a client building the
    // wall from that SetBlock still has the record to fill it from (SidingWallEntity.Initialize).
    private static void RestoreGuestWall(IWorldAccessor world, BlockPos pos)
    {
        // A corrupted UpdatedBlocks queue dequeues null (#128); vanilla's body catches that, but the prefix runs before its try.
        if (pos == null) return;
        IWorldChunk? chunk = world.BlockAccessor.GetChunkAtBlockPos(pos);
        if (chunk == null) return;
        var guest = GuestWalls.GuestAt(world.Api, chunk, pos);
        if (guest == null) return;
        Block current = world.BlockAccessor.GetBlock(pos, BlockLayersAccess.Solid);
        if (ClassifyHostChange(current, guest.Block, Hostable) != HostChange.Restore) return;

        // A hatch's ladder layer becomes the cell's host again, the wall staying its guest.
        if (guest.Ladder != null && world.GetBlock(new AssetLocation(guest.Ladder)) is { BlockId: not 0 } ladder && IsHostableId(ladder.BlockId))
        {
            if (world.Side == EnumAppSide.Client)
            {
                world.BlockAccessor.SetBlock(ladder.BlockId, pos);
                return;
            }

            GuestWalls.GuestRecord kept = GuestWalls.WithLadder(guest, null);
            GuestWalls.Set(world, chunk, pos, kept, sync: false);
            world.BlockAccessor.SetBlock(ladder.BlockId, pos);
            GuestWalls.Sync(pos, kept);
            return;
        }

        if (world.Side == EnumAppSide.Client)
        {
            world.BlockAccessor.SetBlock(guest.Block.BlockId, pos);
            return;
        }

        GuestWalls.Set(world, chunk, pos, null, sync: false);
        world.BlockAccessor.SetBlock(guest.Block.BlockId, pos);
        GuestWalls.Sync(pos, null);

        // The fresh entity starts with no infill, so relight and redraw it exactly as a saw would
        // when laying infill onto a bare frame (OnInfillChanged), instead of duplicating that here.
        if (guest.Block is SidingWallBlock wallBlock
            && world.BlockAccessor.GetBlockEntity<SidingWallEntity>(pos) is { } entity)
        {
            var tree = new TreeAttribute();
            guest.ToTreeAttributes(tree);
            entity.FromTreeAttributes(tree, world);
            wallBlock.OnInfillChanged(world, entity, pos, 0);
        }
    }

    // CollectibleObject.api is protected, and set to whichever side owns this Block instance, so a
    // guest lookup off a block that came with no world reference still reads the right side's data.
    internal static readonly AccessTools.FieldRef<CollectibleObject, ICoreAPI> ApiRef =
        AccessTools.FieldRefAccess<CollectibleObject, ICoreAPI>("api");

    // A trunk's filler draws nothing and takes the trunk's boxes, mirrored, so it shifts by the
    // trunk's inset rather than by its own default cube's. A More Inventorys filler does the same
    // through its block entity, which names its main block only a tick after it is set.
    internal static Block ShiftSource(IBlockAccessor accessor, BlockPos pos, Block block)
    {
        if (block is BlockMultiblock filler) return accessor.GetBlock(pos.AddCopy(filler.OffsetInv));
        if (MainPosByBlock is not { } readers || block.BlockId >= readers.Length || readers[block.BlockId] is not { } reader) return block;
        if (accessor.GetBlockEntity(pos) is not { } entity || reader.GetValue(entity) is not BlockPos mainPos) return block;

        var main = accessor.GetBlock(mainPos);
        return IsHostableId(main.BlockId) ? main : block;
    }

    // The getter rebuilds the position from Pos on every call, so shifting it in place is safe.
    internal static void BedSeatPostfix(BlockEntityBed __instance, EntityPos __result)
    {
        if (__result == null) return;
        var (dx, dz) = GapShiftAt(__instance.Pos, __instance.Block);
        __result.X += dx;
        __result.Z += dz;
    }

    // Getting up tries each cell beside the bed's head, then its feet, and takes the first the sleeper's
    // box fits in. Past a thin wall's panel the cell is open, so it fits; a step across a panel counts
    // as a collision instead.
    internal static bool BedExitBlocked(CollisionTester tester, IBlockAccessor accessor, Cuboidf box, Vec3d pos,
        bool alsoCheckTouch, BlockEntityBed bed)
    {
        if (tester.IsColliding(accessor, box, pos, alsoCheckTouch)) return true;

        var (from, dir) = BedExitStep(bed.Pos, bed.Block.Variant["side"], pos);
        if (dir == null) return false;

        return StepCrossesPanel(SidingWallBlock.WallAt(accessor, from)?.wall, SidingWallBlock.WallAt(accessor, from.AddCopy(dir))?.wall, dir);
    }

    // Which bed cell a spot sits beside, and the step out to it. Only the head's four neighbours are one
    // cell from the head; every other spot is beside the feet, including the head cell itself.
    internal static (BlockPos from, BlockFacing? dir) BedExitStep(BlockPos head, string bedSide, Vec3d spot)
    {
        var from = head.Copy();
        int dx = (int)Math.Floor(spot.X) - from.X, dz = (int)Math.Floor(spot.Z) - from.Z;
        if (Math.Abs(dx) + Math.Abs(dz) != 1)
        {
            var toFeet = BlockFacing.FromCode(bedSide);
            from.Add(toFeet);
            dx -= toFeet.Normali.X;
            dz -= toFeet.Normali.Z;
        }
        return (from, BlockFacing.FromNormal(new Vec3i(dx, 0, dz)));
    }

    // A step crosses a panel on the face it leaves by, or on the face of the cell it lands in.
    internal static bool StepCrossesPanel(SidingWallBlock? from, SidingWallBlock? to, BlockFacing dir)
        => (from != null && SidingWallBlock.ClaimsFace(from.Variant["layout"], from.Variant["side"], dir.Code))
            || (to != null && SidingWallBlock.ClaimsFace(to.Variant["layout"], to.Variant["side"], dir.Opposite.Code));

    internal static IEnumerable<CodeInstruction> BedExitTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var isColliding = AccessTools.Method(typeof(CollisionTester), nameof(CollisionTester.IsColliding),
            new[] { typeof(IBlockAccessor), typeof(Cuboidf), typeof(Vec3d), typeof(bool) });
        var blocked = AccessTools.Method(typeof(SidingModSystem), nameof(BedExitBlocked));

        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (!instruction.Calls(isColliding))
            {
                yield return instruction;
                continue;
            }
            replaced++;
            yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
            yield return new CodeInstruction(OpCodes.Call, blocked);
        }

        if (replaced != 2)
            throw new InvalidOperationException($"Expected two CollisionTester.IsColliding calls in BlockEntityBed.DidUnmount, found {replaced}.");
    }

    // Vanilla's own feet-to-head step (BlockBed.OnBlockInteractStart); null for anything but a bed's feet.
    internal static BlockPos? BedHeadPos(Block block, BlockPos pos)
        => block is BlockBed && block.Variant["part"] == "feet"
            ? pos.AddCopy(BlockFacing.FromCode(block.Variant["side"]).Opposite)
            : null;

    // How far a hosted block at pos shifts off its guest's panel; zero for anything not hosted.
    internal static (double dx, double dz) GapShiftAt(BlockPos pos, Block block)
    {
        if (!IsHostableId(block.BlockId)) return (0, 0);

        ICoreAPI? api = ApiRef(block);
        if (api == null) return (0, 0);

        var guest = GuestWalls.GuestAt(api, pos) ?? (block is BlockBed or BlockMultiblock ? BedGuest(api, pos, block) : null);
        if (guest?.Block is not SidingWallBlock wall) return (0, 0);

        return FaceShiftByBlock![ShiftSource(api.World.BlockAccessor, pos, block).BlockId] is { } shifts ? ShiftOff(wall, shifts) : (0, 0);
    }

    // A bed shifts as one by whichever of its cells holds a guest, or it splits at the seam: head-on
    // the feet stand on open floor, and a double bed's head can stand in the room with only its fillers in the wall.
    private static SidingWallEntity? BedGuest(ICoreAPI api, BlockPos pos, Block block)
        => BedCells(api.World.BlockAccessor, pos, block).Select(cell => GuestWalls.GuestAt(api, cell)).FirstOrDefault(found => found != null);

    // Kept out of GapShiftAt, where a lambda's captures would be built on every call, a block that hosts nothing included.
    private static (double dx, double dz) ShiftOff(SidingWallBlock wall, double[] shifts)
    {
        string layout = wall.Variant["layout"], side = wall.Variant["side"];
        IEnumerable<string> claimed = layout == "cornerin" ? SidingWallBlock.PostFaces(side) : HorizontalFaces.Where(face => SidingWallBlock.ClaimsFace(layout, side, face));
        return Combine(claimed, face => shifts[HorizontalFaceIndex[face]]);
    }

    // Inserts the ShiftTowardWall call right after vars.finalZ = vars.lz is set (the int lz widens
    // to float via conv.r4 first), the anchor Place On Slabs uses for its vertical offset.
    // RandomDrawOffset stores to finalZ further down, so the anchor also checks the value came from vars.lz.
    internal static IEnumerable<CodeInstruction> GapShiftTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var lzField = AccessTools.Field(typeof(TCTCache), nameof(TCTCache.lz));
        var finalZField = AccessTools.Field(typeof(TCTCache), nameof(TCTCache.finalZ));
        var shiftMethod = AccessTools.Method(typeof(SidingModSystem), nameof(ShiftTowardWall));

        var list = instructions.ToList();
        int inserted = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (i < 2 || !list[i].StoresField(finalZField)
                || list[i - 1].opcode != OpCodes.Conv_R4 || !list[i - 2].LoadsField(lzField)) continue;
            inserted++;
            list.InsertRange(i + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, shiftMethod),
            });
            break;
        }

        if (inserted != 1)
            throw new InvalidOperationException($"Expected exactly one vars.finalZ = vars.lz store to follow, found {inserted}.");

        return list;
    }

    // The server's CurrentBlockSelection is its own raytrace; the break packet's face only reaches this event.
    public override void StartServerSide(ICoreServerAPI api)
    {
        GuestWalls.StartServerSide(api);
        SidingModePicker.StartServerSide(api);

        // A guest whose host went without the cell restoring it stays invisible until the cell next
        // changes (#64), so every load re-checks. A tick later, once the column is in the map.
        api.Event.ChunkColumnLoaded += (coord, chunks) =>
        {
            for (int chunkY = 0; chunkY < chunks.Length; chunkY++)
                foreach (var (pos, _) in GuestWalls.GuestsIn(api, chunks[chunkY], coord.X, chunkY, coord.Y))
                    api.World.RegisterCallback(_ => RestoreGuestWall(api.World, pos), 0);
        };

        api.Event.BreakBlock += (IServerPlayer _, BlockSelection blockSel, ref float _, ref EnumHandling _) =>
        {
            // Only a siding block's OnBlockBroken, or a roof's (PanelInteractionPatches), clears it, so set for any other block it outlives the break.
            if (api.World.BlockAccessor.GetBlock(blockSel.Position) is var block && (block is SidingWallBlock or SidingFloorBlock || IsRoofId(block.BlockId)))
                SidingWallBlock.ServerBreakSelection = blockSel;
        };

        api.ChatCommands.Create("sidingroom")
            .WithDescription("Prints the room counts and light level at the player's feet")
            .RequiresPrivilege(Privilege.controlserver)
            .RequiresPlayer()
            .HandleWith(args =>
            {
                var pos = args.Caller.Player.Entity.Pos.AsBlockPos;
                var room = api.ModLoader.GetModSystem<RoomRegistry>().GetRoomForPosition(pos);
                var light = api.World.BlockAccessor.GetLightLevel(pos, EnumLightLevelType.OnlySunLight);
                return TextCommandResult.Success(
                    $"cooling {room.CoolingWallCount}, warm {room.NonCoolingWallCount}, " +
                    $"sky {room.SkylightCount}/{room.SkylightCount + room.NonSkylightCount}, " +
                    $"exits {room.ExitCount}, small {room.IsSmallRoom}, light {light} (sun {api.World.SunBrightness})");
            });
    }

    public override void AssetsFinalize(ICoreAPI api)
    {
        base.AssetsFinalize(api);
        BuildHostableTable(api);

        foreach (var item in api.World.Items.Where(i => TileFill.IsTile(i?.Code)))
            item.CollectibleBehaviors = TileFill.BeforeGroundStorable(item.CollectibleBehaviors, item);

        // Server side only from here: the client receives the expanded block attributes with the block list (decision 0010).
        if (api.Side != EnumAppSide.Server) return;

        // Set here, not by a JSON patch on storageFlags, which fails once another mod has moved or dropped the key (#123).
        foreach (var item in api.World.Items.Where(i => SidingWallBlock.IsBuildSignal(i?.Code)))
            item.StorageFlags |= EnumItemStorageFlags.Offhand;

        foreach (var item in api.World.Items.Where(i => i?.CollectibleBehaviors?.Any(behavior => behavior is PlaceWallFrame) == true))
            item.CollectibleBehaviors = PlaceWallFrame.AfterGroundStorable(item.CollectibleBehaviors);

        // A hatch joins a ladder's cell, not the cell past the clicked face, which the server would otherwise test and
        // refuse when it holds a floor (#138). Each checks its own target: a trapdoor for air, a ladder through CanPlaceBlock.
        foreach (var block in api.World.Blocks.Where(b => b != null && (b.HasBehavior<BlockBehaviorTrapDoor>() || b.HasBehavior<BlockBehaviorLadder>())))
        {
            block.Attributes ??= new JsonObject(new JObject());
            block.Attributes.Token!["ignoreServerReplaceableTest"] = true;
        }

        var candidates = api.World.Items.Where(i => i?.Code != null)
            .Select(i => ("item", i.Code, (IDictionary<string, string>)i.Variant))
            .Concat(api.World.Blocks.Where(b => b?.Code != null)
                .Select(b => ("block", b.Code, (IDictionary<string, string>)b.Variant)))
            .ToList();

        var shared = api.Assets.Get(new AssetLocation("vssiding", "config/materials.json")).ToObject<JObject>();
        var expanded = new Dictionary<string, JsonObject>();
        foreach (var block in api.World.Blocks.Where(b => b is SidingWallBlock or SidingFloorBlock))
        {
            var own = (JObject)block.Attributes.Token;
            var key = own.ToString(Newtonsoft.Json.Formatting.None);
            if (!expanded.TryGetValue(key, out var result))
            {
                var attributes = MaterialFamilies.MergeShared(shared, own);
                foreach (var (familiesKey, materialsKey) in new[] { ("FramingFamilies", "Framings"), ("InfillFamilies", "Infills"), ("FinishFamilies", "Finishes") })
                {
                    if (attributes[familiesKey] is not JObject families) continue;
                    attributes[materialsKey] = MaterialFamilies.Expand(families, attributes[materialsKey] as JObject ?? new JObject(), candidates,
                        message => api.Logger.Warning("{0}: {1}", block.Code, message));
                    attributes.Remove(familiesKey);
                }
                expanded[key] = result = new JsonObject(attributes);
            }
            block.Attributes = result;
        }
    }
}
