// MetrixFluid: an offline ("baked") relativistic probability-fluid, solved
// with the Metrix quantum walk (pyqrack-examples, misc/fluids) and played
// back with MetrixFluidPlayback.
//
// Units. The fluid's "speed of light" and "hbar" are HEURISTIC parameters of
// the fluid model, not the game world's constants:
//   time step       dt    = latticeSpacing / fluidLightSpeed     (one hop per step)
//   mass angle      theta = fluidMass * fluidLightSpeed * latticeSpacing / fluidHbar
//                          (rest phase per step, i.e. Compton frequency x dt;
//                          keep it well below 1)
// In 2D/3D, theta is split between the walk's mass term and its transverse
// mixing term by `isotropy`, so the rest phase stays exactly theta. The
// resulting effective mass m_eff (computed from the walk's own dispersion)
// calibrates drift velocities and gravity, so both come out in true world
// units in every dimension. A blob behaves like a fluid (rather than a
// spreading wave) only when it spans many reduced Compton lengths: its
// quantum-pressure spreading speed is about fluidLightSpeed / (2 m_eff
// sigma_sites); Validate() warns when that is a large fraction of
// fluidLightSpeed. fluidLightSpeed is also the fluid's maximum speed. True game-world physics
// enters only through gravity (Physics.gravity, or the GameState conformal
// map with GameState.SpeedOfLight), as a potential, so the fluid falls at
// the world's true acceleration whatever its heuristic constants are.
//
// Tunneling. The walk is a Dirac-type wave equation, so a finite barrier
// leaks. With tunnelingSurgery on (default), reflectingBoxes are cut out of
// the walk with a full-reflection coin: nothing tunnels. Off, each box is a
// finite potential step of barrierPotential (per unit mass, like g*h) that
// the fluid can tunnel through; above about 2 * fluidLightSpeed^2 the barrier
// is in the Klein regime, where transmission rises again, with resonances
// of near-total transmission at some heights. Grid-edge walls
// (Boundary.ReflectingWalls) always reflect: they are the domain's edge.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Metrix.Core;
using OpenRelativity;

namespace Metrix {
public class MetrixFluid : MonoBehaviour {
  public enum Boundary { ReflectingWalls, Periodic }
  public enum GravitySource { None, UnityPhysicsGravity, ConformalMapMetric }

  [Serializable]
  public class Blob {
    [Tooltip("Center, in this object's local space")]
    public Vector3 center = Vector3.zero;
    [Tooltip("Gaussian radius (standard deviation of the density), world units")]
    public float radius = 0.4f;
    [Tooltip("Relative amplitude")]
    public float weight = 1;
    [Tooltip("Initial drift velocity, local space, world units per second (keep well below fluidLightSpeed)")]
    public Vector3 velocity = Vector3.zero;
    [Tooltip("Quantum phase, degrees. Only phase RELATIVE to other blobs is observable: where blobs meet, " +
             "0 vs 180 swaps bright and dark interference fringes (e.g. a bright vs dark center).")]
    public float phase = 0;
  }

  [Header("Lattice")]
  [Range(1, 3)]
  [Tooltip("1: chain, 2: triangular (local XZ plane), 3: face-centered cubic")]
  public int dimensions = 3;
  [Tooltip("Sites per lattice axis (each a multiple of tileSize; 2D uses x and y, 1D uses x)")]
  public Vector3Int gridSize = new Vector3Int(64, 64, 64);
  [Tooltip("Sparse-storage tile edge, in sites")]
  public int tileSize = 8;
  [Tooltip("Nearest-neighbor distance, world units")]
  public float latticeSpacing = 0.05f;
  public Boundary boundary = Boundary.ReflectingWalls;
  [Tooltip("Static, fluid-only obstacle boxes (local space), e.g. a basin. Not game colliders. " +
           "Full reflection with tunnelingSurgery on; finite barriers of barrierPotential with it off.")]
  public List<Bounds> reflectingBoxes = new List<Bounds>();
  [Tooltip("On: reflectingBoxes fully reflect (no quantum tunneling). Off: they are finite barriers the " +
           "fluid can tunnel through. Grid-edge walls always reflect.")]
  public bool tunnelingSurgery = true;
  [Tooltip("With tunnelingSurgery off: barrier height inside reflectingBoxes, as a potential per unit mass " +
           "(world units^2/s^2; g*h for a step of height h). Fluid with less kinetic energy per unit mass " +
           "than this is classically reflected but partly tunnels.")]
  public float barrierPotential = 20;

  [Header("Fluid heuristics (not the game's physical constants)")]
  [Tooltip("Fluid's maximum speed, world units per second; sets the time step")]
  public float fluidLightSpeed = 20;
  public float fluidHbar = 1;
  public float fluidMass = 0.3f;
  [Range(0.05f, 0.9f)]
  [Tooltip("2D/3D: fraction of the mass angle given to transverse direction mixing (selects a single, isotropic rest branch)")]
  public float isotropy = 0.5f;

  [Header("Pressure: resists compression (conservative)")]
  public bool pressure = true;
  [Tooltip("Phase per step at the initial peak density")]
  public float pressureStrength = 0.02f;
  [Tooltip("Equation-of-state exponent: P ~ rho^gamma")]
  public float pressureGamma = 2;

  [Header("Viscosity: resists the rate of compression (dissipative)")]
  public bool viscosity = true;
  [Tooltip("Strength, relative to the initial peak density; keep the resulting phase well below 2 * mass angle")]
  public float viscosityStrength = 0.2f;
  [Tooltip("Density filter rate; 1/alpha should span several Compton periods (pi / mass angle steps)")]
  public float viscosityFilterAlpha = 0.05f;

  [Header("Gravity (true game-world physics)")]
  public GravitySource gravity = GravitySource.UnityPhysicsGravity;

  [Header("Initial condition")]
  public List<Blob> blobs = new List<Blob> { new Blob() };

  [Header("Bake")]
  public int frames = 240;
  public int stepsPerFrame = 8;
  [Tooltip("Also bake the fluid velocity per site (from the walk's exact probability current), for flow-mapped " +
           "textures, foam or motion blur. Adds dims x 2 bytes per site to the file.")]
  public bool bakeVelocity = false;
  [Tooltip("Velocity time-filter window, in Compton periods. The walk's instantaneous current trembles at the " +
           "Compton frequency (Zitterbewegung) though the density barely shows it; about 2 periods smooths it.")]
  public float velocityFilterPeriods = 2;
  [Tooltip("Asset path of the baked .bytes file")]
  public string bakePath = "Assets/MetrixBakes/fluid.bytes";
  public TextAsset bakedOutput;

  // ---------------------------------------------------------------- derived

  public float MassAngle { get { return fluidMass * fluidLightSpeed * latticeSpacing / fluidHbar; } }
  public float StepSeconds { get { return latticeSpacing / fluidLightSpeed; } }
  public float FrameSeconds { get { return StepSeconds * stepsPerFrame; } }
  public float ComptonPeriodSteps { get { return MassAngle > 0 ? Mathf.PI / MassAngle : float.PositiveInfinity; } }

  /// Walk coin parameters (lattice units) realizing rest phase theta.
  public void CoinParameters(out float m, out float k) {
    float th = MassAngle;
    if (dimensions < 2) {
      m = th;
      k = 0;
      return;
    }
    int kn = dimensions == 2 ? 2 : 4;  // directions at 60 degrees, per direction
    m = (1 - isotropy) * th;
    k = isotropy * th / kn;
  }

  /// Effective mass of the rest branch, lattice units (see header).
  public double EffectiveMass {
    get {
      float m, k;
      CoinParameters(out m, out k);
      return new Geometry(Mathf.Clamp(dimensions, 1, 3)).EffectiveMass(m, k);
    }
  }

  /// Quantum-pressure spreading speed of a Gaussian blob, world units / s.
  public float SpreadingSpeed(Blob b) {
    double sigmaSites = Math.Max(b.radius, 1e-6f) / latticeSpacing;
    return (float)(fluidLightSpeed / (2 * EffectiveMass * sigmaSites));
  }

  public int[] LatticeShape {
    get {
      int[] s = { gridSize.x, gridSize.y, gridSize.z };
      int[] o = new int[dimensions];
      Array.Copy(s, o, dimensions);
      return o;
    }
  }

  /// Settings problems: errors block baking, warnings do not.
  public void Validate(List<string> errors, List<string> w) {
    int[] s = LatticeShape;
    for (int a = 0; a < s.Length; ++a) {
      if (tileSize < 1 || s[a] < tileSize || s[a] % tileSize != 0) {
        errors.Add("Grid axis " + a + " (" + s[a] + ") must be a positive multiple of tileSize (" + tileSize + ").");
      }
    }
    if (latticeSpacing <= 0 || fluidLightSpeed <= 0 || fluidHbar <= 0) {
      errors.Add("latticeSpacing, fluidLightSpeed and fluidHbar must be positive.");
    }
    if (blobs.Count == 0) {
      errors.Add("Add at least one blob to the initial condition.");
    }
    float th = MassAngle;
    if (th <= 0 || th >= 1) {
      errors.Add("Mass angle " + th.ToString("F3") + " must be in (0, 1); about 0.2-0.5 behaves best.");
    } else if (th > 0.6f) {
      w.Add("Mass angle " + th.ToString("F3") + " is large; the fluid will look lattice-like. About 0.2-0.5 behaves best.");
    }
    if (viscosity && viscosityFilterAlpha > 0 && 1 / viscosityFilterAlpha < 2 * ComptonPeriodSteps) {
      w.Add("Viscosity filter too fast: 1/alpha = " + (1 / viscosityFilterAlpha).ToString("F0") +
            " steps should exceed about two Compton periods (" + (2 * ComptonPeriodSteps).ToString("F0") + " steps).");
    }
    if (errors.Count == 0 && !tunnelingSurgery && reflectingBoxes.Count > 0) {
      // Barrier phase per step: m_eff * barrierPotential / fluidLightSpeed^2 (lattice units).
      double phase = EffectiveMass * barrierPotential / (fluidLightSpeed * fluidLightSpeed);
      if (Math.Abs(phase) >= Math.PI) {
        errors.Add("barrierPotential " + barrierPotential.ToString("G3") + " is a phase of " + phase.ToString("F2") +
                   " per step, at or past pi, where the lattice aliases it to a lower barrier. Lower it below " +
                   (Math.PI * fluidLightSpeed * fluidLightSpeed / EffectiveMass).ToString("G3") + ".");
      } else if (Math.Abs(barrierPotential) > 2 * fluidLightSpeed * fluidLightSpeed) {
        w.Add("barrierPotential exceeds 2 x fluidLightSpeed^2: Klein regime, where transmission through the " +
              "barrier rises again, with near-total resonances at some heights. Use a lower barrier for " +
              "ordinary tunneling.");
      }
    }
    if (errors.Count == 0) {
      for (int i = 0; i < blobs.Count; ++i) {
        float vs = SpreadingSpeed(blobs[i]);
        if (vs > 0.1f * fluidLightSpeed) {
          w.Add("Blob " + i + " spreads at about " + vs.ToString("G3") + " world units/s from quantum pressure alone (" +
                (100 * vs / fluidLightSpeed).ToString("F0") + "% of fluidLightSpeed): it will act like a spreading wave, " +
                "not a fluid. Make it span more sites (radius / latticeSpacing), or raise the mass angle.");
        }
      }
    }
    foreach (var b in blobs) {
      if (b.velocity.magnitude > 0.3f * fluidLightSpeed) {
        w.Add("A blob drifts at more than 0.3 x fluidLightSpeed; the fluid is relativistic there.");
        break;
      }
    }
  }

  // ---------------------------------------------------------------- fields

  sealed class UnityFields : FieldSource {
    public MetrixFluid owner;
    public MetrixGridMap map;
    public Matrix4x4 localToWorld;
    public float coinM, coinK;
    public float potScale;        // m_eff / c_fluid^2: lattice phase per step per unit of Phi
    public Vector3 g;             // Physics.gravity
    public Vector3 worldCenter;
    public ConformalMap cmap;
    public float cGameSqr, lapseCenter;

    public override bool IsUniform { get { return false; } }

    public override void Evaluate(int x, int y, int z, out float m, out float k_, out float v, out float lapse,
                                  out bool reflect) {
      m = coinM;
      k_ = coinK;
      lapse = 1;
      v = 0;
      reflect = false;
      int[] s = map.Shape;
      if (owner.boundary == Boundary.ReflectingWalls) {
        for (int a = 0; a < map.Dims; ++a) {
          int c = a == 0 ? x : (a == 1 ? y : z);
          if (c == 0 || c == s[a] - 1) {
            reflect = true;
          }
        }
      }
      Vector3 local = map.LocalOf(x, y, z);
      float barrier = 0;
      if (!reflect) {
        foreach (var box in owner.reflectingBoxes) {
          if (box.Contains(local)) {
            if (owner.tunnelingSurgery) {
              reflect = true;          // surgery: full reflection, no tunneling
            } else {
              barrier = owner.barrierPotential;  // finite barrier: the fluid can tunnel
            }
            break;
          }
        }
      }
      if (reflect) {
        return;
      }
      Vector3 world = localToWorld.MultiplyPoint3x4(local);
      float phi = 0; // Newtonian potential per unit mass, world units^2 / s^2
      if (owner.gravity == GravitySource.UnityPhysicsGravity) {
        phi = -Vector3.Dot(g, world - worldCenter);
      } else if (owner.gravity == GravitySource.ConformalMapMetric && cmap != null) {
        // Lapse N = sqrt(g_tt) (time component last); weak field: N ~ 1 + Phi/c^2.
        float n = Mathf.Sqrt(Mathf.Max(0, cmap.GetMetric(world)[3, 3]));
        phi = cGameSqr * (n - lapseCenter);
      }
      v = potScale * (phi + barrier);
    }
  }

  // ---------------------------------------------------------------- solver

  /// Build the solver with the initial condition; densityScale converts site
  /// probability to "relative to the initial peak density".
  public SparseWalk BuildSolver(out MetrixGridMap map, out float densityScale) {
    var errors = new List<string>();
    Validate(errors, new List<string>());
    if (errors.Count > 0) {
      throw new InvalidOperationException(string.Join("\n", errors.ToArray()));
    }
    int[] shape = LatticeShape;
    map = new MetrixGridMap(dimensions, shape, latticeSpacing);
    MetrixGridMap gm = map;  // lambdas cannot capture out parameters
    float cf = fluidLightSpeed;
    float coinM, coinK;
    CoinParameters(out coinM, out coinK);
    double meff = map.Geo.EffectiveMass(coinM, coinK);

    var fields = new UnityFields {
      owner = this, map = map, localToWorld = transform.localToWorldMatrix, coinM = coinM,
      coinK = coinK, potScale = (float)(meff / (cf * cf)), g = Physics.gravity,
      worldCenter = transform.position };
    if (gravity == GravitySource.ConformalMapMetric) {
      GameState state = FindAnyObjectByType<GameState>();  // GameState.Instance throws if none exists
      if (state == null || state.conformalMap == null) {
        Debug.LogWarning("MetrixFluid: no GameState conformal map found; baking without gravity.");
      } else {
        fields.cmap = state.conformalMap;
        float cg = state.SpeedOfLight;
        fields.cGameSqr = cg * cg;
        fields.lapseCenter = Mathf.Sqrt(Mathf.Max(0, fields.cmap.GetMetric(transform.position)[3, 3]));
      }
    }

    // Initial amplitudes: each blob is a Gaussian envelope times a plane wave
    // exp(i p . (r - r_b)) times the rest-branch eigenvector at p, where |p|
    // inverts the walk's exact dispersion for the requested drift speed. A
    // blob at rest uses the direction-uniform vector (the p = 0 eigenvector).
    int D = map.Geo.D;
    int[] lo, size;
    BlobBox(map, out lo, out size);
    int nb = blobs.Count;
    var blobR = new double[nb][];
    var blobK = new double[nb][];
    var blobVr = new double[nb][];
    var blobVi = new double[nb][];
    var blobPh = new double[nb];
    for (int bi = 0; bi < nb; ++bi) {
      blobPh[bi] = blobs[bi].phase * Math.PI / 180;
      var b = blobs[bi];
      double[] pc = map.PrimitiveOf(b.center);
      double[] pcd = new double[dimensions];
      Array.Copy(pc, pcd, dimensions);
      blobR[bi] = map.Geo.ToReal(pcd);
      blobK[bi] = new double[dimensions];
      blobVr[bi] = new double[D];
      blobVi[bi] = new double[D];
      Vector3 vl = b.velocity / cf;  // sites per step, local axes
      double[] vv = { vl.x, dimensions == 2 ? vl.z : vl.y, vl.z };
      double speed = 0;
      for (int a = 0; a < dimensions; ++a) {
        speed += vv[a] * vv[a];
      }
      speed = Math.Sqrt(speed);
      if (speed > 0) {
        double[] dir = new double[dimensions];
        for (int a = 0; a < dimensions; ++a) {
          dir[a] = vv[a] / speed;
        }
        double p = map.Geo.MomentumForVelocity(coinM, coinK, dir, Math.Min(speed, 0.95));
        for (int a = 0; a < dimensions; ++a) {
          blobK[bi][a] = p * dir[a];
        }
        map.Geo.BranchVector(coinM, coinK, blobK[bi], blobVr[bi], blobVi[bi]);
      } else {
        for (int j = 0; j < D; ++j) {
          blobVr[bi][j] = 1 / Math.Sqrt(D);
        }
      }
    }
    double norm2 = 0, peak = 0;
    double[] accR = new double[D], accI = new double[D];
    for (int pass = 0; pass < 2; ++pass) {
      double scale = pass == 0 ? 1 : 1 / Math.Sqrt(norm2);
      AmplitudeFn fill = (x, y, z, buf) => {
        double[] pd = new double[dimensions];
        int[] xyz = { x, y, z };
        for (int a = 0; a < dimensions; ++a) {
          pd[a] = xyz[a];
        }
        double[] r = gm.Geo.ToReal(pd);
        Array.Clear(accR, 0, D);
        Array.Clear(accI, 0, D);
        for (int bi = 0; bi < nb; ++bi) {
          var b = blobs[bi];
          double sig = Math.Max(b.radius, 1e-6f) / latticeSpacing;
          double d2 = 0, ph = blobPh[bi];
          for (int a = 0; a < dimensions; ++a) {
            double dr = r[a] - blobR[bi][a];
            d2 += dr * dr;
            ph += blobK[bi][a] * dr;
          }
          double env = b.weight * Math.Exp(-d2 / (4 * sig * sig));
          double er = env * Math.Cos(ph), ei = env * Math.Sin(ph);
          for (int j = 0; j < D; ++j) {
            accR[j] += er * blobVr[bi][j] - ei * blobVi[bi][j];
            accI[j] += er * blobVi[bi][j] + ei * blobVr[bi][j];
          }
        }
        double site = 0;
        for (int j = 0; j < D; ++j) {
          site += accR[j] * accR[j] + accI[j] * accI[j];
          buf[2 * j] = pass == 0 ? 0 : (float)(accR[j] * scale);
          buf[2 * j + 1] = pass == 0 ? 0 : (float)(accI[j] * scale);
        }
        if (pass == 0) {
          norm2 += site;
        } else if (site * scale * scale > peak) {
          peak = site * scale * scale;
        }
      };
      if (pass == 0) {
        // Norm only: evaluate without storing.
        var scratch = new float[2 * D];
        ForBox(lo, size, shape, (x, y, z) => fill(x, y, z, scratch));
        if (norm2 <= 0) {
          throw new InvalidOperationException("MetrixFluid: initial condition is empty (check blobs).");
        }
      } else {
        densityScale = 0; // assigned below
        var knobs = new FluidKnobs {
          Pressure = pressure, PressureG = pressureStrength, PressureGamma = pressureGamma,
          Viscosity = viscosity, ViscKappa = viscosityStrength, ViscAlpha = viscosityFilterAlpha,
          FlowFilter = bakeVelocity,
          FlowAlpha = Mathf.Clamp01(1 / Mathf.Max(velocityFilterPeriods * ComptonPeriodSteps, 1)) };
        var walk = new SparseWalk(shape, tileSize, fields, knobs);
        walk.SetAmplitudes(lo, size, fill);
        // Site probability is |psi|^2 summed over the D directions.
        densityScale = (float)(1 / peak);  // peak is already the full site probability
        knobs.PressureScale = densityScale;
        knobs.ViscScale = densityScale;
        return walk;
      }
    }
    throw new InvalidOperationException("unreachable");
  }

  void BlobBox(MetrixGridMap map, out int[] lo, out int[] size) {
    lo = new int[dimensions];
    size = new int[dimensions];
    double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue };
    double[] mx = { double.MinValue, double.MinValue, double.MinValue };
    foreach (var b in blobs) {
      float ext = 4 * b.radius;
      for (int i = 0; i < 8; ++i) {
        Vector3 corner = b.center + new Vector3((i & 1) != 0 ? ext : -ext, (i & 2) != 0 ? ext : -ext,
                                                (i & 4) != 0 ? ext : -ext);
        double[] p = map.PrimitiveOf(corner);
        for (int a = 0; a < dimensions; ++a) {
          mn[a] = Math.Min(mn[a], p[a]);
          mx[a] = Math.Max(mx[a], p[a]);
        }
      }
    }
    int[] s = LatticeShape;
    for (int a = 0; a < dimensions; ++a) {
      int l = (int)Math.Floor(mn[a]) - 1, h = (int)Math.Ceiling(mx[a]) + 1;
      l = Math.Max(l, 0);
      h = Math.Min(h, s[a] - 1);
      lo[a] = l;
      size[a] = Math.Max(h - l + 1, 0);
    }
  }

  static void ForBox(int[] lo, int[] size, int[] shape, Action<int, int, int> f) {
    int d = lo.Length;
    int s0 = size[0], s1 = d > 1 ? size[1] : 1, s2 = d > 2 ? size[2] : 1;
    for (int i = 0; i < s0; ++i) {
      for (int j = 0; j < s1; ++j) {
        for (int k = 0; k < s2; ++k) {
          f(lo[0] + i, d > 1 ? lo[1] + j : 0, d > 2 ? lo[2] + k : 0);
        }
      }
    }
  }

  // ---------------------------------------------------------------- bake

  /// Bake to `path`. Yields progress in [0, 1]; stop iterating to cancel
  /// (the partial file is deleted). Call from the main thread (gravity
  /// fields may query the GameState conformal map).
  public IEnumerable<float> Bake(string path) {
    MetrixGridMap map;
    float densityScale;
    SparseWalk walk = BuildSolver(out map, out densityScale);
    string dir = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(dir)) {
      Directory.CreateDirectory(dir);
    }
    var header = new MetrixBakeHeader { Dims = dimensions, TileSize = tileSize, LatticeSpacing = latticeSpacing,
                                        FrameCount = frames, FrameSeconds = FrameSeconds,
                                        Flags = bakeVelocity ? MetrixBakeHeader.FlagVelocity : 0 };
    int[] shape = LatticeShape;
    for (int a = 0; a < dimensions; ++a) {
      header.Shape[a] = shape[a];
    }
    bool done = false;
    var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
    var w = new BinaryWriter(fs);
    try {
      header.Write(w);
      var keys = new List<long>();
      var slots = new List<int>();
      var dens = new float[walk.Bd];
      var cur = bakeVelocity ? new float[walk.Bd * dimensions] : null;
      for (int f = 0; f < frames; ++f) {
        walk.Occupied(keys, slots);
        float mx = 0;
        foreach (int s in slots) {
          walk.TileDensity(s, dens);
          for (int l = 0; l < dens.Length; ++l) {
            mx = Math.Max(mx, dens[l]);
          }
        }
        w.Write(keys.Count);
        w.Write(mx);
        float q = mx > 0 ? 65535f / mx : 0;
        // Velocity = c_f * j_bar / rho_bar (time-filtered current, see
        // velocityFilterPeriods), only where the quantized density is nonzero.
        // |j| <= rho at every step, so the speed never exceeds fluidLightSpeed.
        float rhoMin = 0.5f / Math.Max(q, 1e-30f), vmax = 0;
        if (bakeVelocity) {
          foreach (int s in slots) {
            walk.TileDensity(s, dens);
            walk.TileFlow(s, cur, 1e-30f);
            for (int l = 0; l < dens.Length; ++l) {
              if (dens[l] < rhoMin) {
                continue;
              }
              for (int a = 0; a < dimensions; ++a) {
                vmax = Math.Max(vmax, Math.Abs(cur[l * dimensions + a]));
              }
            }
          }
          vmax *= fluidLightSpeed;
          w.Write(vmax);
        }
        float vq = vmax > 0 ? 32767f * fluidLightSpeed / vmax : 0;
        for (int t = 0; t < keys.Count; ++t) {
          int tx, ty, tz;
          walk.TileCoords(keys[t], out tx, out ty, out tz);
          w.Write(tx);
          w.Write(ty);
          w.Write(tz);
          walk.TileDensity(slots[t], dens);
          for (int l = 0; l < dens.Length; ++l) {
            w.Write((ushort)Math.Min(65535f, Mathf.Round(dens[l] * q)));
          }
          if (bakeVelocity) {
            walk.TileFlow(slots[t], cur, 1e-30f);
            for (int l = 0; l < dens.Length; ++l) {
              bool live = dens[l] >= rhoMin;
              for (int a = 0; a < dimensions; ++a) {
                float c = live ? Mathf.Round(cur[l * dimensions + a] * vq) : 0;
                w.Write((short)Math.Max(-32767f, Math.Min(32767f, c)));
              }
            }
          }
        }
        if (f + 1 < frames) {
          for (int s = 0; s < stepsPerFrame; ++s) {
            walk.Step();
          }
        }
        yield return (f + 1f) / frames;
      }
      done = true;
    } finally {
      w.Dispose();
      if (!done && File.Exists(path)) {
        File.Delete(path);
      }
    }
  }

  void OnDrawGizmosSelected() {
    var errors = new List<string>();
    Validate(errors, new List<string>());
    if (errors.Count > 0) {
      return;
    }
    var map = new MetrixGridMap(dimensions, LatticeShape, latticeSpacing);
    Gizmos.matrix = transform.localToWorldMatrix;
    Gizmos.color = new Color(0.3f, 0.8f, 1f, 0.6f);
    Bounds b = map.LocalBounds();
    Gizmos.DrawWireCube(b.center, b.size);
    Gizmos.color = new Color(1f, 0.6f, 0.2f, 0.8f);
    foreach (var bl in blobs) {
      Gizmos.DrawWireSphere(bl.center, 2 * bl.radius);
    }
    // red: full reflection (surgery); magenta: finite, tunnelable barrier
    Gizmos.color = tunnelingSurgery ? new Color(1f, 0.2f, 0.2f, 0.6f) : new Color(0.9f, 0.3f, 1f, 0.6f);
    foreach (var box in reflectingBoxes) {
      Gizmos.DrawWireCube(box.center, box.size);
    }
  }
}
}
