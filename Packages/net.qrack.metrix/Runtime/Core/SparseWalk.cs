// Metrix core: single-particle relativistic quantum walk on a sparse tiled
// lattice, used as a compressible probability fluid. Engine-independent C#
// (no UnityEngine), port of SparseWalk in metrix.py (pyqrack-examples,
// misc/fluids).
//
// One step: per active tile (occupied tiles dilated by one tile), gather the
// tile plus a 1-site halo through the tile hash (empty -> zeros), apply the
// site-local coin Q diag(exp(-i lam)) Q^T, hop every direction component one
// site, add the pressure/viscosity phase, then commit (allocate/free tiles).
// Amplitude outside the light cone is exactly zero, so culling is exact.
//
// Knobs (all site-local, all keep the norm exact):
//   pressure   W += g (scale rho)^(gamma-1)                (equation of state)
//   viscosity  W += kappa scale (rbar_new - rbar_old),       (bulk viscosity)
//              rbar = (1-alpha) rbar + alpha rho  (time-filtered density;
//              1/alpha must span several Compton periods pi/m)
//   reflect    full-reflection coin at masked sites (tunneling surgery)
// Readouts: TileDensity (rho = sum_d |psi_d|^2) and TileCurrent
// (j = sum_d e_d |psi_d|^2, e_d the unit hop direction). Every component hops
// exactly one site per step, so j is exactly the flow per step: summed over
// the grid it equals the step's center-of-mass displacement, and j / rho is
// the local fluid velocity (in nearest-neighbor distances per step, |j| <= rho).
// Instantaneous j trembles at the Compton frequency (Zitterbewegung: any
// negative-branch content, e.g. from a Gaussian envelope's momentum spread),
// though the density barely shows it. FlowFilter keeps exponentially
// time-filtered (rho, j) per site, read by TileFlow; it only observes, so the
// walk itself (amplitudes, tile set) is identical with it on or off.
// Precision: float32 (complex as interleaved re, im).

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Metrix.Core {
/// Static site fields, evaluated once per tile when the tile is allocated.
public abstract class FieldSource {
  /// Uniform sources skip the per-site field cache entirely.
  public virtual bool IsUniform { get { return false; } }
  /// Lattice-unit fields at primitive coordinates (x, y, z); unused axes are 0.
  public abstract void Evaluate(int x, int y, int z, out float m, out float k, out float v,
                                out float lapse, out bool reflect);
}

public sealed class UniformFields : FieldSource {
  readonly float m, k, v, lapse;
  public UniformFields(float m, float k = 0, float v = 0, float lapse = 1) {
    this.m = m;
    this.k = k;
    this.v = v;
    this.lapse = lapse;
  }
  public override bool IsUniform { get { return true; } }
  public override void Evaluate(int x, int y, int z, out float m_, out float k_, out float v_,
                                out float lapse_, out bool reflect) {
    m_ = m;
    k_ = k;
    v_ = v;
    lapse_ = lapse;
    reflect = false;
  }
}

public sealed class FluidKnobs {
  public bool Pressure;
  public float PressureG, PressureGamma = 2, PressureScale = 1;
  public bool Viscosity;
  public float ViscKappa, ViscAlpha = 0.05f, ViscScale = 1;
  public bool FlowFilter;
  public float FlowAlpha = 0.05f;  // 1/alpha should span a few Compton periods (pi / mass angle steps)
}

/// Fills the D complex amplitudes (interleaved re, im) of site (x, y, z).
public delegate void AmplitudeFn(int x, int y, int z, float[] reIm);

public sealed class SparseWalk {
  public readonly Geometry Geo;
  public readonly int Dims, D, B;
  public readonly int[] Shape = { 1, 1, 1 };
  public readonly int[] NT = { 1, 1, 1 };
  readonly int[] TB = { 1, 1, 1 };  // tile extent per axis
  readonly int[] PB = { 1, 1, 1 };  // patch extent per axis (tile + halo)
  readonly int[] HC = { 0, 0, 0 };  // halo offset per axis (1 if axis used)
  public readonly int Bd;           // sites per tile
  readonly int Pd;                  // sites per patch
  readonly int nOff;                // 3^Dims neighbor offsets
  readonly int[][] offs;
  readonly int[] offIndex = new int[27];
  readonly int center;

  public readonly FieldSource Fields;
  public readonly FluidKnobs Knobs;
  public float Threshold;
  public double Discarded { get; private set; }

  readonly TileHash table = new TileHash();
  float[] pool;   // slots * Bd * D * 2
  float[] fpool;  // slots * Bd * 4  (m, k, V, lapse; reflect folded in); null if uniform
  float[] rbar;   // slots * Bd; null unless viscosity
  float[] fbar;   // slots * Bd * (1 + Dims): filtered (rho, j); null unless FlowFilter
  int slots = 1;  // slot 0 is the all-zeros sentinel
  readonly Stack<int> free = new Stack<int>();
  long[] occ = new long[0];

  readonly float[] Q, LamR, LamK;
  readonly float[] uniPhRe, uniPhIm;

  public SparseWalk(int[] shape, int tileSize, FieldSource fields, FluidKnobs knobs = null,
                    float threshold = 0) {
    Dims = shape.Length;
    Geo = new Geometry(Dims);
    D = Geo.D;
    B = tileSize;
    for (int a = 0; a < Dims; ++a) {
      if (shape[a] % B != 0) {
        throw new ArgumentException("grid dimension " + shape[a] + " is not a multiple of tile size " + B);
      }
      Shape[a] = shape[a];
      NT[a] = shape[a] / B;
      TB[a] = B;
      PB[a] = B + 2;
      HC[a] = 1;
    }
    if ((double)NT[0] * NT[1] * NT[2] > 4.0e18) {
      throw new ArgumentException("tile key space exceeds 64 bits");
    }
    Bd = TB[0] * TB[1] * TB[2];
    Pd = PB[0] * PB[1] * PB[2];
    Fields = fields ?? new UniformFields(0);
    Knobs = knobs ?? new FluidKnobs();
    Threshold = threshold;

    var offList = new List<int[]>();
    for (int i = 0; i < 27; ++i) {
      offIndex[i] = -1;
    }
    for (int ox = (Dims > 0 ? -1 : 0); ox <= (Dims > 0 ? 1 : 0); ++ox) {
      for (int oy = (Dims > 1 ? -1 : 0); oy <= (Dims > 1 ? 1 : 0); ++oy) {
        for (int oz = (Dims > 2 ? -1 : 0); oz <= (Dims > 2 ? 1 : 0); ++oz) {
          offIndex[(ox + 1) * 9 + (oy + 1) * 3 + (oz + 1)] = offList.Count;
          offList.Add(new[] { ox, oy, oz });
        }
      }
    }
    offs = offList.ToArray();
    nOff = offs.Length;
    center = offIndex[13];

    unitDir = new float[D * Dims];
    for (int d = 0; d < D; ++d) {
      double[] e = Geo.ToReal(Geo.Dirs[d]);
      double n = 0;
      for (int a = 0; a < Dims; ++a) {
        n += e[a] * e[a];
      }
      n = Math.Sqrt(n);
      for (int a = 0; a < Dims; ++a) {
        unitDir[d * Dims + a] = (float)(e[a] / n);
      }
    }
    Q = Geo.Q;
    LamR = Geo.LamR;
    LamK = Geo.LamK;
    pool = new float[Bd * D * 2];
    if (!Fields.IsUniform) {
      fpool = new float[Bd * 4];
    }
    if (Knobs.Viscosity) {
      rbar = new float[Bd];
    }
    if (Knobs.FlowFilter) {
      fbar = new float[Bd * (1 + Dims)];
    }
    if (Fields.IsUniform) {
      float m, k, v, l;
      bool r;
      Fields.Evaluate(0, 0, 0, out m, out k, out v, out l, out r);
      uniPhRe = new float[D];
      uniPhIm = new float[D];
      for (int j = 0; j < D; ++j) {
        float lam = l * (m * LamR[j] + k * LamK[j] + v);
        uniPhRe[j] = (float)Math.Cos(lam);
        uniPhIm[j] = -(float)Math.Sin(lam);
      }
    }
  }

  // ------------------------------------------------------------ indexing

  public long Key(int tx, int ty, int tz) { return ((long)tx * NT[1] + ty) * NT[2] + tz; }

  public void TileCoords(long key, out int tx, out int ty, out int tz) {
    tz = (int)(key % NT[2]);
    long r = key / NT[2];
    ty = (int)(r % NT[1]);
    tx = (int)(r / NT[1]);
  }

  static int Wrap(int i, int n) {
    int r = i % n;
    return r < 0 ? r + n : r;
  }

  public int OccupiedCount { get { return occ.Length; } }
  public int SlotCapacity { get { return slots; } }
  public long PoolBytes {
    get {
      return 4L * (pool.Length + (fpool == null ? 0 : fpool.Length) + (rbar == null ? 0 : rbar.Length) +
                   (fbar == null ? 0 : fbar.Length));
    }
  }
  public long TableBytes { get { return table.Bytes; } }

  // ------------------------------------------------------------ storage

  int Alloc() {
    if (free.Count > 0) {
      return free.Pop();
    }
    if (slots * Bd * D * 2 >= pool.Length) {
      int cap = Math.Max(2 * slots, 16);
      Array.Resize(ref pool, cap * Bd * D * 2);
      if (fpool != null) {
        Array.Resize(ref fpool, cap * Bd * 4);
      }
      if (rbar != null) {
        Array.Resize(ref rbar, cap * Bd);
      }
      if (fbar != null) {
        Array.Resize(ref fbar, cap * Bd * (1 + Dims));
      }
    }
    return slots++;
  }

  void Release(int slot) {
    Array.Clear(pool, slot * Bd * D * 2, Bd * D * 2);
    if (rbar != null) {
      Array.Clear(rbar, slot * Bd, Bd);
    }
    if (fbar != null) {
      Array.Clear(fbar, slot * Bd * (1 + Dims), Bd * (1 + Dims));
    }
    free.Push(slot);
  }

  void InitFields(int slot, int tx, int ty, int tz) {
    if (fpool == null) {
      return;
    }
    for (int lx = 0; lx < TB[0]; ++lx) {
      for (int ly = 0; ly < TB[1]; ++ly) {
        for (int lz = 0; lz < TB[2]; ++lz) {
          float m, k, v, l;
          bool refl;
          Fields.Evaluate(tx * TB[0] + lx, ty * TB[1] + ly, tz * TB[2] + lz, out m, out k, out v, out l,
                          out refl);
          if (refl) { // coin = -i R: full reflection, no hop continues inward
            m = (float)(Math.PI / 2);
            k = 0;
            v = 0;
            l = 1;
          }
          int idx = ((slot * Bd) + (lx * TB[1] + ly) * TB[2] + lz) * 4;
          fpool[idx] = m;
          fpool[idx + 1] = k;
          fpool[idx + 2] = v;
          fpool[idx + 3] = l;
        }
      }
    }
  }

  void RebuildOcc() {
    var ks = new List<long>();
    table.Items(ks, null);
    ks.Sort();
    occ = ks.ToArray();
  }

  /// Write amplitudes for every site of a box (lo, size in primitive coords).
  public void SetAmplitudes(int[] lo, int[] size, AmplitudeFn fn) {
    float[] buf = new float[D * 2];
    int[] l3 = { 0, 0, 0 }, s3 = { 1, 1, 1 };
    for (int a = 0; a < Dims; ++a) {
      l3[a] = lo[a];
      s3[a] = size[a];
    }
    for (int ix = 0; ix < s3[0]; ++ix) {
      for (int iy = 0; iy < s3[1]; ++iy) {
        for (int iz = 0; iz < s3[2]; ++iz) {
          int x = Wrap(l3[0] + ix, Shape[0]), y = Wrap(l3[1] + iy, Shape[1]), z = Wrap(l3[2] + iz, Shape[2]);
          Array.Clear(buf, 0, buf.Length);
          fn(x, y, z, buf);
          bool any = false;
          for (int q = 0; q < buf.Length; ++q) {
            any |= buf[q] != 0;
          }
          int tx = x / TB[0], ty = y / TB[1], tz = z / TB[2];
          long key = Key(tx, ty, tz);
          int slot = table.Get(key);
          if (slot == 0) {
            if (!any) {
              continue;
            }
            slot = Alloc();
            table.Put(key, slot);
            InitFields(slot, tx, ty, tz);
          }
          int l = ((x % TB[0]) * TB[1] + (y % TB[1])) * TB[2] + (z % TB[2]);
          int b = (slot * Bd + l) * D * 2;
          float p = 0;
          for (int q = 0; q < D * 2; ++q) {
            pool[b + q] = buf[q];
            p += buf[q] * buf[q];
          }
          if (rbar != null) {
            rbar[slot * Bd + l] = p;
          }
          if (fbar != null) {  // start the filter at the initial (rho, j)
            int fb = (slot * Bd + l) * (1 + Dims);
            fbar[fb] = p;
            for (int a = 0; a < Dims; ++a) {
              float ja = 0;
              for (int d = 0; d < D; ++d) {
                ja += (buf[2 * d] * buf[2 * d] + buf[2 * d + 1] * buf[2 * d + 1]) * unitDir[d * Dims + a];
              }
              fbar[fb + 1 + a] = ja;
            }
          }
        }
      }
    }
    RebuildOcc();
  }

  // ------------------------------------------------------------ one step

  sealed class Scratch {
    public float[] patch, fpatch, tmpRe, tmpIm;
  }

  public void Step() {
    // 1. Active tiles: occupied tiles dilated by one tile, deduplicated.
    long[] cand = new long[occ.Length * nOff];
    for (int i = 0; i < occ.Length; ++i) {
      int tx, ty, tz;
      TileCoords(occ[i], out tx, out ty, out tz);
      for (int o = 0; o < nOff; ++o) {
        cand[i * nOff + o] = Key(Wrap(tx + offs[o][0], NT[0]), Wrap(ty + offs[o][1], NT[1]),
                                 Wrap(tz + offs[o][2], NT[2]));
      }
    }
    Array.Sort(cand);
    int n = 0;
    for (int i = 0; i < cand.Length; ++i) {
      if (i == 0 || cand[i] != cand[i - 1]) {
        cand[n++] = cand[i];
      }
    }
    if (n == 0) {
      return;
    }
    long[] act = new long[n];
    Array.Copy(cand, act, n);

    // 2. Neighbor slots (read-only hash lookups).
    int[] nsl = new int[n * nOff];
    for (int i = 0; i < n; ++i) {
      int tx, ty, tz;
      TileCoords(act[i], out tx, out ty, out tz);
      for (int o = 0; o < nOff; ++o) {
        nsl[i * nOff + o] = table.Get(Key(Wrap(tx + offs[o][0], NT[0]), Wrap(ty + offs[o][1], NT[1]),
                                          Wrap(tz + offs[o][2], NT[2])));
      }
    }

    // 3. Compute every active tile in parallel into a double buffer.
    int tileFloats = Bd * D * 2;
    float[] outBuf = new float[n * tileFloats];
    float[] tmax = new float[n];
    float[] rbNew = Knobs.Viscosity ? new float[n * Bd] : null;
    int Fs = Bd * (1 + Dims);
    float[] fbNew = Knobs.FlowFilter ? new float[n * Fs] : null;
    Parallel.For(0, n, () => new Scratch {
        patch = new float[Pd * D * 2], fpatch = fpool != null ? new float[Pd * 4] : null,
        tmpRe = new float[D], tmpIm = new float[D] },
      (i, state, s) => { ComputeTile(i, nsl, outBuf, tmax, rbNew, s); FilterFlow(i, nsl, outBuf, fbNew); return s; },
      s => { });

    // 4. Commit (serial): free emptied tiles, allocate new ones, write back.
    var kept = new List<long>(n);
    for (int i = 0; i < n; ++i) {
      int cur = nsl[i * nOff + center];
      bool keep = tmax[i] > 0;
      if (Threshold > 0 && keep && tmax[i] <= Threshold) {
        double dsum = 0;
        for (int q = 0; q < tileFloats; ++q) {
          dsum += (double)outBuf[i * tileFloats + q] * outBuf[i * tileFloats + q];
        }
        Discarded += dsum;
        keep = false;
        Array.Clear(outBuf, i * tileFloats, tileFloats);
      }
      if (!keep && rbNew != null) {
        for (int l = 0; l < Bd; ++l) {
          if (rbNew[i * Bd + l] > 1e-30f) { // a tile also lives while its filtered density does
            keep = true;
            break;
          }
        }
      }
      if (!keep) {
        if (cur != 0) {
          table.Remove(act[i]);
          Release(cur);
        }
        continue;
      }
      if (cur == 0) {
        cur = Alloc();
        table.Put(act[i], cur);
        int tx, ty, tz;
        TileCoords(act[i], out tx, out ty, out tz);
        InitFields(cur, tx, ty, tz);
      }
      Array.Copy(outBuf, i * tileFloats, pool, cur * tileFloats, tileFloats);
      if (rbNew != null) {
        Array.Copy(rbNew, i * Bd, rbar, cur * Bd, Bd);
      }
      if (fbNew != null) {
        Array.Copy(fbNew, i * Fs, fbar, cur * Fs, Fs);
      }
      kept.Add(act[i]);
    }
    occ = kept.ToArray();
  }

  /// Observer only: update the filtered (rho, j) of active tile i from its new amplitudes.
  void FilterFlow(int i, int[] nsl, float[] outBuf, float[] fbNew) {
    if (fbNew == null) {
      return;
    }
    int Fs = 1 + Dims, Dc = D * 2;
    int cur = nsl[i * nOff + center];
    float al = Knobs.FlowAlpha;
    for (int l = 0; l < Bd; ++l) {
      int o = (i * Bd + l) * Dc, fo = (i * Bd + l) * Fs, fi = (cur * Bd + l) * Fs;
      float rho = 0;
      for (int d = 0; d < D; ++d) {
        rho += outBuf[o + 2 * d] * outBuf[o + 2 * d] + outBuf[o + 2 * d + 1] * outBuf[o + 2 * d + 1];
      }
      fbNew[fo] = (1 - al) * (cur == 0 ? 0 : fbar[fi]) + al * rho;
      for (int a = 0; a < Dims; ++a) {
        float ja = 0;
        for (int d = 0; d < D; ++d) {
          ja += (outBuf[o + 2 * d] * outBuf[o + 2 * d] + outBuf[o + 2 * d + 1] * outBuf[o + 2 * d + 1]) *
                unitDir[d * Dims + a];
        }
        fbNew[fo + 1 + a] = (1 - al) * (cur == 0 ? 0 : fbar[fi + 1 + a]) + al * ja;
      }
    }
  }

  void ComputeTile(int i, int[] nsl, float[] outBuf, float[] tmax, float[] rbNew, Scratch s) {
    float[] patch = s.patch, fpatch = s.fpatch;
    int Dc = D * 2;
    // Gather tile + halo.
    for (int px = 0; px < PB[0]; ++px) {
      int ox = HC[0] == 0 ? 0 : (px == 0 ? -1 : (px == B + 1 ? 1 : 0));
      int lx = HC[0] == 0 ? 0 : (ox == -1 ? B - 1 : (ox == 1 ? 0 : px - 1));
      for (int py = 0; py < PB[1]; ++py) {
        int oy = HC[1] == 0 ? 0 : (py == 0 ? -1 : (py == B + 1 ? 1 : 0));
        int ly = HC[1] == 0 ? 0 : (oy == -1 ? B - 1 : (oy == 1 ? 0 : py - 1));
        for (int pz = 0; pz < PB[2]; ++pz) {
          int oz = HC[2] == 0 ? 0 : (pz == 0 ? -1 : (pz == B + 1 ? 1 : 0));
          int lz = HC[2] == 0 ? 0 : (oz == -1 ? B - 1 : (oz == 1 ? 0 : pz - 1));
          int slot = nsl[i * nOff + offIndex[(ox + 1) * 9 + (oy + 1) * 3 + (oz + 1)]];
          int p = (px * PB[1] + py) * PB[2] + pz;
          int l = (lx * TB[1] + ly) * TB[2] + lz;
          if (slot == 0) {
            Array.Clear(patch, p * Dc, Dc);
            continue;
          }
          Array.Copy(pool, (slot * Bd + l) * Dc, patch, p * Dc, Dc);
          if (fpatch != null) {
            Array.Copy(fpool, (slot * Bd + l) * 4, fpatch, p * 4, 4);
          }
        }
      }
    }
    // Coin: psi' = Q diag(ph) Q^T psi, per patch site.
    float[] tre = s.tmpRe, tim = s.tmpIm;
    for (int p = 0; p < Pd; ++p) {
      int b = p * Dc;
      bool any = false;
      for (int q = 0; q < Dc; ++q) {
        if (patch[b + q] != 0) {
          any = true;
          break;
        }
      }
      if (!any) {
        continue;
      }
      // u = Q^T psi
      for (int j = 0; j < D; ++j) {
        float ur = 0, ui = 0;
        for (int r = 0; r < D; ++r) {
          float qv = Q[r * D + j];
          ur += qv * patch[b + 2 * r];
          ui += qv * patch[b + 2 * r + 1];
        }
        float pr, pi;
        if (fpatch == null) {
          pr = uniPhRe[j];
          pi = uniPhIm[j];
        } else {
          int f = p * 4;
          float lam = fpatch[f + 3] * (fpatch[f] * LamR[j] + fpatch[f + 1] * LamK[j] + fpatch[f + 2]);
          pr = (float)Math.Cos(lam);
          pi = -(float)Math.Sin(lam);
        }
        tre[j] = ur * pr - ui * pi;
        tim[j] = ur * pi + ui * pr;
      }
      // psi' = Q u
      for (int r = 0; r < D; ++r) {
        float vr = 0, vi = 0;
        for (int j = 0; j < D; ++j) {
          float qv = Q[r * D + j];
          vr += qv * tre[j];
          vi += qv * tim[j];
        }
        patch[b + 2 * r] = vr;
        patch[b + 2 * r + 1] = vi;
      }
    }
    // Shift into the interior, then pressure/viscosity phase.
    int tileFloats = Bd * Dc;
    int ob = i * tileFloats;
    float mx = 0;
    bool press = Knobs.Pressure, visc = Knobs.Viscosity;
    int curSlot = nsl[i * nOff + center];
    for (int lx = 0; lx < TB[0]; ++lx) {
      for (int ly = 0; ly < TB[1]; ++ly) {
        for (int lz = 0; lz < TB[2]; ++lz) {
          int l = (lx * TB[1] + ly) * TB[2] + lz;
          int o = ob + l * Dc;
          float rho = 0;
          for (int j = 0; j < D; ++j) {
            int[] v = Geo.Dirs[j];
            int sx = lx + HC[0] - (Dims > 0 ? v[0] : 0);
            int sy = ly + HC[1] - (Dims > 1 ? v[1] : 0);
            int sz = lz + HC[2] - (Dims > 2 ? v[2] : 0);
            int p = (sx * PB[1] + sy) * PB[2] + sz;
            float re = patch[p * Dc + 2 * j], im = patch[p * Dc + 2 * j + 1];
            outBuf[o + 2 * j] = re;
            outBuf[o + 2 * j + 1] = im;
            rho += re * re + im * im;
          }
          if (press || visc) {
            float W = 0;
            if (press) {
              W += Knobs.PressureG * (float)Math.Pow(Knobs.PressureScale * rho, Knobs.PressureGamma - 1);
            }
            if (visc) {
              float rbOld = curSlot == 0 ? 0 : rbar[curSlot * Bd + l];
              float a = Knobs.ViscAlpha;
              float rn = (1 - a) * rbOld + a * rho;
              rbNew[i * Bd + l] = rn;
              W += Knobs.ViscKappa * Knobs.ViscScale * (rn - rbOld);
            }
            float c = (float)Math.Cos(W), sn = -(float)Math.Sin(W);
            for (int j = 0; j < D; ++j) {
              float re = outBuf[o + 2 * j], im = outBuf[o + 2 * j + 1];
              outBuf[o + 2 * j] = re * c - im * sn;
              outBuf[o + 2 * j + 1] = re * sn + im * c;
            }
          }
          if (rho > mx) {
            mx = rho;
          }
        }
      }
    }
    tmax[i] = mx;
  }

  // ------------------------------------------------------------ readout

  public double Norm() {
    double s = 0;
    var ks = new List<long>();
    var vs = new List<int>();
    table.Items(ks, vs);
    foreach (int slot in vs) {
      int b = slot * Bd * D * 2;
      for (int q = 0; q < Bd * D * 2; ++q) {
        s += (double)pool[b + q] * pool[b + q];
      }
    }
    return Math.Sqrt(s);
  }

  /// Occupied tiles and their slots (unordered).
  public void Occupied(List<long> keys, List<int> slotsOut) { table.Items(keys, slotsOut); }

  /// Per-site probability of one tile slot into dst[Bd] (site order: x-major, then y, then z).
  public void TileDensity(int slot, float[] dst) {
    int Dc = D * 2;
    for (int l = 0; l < Bd; ++l) {
      float r = 0;
      int b = (slot * Bd + l) * Dc;
      for (int q = 0; q < Dc; ++q) {
        r += pool[b + q] * pool[b + q];
      }
      dst[l] = r;
    }
  }

  readonly float[] unitDir;  // D x Dims: real-space unit hop directions

  /// Per-site probability current of one tile slot into dst[Bd * Dims]
  /// (site-major; real-space lattice axes; nearest-neighbor distances per step).
  public void TileCurrent(int slot, float[] dst) {
    int Dc = D * 2;
    Array.Clear(dst, 0, Bd * Dims);
    for (int l = 0; l < Bd; ++l) {
      int b = (slot * Bd + l) * Dc;
      for (int d = 0; d < D; ++d) {
        float re = pool[b + 2 * d], im = pool[b + 2 * d + 1];
        float p = re * re + im * im;
        if (p == 0) {
          continue;
        }
        for (int a = 0; a < Dims; ++a) {
          dst[l * Dims + a] += p * unitDir[d * Dims + a];
        }
      }
    }
  }

  /// Time-filtered velocity j_bar / rho_bar of one tile slot into dst[Bd * Dims] (needs
  /// FluidKnobs.FlowFilter; real-space lattice axes; nearest-neighbor distances per step).
  /// Sites with rho_bar <= rhoMin read 0. Also writes rho_bar to rhoBar[Bd] if non-null.
  public void TileFlow(int slot, float[] dst, float rhoMin, float[] rhoBar = null) {
    if (fbar == null) {
      throw new InvalidOperationException("TileFlow needs FluidKnobs.FlowFilter");
    }
    int Fs = 1 + Dims;
    for (int l = 0; l < Bd; ++l) {
      int fb = (slot * Bd + l) * Fs;
      float r = fbar[fb];
      if (rhoBar != null) {
        rhoBar[l] = r;
      }
      for (int a = 0; a < Dims; ++a) {
        dst[l * Dims + a] = r > rhoMin ? fbar[fb + 1 + a] / r : 0;
      }
    }
  }

  /// Dense amplitudes (re, im interleaved), for tests on small grids.
  public float[] ToDense() {
    int Dc = D * 2;
    float[] outA = new float[(long)Shape[0] * Shape[1] * Shape[2] * Dc];
    var ks = new List<long>();
    var vs = new List<int>();
    table.Items(ks, vs);
    for (int t = 0; t < ks.Count; ++t) {
      int tx, ty, tz;
      TileCoords(ks[t], out tx, out ty, out tz);
      for (int lx = 0; lx < TB[0]; ++lx) {
        for (int ly = 0; ly < TB[1]; ++ly) {
          for (int lz = 0; lz < TB[2]; ++lz) {
            int x = tx * TB[0] + lx, y = ty * TB[1] + ly, z = tz * TB[2] + lz;
            int l = (lx * TB[1] + ly) * TB[2] + lz;
            Array.Copy(pool, (vs[t] * Bd + l) * Dc, outA, (((long)x * Shape[1] + y) * Shape[2] + z) * Dc, Dc);
          }
        }
      }
    }
    return outA;
  }
}
}
