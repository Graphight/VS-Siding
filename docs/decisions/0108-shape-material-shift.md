# 0108 — Shape-material blocks shift off the panel on every face

- Status: Accepted
- Created: 2026-11-30
- Reflects: issue #202; branch `202-antler-mount`; `SidingModSystem.FaceShifts`; `PanelOffsetTests.AShapeMaterialBlockTakesItsLargestShiftOnEveryFace`; `AntlerMountScenarios`; vanilla 1.22.7 `BlockAntlerMount` and `antlermount.json`; decisions 0035 and 0036

## Summary
Every `BlockShapeMaterialFromAttributes` block hosted in a wall's cell (the antler mount, the scroll rack, the bookshelf, and any mod subclass) takes its largest off-panel shift on every face, the rule 0036 gave cabinets.

## Context
A player reported antler mounts misbehaving on Siding walls (#202).
A mount on a south wall drew on the wall's far side, one on an east or west wall sat on the player's side, and only a mount on a north wall took an antler.

The mount's one box, `x 0.15–0.85, z 0–0.0625`, lies against the north face, and `BlockAntlerMount.GetSelectionBoxes` turns it by the block entity's `MeshAngleY`.
`FaceShifts` read the unturned box once per block id, which gave north 0.25, east 0.1, south 0 and west 0.1.
Only a north wall got a shift that matched the turned box.
On a south wall the turned box sat at `z 0.9375–1` with no shift, flush with the panel's outer surface; on an east or west wall the 0.1 shift left it inside the panel.
In both cases the panel's box was nearer the player, so the ray picked the panel and the antler click never reached the mount.

Vanilla's `DoPlaceBlock` picks the right angle on every facing, since only the cell beyond the panel answers `CanAttachBlockAt`, so placement needed no change.

## Design
`FaceShifts` gives a `BlockShapeMaterialFromAttributes` block the largest of its four face shifts on every face, next to the `RotateablePlaceable` condition from 0036.
The table is still built once per block id, so `GapShiftAt` reads no block entity.
The antler mount now takes 0.25 on every face.

Scroll racks and bookshelves share the class but carry no boxes, which reads as a full cube with no inset, so they already shifted 0.25 on every face and do not change.

## Alternatives considered
- **An exact shift from the block entity's angle.** `GapShiftAt` would read `MeshAngleY` on every collision and selection query, a block entity lookup on a hot path, to save at most the overhang below.

## Consequences & open questions
- In a `cornerout`, a mount shifted off one leg also shifts 0.25 off the other, so it overhangs its cell by 0.1 toward that leg, as a cabinet does.
- Vanilla's own last-match loop in `BlockAntlerMount.DoPlaceBlock` picks the wrong side in an inside corner against a solid block; that happens without Siding too and is left alone.
- Checked by the unit test and by `AntlerMountScenarios`, which failed on the south, east and west walls without the rule and passes on all four with it.
