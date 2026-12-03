// Metrix core validation cases against golden files from metrix.py
// (complex128 dense reference; see make_goldens.py). No test-framework
// dependency: MetrixCoreTests.cs wraps these for Unity's Test Runner, and the
// same code runs as a console program outside Unity.

using System;
using System.Collections.Generic;
using System.IO;
using Metrix.Core;

namespace Metrix.Tests {
public sealed class CaseResult {
  public string Name;
  public double MaxError, NormDrift, Tolerance;
  public string Note = "";
  public bool Passed { get { return MaxError <= Tolerance && NormDrift <= 1e-3; } }
  public override string ToString() {
    return string.Format("{0,-12} error {1:E2} (tol {2:E0}), norm drift {3:E2} {4} {5}",
                         Name, MaxError, Tolerance, NormDrift, Passed ? "PASS" : "FAIL", Note);
  }
}

public static class MetrixGoldenCases {
  sealed class Golden {
    public int Dims, D, Steps;
    public int[] Shape = new int[3];
    public float[] Init, Final;
  }

  static Golden Load(string path) {
    using (var br = new BinaryReader(File.OpenRead(path))) {
      if (br.ReadInt32() != 0x4D545258) {
        throw new InvalidDataException("not a Metrix golden file: " + path);
      }
      var g = new Golden();
      g.Dims = br.ReadInt32();
      for (int a = 0; a < 3; ++a) {
        g.Shape[a] = br.ReadInt32();
      }
      g.D = br.ReadInt32();
      g.Steps = br.ReadInt32();
      g.Init = ReadFloats(br);
      g.Final = ReadFloats(br);
      return g;
    }
  }

  static float[] ReadFloats(BinaryReader br) {
    int n = br.ReadInt32();
    var f = new float[n];
    byte[] bytes = br.ReadBytes(4 * n);
    Buffer.BlockCopy(bytes, 0, f, 0, bytes.Length);
    return f;
  }

  delegate void FieldFn(int x, int y, int z, out float m, out float k, out float v, out float l,
                        out bool r);

  sealed class FnFields : FieldSource {
    readonly FieldFn fn;
    public FnFields(FieldFn fn) { this.fn = fn; }
    public override void Evaluate(int x, int y, int z, out float m, out float k, out float v,
                                  out float lapse, out bool reflect) {
      fn(x, y, z, out m, out k, out v, out lapse, out reflect);
    }
  }

  static int[] ShapeOf(Golden g) {
    var s = new int[g.Dims];
    Array.Copy(g.Shape, s, g.Dims);
    return s;
  }

  static CaseResult Run(string name, Golden g, SparseWalk sw, double tol) {
    int Dc = g.D * 2;
    sw.SetAmplitudes(new int[g.Dims], ShapeOf(g), (x, y, z, buf) => {
      long b = (((long)x * g.Shape[1] + y) * g.Shape[2] + z) * Dc;
      Array.Copy(g.Init, b, buf, 0, Dc);
    });
    double n0 = sw.Norm();
    for (int s = 0; s < g.Steps; ++s) {
      sw.Step();
    }
    float[] got = sw.ToDense();
    double err = 0;
    for (int i = 0; i < got.Length; ++i) {
      err = Math.Max(err, Math.Abs(got[i] - g.Final[i]));
    }
    return new CaseResult { Name = name, MaxError = err, Tolerance = tol, NormDrift = Math.Abs(sw.Norm() - n0) };
  }

  public static List<CaseResult> RunAll(string goldenDir) {
    var results = new List<CaseResult>();

    // A/B: site-dependent mass and potential, transverse mixing 0.2
    FieldFn fieldsAB = (int x, int y, int z, out float m, out float k, out float v, out float l, out bool r) => {
      m = (float)(0.3 + 0.1 * Math.Sin(x / 4.0));
      k = 0.2f;
      v = (float)(0.05 * Math.Cos((x + y + z) / 6.0));
      l = 1;
      r = false;
    };
    var gA = Load(Path.Combine(goldenDir, "fields2d.bytes"));
    results.Add(Run("fields2d", gA, new SparseWalk(ShapeOf(gA), 8, new FnFields(fieldsAB)), 2e-6));
    var gB = Load(Path.Combine(goldenDir, "fields3d.bytes"));
    results.Add(Run("fields3d", gB, new SparseWalk(ShapeOf(gB), 8, new FnFields(fieldsAB)), 2e-6));

    // C: pressure (compress.py), W = g (L rho)^(gamma-1)
    var gC = Load(Path.Combine(goldenDir, "pressure1d.bytes"));
    var kC = new FluidKnobs { Pressure = true, PressureG = 0.01f, PressureGamma = 2, PressureScale = gC.Shape[0] };
    results.Add(Run("pressure1d", gC, new SparseWalk(ShapeOf(gC), 8, new UniformFields(0.3f), kC), 1e-4));

    // D: viscosity (viscous_walk.py) in a harmonic trap
    var gD = Load(Path.Combine(goldenDir, "viscosity1d.bytes"));
    int LD = gD.Shape[0];
    FieldFn trap = (int x, int y, int z, out float m, out float k, out float v, out float l, out bool r) => {
      m = 0.3f;
      k = 0;
      v = (float)(0.5 * 1e-5 * (x - LD / 2) * (double)(x - LD / 2));
      l = 1;
      r = false;
    };
    var kD = new FluidKnobs { Viscosity = true, ViscKappa = 0.1f, ViscAlpha = 0.05f, ViscScale = LD };
    var rD = Run("viscosity1d", gD, new SparseWalk(ShapeOf(gD), 8, new FnFields(trap), kD), 2e-3);
    rD.Note = "(3000 steps of float32 vs complex128)";
    results.Add(rD);

    // E: tunneling surgery (no_tunnel.py): reflect mask on a 6-site barrier
    var gE = Load(Path.Combine(goldenDir, "surgery1d.bytes"));
    int cE = gE.Shape[0] / 2;
    FieldFn barrier = (int x, int y, int z, out float m, out float k, out float v, out float l, out bool r) => {
      m = 0.3f;
      k = 0;
      v = 0;
      l = 1;
      r = x >= cE && x < cE + 6;
    };
    results.Add(Run("surgery1d", gE, new SparseWalk(ShapeOf(gE), 8, new FnFields(barrier)), 2e-5));

    results.Add(TileHashChurn());
    results.Add(Calibration());
    results.Add(CurrentIdentity(fieldsAB, 2));
    results.Add(CurrentIdentity(fieldsAB, 3));
    return results;
  }

  /// Effective mass of the rest branch vs numpy's eigensolver (metrix.py
  /// momentum_step), and the exact-dispersion momentum for a drift speed.
  public static CaseResult Calibration() {
    double err = 0;
    double[][] cases = {
      new[] { 1, 0.3, 0.0, 0.3094 }, new[] { 2, 0.3, 0.15, 0.7873 }, new[] { 3, 0.3, 0.15, 1.4492 },
      new[] { 2, 0.15, 0.075, 0.3795 }, new[] { 3, 0.15, 0.0375, 0.5692 } };
    foreach (var c in cases) {
      var g = new Geometry((int)c[0]);
      err = Math.Max(err, Math.Abs(g.EffectiveMass(c[1], c[2]) - c[3]));
    }
    var g2 = new Geometry(2);
    foreach (double v in new[] { 0.1, 0.25, 0.5 }) {
      double p = g2.MomentumForVelocity(0.15, 0.075, new[] { 1.0, 0.0 }, v);
      err = Math.Max(err, Math.Abs(g2.GroupVelocity(0.15, 0.075, new[] { 1.0, 0.0 }, p) - v));
    }
    return new CaseResult { Name = "calibration", MaxError = err, Tolerance = 2e-4, NormDrift = 0,
                            Note = "(m_eff vs numpy eigensolver; group-velocity inversion)" };
  }

  /// Exact readout check for TileCurrent (velocity bakes): every component hops
  /// one site per step and the knobs only add phases, so the grid-summed
  /// current after a step equals that step's center-of-mass displacement.
  /// Runs with site-dependent fields plus pressure and viscosity.
  static CaseResult CurrentIdentity(FieldFn fields, int dims) {
    int L = 64, steps = 16;  // initial box [20, 44) plus the 16-step light cone stays off the torus seam
    int[] shape = new int[dims];
    for (int a = 0; a < dims; ++a) {
      shape[a] = L;
    }
    var knobs = new FluidKnobs { Pressure = true, PressureG = 0.02f, PressureGamma = 2, Viscosity = true,
                                 ViscKappa = 0.2f, ViscAlpha = 0.05f };
    var sw = new SparseWalk(shape, 8, new FnFields(fields), knobs);
    var geo = sw.Geo;
    int D = sw.D;
    var lo = new int[dims];
    var size = new int[dims];
    for (int a = 0; a < dims; ++a) {
      lo[a] = L / 2 - 12;
      size[a] = 24;
    }
    double peak = 0;
    sw.SetAmplitudes(lo, size, (x, y, z, buf) => {
      int[] p = { x - L / 2, y - L / 2, z - L / 2 };
      double r2 = 0;
      for (int a = 0; a < dims; ++a) {
        r2 += p[a] * p[a];
      }
      double env = Math.Exp(-r2 / 18.0) / Math.Pow(L, dims / 4.0);
      for (int d = 0; d < D; ++d) {
        double ph = 0.4 * p[0] + 0.7 * d;  // drift along x plus direction structure
        buf[2 * d] = (float)(env * Math.Cos(ph));
        buf[2 * d + 1] = (float)(env * Math.Sin(ph));
      }
      peak = Math.Max(peak, env * env * D);
    });
    knobs.PressureScale = knobs.ViscScale = (float)(1 / peak);
    var keys = new List<long>();
    var slots = new List<int>();
    var dens = new float[sw.Bd];
    var cur = new float[sw.Bd * dims];
    Func<bool, double[]> moments = (bool current) => {
      var acc = new double[dims];
      sw.Occupied(keys, slots);
      for (int t = 0; t < keys.Count; ++t) {
        int tx, ty, tz;
        sw.TileCoords(keys[t], out tx, out ty, out tz);
        sw.TileDensity(slots[t], dens);
        sw.TileCurrent(slots[t], cur);
        for (int l = 0; l < sw.Bd; ++l) {
          int lz = dims > 2 ? l % 8 : 0, ly = dims > 1 ? (dims > 2 ? (l / 8) % 8 : l % 8) : 0;
          int lx = l / (dims > 2 ? 64 : (dims > 1 ? 8 : 1));
          double[] r = geo.ToReal(new double[] { tx * 8 + lx, ty * 8 + ly, tz * 8 + lz }.Take(dims));
          for (int a = 0; a < dims; ++a) {
            acc[a] += current ? cur[l * dims + a] : dens[l] * r[a];
          }
        }
      }
      return acc;
    };
    double err = 0, moved = 0, n0 = sw.Norm();
    double[] prev = moments(false);
    for (int s = 0; s < steps; ++s) {
      sw.Step();
      double[] x = moments(false), j = moments(true);
      for (int a = 0; a < dims; ++a) {
        err = Math.Max(err, Math.Abs((x[a] - prev[a]) - j[a]) / n0);
        moved += Math.Abs(x[a] - prev[a]) / n0;
      }
      prev = x;
    }
    return new CaseResult { Name = "current" + dims + "d", MaxError = err, Tolerance = 2e-5, NormDrift = 0,
                            Note = string.Format("(sum of j vs center-of-mass step; mean |step| {0:E1} sites)",
                                                 moved / steps) };
  }

  static double[] Take(this double[] a, int n) {
    var o = new double[n];
    Array.Copy(a, o, n);
    return o;
  }

  /// TileHash against a Dictionary under random insert/remove/lookup churn.
  public static CaseResult TileHashChurn() {
    var rng = new Random(0);
    var th = new TileHash();
    var reference = new Dictionary<long, int>();
    double mismatches = 0;
    for (int round = 0; round < 200; ++round) {
      int nIns = rng.Next(0, 200);
      for (int i = 0; i < nIns; ++i) {
        long k = ((long)rng.Next() << 20) ^ rng.Next();
        if (reference.ContainsKey(k)) {
          continue;
        }
        int v = rng.Next(1, int.MaxValue);
        th.Put(k, v);
        reference[k] = v;
      }
      if (reference.Count > 0 && rng.NextDouble() < 0.7) {
        var keys = new List<long>(reference.Keys);
        int nDel = rng.Next(0, Math.Min(150, keys.Count));
        for (int i = 0; i < nDel; ++i) {
          long k = keys[rng.Next(keys.Count)];
          if (reference.Remove(k)) {
            th.Remove(k);
          }
        }
      }
      foreach (var kv in reference) {
        if (th.Get(kv.Key) != kv.Value) {
          ++mismatches;
        }
      }
      for (int i = 0; i < 50; ++i) {
        long k = ((long)rng.Next() << 20) ^ rng.Next();
        int expect;
        if (!reference.TryGetValue(k, out expect)) {
          expect = 0;
        }
        if (th.Get(k) != expect) {
          ++mismatches;
        }
      }
    }
    if (th.Count != reference.Count) {
      ++mismatches;
    }
    return new CaseResult { Name = "tilehash", MaxError = mismatches, Tolerance = 0, NormDrift = 0,
                            Note = "(" + reference.Count + " live keys vs Dictionary)" };
  }
}
}
