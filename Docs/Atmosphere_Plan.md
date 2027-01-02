# The atmosphere and its light: Implementation Plan

**Audience:** a coding agent working in `G:\UnityProjects\TerrainGen`, with `CLAUDE.md` to hand.
**Branch:** `atmosphere`, cut from `main` at 201ae60. PR #31 (`m6-colliders`, M6c) is open and touches
`TerrainRoot.cs`, which this plan also changes. Whichever merges second rebases.
**Prerequisite:** all EditMode tests green on `main`. The user has uncommitted edits of `Ocean.mat`,
`TerrainBiomes.mat`, `SandboxContinents.asset`, the Windows build profile and `ProjectSettings.asset`.
They are the user's: leave them alone, and when a step has to change one of those materials, change only
the properties it names.
**Not in this plan:** the ambient-occlusion tint on the ground, which has its own branch and plan (see
the last section); lens flare, which can follow later; clouds, stars and moons.

---

## Why

The sky is a gradient, not a model. `SonomaSky.hlsl` has three pieces:

- the haze, an exponential optical depth towards one haze colour (`SonomaApplyHaze`);
- a gradient from the lit haze at the horizon to `TerrainSettings.SkyAmbient` overhead (`SonomaSkyLight`),
  which the skybox draws and the sea reflects;
- a hemisphere ambient from two constant colours in `TerrainSettings`.

Above `AtmosphereSettings.Thickness` the skybox fades to black (`SonomaSkyFactor`, `AtmosphereParams`).
So:

- **From orbit there is no atmosphere to see:** no limb, and no blue over the planet's disc.
- **There is no sun:** the light has a direction and nothing in the sky marks it.
- **Sunsets do not redden,** and the ground at the terminator is lit by the noon sun.
- **The night side is lit by a constant ambient,** the same as noon's.
- **The ground's ambient knows nothing of the sky above it.** Retinting the sky leaves the ground as it was.
- **The sky's settings live in two places,** `TerrainSettings` (ambient, haze density and scale height)
  and `AtmosphereSettings` (extent, haze colour, gradient).

What the user asked for:

- An atmosphere visible from space: round a planet, a shell larger than the planet; round a ring, a
  concentric band inside it; in an O'Neill cylinder the air fills to the axis, and there is no outside view
  to serve.
- Its colour and opacity by the length of the ray through the air, a Fresnel-like brightening at grazing
  angles, and the angle to the sun, so the top of the air shows a blue rim seen from an angle.
- A white-yellow sun disc with a glow and bloom, in the light's direction at infinity.
- A volume found by ray intersection in the shader rather than geometry in the world.
- Inside the air, a sky and haze from a simplified scattering model, not necessarily physical, whose colour
  matches the atmosphere's light at that place.
- A night side that is dark, not black.
- At the ground by day, a sky-blue zenith and a paler horizon, brighter than the ground.
- An ambient light tied to the sky's colour.
- Settings and colours per world type, in data assets.
- The ground lit and hazed by the atmosphere the same way whether the camera is inside or outside it.

---

## Decisions

Each has a recommendation, which the steps assume. A1 and A7's lens flare were settled with the user
on 2026-11-28.

### A1 — One cheap scattering model, evaluated along a ray clipped to the air

**Settled: cheap single scattering**, not hand-faked gradients. Rayleigh and Mie single scattering with a
few steps a ray and two small lookup tables (A3). The skybox, the terrain and the sea all evaluate it, along
a ray clipped to the air (A2). That single fact is what makes the view from orbit and the view from the
ground agree, and what ties the sky's colour, the sunlight, the ambient and the haze to one source.

Blue overhead, a pale horizon, red sunsets, a blue limb from space and a dark night side are then
consequences of the model, not separate tunings. The faked alternative would be cheaper and fully
art-directed, but each of those would need its own tuning, and they would not follow the geometry: a ring's
band seen edge-on, or a sunset seen from orbit.

### A2 — The air is a shell found by intersection, per topology

`AtmosphereShell` (new, `Core/Rendering/`, UnityEngine-free) and its copy in `SonomaSky.hlsl` give
`Segment(eye, dir, tMax) → (t0, t1)`: the part of a ray inside the air, ended by the ground.

| surface | air | ground that ends a ray |
|---|---|---|
| sphere | radius R to R + `Height` | the base sphere, R |
| cylinder (ring) | the annulus `max(R − Height, 0)` to R, z in [0, `Length`]; rays leave through the open rims | the wall, r = R |
| cylinder (terrarium) | `Height` ≥ R: the air fills to the axis | the wall |
| plane grid (`SampleScene`) | the slab y in [0, `Height`] | y = 0 |

- **Altitude** is `SonomaAltitude`, as now, and `LodVertical.Altitude` in C#. The cylinder's `Length`
  rides in `_SonomaSurface.w`, which nothing reads today.
- **Precision.** The shader works centre-relative, `_WorldSpaceCameraPos + _SonomaWorldOrigin`, in float:
  about half a metre at Earth radius, against scale heights of kilometres. The quadratics use the
  cancellation-free form, `c = (|p| − r)(|p| + r)`, so a grazing ray near the surface does not lose its
  intersection to rounding.
- **The ground is the base surface,** not the terrain. A ray in the skybox meets the base surface only where
  no terrain was drawn (A5).

### A3 — Two lookup tables, baked in C# under Burst

- **Transmittance,** `T(h, μ)`, 256 × 64, RGBA half. From altitude h at zenith cosine μ out to the top of the
  air, 0 where the ray meets the ground. On a sphere this is exact for any ray. Plane grids and cylinders use
  the plane-parallel form, where μ < 0 is night. That approximation undercounts the terrarium's sunward
  paths, which cross the whole drum. Accepted.
- **Ambient,** `E(h, μs)`, 64 × 16. The cosine-weighted integral of the sky's radiance over the hemisphere
  about the local up, with the sun at zenith cosine μs: the sky's irradiance.
- **Built like `MacroPyramidJob`:** a single-threaded Burst job calls the same static functions as the
  managed reference. They cannot match to the bit, because Burst's `exp` is not managed code's (see "No
  trigonometry inside the continent jobs"), so a test holds them within a tolerance.
- **Owned by `AtmosphereLuts`,** pushed as `_SonomaTransmittanceLut` and `_SonomaAmbientLut`, disposed in
  `TerrainRoot.OnDestroy`. Rebaked when the settings change: `AtmosphereSettings.OnValidate` bumps a version
  and `TerrainRoot` compares it each frame, so the sky can still be tuned in play. Baked in edit mode from
  `TerrainRoot.OnValidate`, which already pushes the sky, so the Scene view has it before play. Target: under
  30 ms a bake.

### A4 — The model

`AtmosphereModel` (new, `Core/Rendering/`, double); `SonomaSky.hlsl` repeats it in float.

- **Density** `ρR = exp(−h / HR)`, `ρM = exp(−h / HM)`; extinction `βR ρR + βM ρM (1 + absorption)`.
- **Optical depth** by the existing integrator, exact per step with the altitude linear within it
  (`SonomaOpticalDepth`), generalised to the two densities and to the clipped segment.
- **In-scatter** over N steps, each lit by the sun's transmittance from the LUT, with the Rayleigh phase and
  a Henyey–Greenstein Mie phase (g about 0.76). The skybox takes 12–16 steps, terrain and sea fragments 6.
  Multiple scattering is faked by an isotropic term, `MultiScatter` × the ambient.
- **The scene's light stays its tuning.** The directional light's colour is defined as the sun seen at the
  zenith from the base surface: the sun's transmittance is divided by `T(0, 1)`. Noon at sea level is then
  exactly today's light, and above the air the sun is brighter by `1 / T(0, 1)`.
- **The night floor.** `NightSkyColor`, a faint blue-grey, is added to the sky's radiance, and
  `NightAmbient` to the ground's ambient. Twilight comes from the model: high air still lit after sunset.
- **The rim term.** `RimStrength`, the user's Fresnel term: it raises the in-scatter of a ray that enters
  the air from outside at a grazing angle. It defaults to 0, because the path length already brightens the
  limb; it is there to exaggerate it.

### A5 — The skybox draws the air, the sun, and a fallback ground

- Each pixel is the shell segment from the camera along the view ray, from inside the air or outside it:
  the in-scatter, the sun disc and `NightSkyColor`.
- **The sun disc** (`SonomaSunDisc`): HDR, `SunAngularRadius` (default 0.5°, about twice the real sun's,
  so it reads), limb-darkened, scaled by `SunDiscIntensity` and dimmed and reddened by the transmittance of
  the view ray. Bloom picks it up because it is over 1. Above the air a glow, `SunGlowStrength ×
  pow(dot(dir, L), k) × T`, stands in for the corona; inside the air the Mie phase is the halo. Hidden
  where the ray meets the ground.
- **A ray that meets the ground** ends at the base surface and adds a fallback ground,
  `GroundAlbedo × its light × T`. That happens only where no terrain was drawn: past the far plane, or
  before chunks arrive. It replaces a black hole with something the colour of distant ground.
- `SonomaSkyFactor` and the fade go. Above the air nothing scatters, which is black space with a limb.

### A6 — Terrain and sea read the same functions

Only the `_SONOMA_SKY` blocks of ForwardLit change, in `SonomaTerrainTriplanar.shader` and
`SonomaOcean.shader`:

- **Direct light** is `SonomaSunLight`: the light's colour × the sun's transmittance at the fragment, over
  `T(0, 1)`. Sunsets light the ground orange, and the terminator is soft.
- **Ambient** is `SonomaAmbient`: the ambient LUT by the hemisphere the surface faces (`skyView`, as now),
  ground bounce `GroundAlbedo × (sun + sky)` for the lower half, and `NightAmbient`. It replaces
  `_SonomaSkyAmbient` and `_SonomaGroundAmbient`.
- **Haze** is `SonomaAerialPerspective`: `colour × T + in-scatter` from the camera to the fragment, entering
  at the shell when the camera is outside it. It replaces `SonomaApplyHaze`. That is the decision that keeps
  the ground consistent inside and outside the air.
- **The sea's reflection** is `SonomaSkyLight(R, …)`, a 4-step march from the fragment along the reflected
  ray; its foam takes `SonomaAmbient`.
- `SampleScene`'s material has no `_SONOMA_SKY`, so its terrain keeps its bits. Its skybox changes.

### A7 — The scene's ambient for everything that is not terrain

Each frame `TerrainRoot` sets `RenderSettings.ambientProbe`, an L2 harmonic built at the camera from the C#
model: the sky's irradiance from the hemisphere about the local up, ground bounce from the other, turned to
the surface's up, because world Y is up only at a pole. The collider test ball, and M7's vegetation, then
take the sky's ambient. It must not allocate (`SphericalHarmonicsL2` is a struct), so
`FramesDoNotAllocateOnceThePoolIsWarm` still holds. The stress scenes' ambient mode moves to what Unity
needs for a script-set probe; `SampleScene` keeps its Trilight.

**Lens flare: settled, not this pass.** The disc, glow and bloom; URP's Lens Flare (SRP) can follow.

### A8 — One home for the sky's settings, `AtmosphereSettings`

- **Extent:** `Height`, the top of the air, replacing `Thickness` and `FadeDistance`.
- **Rayleigh:** `RayleighScatter` (rgb per metre at the base surface; Earth's 5.8, 13.5, 33.1 × 10⁻⁶) and
  `RayleighScaleHeight`.
- **Mie:** `MieScatter`, `MieAbsorption`, `MieScaleHeight`, `MieAnisotropy`.
- **Light:** `SkyIntensity`, `MultiScatter`, `GroundAlbedo`, `NightSkyColor`, `NightAmbient`.
- **Sun:** `SunAngularRadius`, `SunDiscIntensity`, `SunGlowStrength`.
- **`RimStrength`.**
- **Out of `TerrainSettings`:** `SkyAmbient` and `GroundAmbient`, now the LUT's; `HazeVisibility` and
  `HazeScaleHeight`, now Mie's. `HazeColor` leaves `AtmosphereSettings`.
- Every field gets a tooltip; `AtmosphereParams.Create` validates them once, as now.
- **Bloom:** a new `StressSceneProfile.asset`, bloom tuned for the sun, on the five stress scenes and
  `ContinentSandbox`. `SampleSceneProfile` is left as it is.

---

## Step 1 — This plan (commit)

## Step 2 — The shell and the model (commit)

`AtmosphereShell` and `AtmosphereModel`, double, UnityEngine-free, and `AtmosphereModelTests`, pure:

- shell segments on every topology: from inside, from outside, grazing, missing, through a ring's rims,
  the terrarium's full disc, the slab;
- transmittance in [0, 1], monotone along a ray, and 1 at zero density;
- the user's requirements as assertions, at each world's defaults:
  - at the base surface with the sun 60° up, the zenith is blue-dominant;
  - the horizon is less saturated than the zenith, and brighter than ground of `GroundAlbedo` lit by the
    same sun and sky;
  - with the sun 20° below the horizon the sky is above `NightSkyColor` and under 1% of noon's;
  - at sunset the sun's transmittance is red-dominant;
  - a limb ray seen from orbit is blue;
  - above the air, the sky is `NightSkyColor` alone;
- the ambient continuous across the terminator;
- what `AtmosphereParams.Create` refuses.

## Step 3 — The tables (commit)

`AtmosphereLutJob` and `AtmosphereLuts`; the pushes in `TerrainRoot.PushSky`, the edit-mode bake, the
teardown. Tests: the Burst bake against the managed one, the tables against direct integration, a bake's
time.

## Step 4 — The sky include and the skybox (commit)

`SonomaSky.hlsl` rewritten around the shell and the model; `SonomaSkybox.shader` per A5. Tests: the
skybox compiles clean; it calls the shared functions and defines no copy of them; a **render check**
(Editor-only) draws the skybox into a small `RenderTexture` from cameras at the ground at noon, at the
ground at night and in orbit looking at the limb, and holds pixels to `AtmosphereModel` within a few
percent. That is the test that catches the shader drifting from the C#.

## Step 5 — Terrain and sea (commit)

The `_SONOMA_SKY` blocks per A6. Tests: every ocean and terrain pass compiles clean; both shaders include
the shared sky and define none of its functions; `OceanShaderTests`' and `ShaderShadowTests`' existing
guards still hold.

## Step 6 — The scene's ambient (commit)

A7. Tests: the probe at the camera against the model; a warm frame still allocates nothing.

## Step 7 — Settings, assets and tuning (commit per world if it helps)

A8's migration, the assets, the volume profile. Then tune by eye with the user, world by world: Earth, the
small planet, the ring, the narrow ring, the terrarium, `SampleScene`.

## Step 8 — Measuring, documentation and the PR

The GPU frame time at the ground and in orbit, before and after, in a development build. If the fragment
cost is too high, in order: in-scatter per vertex with transmittance per fragment; then a per-frame
camera sky-view and aerial-perspective table blitted from `TerrainRoot`. CLAUDE.md and the amendments
below, then the PR.

---

## Definition of done

- The full suite green in the Editor, the atmosphere and haze tests reworked rather than deleted.
- In `EarthStress`, a descent from orbit to the ground shows the limb and the blue over the disc from space,
  no seam where the terrain meets the sky, and no jump in the ground's colour as the camera crosses the top
  of the air; a sunset reddens at the terminator; the night side is dark and not black.
- The same in the ring, its band seen from its far side, and in the terrarium.
- The GPU cost measured and recorded.

## Risks

- **Fragment cost.** Six steps of two exponentials and a table read on every terrain and sea fragment,
  plus a second march for the sea's reflection. Step 8 measures it; the contingencies are listed there.
- **The seam at the horizon.** The skybox's ray continues past where the terrain's ends, so fully hazed
  ground and the sky just above it are not the same integral, as they are by construction today. Both go to
  the same limit as the transmittance falls; the play check judges the rest.
- **Cylinders' approximations.** The plane-parallel transmittance in a ring and a terrarium (A3).
- **Retuning.** The scenes are lit by today's ambient and haze; the first frames under the model will look
  different everywhere, which is the point and also the cost.

---

## Separate task — an ambient-occlusion tint on the ground

Valleys darker than ridges, through a per-vertex cavity term. Its own branch and plan.

- **It must morph,** as the elevation does, or it pops at every swap, and the 80-byte vertex is full: a slot
  has to be found by packing (the splat's precision, or a half-precision morph normal).
- **It must not depend on depth.** A Laplacian of a chunk's own grid changes with the LOD. Candidates: the
  height minus its mean over a ring of fixed world radius, through the band-limited height function in the
  sample job; or erosion's wetness, a macro channel that already draws ridges dark and rivers bright, with
  the local curvature on top.
- It changes `ChunkMeshJob`, the vertex layout and the terrain shader's albedo, so it should not run at the
  same time as Step 5.

---

## Amendments

### 1. Building Step 2 (2026-11-28)

- **The shell returns up to two pieces.** A ray across a ring leaves the band at its inner surface, crosses
  the vacuum about the axis and enters the band again on the far side, so `AtmosphereShell.Air` returns
  `Segments` with a count of 0, 1 or 2. A sphere and a plane always give at most one.
- **Below the base surface.** A sphere's and a plane's air includes what lies below the base surface, as the
  haze's does today, so a basin is hazed by the air above it. Densities read the altitude clamped at 0, so a
  basin has the base surface's air rather than a density that grows without bound. A cylinder's air stops at
  its wall: ground in a basin past the wall misses its last few kilometres of air. Accepted.
- **The ground is met from the side the world is seen from:** a sphere from outside, a cylinder's wall from
  inside, a plane from above. From outside a ring, or from a sphere's basin, a skybox ray never meets it.
- **The step weights the species by their own depths across it.** First built with the midpoint's densities,
  16 steps put the zenith 4% off a 512-step integration, because Mie's 1.2 km layer sits under the first 5 km
  step. Weighted by each species' optical depth across the step it is within 3% at the zenith, 5% at the
  horizon, and 3–5% over 30 and 120 km of ground at 6 steps (`FewStepsStayCloseToAFineIntegration`). The
  horizon's transmittance is 4% off at 16 steps, the altitude being curved along a 1,000 km ray; only the
  fallback ground and the sun's disc read it there.
- **Units.** Everything is per unit of the scene's light, and radiances are in Unity's units, a physical
  radiance times π, so a sky and a lit Lambert ground compare directly.
- **What the defaults give** (`AtmosphereScattering.EarthLike` on Earth, 2 m up, linear, per unit of light):

  | sun | zenith | horizon, away from the sun | sun's light at the ground |
  |---|---|---|---|
  | 60° | (0.042, 0.069, 0.141) | (0.20, 0.25, 0.29) | (0.99, 0.98, 0.96) |
  | 20° | (0.022, 0.041, 0.080) | (0.21, 0.25, 0.23) | (0.87, 0.77, 0.58) |
  | 5° | (0.017, 0.027, 0.037) | (0.14, 0.10, 0.03) | (0.50, 0.28, 0.07) |
  | −3° | (0.0030, 0.0036, 0.0056) | | 0 |
  | −20° | the night floor, (0.0015, 0.002, 0.004) | | 0 |

  Ground of albedo 0.2 lit by the noon sun is about 0.17: darker than the horizon, brighter than the zenith.
  The zenith brighter than the ground too is `SkyIntensity`'s, for the tuning in Step 7.
- **Tests.** `AtmosphereModelTests`, 16 of them, pure: the shell on every topology and against a point test
  along 1,600 random rays, the transmittance, the steps, and the user's requirements as numbers. 22 with
  `AtmosphereTests` passed in the harness; the Editor's suite passed 334 with four failures, all four in tests
  that read assets the Editor holds edited in memory (the sky off in `TerrainBiomes.mat` and `Ocean.mat`,
  Earth's `HazeColor`, Grassland's colour), none touching these files.

### 2. Building Step 3 (2026-11-29)

- **The ambient bake reads the table it has just baked,** as the shader will. On a sphere, integrating each
  of its 590,000 samples' sun rays again would have been 64 steps each. So the model's sky functions are
  generic over where the sunlight comes from (`ISunLight`): `ExactSun` integrates it, and `TableSun` reads a
  baked table bilinearly.
- **Two parallel Burst jobs,** `AtmosphereTransmittanceJob` then `AtmosphereAmbientJob`. They write
  half-precision arrays that live only for the bake, which fill `RGBAHalf` textures that `AtmosphereLuts`
  keeps. In the Editor a bake takes 17 ms on Earth, 14 on the ring and 12 on a plane, under the 30 ms target.
- **The tables' axes.** μ runs linearly over [−1, 1], and the altitude as `sqrt(h / Height)`, which puts rows
  near the ground. The transmittance table holds the sun's light, already divided by the noon sun's
  transmittance. The ambient table holds the sky's ambient, the night sky included.
- **The new settings sit beside the old.** `AtmosphereSettings` has the model's fields, with
  `AtmosphereScattering.EarthLike`'s values as defaults: coefficients in millionths per metre, and colours in
  sRGB, converted as the other colours are. `Thickness`, `FadeDistance` and `HazeColor` are still read until
  Step 7. The asset files are unchanged until they are next saved.
- **Baking again.** `AtmosphereSettings.OnValidate` bumps a version, and `TerrainRoot.PushSky` compares it
  every frame and bakes again on a change. A value the model refuses is warned of once, and the last tables
  stay. In edit mode, `TerrainRoot.OnValidate` bakes into one pair of tables the Editor shares. The
  Atmosphere asset's own `Validated` event and the return to edit mode bake them again, and they are freed
  before a domain reload.
- **The globals** for Step 4:
  - the two textures;
  - `_SonomaAirRayleigh`, `_SonomaAirMie` and `_SonomaAirShape`;
  - `_SonomaAirNight`, `_SonomaAirNightAmbient` and `_SonomaAirGround`;
  - `_SonomaSunAbove`, whose w is 1 with air and 0 without, and `_SonomaSunDisc`;
  - `_SonomaSurface.w`, which now carries a cylinder's length, where its air's rims are.

  `AtmosphereLuts.PushNone` binds black textures and zeros. A teardown pushes it when its own tables were the
  ones bound.
- **Tests.**
  - `AtmosphereTableTests`, pure: the layout and its inverse, the bilinear read, each ambient texel's frame on
    every topology, and a table's sun against the model.
  - `AtmosphereLutTests`, Editor-only: the Burst bake against the managed texels on a sphere and a ring; the
    tables against the model between texels, within 2% for the sun and 8% for the ambient; a bake's time; the
    globals bound and unbound; and the settings' defaults against `EarthLike`.
  - The Editor's suite passed 343. It failed Step 2's four, from assets edited in memory, and one more, in
    `TheSettingsDefaultsAreEarthLike`, whose Rayleigh check asked for 1e-12 of a float.
  - With that check at a float's precision, the atmosphere fixtures passed 36 of 37. The 37th is the
    in-memory `HazeColor`.

### 3. Building Step 4 (2026-11-29)

- **The skybox draws one function.** `SonomaSkyView`, in `SonomaSky.hlsl`, gives the air's in-scatter along
  the view ray, the night sky, and either the fallback ground or the sun's disc and glow. The skybox
  multiplies it by the main light's colour, and names no other Sonoma function. `SonomaSkyFactor` and the
  fade are gone from the shaders. `AtmosphereParams` keeps its C# fade, and its tests, until Step 7.
- **The old haze stays beside the model until Step 5.** `SonomaApplyHaze`, `SonomaHazeLight` and
  `SonomaSkyLight` still light the terrain and the sea, so their tests stand, and the sea still reflects the
  old gradient for now. Until Step 5 the sky above the horizon and the haze in front of it are two models,
  so a seam at the horizon is expected in play.
- **The shell in float.** The discriminant is taken at the closest approach, `(r − |h|)(r + |h|)`, as well
  as `c = (|p| − r)(|p| + r)`, so a grazing ray from orbit keeps its intersection: the C#'s `b² − c` would
  lose kilometres of chord in float. The step depth switches to the midpoint form below a climb of 1e-3
  scale heights rather than 1e-4, and `1 − exp(−x)` is a series below 1e-3, so a thin step keeps its light.
- **One exit.** Written with the C#'s early returns, the D3D compiler warned of an uninitialised variable in
  both cylinder branches, because it cannot follow an out parameter through an early return. The shell's
  functions now compute every intersection and return once. HLSL's `&&` does not short-circuit anyway.
- **The disc and the glow.**
  - The disc is limb-darkened (`1 − 0.6 (1 − μ)`), its edge softened over its last tenth, and measured by
    the chord `|dir − toSun|`, which keeps its digits where `1 − cos` does not.
  - The glow falls to 1/e at six radii. It is weighted by `1 − ρM` at the camera, Mie's density there, so
    it rises as the Mie halo it stands in for fades with altitude: 0 at the ground, nearly 1 a few scale
    heights up, and 1 outside a ring.
  - Both are in the colour of the sun above the air, dimmed by the view ray's transmittance.
- **The render check.**
  - `AtmosphereSkyTests.TheSkyboxDrawsTheModel` draws `SonomaSkyView` through a test-only probe shader,
    `SonomaSkyProbe.shader`, one pixel per ray, into a one-row float target. It compares the pixels with
    `AtmosphereModel` in double, at the same 16 steps and reading the same baked table.
  - It draws 26 rays in four worlds:
    - Earth by day, at sunset and at night, into the ground, at the sun's disc and halo, and from orbit at
      the lit and backlit limb, the day side, space and the sun;
    - the ring, across to its far side and out of a rim;
    - the terrarium;
    - a plane, from the ground and from above its air.
  - Every ray agreed within 0.05%, against the test's 3%.
  - The figures it prints, per unit of light:

    | ray | rgb |
    |---|---|
    | the noon zenith | (0.045, 0.073, 0.145) |
    | the horizon | (0.19, 0.26, 0.31) |
    | the sunset horizon | (1.11, 0.44, 0.044) |
    | the noon disc | 20.0 |
    | the disc from orbit | (22.1, 23.5, 27.4) |
    | the lit limb from orbit | (0.085, 0.18, 0.35) |
    | the ring's far side at night | (0.17, 0.18, 0.19) |

    The ring's far side is lit, because the sun that has set on the near floor is up over the far one.
- **Tests.**
  - `TheSkyboxDrawsTheSharedSky` is reworked:
    - the skybox draws `SonomaSkyView` from the absolute camera, per unit of light, and names no other
      Sonoma function;
    - the include holds the model's functions, reads the tables `AtmosphereLuts` binds at
      `AtmosphereTables`' sizes, and nothing fades.
  - `TheSkyboxCompiles` now passes with no warning.
  - The Editor's suite passed 345 and failed the four from assets edited in memory.

### 4. Building Step 5 (2026-11-29)

- **Four functions, one per thing ForwardLit takes from the model,** all in `SonomaSky.hlsl`, per unit of
  the light, multiplied by `ml.color` at the call:
  - `SonomaSunLight`, the transmittance table at the fragment's altitude and sun angle;
  - `SonomaAmbient`, `AtmosphereModel.Ambient` with the ambient table for the sky;
  - `SonomaAerialPerspective`, the 6-step in-scatter from the camera to the fragment;
  - `SonomaSkyLight`, the sea's reflection, a 4-step march.
- **The night sky in the haze.** The aerial perspective adds the night sky by `1 − T`, so fully hazed ground
  is exactly what the skybox draws behind it, by night as by day.
- **The reflection starts a metre up and no lower than the horizon.** A float position puts the sea's
  surface on either side of the base surface, so a ray from it could start in the ground. A ray reflected
  below the horizon, off a wave's back, is lifted to it and takes the horizon's colour, as the old gradient
  did.
- **The aerial perspective has a core that takes the eye**, `SonomaAerialPerspectiveFrom`, which the probe
  calls with no camera. The terrain and sea call the wrapper, which takes the eye from
  `_WorldSpaceCameraPos` and the ray from render space.
- **The sun in the sea's light.** `light`, which the diffuse, the glint, the crests' backlight and the foam
  share, takes the sun's transmittance once. The foam's ambient is the model's.
- **No air.** The sun's light is 1, the ambient 0, the haze nothing and the reflection black, so a world with
  no `AtmosphereSettings` is lit by its light alone under a black sky.
- **The plain path keeps its bits.** `SampleScene`'s direct light is still written operation for operation
  as before, so it is not reassociated, and `ShaderSkyIsAForwardLitFeature` holds it.
- **The old haze is gone from the shaders:** `SonomaApplyHaze`, `SonomaHazeLight`, `SonomaOpticalDepth`,
  the old `SonomaSkyLight`, and the declarations of `_SonomaSkyAmbient`, `_SonomaGroundAmbient`, `_SonomaHaze`
  and `_SonomaAtmosphere`. `TerrainRoot` still pushes them, which nothing reads, until Step 7 removes their
  settings.
- **The render check for the ground and sea.** `TheGroundAndSeaFollowTheModel` runs the four functions
  through the probe in 27 cases across the four worlds, against the model reading the same tables. Every case
  agreed within about 0.1%, against the test's 3%. On Earth at noon, per unit of light:

  | case | rgb |
  |---|---|
  | the sun's light | (0.99, 0.98, 0.96) |
  | the sun 4° up | (0.43, 0.22, 0.04) |
  | the ambient facing up | (0.067, 0.107, 0.200) |
  | the ambient facing down | (0.193, 0.201, 0.220) |
  | the sea reflecting 10° above the horizon | (0.094, 0.172, 0.309) |
  | the sea reflecting the horizon | (0.21, 0.28, 0.32) |
  | ground 60 km off, hazed | (0.21, 0.21, 0.24) |

  Ground of albedo 0.2 bounces more than the sky gives from above. That is physical for a clear sky, and is
  for the tuning in Step 7: `SkyIntensity` and `MultiScatter` raise the sky's share.
- **Tests.**
  - `GeomorphTests.ShaderSkyIsAForwardLitFeature` and `OceanShaderTests.OceanSkyIsAForwardLitFeature` check
    the model's globals and calls, and that nothing reads the old ambient.
  - `OceanShadingReadsTheWaves` checks the reflection is the model's march along the reflected ray, lifted
    off a wave's back.
  - Every terrain, ocean and skybox pass compiles with no warning, with the keyword on and off.
  - The Editor's suite passed 346 and failed the four from assets edited in memory. The look in play is not
    yet judged.
- **In play (2026-11-29).** The user found the night side lit. The cause was that `_SONOMA_SKY` was off,
  unsaved, in the Editor's copies of `TerrainBiomes.mat` and `Ocean.mat`, so the plain path's uniform
  Trilight ambient lit both hemispheres. With it back on the night side is dark.

### 5. Building Step 6 (2026-11-29)

- **Unity's convention, measured.** `SphericalHarmonicsL2` holds its coefficients already convolved for a
  diffuse surface, in the order 1, y, z, x, then L2:
  - `AddAmbientLight(C)` stores `[0] = C`, and `Evaluate` gives C in every direction;
  - a light from straight up evaluates to 2.0 up and 0.1176 down, the cosine-convolved ratio of 17, not
    radiance's 3.

  So `Evaluate(n)`, and the shader's `SampleSH(n)`, is `c0 + c1 n.y + c2 n.z + c3 n.x` plus the L2 terms.
  The shader's ambient, `lerp(ground, sky, (1 + n·up) / 2) + night`, is linear in n, so L0 and L1 hold it
  exactly: `L0 = (sky + ground) / 2 + night` and `L1 = (sky − ground) / 2` along the up
  (`AtmosphereTables.ProbeCoefficients`). The L2 terms are 0.
- **Only Skybox mode draws a probe a script sets.** Measured on a quad a camera drew:
  - in Skybox mode `SampleSH` drew the script's probe to the fourth decimal;
  - in Trilight and Flat mode Unity rebuilt the probe from the scene's colours and drew those.

  So the five stress scenes and `ContinentSandbox` run Skybox mode. `SampleScene` keeps Trilight, and
  `TerrainRoot` sets the probe only in Skybox mode, so a scene opts in by its mode.
  `AtmosphereSkyTests.AScriptSetProbeIsDrawnOnlyInSkyboxMode` holds Unity to this behaviour.
- **What a frame does.** `TerrainRoot.PushAmbientProbe`, in `RunFrame`, takes the real camera, not a frozen
  LOD's, and `RenderSettings.sun`. It reads the tables at the camera through `AtmosphereTables.AmbientAt`,
  which is `SonomaAmbient`'s arithmetic. It multiplies by the light's colour, as `ml.color` has it: linear,
  times the intensity, and times the colour temperature where the pipeline uses one. Then it sets
  `RenderSettings.ambientProbe`. A settled frame allocates nothing.
- **The CPU reads the tables the GPU reads.** Every bake copies the half-precision texels into
  `AtmosphereLuts.TransmittanceTable` and `AmbientTable`, filled in place.
- **The ambient bake took more steps.** The probe's test against the model found the sky's ambient on the
  ring 12% over the exact model, with the sun 6° up. The error was the bake's, not the probe's: the steps
  along each ray, not the directions. With the sun low, the long rays near the horizon dominate, and 12
  steps along a ring's chords overcount, as these figures for a surface facing up 400 m above the floor
  show:

  | | 12 steps | 24 | 48 |
  |---|---|---|---|
  | the ring | 0.100 | 0.088 | 0.085 |
  | Earth | 0.070 | 0.066 | 0.065 |

  `AmbientSteps` went from 12 to 32. The bake went from 17 to 44 ms on Earth, 41 on the ring and 36 on a
  plane: over the 30 ms target, though it runs only at a build and when the settings change. Step 5's
  terrain and sea read the same table, so their ambient at a low sun changed with it.
- **The tables away from the ring's middle.** They assume the sky depends on the altitude and the sun's
  angle alone. Inside a cylinder that holds only half way along, where the tables are baked: 125 km
  towards a rim, the probe facing up was 12% over the exact model with the sun 6° up (A3).
- **Tests.**
  - `AtmosphereTableTests.ProbeCoefficientsAreTheShadersAmbient`, pure: the coefficients are the shader's
    ambient for every normal and up.
  - `AtmosphereLutTests.TheProbeIsTheShadersAmbient`: the probe through Unity's `Evaluate` is the shader's
    ambient to 1e-5, on a sphere and a ring, by day, at sunset and at night. Facing up it is within 8% of
    the model integrated to convergence.
  - `TerrainRootTests.AFrameSetsTheSceneAmbientAtTheCamera`: a frame sets the probe at the camera,
    coefficient for coefficient, turned to the camera's up, and 20 settled frames allocate nothing.
  - The render check's ambient case now goes through `AmbientAt` and `ProbeCoefficients`, so the shader's
    ambient and the scene's probe are held to one formula.
  - `EverySceneDrawsTheAtmosphereSkybox` holds the stress scenes to Skybox mode and `SampleScene` to
    Trilight.
  - The Editor's suite passed 353. It failed two, from assets the Editor still holds edited in memory:
    Earth's `HazeColor` and Grassland's colour.

### 6. Building Step 7 (2026-11-29)

- **The user's hand-edits went first, at their word:** the materials, Grassland's colour, the default volume
  profile's temperature, Earth's atmosphere and terrain settings, the waves and the sandbox's continents,
  back to what git holds. The build profile, `PC_Renderer` and `ProjectSettings`, configuration rather than
  tuning, were left as they were.
- **One home.** `AtmosphereSettings` holds only the model's fields. `Thickness`, `FadeDistance`,
  `HazeColor` and `SkyGradientHeight` are gone, and so is `AtmosphereParams`, with its fade and its tests,
  since `AtmosphereModel.Create` validates the model. `TerrainSettings` loses `SkyAmbient`,
  `GroundAmbient`, `HazeVisibility` and `HazeScaleHeight`, and `TerrainRoot` pushes only `_SonomaSurface`
  beside the model's globals. The assets were rewritten without the old keys.
- **The worlds.**

  | world | top of the air | Rayleigh, per million metres; scale height | Mie; scale height |
  |---|---|---|---|
  | Earth, the small planet | 80 km | 5.8, 13.5, 33.1; 8 km | 20; 1.2 km |
  | the ring, the narrow ring | 80 km | the same | 6; 1.2 km |
  | the terrarium | 10 km, its radius: the drum is full | the same | 20; 2 km |
  | `SampleScene` | 500 m | ×160: 928, 2,160, 5,296; 50 m | 3,200; 7.5 m |

  - **Mie from the old visibility.** The old haze set Mie on each world: extinction 3.912 / visibility,
    less Rayleigh's green. Earth's 120 km gives `EarthLike`'s 20, and the rings' 200 km gives 6.
  - **The terrarium's haze was lightened.** Its old 30 km gives about 100, and at that the noon zenith was
    grey, (0.20, 0.22, 0.26). At 20 over 2 km it is blue, with blue 2.3 times red, the horizon is pale, and
    5 km along the floor still keeps about 80%.
  - **`SampleScene`, a 300 m sphere, shrinks Earth's air by 160.** Shrunk by 20, the vertical depths were
    Earth's but the horizon was darker than the zenith. A horizontal path is about √(2 R H) long, nearly
    the vertical one on so small a world, so nothing whitens it. At 160 the horizon is paler and brighter
    than the zenith, with red over blue 0.30 against 0.28, and a 5° sun reddens to (0.85, 0.77, 0.59).
  - **The rest are `EarthLike`.** The light, night and sun fields are its values on every world.
- **Bloom.** `StressSceneProfile.asset` is `SampleSceneProfile` with its bloom at a threshold of 2,
  intensity 0.6 and scatter 0.7, so the disc and the glints bloom and the brightest sky does not. The five
  stress scenes and `ContinentSandbox` run it; `SampleScene` keeps its own.
- **Tests.**
  - `EveryWorldHasItsAtmosphere` builds each scene's surface from its file. It holds each world's air to
    the model's acceptance, to no old keys, and to a noon sky blue overhead and paler at the horizon. It
    also holds the planets' and rings' air at 80 km, and the terrarium's to its radius.
  - `TheStressScenesBloomTheSun` holds the profile and the scenes, reading both as text, since the test
    assembly references no render pipeline.
  - `MacroMapsTests` asks for the stress scenes' air rather than their haze.
  - The Editor's suite passed 350 with no failures, the first green run of the pass, now that the
    hand-edits are gone.
- **Tuning by eye is next,** world by world, with the user.

### 7. Tuning Earth (2026-11-29)

- **How the views were taken.** In play in `EarthStress`, the camera was placed relative to the sun:
  - noon over snow and over the sea;
  - a sunset over the sea, facing the sun;
  - orbit at 3,000 km, facing the lit limb.

  Each was rendered from the camera.
  - **Capture through a float target.** Rendered into an 8-bit sRGB target, URP clipped every highlight at
    0.82 towards white, and the setting sun came out (0.82, 0.82, 0.79). Through a float target, then
    converted to sRGB, it is (0.99, 0.89, 0.36), as the Game view draws it.
- **As shipped.** The sky met the ground and sea with no seam, the sunset reddened, and the limb lit from
  orbit. But at noon the sky was a dull slate, (0.33, 0.42, 0.57) in sRGB at the zenith, darker than snow.
  At sunset the sky away from the sun was olive-grey.
- **Why.** The model's noon zenith has blue only 3.2 times red. Rayleigh alone would give 5.7. Mie, the
  haze carried over from the old 120 km visibility, and the grey half of the multiple-scatter term make up
  the difference. Even with almost no Mie the zenith is at most 4.5 times as blue as red: a physical clear
  sky, less saturated than a photograph's.
- **The user's choices, all four.**
  - **`SkyIntensity` 2.** The sky and its ambient are twice as bright against the ground.
  - **Mie 8.** The noon zenith's blue over red goes from 3.2 to 4.2, the horizon whitens, and land 60 km
    off keeps 26% of its contrast rather than 12%.
  - **Ozone, added to the model.** `AtmosphereScattering.OzoneAbsorption`, `OzoneCentre` and `OzoneWidth`,
    with the matching `AtmosphereSettings` fields:
    - a tent from 10 to 40 km peaking at 25 km, absorbing 0.650, 1.881 and 0.085 per million metres at
      its peak, in the extinction and not the scattering;
    - a step's depth is exact for an altitude linear along it, through the tent's piecewise-quadratic
      column (`OzoneColumn`);
    - in the shader the threshold for the midpoint form is 10 m, against the C#'s 1 m, for float.

    `EarthLike` carries Earth's ozone, and so do the planets and rings. The terrarium and `SampleScene`
    have none, since their air ends below the layer.
  - **A bigger, dimmer sun.** `SunAngularRadius` went from 0.5° to 1°. `SunDiscIntensity` went from 20 to
    5: at 20 the setting disc, times the scene's light intensity of 2, was (16, 6, 0.9), which the neutral
    tonemapper drives towards white. At 5 it stays cream-yellow at sunset and still blooms at noon.
- **What they give.**
  - Noon over the sea is brighter and bluer, with a pale horizon.
  - The sunset has a cream-yellow disc, a golden glow and a gold glint path.
  - Ozone moved the sunset sky away from the sun from olive to a grey-mauve. It is still not blue, and an
    artistic saturation control would be the next lever.
  - From orbit the day side is hazier and paler than at `SkyIntensity` 1, since the extra in-scatter also
    brightens the view from above. About 1.5 would trade some noon brightness for a darker ocean from space.
- **Tests.**
  - `TheOzoneColumnIsTheTentsIntegral`: the column against a fine sum across the tent's corners.
  - `OzoneKeepsTheTwilightZenithBlue`: blue's share of the zenith with the sun 2° down is over 5 points
    higher with ozone, and the noon zenith moves under 5%.
  - Create refuses negative ozone, a layer of no width and a NaN centre.
  - The settings' defaults are held to `EarthLike`'s ozone.
  - The render checks push ozone, so they hold the shader's ozone to the C#'s.
  - The Editor's suite passed 352 with no failures.

### 8. Tuning the small planet (2026-11-29)

- **Earth's tuned values, kept at the user's word:** `SkyIntensity` 2, Mie 8, and a 1° sun at disc
  intensity 5, with Earth's ozone.
- **What they give.** Viewed at noon over land, at sunset over the sea, and from orbit at 750 km:
  - **Noon:** a clear blue gradient to a pale horizon.
  - **Sunset:** paler and yellower than Earth's. A low sun's path through the air is about √(2 R H) long,
    so a planet a quarter of Earth's radius gives it about half the path and less reddening. Doubling the
    scale heights would restore Earth's sunset; the user kept the smaller world's own.
  - **Orbit:** the 80 km shell is a thicker blue rim against the smaller disc.
- **The bake's time.** Since the ambient's 32 steps and ozone, a bake on Earth measures 44–70 ms in the
  Editor, and higher with the Editor's window in the background, where an ozone-free bake took 61 ms. Ozone
  itself costs about 6%. `ABakeIsQuick`'s ceiling went from 60 to 100 ms: a bake runs at a build and when the
  settings change, never in a frame, and the test is there to catch a bake gone managed, not a slow machine.
  The plan's first target of 30 ms is not met.
- **How the views are taken.** A temporary, uncommitted Editor helper, `AtmosphereViews`, places the camera
  relative to the sun and captures through a float target. The 8-bit capture's highlight clipping is
  described in amendment 7.

### 9. Tuning the ring (2026-11-29)

- **Values kept at the user's word.** Earth's `SkyIntensity` 2 and its 1° sun at disc intensity 5, with
  the ring's own lighter haze, Mie 6. The views were taken halfway along, 30 m up: noon with the sun 50° up,
  looking round the ring 12° above the floor, and a sunset over the sea with the sun 3° up.
- **Noon.**
  - **The arch.** It is a bright, pale channel of haze. Rays that stay inside the band run through
    hundreds of kilometres of air before they reach the floor rising ahead. Above it, rays that climb out of
    the band cross the empty middle of the ring and show the blue of the far side's air.
  - **The hard edges** round the channel are the far floor's terminator, where the rays land past the far
    side's sunset. They are not the march: along the ring's curve the 16-step sky is within about 6% of a
    512-step one, and the brightness falls over 22–25° of pitch in both.
  - **The cause.** The scene's sun is a directional light across the ring's axis, so the far side has a
    night. A real ringworld's sun sits on its axis and keeps the whole floor lit, which CLAUDE.md already
    records as needing shader work.
- **Sunset.**
  - **The colour.** Deep orange, deeper than the planets': on a concave floor a low sun's light runs through
    more air.
  - **Two straight lines across the sky** are where the camera's rays stop meeting the far floor and leave
    through the ring's open rim instead: the edge of the ring's far side, in perspective.
  - **Dark flecks on the water** are wave facets reflecting rays that cross the ring to its far floor, in
    darkness at this sun.

### 10. A cylinder's own shadow (2026-11-29)

- **What the user saw.** From outside the ring, the day/night line ran straight along the axis whatever
  the sun's angle, and it was hard. Nothing glowed on the band's edge in front of the sun.
- **Why.** A cylinder's sunlight came from the table alone, by the sun's angle above each point's local
  horizon. There the up points at the axis, so only the sun's direction across the axis counted, and its
  tilt along the axis never entered. Nothing asked whether the sun's ray left the ring. The air by the
  band's edge in front of the sun had the sun below its horizon, so it scattered nothing, though sunlight
  comes in through the open rim there.
- **The shadow.** `AtmosphereShell.SunVisibility` decides whether a point inside a cylinder sees the sun:
  - lit if the sun's ray from the point leaves through an open rim before meeting the wall;
  - the point's radius is convex along the ray, so the ray is inside all the way if it is inside where it
    crosses the rim's plane;
  - the angle by which it clears the rim's edge is smoothed over the sun's disc for a penumbra, using the
    new `AtmosphereScattering.SunAngularRadius`, the settings' `SunAngularRadius`;
  - a sun with no component along the axis lights nothing inside, and a sphere or a plane is always 1.

  `SonomaSunVisibility` repeats it in float.
- **Where it applies.** The model and the shader multiply it into:
  - the sun's light at every step of the sky's march;
  - the fallback ground;
  - the terrain's and sea's direct sun;
  - the day part of the ambient (`SonomaAmbient`, `AtmosphereLuts.AmbientProbe`), so a shadowed floor
    goes to the night ambient rather than a dim day.

  The ambient table is baked unshadowed (`selfShadow: false`), since the shadow depends on the position
  along the axis, which the table does not hold.
- **The rings' sun.** A directional sun lights at most half the floor, the side facing it.
  - Tilting it towards the axis lets more of that side see it through a rim, but lowers it: its highest
    elevation anywhere is its angle from the axis.
  - The lit share of the floor, measured over 360 × 50 points:

    | sun's angle from the axis | the ring | the narrow ring |
    |---|---|---|
    | 65°, as it was | 35% | 47% |
    | 45° | 44% | 49% |
    | 35° | 46% | 49% |
    | 25° | 47% | 49% |

  - Both rings now run 45°, keeping the bearing round the axis. Each scene's starting camera stays in full
    sun, now 41° up rather than 58°.
  - `RingworldStress`'s unsaved changes in the Editor were discarded at the user's word before saving.
    Saving also wrote `TerrainRoot`'s `FrameLog` fields, at their defaults, into both scenes.
- **What it gives.** From the sun's side the lit inner wall's edges curve and run diagonally across the
  band, set by where the sun comes in through the rim, with a reddened fringe where it grazes the rim
  through a long path of air. The terrarium shadows itself by the same rule. Its sun is to become a
  central light, a separate piece of work.
- **Tests.**
  - `ACylinderShadowsItselfButNotThroughItsRims`, pure: a sun across the axis lights nothing; near the
    rim the light comes in through, the floor is lit, and far from it, with a steep sun, it is not; along
    the floor the light goes once, smoothly, through a penumbra of several points; a sphere and a plane
    are never shadowed here.
  - `EveryTopologyHasABlueDaySky` now asks for a ring sky lit far above the night's, and one behind the
    far wall that is not.
  - The render checks give the cylinders a sun that leans along the axis, and add the shadow's sunlight
    and ambient; the shader matches the C# on every case.
  - The probe test and `EveryWorldHasItsAtmosphere` lean the cylinders' sun the same way.
  - The Editor's suite passed 353 with no failures.
- **The ring's night ambient,** the user's own tuning: a neutral 0.14 rather than the bluish (0.10, 0.11,
  0.14), so its shadowed floor reads more clearly.

### 11. Tuning the narrow ring (2026-11-29)

- **The ring's tuned values, kept at the user's word.** `SkyIntensity` 2, a 1° sun at disc intensity 5,
  and the grey night ambient of 0.14, with its own haze of 6. Its sun is 45° from the axis, as the ring's
  is (amendment 10).
- **What they give.** On the floor halfway across, the sun 35° up, looking round the ring 10° above the
  floor:
  - the arch rises ahead as a slim pillar of pale haze, the band's 187.5 km width seen edge-on, curving up
    from the horizon into a blue sky;
  - the sea and the far coast in front fade into it.

### 12. Tuning `SampleScene` (2026-11-29)

- **The other worlds' presentation, kept at the user's word.** `SkyIntensity` 2 and a 1° sun at disc
  intensity 5, on its shrunk air (amendment 6).
- **What they give.**
  - **From space.** The opening view, from 1.9 km out, shows a green planet in a bright blue-white halo.
    The planet is not hazed, since its material runs the plain path, as the M3 reference scene should.
  - **On its surface.** Noon is a blue gradient to a pale horizon, and a 3° sun a warm glow round the disc.
- **A known defect, left at the user's word.** The skybox's stand-in ground is the base surface. Where the
  real terrain dips below it with no sea to fill it, the stand-in sphere stands above the real horizon as a
  grey dome. Rays that pass over the lower real ground hit it instead of the sky. On `SampleScene`, ±50 m of
  relief on a 300 m sphere, that is plain at noon and at sunset. On every stress world the sea covers the
  ground below sea level, so it does not show there. The fix would put the stand-in ground at the lowest
  the terrain can reach, or at sea level where there is a sea, as one more pushed value mirrored in the C#.

### 13. Step 8: the cost, the documentation and what is left (2026-11-29)

- **How the cost was measured.**
  - **Not a development build.** Two builds, one of `main` for "before", would have taken long, so the cost
    was measured within this branch in Editor play mode on `EarthStress`, on an RTX 3060 Ti.
  - **Not Unity's frame timing.** `FrameTimingManager` reports no GPU time in the Editor on D3D11, even with
    frame-timing stats switched on (they were switched back off), and the Editor in the background
    throttles to about 10 fps.
  - **Timed renders.** So the camera was rendered 30 or 40 times into a texture and the GPU made to
    finish, comparing three setups: the full atmosphere, the sky path off on the terrain and sea, and the
    skybox off as well.
  - **Why 4K.** At 1080p every setup took 3.7–4.5 ms, with no difference above the noise between rounds:
    the render is CPU-bound by URP's setup for some 7,000 chunks. At 4K the per-pixel cost shows, steadily
    across three rounds.

  | view, 3840 × 2160 | full | sky path off | skybox off too | the sky path costs | the skybox costs |
  |---|---|---|---|---|---|
  | the ground, 30 m up | 9.9 ms | 7.5 ms | 5.3 ms | 2.4 ms | 2.2 ms |
  | orbit, 3,000 km | 5.75 ms | 4.3 ms | 3.5 ms | 1.4 ms | 0.85 ms |

  At 8K the ground's costs were about four times as large, 8 ms each. At 1080p they would be about a
  quarter of 4K's: about 1.15 ms at the ground and 0.55 ms in orbit. The plan's fallbacks, in-scatter per
  vertex or camera tables, are not needed on this card. A weaker one, or a build that is no longer
  CPU-bound, should be measured before shipping.
- **Documentation.** CLAUDE.md describes the atmosphere in place of the haze, the fade and the old skybox:
  the status, the systems, the tests, the ocean's reflection, cylinders, the layout and a milestone line.
- **The temporary capture helper,** `Assets/Editor/AtmosphereViews.cs`, was deleted, uncommitted, as
  planned.
- **What is left.**
  - The terrarium's central light: a point light at the axis in the shader and the model, in place of a
    sun direction.
  - `SampleScene`'s stand-in-ground dome (amendment 12).
  - A saturation control for the twilight sky, should it want to be bluer (amendment 7).
  - The AO-style vertex tint, a separate task.

### 14. The terrarium's axial light (2026-11-29)

The terrarium waited for a central light (amendment 13). The user chose a line along the axis, always on.

- **The model.** `AtmosphereSettings.AxialLight` and `AxialLightRadius` (metres) give a cylinder a sun tube
  about its axis in place of a sun. `AtmosphereModel.LightDirection` is then every point's own up, straight
  to the axis, so every point has the light overhead, and `SunVisibility` is 1: nothing inside casts the
  tube's shadow. The march takes the light's direction and both phases at each step, since the direction
  changes along a ray. The ambient table is unchanged: it is baked by altitude and the light's zenith
  angle, and every point's angle is 0. `Create` refuses an axial light off a cylinder, or a tube not inside
  the drum. The scene's directional light still sets the light's colour; its direction is ignored, and
  the terrarium's casts no shadows, which from a fixed direction would contradict a light overhead
  everywhere.
- **The tube.** `AtmosphereShell.AxialTubeDistance` (`SonomaTubeDistance`) is where a ray meets it, within
  the drum's length, and how near the ray passes the axis, for a soft edge over the outer 15% of the
  radius. It glows at `SunDiscIntensity` in the light's colour at its source, `_SonomaSunAbove`, and
  blooms. `_SonomaSunDisc.w` carries the radius, 0 without one; there is no sun disc.
- **The tube in front of the far wall.** The skybox drew it first, and the skybox shows only where no
  terrain was drawn, so the far wall hid it, which the user saw in play. Terrain and sea now draw it in
  their aerial perspective wherever it lies between the camera and the fragment, hazed up to the tube and
  blended over the fragment by its edge. Only pixels on the tube march twice.
- **Tests.** `AtmosphereModelTests.AnAxialLightLightsTheDrumFromItsAxis`: the light overhead everywhere, no
  shadow, the sky as lit near a rim as half way along, the tube's distance, and the refusals. The GPU
  render checks add the terrarium under a 200 m tube: the tube from the floor and near a rim, its edge,
  the light, the ambient, the haze, the reflection, and the tube in front of a far wall, through its
  middle and its edge. Shader and model agree to four figures. Straight up under an axial light is Mie's
  forward glow about the tube, white, so `EveryWorldHasItsAtmosphere` looks 40° along the axis for the
  blue.
- **Tuned by the user in the Editor.** `Height` 8,382 m, leaving a vacuum 1.6 km about the axis; Rayleigh
  (10, 10, 15) e-6 over 677 m; Mie 7.1 with absorption 6.35 over 2 km; `SkyIntensity` 2.61,
  `MultiScatter` 2.68 and a warm grey ground albedo (0.447, 0.378, 0.378); the tube 100 m in radius at
  intensity 5. The sky is near grey, 1.16 times as blue as red away from the tube, so the terrarium's
  blue check asks 1.1 where the other worlds ask 1.5, and its pin that the air reaches the axis became
  one that it runs the axial light. No other world changed.

### 15. The terrarium's cost (2026-11-29)

Measured as amendment 13 measured Earth: Editor play mode, an RTX 3060 Ti, 30 timed renders at
3840 × 2160 per setup, three rounds, in `TerrariumStress` under its tuned air and axial light, 836 m up
with 1,688 chunks drawn.

| view, 3840 × 2160 | full | sky path off | skybox off too | the sky path costs | the skybox costs |
|---|---|---|---|---|---|
| straight up across the drum, the tube over the far wall | 14.7 ms | 9.9 ms | 6.5 ms | 4.9 ms | 3.4 ms |
| level, along the axis | 13.3 ms | 6.5 ms | 5.3 ms | 6.8 ms | 1.1 ms |

- **The sky path costs two to three times Earth's 2.4 ms,** because terrain and sea fill the whole view
  inside a drum, where at Earth's ground half the screen is sky. The level view also has the sea, drawn
  transparent over the floor, in most of the lower half. About a quarter of that at 1080p: 1.2–1.7 ms.
- **The tube costs nothing measurable.** Shrinking it to 1 mm through `_SonomaSunDisc.w`, so that no pixel
  meets it, moved the frame by under 0.1 ms in both views, within the noise between rounds: it covers about
  1% of the screen, and only those pixels march twice.
- **The skybox's 3.4 ms looking up** is where only the rim's opening shows sky. That it costs more than
  Earth's at the ground suggests the skybox's pixels are shaded before the depth test rejects them; not
  investigated here.
- As for Earth, a weaker card, or a build no longer CPU-bound, should be measured before shipping.

### 16. The review of PR #32 (2026-11-30)

Three reviewers read the branch: the C# model, the shaders against it, and the integration. They found no
error in the model, the tables' addressing, the probe's coefficients or the shaders' agreement with the C#.
What they did find, and what was done:

- **An Atmosphere set back after None stayed black.** `TerrainRoot.RefreshAir` rebaked only when the
  asset's `Version` moved, and a `Version` counts one asset's own validations. Cleared during play and set
  back, the same asset was at the same count, so the sky stayed black; another asset at the same count kept
  the old tables. It now remembers the asset too. `TerrainRootTests.AnAtmosphereSetBackAfterNoneIsDrawnAgain`
  fails without it.
- **The top of the air was lit with the sun under the horizon.** `SunTransmittance` returned the full sun at
  the top of the air before a sphere's ground test and a plane's horizon test, so the tables' last row was
  lit for a sun behind the planet, and reads between the last two rows lit the night side's top 2.5 km by a
  few percent. The ground comes first now (`TheTopOfTheAirIsNightUnderTheHorizon`).
- **`Create` let through air that overflows the tables.** The sunlight is divided by the zenith
  transmittance, and the tables are half floats, which end at 65,504, so the accepted 1e-6 put infinities in
  them. It now asks at least 2e-5 (`MinZenithTransmittance`), and `SkyIntensity` at most 100
  (`MaxSkyIntensity`).
- **`SonomaUp`'s guard did nothing.** `1e-30` squared is 0 in float, so a point exactly on a cylinder's axis
  or at a sphere's centre normalised to NaN. It now tests the length and takes `LodVertical`'s fallbacks.
- **Edit-mode teardown left the Editor's sky black.** Disposing the tables the shaders read pushes no air,
  which every `TerrainRoot` test and the bake tests did. `AtmosphereLuts` now raises `UnboundInEditMode`,
  and `TerrainRoot` puts the Editor's sky back once, on the next `delayCall`. The Editor's sky also pushes
  its surface only once `Create` accepts the settings, so refused settings keep both.
- **The terrain's sky variant was never compiled by a test.** `AtmosphereSkyTests.TheTerrainCompiles`
  compiles every pass with the sky and the biomes on and off under every main light shadow keyword, as
  `OceanPassesCompile` does for the sea.

One finding was wrong: that the ambient probe is never set because every scene's Sun Source is unset.
`RenderSettings.sun` falls back to the scene's directional light: in `TerrariumStress`, with `m_Sun` unset,
it returns the Directional Light. Left as they were: a debounce of the 44–70 ms bake on every inspector
event, a NaN on an exactly horizontal plane-grid ray in the C# reference, which no bake reaches and no
scene uses, and the 8% and night-time tolerances of the checks against the model.

### 17. Earth's air and the sea's colours, retuned (2026-12-29)

- **The user's retune, by eye.** It is `EarthAtmosphere.asset`'s, so `EarthStress` and `ContinentSandbox`
  draw it. The small planet and the other worlds keep their own air.

  | field | amendment 7 | now |
  |---|---|---|
  | `RayleighScatter` | (5.8, 13.5, 33.1) | (4, 18, 50) |
  | `RayleighScaleHeight` | 8,000 m | 6,598 m |
  | `MieScatter` | 8 | 11.97 |
  | `OzoneAbsorption` | (0.65, 1.881, 0.085) | (1.18, 1.94, 0.085) |
  | `SkyIntensity`, `MultiScatter` | 2, 0.5 | 1.37, 0.8 |
  | `GroundAlbedo` (sRGB) | 0.484 | 0.509 |
  | `NightSky` (sRGB) | (0.0194, 0.0258, 0.0509) | (0.0097, 0.0129, 0.0258) |
  | `NightAmbient` (sRGB) | (0.0999, 0.112, 0.1426) | (0.169, 0.174, 0.179) |
  | `SunAngularRadius` | 1° | 1.62° |

- **What it gives.** The noon zenith is 6.5 times as blue as red, against 4.2. The night sky is half as
  bright, and the night side's ground brighter and greyer. The sun's glow falls off over six disc radii, so
  it is wider with the disc.
- **Why red Rayleigh is 4.** The retune first had it at 1.6, and the sky opposite a low sun went green: by
  then the air has absorbed the blue, and with little red scattered, green is what is left. With the sun 5°
  up the sky near the horizon there was (0.13, 0.21, 0.06), against (0.33, 0.29, 0.13) before the retune, and
  is (0.20, 0.21, 0.06) at 4. Lowering green, or restoring the old ozone or Mie, hardly helped. Some green is
  left at 10°; 5.8 would nearly remove it, for a noon ratio of 5.4.
- **Why the night sky is not 0.** The retune first had it black, against the requirement of a night that is
  dark, not black. Distant ground also hazes to the night sky, and so went black over lit ground nearby.
- **The sea, in every stress scene,** since they share `Ocean.mat`: `_ShallowColor` (0.05, 0.35, 0.38) →
  (0.072, 0.497, 0.547) and `_DeepColor` (0.03, 0.16, 0.33) → (0.043, 0.139, 0.26). `_CrestColor` stays at
  (0.22, 0.58, 0.56): a darker one was tried, and being darker than the new shallows it darkened the crests
  over water less than about 10 m deep.
- **How it was measured.** The figures are from a port of `AtmosphereModel`'s sphere outside the Editor,
  32 steps a ray, 2 m up, linear, per unit of light. The port reproduces amendment 7's 4.2. When this was
  written the final values had not been rendered or run through the Editor's suite.

### 18. The rings' reflected light (2027-01-01)

The user asked for the rings' dark side to be lit by the sunlit side, with a glow like a moon's. It is built as
a term of the ambient rather than a second directional `Light`, which none of our shaders reads and URP gives no
shadow.

- **The light.** At a point whose up is `u`, with the sun towards `s`: the direction is `g = -s_xy / |s_xy|`, and
  the light on a surface of normal `n` is `C |s_xy| smoothstep(0, 0.2, u . g) max(n . g, 0)`. The lit floor is the
  one whose up faces the sun, so from the dark side it lies along `g`, straight overhead at midnight. `|s_xy|` is
  the share of the sun that falls square on the lit floor, and takes the light to nothing where a sun along the
  axis leaves `g` undefined. The fade keeps the light from coming up through the floor by day.
- **What takes it.** Everything that calls `SonomaAmbient`, the skybox's stand-in ground, and the ambient probe, to
  three bands, within a tenth of the light. The sea adds a glint, no sharper than a power of 48, because the source
  is an arch across the sky and not a disc.
- **The strength.** A floor point sees the strip opposite with a form factor of about its width over the diameter,
  half of it lit: about 0.2 on the wide ring and 0.04 on the narrow one. At a reflectance of 0.3 that gives a
  strength of about 0.05 and 0.01. In play 0.06 was hardly visible and 0.12 still dark, so both rings run 0.2, in
  sRGB (0.7, 0.84, 1). The flat night ambient came down from 0.14 to 0.09, which in linear light is from 0.018 to
  0.009, so that shade stays darker than light.
- **Left out.** Cast shadows, and the night air, which the glow does not light. The glow does not weaken along the
  axis towards the rims, though the sun reaches only part of the floor's width.
- **The user's retune, the same day.** The narrow ring's night is darker: `ReflectedStrength` 0.138, `NightAmbient`
  0.14 → 0.02 and `NightSky` (0.0194, 0.0258, 0.0509) → (0.0073, 0.0102, 0.019), so nearly all the light on its
  dark side is the glow. The wide ring keeps the values above.
- **The sea, in every stress scene,** in the same retune: `_DeepColor` (0.043, 0.139, 0.26) → (0.035, 0.110, 0.208).
  `_FarSmoothness` was first lowered too, 1 → 0.249, for a softer glint far off. But from orbit by day that spread
  the sun's glint over whole seas and turned them a pinkish grey, close to the land's colour. So it is 1 again, and
  the rings' glow has a far smoothness of its own, `_GlowFarSmoothness` 0.249, which keeps the nights as tuned.

---

### 19. Night vision (2027-01-02)

The user found the worlds too saturated at night, on the planets and the rings alike. An eye sees no colour by
starlight: the cones give out and the rods take over, which have no colour, hardly see red and see blue-green best.
So the dark of the picture goes that way, in a full-screen pass (`NightVisionFeature`) before bloom and tonemapping.

- **A pixel.** Its share of rod vision runs from 1 at a luminance of `Dark` to 0 at `Bright`, a smoothstep in stops.
  What the rods see is linear sRGB weighted (0.033, 0.765, 0.202), which is Larson's fit
  `Y (1.33 (1 + (Y + Z) / X) - 1.68)` for each primary, scaled so that a grey keeps its brightness. A red goes to
  about a sixth of its luminance and a blue to 2.8 times. The tint is scaled to a luminance of 1, so it does not
  change the brightness either.
- **When.** Luminance alone would grey the shade of a forest and the deep sea at noon. `EyeLight` takes the sun and
  the sky's light on level ground at the camera from the atmosphere's tables, without the night ambient and a
  ring's reflected light. The effect is full at 0 and gone at `Daylight`, 0.15 against about 0.8 at noon, and then
  there is no pass. Above the air it is held at `Space`.
- **Built-in colour curves were not used.** Lum Vs Sat knows a pixel's brightness and not the time of day, and it
  takes saturation out without the shift from red to blue.
- **The far camera.** On a ring near the ground the picture is finished by `FarCameraStack`'s second camera, so the
  pass runs at the last camera of a stack and the feature is on both renderers.
- **The tuning.** First a `Strength` of 0.9 between 0.02 and 0.3: that greyed a ring's sunlit sea seen from above
  and the last sun on Earth's trees. Then 0.85 between 0.015 and 0.1, with a tint of sRGB (0.76, 0.87, 1). The user turned
  `Strength` down to 0.5 the same day, which leaves the night some of its colour.
- **Its own target has 16 bits a channel.** The picture's 11, 11 and 10 bits have a coarser blue, and the darkest
  greys came out green in them.
- **Measured** (Editor, RTX 3060 Ti, 1080p, at night, switched off and on in turns): 5.30 ms of GPU without and
  5.42 with on `EarthStress`, 6.79 and 7.15 on `RingworldStress`. By day nothing is drawn, and the pictures'
  mean saturation at noon is the same with and without, on all four worlds. At night it falls from 0.63 to 0.33 on
  Earth and from 0.47 to 0.27 on the wide ring, at a `Strength` of 0.85.
- **Left out.** The eye's slow adaptation to the dark, its loss of sharpness, and its noise.
