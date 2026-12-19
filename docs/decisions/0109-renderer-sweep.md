# 0109 — Every block renderer is swept for the off-panel shift

- Status: Accepted
- Created: 2026-12-18
- Reflects: issue #209; branch `209-renderer-shift`; `SidingModSystem.LoadedTypes`, `RendererPosField`, `BlockRendererMethods`, `IsShiftAnchor`, `RendererMatrixTranspiler`, `ShiftMatrix`, `ShiftEntityMatrix`, `LightSwaps`, `HostedLightRGBsAt`, `HostedStandardShader`, `OpenSideLightAt`; `GapShiftRendererPatchTests`; `HotPathAllocationTests.AnUnhostedCellsLightAllocatesNothingPastItsAccessorCalls`; every `IRenderer` in decompiled vanilla 1.22.7 `VSSurvivalMod` and `VSEssentials`, and `RenderAPIGame.PreparedStandardShader` (`VintagestoryLib`); decisions 0035 and 0101

## Summary
Every loaded block renderer, vanilla or another mod's, is found by its shape at startup and patched to draw a hosted block off the panel and light it from the open side, in place of a hand-kept list of three.

## Context
A player reported an ingot mold against a Siding wall drawing its molten metal beside the mold (#209).
The mold is hosted in the wall's cell (decision 0035), and the `TesselateBlock` transpiler shifts its chunk mesh off the panel.
Vanilla draws the metal through `IngotMoldRenderer`, which builds its model matrix as `ModelMat.Identity().Translate(pos - camera)` from the whole-block `pos`, so that matrix never takes the shift.
`SidingModSystem` already patched the same translation in three renderers, the firepit's contents, the pot in a firepit and the sign, named in a list.
Each entry followed a report, so the list grew one bug at a time and could never reach another mod's renderer.

## Design

**The filter.**
A type is swept when it implements `IRenderer`, declares its own `OnRenderFrame(float, EnumRenderStage)`, and that method calls `Matrixf.Identity()`.
It must also have exactly one `BlockPos` instance field, inherited ones counted, or none and exactly one field holding a `BlockEntity`, whose `Pos` field it draws at (`RendererPosField`).
Every vanilla block renderer has that shape, and none of the cloud, entity, weather or measuring-rope renderers does.
`StartClientSide` runs the filter over every type of every assembly loaded in the app domain, through the guest-wall patches' `SafeGetTypes`: an assembly whose types fail to load (`ReflectionTypeLoadException`) keeps the ones that did, and one that throws anything else is skipped.
It runs on the client alone: `ModCompilationContext` compiles a source-code mod once per side into separate assemblies, and in singleplayer `Start` applies its patches once, from whichever side starts first, so a sweep there would patch the server's copy of such a mod's renderers while the client draws with its own.
A type whose patch fails is logged by name and the sweep goes on.

**The vanilla set is 18 renderers.**
FirepitContentsRenderer, PotInFirepitRenderer, BlockEntitySignRenderer, IngotMoldRenderer, ToolMoldRenderer, ForgeContentsRenderer, AnvilWorkItemRenderer, AnvilPartRenderer (field `beAnvil`), ResonatorRenderer, BlockEntitySignPostRenderer, GroundStorageRenderer (field `groundStorage`, used once items pass 500°C), QuernTopRenderer, HelveHammerRenderer, FruitpressContentsRenderer, BloomeryContentsRenderer, KnappingRenderer, ClayFormRenderer and ChestLabelRenderer.
`GapShiftRendererPatchTests` pins the set as one assert, so a game update that adds, renames or reshapes one fails the test.
A text search of the decompile for `IRenderer` misses `ChestLabelRenderer`: it subclasses `BlockEntitySignRenderer` without naming the interface, overrides `OnRenderFrame`, and draws a labelled chest's label at the inherited `pos`.
Reflection over the assemblies counts inherited interfaces and fields, and finds it.
`VintagestoryLib`'s one renderer of this shape, `SystemRenderInsideBlock`, is a `ClientSystem` registering a delegate, not an `IRenderer`, and is not swept.

**Where the shift goes.**
The transpiler inserts `ShiftMatrix` after every anchor, translating the matrix by `GapShiftAt` at the renderer's position, with the block read through the static `capi`, so a renderer needs no `api` field of its own.
Translations commute, so shifting first moves everything the renderer then draws at that position.
An anchor is a `Matrixf.Identity()` call, or a `Matrixf.Set(float[])` whose argument is `IRenderAPI.CameraMatrixOriginf`.
The second is how the anvil, knapping and clay form start their recipe outlines (`ModelMat.Set(render.CameraMatrixOriginf).Translate(pos - camera)`), so each wireframe shifts with the work it outlines.
Every other `Set` is left alone: `HelveHammerRenderer`'s shadow matrix is `shadowMvpMat.Set(CurrentProjectionMatrix)...Mul(ModelMat.Values)`, which multiplies in a model matrix already shifted, and shifting it again would move the shadow twice as far.
The outlines are built in a private `RenderRecipeOutLine()` that `OnRenderFrame` calls, so the transpiler goes on every instance method a swept type declares that holds an anchor, not only `OnRenderFrame` (`BlockRendererMethods`).
In vanilla that adds the three `RenderRecipeOutLine`s, each read in the decompile to translate from the renderer's position; the test pins the list of patched methods.
A block-entity renderer whose entity is null at render time is not shifted that frame (`ShiftEntityMatrix`), rather than throwing every frame.

**The light swap.**
A hosted cell's own stored light can read dark while its open side is lit, which drew 0101's open hatch black.
The same transpiler swaps each swept method's `IBlockAccessor.GetLightRGBs`, by coordinates or by `BlockPos`, for `HostedLightRGBs` or `HostedLightRGBsAt`, 0101's open-side answer.
The signpost and the pot in a firepit read no light themselves: `PreparedStandardShader(x, y, z)` (`RenderAPIGame`) seeds the shader's `RgbaLightIn` from the cell's light.
That call is swapped for `HostedStandardShader`, which in a hosted cell overwrites the seed from the open side, times `colorMul` as vanilla does.
A test checks that no method of the 18 keeps an unswapped light call.
Another fakes a sealed guest and checks that both paths return the open side's light, never the light behind the panel.

**A renderer that never hosts is left as it was.**
Outside a hosted cell `GapShiftAt` returns (0, 0) and `ShiftMatrix` hands back the matrix untouched, `HostedLightRGBs` returns the cell's own light, and `HostedStandardShader` returns the shader as vanilla prepared it.
So the sweep can patch a renderer no list or test names: the patched method differs from vanilla only in a cell that hosts a Siding wall.
The light reads run every frame for every swept renderer, so the hostable-id check reads `GetBlockRaw` before any `BlockPos` is built, and an unhosted cell allocates nothing (`HotPathAllocationTests`).

**Other mods' renderers are covered without a list.**
A mod's renderer of the same shape is swept with no entry anywhere, as the three-entry list never could be.

## Alternatives considered
- **Add the ingot and tool molds to the list.** Fixes #209 and leaves the forge, anvil, quern, ground storage and the rest to be found one report at a time, and every other mod's renderer never.
- **The shift alone, the light unchanged.** A swept renderer in a sealed guest's cell would draw in the right place but as dark as 0101's hatch.
- **Every `Matrixf.Set` as an anchor.** Shifts the helve hammer's shadow twice.
- **`OnRenderFrame` alone patched.** Leaves the anvil's, knapping's and clay form's outlines where the unshifted block would be.

## Consequences & open questions
- The sweep misses a renderer that keeps its position in a property or a local, has two `BlockPos` fields, or never calls `Matrixf.Identity()` in its own `OnRenderFrame`; `AnimatableRenderer` starts from `Mat4f.Identity` and keeps its own patch from 0101.
- In another mod's renderer, a method outside `OnRenderFrame` is patched on its anchor alone, without the reading each vanilla one had; one that starts a matrix somewhere other than the renderer's position would be shifted wrongly in a hosted cell.
- A game update that changes a vanilla renderer fails the pinned set or method list, which is the prompt to read it again.
- Every client start reflects over every loaded type and reads the IL of each candidate's `OnRenderFrame`; a dedicated server skips it, and the cost is not timed.
- Checked by the unit tests, and in a singleplayer game on 2026-12-18: an ingot mold and an anvil's work item hosted in a wall draw in place, a lantern on the open side lights the mold at night while one behind the panel does not, and the client log shows no skipped patch.
- The renderers that draw at a block entity's position (`ShiftEntityMatrix`: hot ground storage, anvil parts) are not yet looked at in game.
