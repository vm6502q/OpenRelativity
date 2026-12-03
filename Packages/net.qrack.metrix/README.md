# Metrix for OpenRelativity

An offline-baked, relativistic, compressible "probability fluid" for the
vm6502q fork of OpenRelativity. The solver is the Metrix quantum walk from
[pyqrack-examples/misc/fluids](https://github.com/vm6502q/pyqrack-examples/tree/main/misc/fluids)
(`metrix.py`), ported to C#: a Dirac-type walk on close-packed lattices,
whose locally conserved probability current behaves like a fluid. On top of
the walk sit three site-local knobs: pressure (an equation of state),
viscosity (filtered bulk viscosity) and tunneling surgery (reflecting
regions). Every step keeps the norm exact.

## Tunneling

Because the walk is a Dirac-type wave equation, a finite barrier leaks:
the fluid quantum mechanically tunnels. `tunnelingSurgery` (default on)
chooses what `reflectingBoxes` do:

- **On:** the boxes are cut out of the walk with a full-reflection coin, so
  nothing tunnels (as in `no_tunnel.py`).
- **Off:** each box is a finite potential step of `barrierPotential`, per
  unit mass in world units²/s² (g·h for a step of height h). Fluid with less
  kinetic energy per unit mass is classically reflected but partly tunnels.
  Above about 2·c_f² the barrier is in the Klein regime: transmission rises
  again, with near-total resonances at some heights. The Inspector warns
  there. A
  barrier phase of π per step or more is rejected, since the lattice
  aliases it.

The gizmo draws surgery boxes red and finite barriers magenta. Grid-edge
walls (`Boundary.ReflectingWalls`) always reflect, because they are the
edge of the domain. In `metrix.py` the same switch is
`SparseWalk(..., reflect=mask, tunneling_surgery=False)`, with the barrier
given in `V`.

The fluid is **baked in the Editor** and **played back in world time**. It
does not interact with the player, colliders or other physics objects, by
design.

## Phase and velocity

The fluid is a complex amplitude, and its phase is what carries the motion.

- **Blob phase.** Each `Blob` has a `phase` (degrees). Only phase relative to
  other blobs is observable: where blobs meet they interfere, and 0° vs 180°
  swaps bright and dark fringes. In a 1D head-on collision at ±4 units/s the
  midpoint density is 2.29× the initial peak at 0°, 1.16× at 90° and 0.025×
  at 180°. The 180° node isn't exact, because the walk's mirror symmetry swaps
  its direction components.
- **Velocity bakes.** With `bakeVelocity`, every frame also stores the fluid
  velocity per site. It comes from the walk's probability current
  j = Σ_d e_d |ψ_d|² (the direction populations). Each component hops exactly
  one site per step, so j summed over the grid is exactly the step's
  center-of-mass displacement, and |j| ≤ ρ keeps speeds ≤ c_f.
- **Filtering.** The instantaneous current trembles at the Compton frequency
  (Zitterbewegung). A Gaussian blob's momentum spread puts a little amplitude
  on the negative-energy branch, which makes the current flicker by ±20%
  for a 1-unit blob at 3 units/s, though the density barely moves. The bake
  therefore stores a time-filtered j̄/ρ̄ over `velocityFilterPeriods` Compton
  periods (default 2), which brings that to about ±5%. The filter only
  observes: the walk's amplitudes are bit-identical with it on or off.
- **Playback.** `MetrixFluidPlayback.SampleVelocity(worldPos)` and
  `SampleDensity(worldPos)` read the shown frame. `FlowTexture` (RG float,
  in-plane slice velocity) is bound to the chunk materials as `_MetrixFlow`
  when their shader declares it, for flow-mapped textures, foam or motion
  blur. Velocities are per fluid second; multiply by `playbackSpeed` for the
  on-screen rate.
- **Cost.** Velocity adds `dims` × 2 bytes per site per frame (a 2D bake
  roughly triples), and the filter adds 1 + `dims` floats per site to the
  solver. It's off by default. Bake format version 2 holds it; version 1
  bakes still load.

## Layout

| Path | Contents |
|---|---|
| `Runtime/Core/` | Engine-independent solver (`net.qrack.metrix.core`, `noEngineReferences`): `Geometry` (1D chain, 2D triangular, 3D FCC; walk calibration), `TileHash` (sparse tile table), `SparseWalk` (sparse tiled walk with pressure, viscosity, reflection). Plain parallel C#, float32. |
| `Runtime/` | Unity layer: `MetrixFluid` (parameters and baking), `MetrixFluidPlayback` (world-time playback and display), `MetrixGridMap`, `MetrixBakeFormat`. |
| `Editor/` | `MetrixFluidEditor`: derived quantities, settings checks, **Bake** button. |
| `Tests/` | EditMode tests against golden files from `metrix.py` (`Tests/Golden`); generator in `Tests/Tools~`. |

## Quick start

1. In an OpenRelativity scene (with a `GameState`), add an empty GameObject
   with **MetrixFluid** and **MetrixFluidPlayback**.
2. Place blobs (local space). The gizmo shows the grid box, blobs and
   reflecting boxes (red: full reflection; magenta: tunnelable barrier).
3. Check the Inspector's derived values and warnings, then press **Bake**.
   The `.bytes` file goes to `bakePath` and is assigned to both components.
4. Press Play. The playback creates a slice display out of relativistic chunks.

## Units and heuristics

The fluid's `fluidLightSpeed` (c_f), `fluidHbar` and `fluidMass` are
**heuristic** parameters of the fluid model, not the game's constants:

- **Time step** dt = `latticeSpacing` / c_f. One hop per step, so c_f is also
  the fluid's maximum speed.
- **Mass angle** θ = m c_f Δx / ħ is the rest phase per step (Compton
  frequency × dt). Keep it in about 0.2–0.5.
- **`isotropy`** (2D/3D): the fraction of θ given to transverse direction
  mixing. It selects a single, isotropic rest branch; the rest phase stays
  exactly θ.
- **Effective mass** m_eff is computed from the walk's own dispersion
  (`Geometry.EffectiveMass`). It calibrates gravity, and drift speeds are set
  by inverting the exact dispersion (`MomentumForVelocity`). So drift speeds
  and fall rates come out in true world units in every dimension.
- **Fluid-likeness.** A blob spreads from "quantum pressure" at about
  c_f / (2 m_eff σ_sites), where σ_sites = radius / `latticeSpacing`. It acts
  like a fluid only when it spans many reduced Compton lengths. The Inspector
  warns when spreading exceeds 10% of c_f. The cure is more sites per blob
  (bigger grids, longer bakes) or a larger mass angle.

True game-world physics enters **only through gravity**, as a potential:

- **`UnityPhysicsGravity`**: Φ = −g·(x − x₀) from `Physics.gravity`.
- **`ConformalMapMetric`**: Φ = c_game² (N − N₀), with the lapse N = √g₃₃
  from `GameState.conformalMap.GetMetric` and c_game =
  `GameState.SpeedOfLight`. For `RindlerGravity` this equals the
  `Physics.gravity` potential. For `Schwarzschild` (and `Kerr`,
  `ReissnerNordstroem`, through their effective radius) it is the weak-field
  potential −r_s c²/(2r).

Both apply V = m_eff Φ / c_f² per step, so the fluid falls at the world's true
acceleration whatever its heuristic constants are, including relativistic
saturation at c_f.

**Pressure** and **viscosity** strengths are relative to the initial peak
density:

- **Pressure** is the phase per step at that density, with P ∝ ρ^γ.
- **Viscosity** responds to a time-filtered density. 1/α must span several
  Compton periods (π/θ steps), or the filter feeds back the walk's
  Zitterbewegung and runs away. The Inspector warns about this.

## Time and playback

- **Fluid time.** It advances by `GameState.DeltaTimeWorld` × `playbackSpeed`.
  That's the world-time increment, already rescaled by the player's time
  dilation, like other OpenRelativity behaviours.
- **Frames.** A bake stores one frame every `stepsPerFrame` steps, so frame
  interval = `stepsPerFrame` × dt of fluid time.
- **Storage.** Frames are sparse: occupied tiles only, densities quantized to
  16 bits per site per frame (plus 16-bit velocity components with
  `bakeVelocity`).

## Display (debug-grade by design)

- **Slice.** `MetrixFluidPlayback` shows one density slice, colored through a
  gradient whose alpha makes thin fluid transparent. It is drawn with
  `Relativity/Unlit/ColorOnly` (or your material), so aberration and Doppler
  come from OpenRelativity's own shader.
- **Curvature resolution.** The slice is split into `chunksPerSide`² child
  `RelativisticObject`s, which all share one texture. OpenRelativity samples
  the background metric (`_intrinsicMetric`) once per object, at its position,
  and the shader adds the per-vertex player-acceleration metric. So
  `chunksPerSide` is the curvature sampling resolution, between one sample for
  the whole fluid and one per grid point, and `chunkSubdivisions` sets
  per-vertex detail.
- **Assets.** Rendering uses no third-party assets. Replace it freely.

## Validation

`Tests/Editor/MetrixCoreTests` runs EditMode under Unity's Test Runner. It
needs the Test Framework package and `"testables": ["net.qrack.metrix"]` in
`Packages/manifest.json`. It checks the C# core (float32) against `metrix.py`
(complex128 dense reference):

| Case | Typical error |
|---|---|
| site-dependent fields, 2D and 3D | ~1e-7 |
| pressure | ~2e-7 |
| viscosity, 3000 steps | ~4e-5 |
| tunneling surgery | ~5e-7 |
| `TileHash` vs `Dictionary` under churn | exact |
| effective mass vs numpy eigensolver | ~4e-5 |
| current readout: Σj vs center-of-mass step, 2D and 3D, all knobs | ~6e-6 sites |

End-to-end bakes through `MetrixFluid`, run outside Unity during development:

| Test | Result |
|---|---|
| 1D fall under `Physics.gravity` | matches **exact relativistic free fall** to 0.2–0.8% out to gt = 1.5 c_f; Newtonian would be 39% off there |
| 2D fall | matches to 0.1–0.5% until the fluid reaches the grid floor |
| 2D drift | within about 1.5% of the requested speed until the tails reach the walls |
| 3D | agrees early; small grids hit walls quickly |
| 2D velocity bake | filtered velocity tracks the center-of-mass rate within ~5% per frame |
| Norm | 1.0000 throughout |

Regenerate the goldens with
`python3 Tests/Tools~/make_goldens.py Tests/Golden` from a checkout of
`pyqrack-examples/misc/fluids`. `RunGoldenCases.cs` runs the same cases with
plain mono/.NET.

## Limits

- **CPU only.** Bakes cost time proportional to fluid volume × steps. A
  Burst/Jobs or compute-shader path can reuse the same tile-pool layout.
- **Grid shape.** The close-packed grid is a sheared box (a parallelepiped in
  local space). The display samples the nearest lattice site.
- **Phase limits.** Gravity and knob phases must stay well below π per step;
  big potentials need smaller steps (larger c_f or finer spacing).
- **No interaction with game objects.** Fluid-only reflecting boxes (or
  barriers) are the only obstacles.
