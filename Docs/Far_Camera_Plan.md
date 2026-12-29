# The far camera: a ring's far side, seen from the ground

Branch `ring-far-camera`, off main at dcb46e2, 2026-12-29. Independent of M7.

## The problem

A cylinder has no horizon, so on the rings terrain is in view 2,400 to 3,200 km away. The fly camera's far plane is at most 1e6 times its near plane (`TopologyFlyCamera.MaxClipRatio`), because Unity's float culling frustum degenerates past about 3.4e7. Two metres up that is 200 km. Beyond it the sky drew its plain stand-in ground, so the arch kept its outline and lost its continents and seas. The planes reach the far side again from about 250 m up on the narrow ring and 340 m on the wide one.

## What was built

`FarCameraStack` (`Core/Rendering`), on the camera of `RingworldStress` and `NarrowRingStress`. Its `Method` picks one of two ways, and can be switched in play:

- **Stacked**, the default. A second camera draws from 0.9 of the main camera's far plane to the far side.
- **WideFrustum**. One camera with no far plane, and a culling matrix of its own.

Either works only while the main camera's far plane falls short; higher up the main camera is an ordinary Base camera and there is no second one. Spheres and planes are left alone (`Reach` is 0).

## What the stack needs

- **The far camera is the Base, the main camera the Overlay.** The base draws first, and only a base draws the skybox.
- **Post-processing off on the far camera.** URP grades at every camera of a stack that asks. With both on, the distance was tonemapped twice and came out flat and grey.
- **A tenth of overlap.** At a ratio of 1e6 the projection's float rounding moves the main camera's far plane by several percent. `TheRangesCoverTheWholeCylinder` checks the plane the GPU really clips at, over every height.
- **The far camera is a child at the identity,** so a rebase carries it. It casts and receives no shadows: it starts far past the shadow distance.

The morph, the LOD and the haze needed nothing: all measure from the one view position.

## What the single camera needs

- **A far plane at infinity.** At a ratio of 1.25e7 the rounding is as large as the term it rounds, and the narrow ring lost the far third of its arch. Past 3.4e7 the projection has no far plane at all.
- **The skybox at the far plane exactly.** `SonomaSkybox` now sets its depth itself. The mesh's own depth was nearer than the distant land, and the sky's stand-in ground covered it. The stacked camera does not depend on this.

## Measurements

Editor in batchmode, RTX 3060 Ti, one frame waited for on the GPU, medians of 36; 2 m and 30 m up, looking 8°, 35° and 80° above the horizon along the ring. Added milliseconds over the clipped view:

| | 1080p stacked | 1080p wide | 4K stacked | 4K wide |
|---|---|---|---|---|
| `NarrowRingStress` | 1.5–3.9 | 1.1–3.7 | 2.1–6.4 | 0.9–3.0 |
| `RingworldStress` | 2.4–7.3 | 1.8–5.5 | 3.7–9.7 | 2.9–7.4 |

- **Most of it is the land and sea now drawn,** which either method pays. The stack's own share is up to about 5 ms at 4K, largest looking level: its skybox is drawn under the ground the main camera then covers.
- **CPU submission** rises 1 to 2 ms with either.
- **The two pictures agree.** At 1080p, under 0.001% of pixels differ by more than 2 levels in 255, in all twelve views, so the stack's join does not show.
- Absolute times are the Editor's and noisy between runs. No build was measured.

## Tests

`FarCameraStackTests`, five cases: the ranges, the wide culling matrix, the main camera put back by each method (with a rebase and no allocation), and both scenes carrying it. On this branch 380 pass. `CLAUDE.md`'s test count is left for the merge, since M7c changes the same line.

## Open

- A look by eye in motion: crossing the height where the far camera switches, and the arch during a fast descent.
- `EarthStress` has the same cap: mountains past 200 km are not drawn from the ground. The same component would serve, given a horizon reach for spheres.
