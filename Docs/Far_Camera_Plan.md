# The far camera: a ring's far side, seen from the ground

Branch `ring-far-camera`, begun 2026-12-29, rebased onto main at 8873ad2 and reworked on 2026-12-31, once there were rocks and trees to try it with.

## The problem

A cylinder has no horizon, so on the rings terrain is in view 2,400 to 3,200 km away. The fly camera's far plane is at most 1e6 times its near plane (`TopologyFlyCamera.MaxClipRatio`), because Unity's float culling frustum degenerates past about 3.4e7. Two metres up that is 200 km. Beyond it the sky drew its plain stand-in ground, so the arch kept its outline and lost its continents and seas. The planes reach the far side again from 251 m up on the narrow ring and 351 m on the wide one.

## What was built

`FarCameraStack` (`Core/Rendering`), on the camera of `RingworldStress` and `NarrowRingStress`. A second camera draws from 0.9 of the main camera's far plane to the far side.

- **It is an Overlay on the main camera, drawn last,** against the depth the main camera left. What the near world hides then costs next to nothing.
- **Its depths all lie behind the main camera's** (`FarProjection`): no far plane, and a near plane a hundredth of the main camera's. It is culled by its real planes, through its own `cullingMatrix`.
- **It is there only while the main camera's far plane falls short.** Higher up the main camera is alone. Spheres and planes are left alone (`Reach` is 0).

## What it needs

- **Depth not cleared.** URP has no setter for that, so the component writes the serialized field.
- **A renderer without ambient occlusion,** `PC_FarRenderer`, second in `PC_RPAsset`'s list. With the main camera's own renderer the near picture would be occluded twice.
- **Post-processing on the last camera only.** URP grades at every camera of a stack that asks. The component moves the main camera's setting to the far camera, and puts it back.
- **A tenth of overlap.** At a ratio of 1e6 the projection's float rounding moves the main camera's far plane by several percent. `TheRangesCoverTheWholeCylinder` checks the plane the GPU really clips at, over every height.
- **The main camera's aspect.** URP corrects an overlay's projection by the overlay's own aspect when the two draw to different sizes.
- **The skybox at the far plane exactly.** `SonomaSkybox` sets its depth itself. The mesh's own depth is off by a rounding, which at a ratio of 1e6 put the sky in front of all land past about two thirds of the range. From 30 m up that was the band from 205 to 296 km. The land's depth stayed, so the far camera could not draw there either. Main has the same fault wherever land is that far off.
- **A child at the identity,** so a rebase carries it. It casts and receives no shadows: it starts far past the shadow distance.

The morph, the LOD and the haze needed nothing: all measure from the one view position. Anti-aliasing is taken from a stack's base, which is the main camera.

## What was tried and dropped

- **One camera with no far plane,** the first version's `WideFrustum`. Unity draws no directional shadows for a camera whose far plane is much past 1e7 times its near: in a woodland every shadow was gone at 1e8, and most at 3e7. The first version's measurements said the two pictures agreed and that this one was cheaper. Both were taken before there were trees or rocks, and part of the saving was the missing shadows.
- **The far camera drawn first,** as the stack's base. The picture was right, but it drew the whole arch and sky behind a forest that then covered them: 1.6 to 3.3 ms of GPU standing among the trees.

## Measurements

IL2CPP development build, 1080p, RTX 3060 Ti, i5-6600K, in each ring's densest forest, looking along the ring. GPU medians of 120 frames, in ms:

| | without | far camera first | far camera last |
|---|---|---|---|
| `NarrowRingStress`, 2 m up, looking 8° up | 9.5 | +1.6 | +0.1 |
| 2 m, 35° | 7.9 | +2.2 | −0.2 |
| 30 m, 35° | 4.1 | +0.5 | +0.3 |
| `RingworldStress`, 2 m, 8° | 7.1 | +2.9 | +0.3 |
| 2 m, 35° | 6.1 | +3.3 | +0.3 |
| 30 m, 35° | 4.9 | +1.7 | +1.4 |

- **Runs differ by a few tenths,** so the small figures mean "about nothing". At 30 m the arch is in view, and the cost is the land and sea it brings back.
- **The main thread** pays 0.5 to 0.9 ms more, for a second camera's culling and submission.
- **The switch does not show.** Just under the height where the far camera goes, the picture with it and without it differs in no pixel by more than 2 levels in 255, the first frame either way included.
- **Occlusion drawn onto the picture** (depth source, after the opaques) took 1 to 3 ms off every one of these views, with or without the far camera, because the depth-normals prepass goes. That is for M7g's first step.

## Tests

`FarCameraStackTests`, six cases: the ranges and the depths, the main camera put back (with a rebase and no allocation), the near world with its trees and shadows drawn the same while the far side comes back, the sky behind the last land in range, the far renderer without occlusion, and both scenes carrying it. 460 pass.

## Open

- A look by eye in motion: crossing the height where the far camera switches, and the arch during a fast descent.
- The Mobile quality level's pipeline asset has no second renderer, so there the far camera uses the main one's.
- `EarthStress` has the same cap: mountains past 200 km are not drawn from the ground. The same component would serve, given a horizon reach for spheres.
