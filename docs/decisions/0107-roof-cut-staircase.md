# 0107 — A wall under a roof draws as a voxel staircase

- Status: Accepted
- Created: 2026-11-30
- Supersedes only the mesh cut in 0106 (`ClipMesh` and `Caps`).
- Reflects: issue #198 (Vintage Story 1.22.7, Siding 1.7.0, Roofing 2.1.1); branch `198-roof-cut-staircase`; the decompiled 1.22 client's `ClientPlatformWindows.UpdateSSBOMesh`, the `FaceData` constructor, `chunkopaque.vsh` and `ClientProgram`'s `AllowSSBOs`; `RoofCut.Staircase`, `StairsOf`, `Filled`, `SubBox`, `UvLayout`; `SidingWallEntity.Tesselate`; `SidingWallBlock.PanelSelectionBoxes`; `GapShiftCollisionPatches.PostfixSelection`; `RoofCutTests`, `SidingWallBlockCollisionTests`; decision 0106

## Summary
A wall hosted by a Roofing roof is cut to the roof's slope as a staircase of one-voxel strips, built in the wall's shape before the vanilla tesselator draws it, in place of 0106's clipped mesh.
Every face of the cut is then a rectangle with its own uvs, which both of the client's chunk render paths draw as laid out.
A hosted bare frame now selects on its whole panel.

## Context
Issue #198 reported a gable wall, one running along a roof's slope, drawing wrong in a Roofing cell: squashed, sheared and z-fighting textures, a plank finish showing horizontal boards whatever board direction was picked, and a triangle of the wall showing above the roof.
A wall running across the slope drew correctly.
The reporter could also click through a bare frame under a roof, and the outline showed many edges.

With SSBOs on, `ClientPlatformWindows.UpdateSSBOMesh` packs each chunk quad as one `FaceData`: corner 0, half-edges to corners 1 and 3, and a uv rectangle from corner 0's uv to corner 2's, with a turn bit guessed from the corner order.
`chunkopaque.vsh` rebuilds corner 2 as v1 + v3 − v0, so every quad on that path is drawn as a parallelogram with rectangle uvs.
0106's `ClipMesh` emitted trapezoids, triangles (a quad repeating a corner) and pentagons fanned into quads, and `Caps` laid sloped tops of the same shapes.
Redrawn as parallelograms, those faces shear and squash, overlap one another, take the wrong board direction, and put a rebuilt corner 2 above the roof, which is the triangle.
A wall across the slope is cut level on its big faces, so they stay rectangles.

`ClientProgram` sets `AllowSSBOs` false below OpenGL 4.3, so a Mac (4.1) draws each quad from its four vertices and never takes that path.
0106's one playtest was on a Mac, which is why it looked right there.

No finite set of parallelograms tiles a triangle, so an exact sloped cut cannot be drawn on the SSBO path at all.

The click-through was a separate fault.
`GapShiftCollisionPatches` built a guest's selection from `SidingWallBlock.PanelCollisionBoxes`, which for a bare frame answers only its posts and plate, so a hosted bare frame selected on its members alone, while one in its own cell selects on its whole panel.

## Design
**The cut is a staircase in the shape, not a clip of the mesh.**
`RoofCut.Staircase` copies the wall's shape, and each selected element the cut crosses is cut at every voxel along each way the cut falls across it: into strips under a slope, and into columns under a hip or valley, where it falls both ways.
Each piece is as high as the cut at its middle, read by turning the point through the mesh rotation `TesselateShape` applies.
A piece wholly over the cut is dropped, and an element wholly under it is kept as it is.
`SubBox` cuts each piece from its element with every face's uv clipped to match, face rotation included, a runtime port of `WallShapeGen`'s clip, so a piece samples the same texels the element drew there.
The vanilla tesselator then lays every face as a rectangle, so board direction, shading and texture follow the wall's own on both render paths.
`SidingWallEntity.Tesselate` tesselates the staircase in place of calling `ClipMesh` and `Caps`, which are gone with their helpers; the mesh cache key still carries the cut.

**Faces the cut opens are filled in.**
A piece's top under the cut, and each side facing a lower piece or the element's own end, can be faces the element left out because another element covered them before the cut.
`Filled` gives each such face its opposite face's texture, or the up face's, or any the element has, with uvs from the face's own voxels.
Between two pieces of one element only the taller one's side is drawn, so a glazed pane shows no seam where its pieces meet.

**Collision and selection keep 0106's eight strips.**
`ClipBoxes` is unchanged, and the selection outline keeps one box per strip.

**A hosted bare frame selects on its whole panel.**
`SidingWallBlock.PanelSelectionBoxes` is the selection twin of `PanelCollisionBoxes`, the full selection boxes through `AddOpenPartBoxes` as the wall's own `GetSelectionBoxes` builds them, and `PostfixSelection` uses it.
Collision is unchanged, so a bare frame under a roof still lets a player through between its members.

## Alternatives considered
- **A depth bias on the cut faces.** It answers the z-fight alone, and the z-fight was not one with Roofing's gable boards: it was the cut's own faces overlapping once redrawn as parallelograms.
- **An exact sloped clip drawn some other way on the SSBO path.** No finite set of parallelograms tiles a triangle, so the path cannot draw one.
- **A patch on the selection outline renderer to draw one outline for the cut.** The outline of one box per strip was kept.
- **A `BlockEntityRenderer` drawing the cut mesh off the chunk mesh.** It would take the wall out of the chunk mesh and give it its own lighting, apart from the walls beside it.

## Consequences & open questions
- A gable wall's top is a staircase of one-voxel steps rather than a smooth slope.
- A piece is as high as the cut at its middle, so its lowest corner stands over the slope by half the cut's fall across one voxel and its highest falls short by as much, under a hip or valley too; whether that shows through a roof's thinnest pieces is unseen in game.
- Cut one way only, a post two voxels across stood a voxel over a hip's cut at one corner, read at its middle across, which is why an element the cut falls across both ways is cut into columns.
- A cut element draws faces per voxel along its fall, and per voxel both ways under a hip or valley: a plank wall's 42 quads become 51 across a slope or 251 along it, and 201 or 297 under a hip or valley, by which way it runs.
- Collision's eight strips are still read at a box's middle across it (`ClipBoxes`), so under a hip or valley a thick box collides a little over or under the drawn cut.
- The staircase is checked by unit tests that redraw the mesh as the SSBO path does and compare each face with the mesh the tesselator laid out, and that hold every level face of a wall, corner and post within half a voxel's fall of the cut at its corners; the SSBO path itself has not been run, since the playtest machine is a Mac and never takes it.
- The reporter on #198 is the first SSBO-path check in game.
