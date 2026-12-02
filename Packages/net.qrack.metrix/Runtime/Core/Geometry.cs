// Metrix core: lattice geometry for the close-packed quantum-walk lattices.
// Engine-independent (no UnityEngine references).
//
//   dims = 1: chain                         2 directions
//   dims = 2: triangular (6-neighbor hex)   6 directions
//   dims = 3: face-centered cubic (FCC)    12 directions
//
// Coordinates are primitive-basis integers. Real-space basis vectors are used
// to decide which directions are 60 degrees apart (the K mixing term) and to
// map lattice sites to world positions.

using System;

namespace Metrix.Core {
public sealed class Geometry {
  public readonly int Dims;
  public readonly int D;           // number of directions (internal states per site)
  public readonly int[][] Dirs;    // Dirs[d] = primitive-coordinate step, length Dims
  public readonly int[] Opp;       // Opp[d] = opposite direction index
  public readonly double[,] Basis; // rows = primitive vectors in real space, nearest-neighbor distance 1

  // Common eigenbasis of R (reverse direction) and K (mix 60-degree neighbors).
  // The coin is Q diag(exp(-i lam)) Q^T, lam = lapse * (m*LamR + k*LamK + V).
  public readonly float[] Q;       // D x D, row-major: Q[i * D + j] = component i of eigenvector j
  public readonly float[] LamR;
  public readonly float[] LamK;
  public readonly int KNeighbors;  // directions at 60 degrees, per direction

  public Geometry(int dims) {
    if (dims < 1 || dims > 3) {
      throw new ArgumentException("dims must be 1, 2 or 3");
    }
    Dims = dims;
    int[][] half;
    double[,] basis;
    if (dims == 1) {
      half = new[] { new[] { 1 } };
      basis = new double[,] { { 1 } };
    } else if (dims == 2) {
      half = new[] { new[] { 1, 0 }, new[] { 0, 1 }, new[] { -1, 1 } };
      basis = new double[,] { { 1, 0 }, { 0.5, Math.Sqrt(3) / 2 } };
    } else {
      half = new[] { new[] { 1, 0, 0 }, new[] { 0, 1, 0 }, new[] { 0, 0, 1 },
                     new[] { -1, 1, 0 }, new[] { 0, -1, 1 }, new[] { -1, 0, 1 } };
      double s = 1.0 / Math.Sqrt(2); // FCC primitive vectors (0,1,1)/sqrt2 etc.: neighbor distance 1
      basis = new double[,] { { 0, s, s }, { s, 0, s }, { s, s, 0 } };
    }
    Basis = basis;
    D = 2 * half.Length;
    Dirs = new int[D][];
    for (int i = 0; i < half.Length; ++i) {
      Dirs[i] = (int[])half[i].Clone();
      Dirs[i + half.Length] = new int[dims];
      for (int a = 0; a < dims; ++a) {
        Dirs[i + half.Length][a] = -half[i][a];
      }
    }
    Opp = new int[D];
    for (int i = 0; i < D; ++i) {
      Opp[i] = (i + D / 2) % D;
    }

    // Real-space direction vectors and the R, K matrices.
    double[][] vec = new double[D][];
    for (int i = 0; i < D; ++i) {
      vec[i] = ToReal(Dirs[i]);
    }
    double n2 = Dot(vec[0], vec[0]);
    double[,] R = new double[D, D];
    double[,] K = new double[D, D];
    for (int i = 0; i < D; ++i) {
      R[i, Opp[i]] = 1;
      for (int j = 0; j < D; ++j) {
        if (i != j && Math.Abs(Dot(vec[i], vec[j]) - n2 / 2) < 1e-9) {
          K[i, j] = 1;
        }
      }
    }
    int kn = 0;
    for (int j = 0; j < D; ++j) {
      kn += (int)K[0, j];
    }
    KNeighbors = kn;

    // A generic combination splits all joint degeneracies, so its eigenvectors
    // diagonalize R and K simultaneously.
    double[,] M = new double[D, D];
    for (int i = 0; i < D; ++i) {
      for (int j = 0; j < D; ++j) {
        M[i, j] = R[i, j] + Math.Sqrt(2) * K[i, j];
      }
    }
    double[,] V = JacobiEigenvectors(M);
    Q = new float[D * D];
    LamR = new float[D];
    LamK = new float[D];
    for (int j = 0; j < D; ++j) {
      LamR[j] = (float)Quad(V, R, j);
      LamK[j] = (float)Quad(V, K, j);
      for (int i = 0; i < D; ++i) {
        Q[i * D + j] = (float)V[i, j];
      }
    }
    // Sanity: off-diagonals of Q^T R Q and Q^T K Q vanish.
    for (int a = 0; a < D; ++a) {
      for (int b = 0; b < D; ++b) {
        if (a == b) {
          continue;
        }
        if (Math.Abs(Bilinear(V, R, a, b)) > 1e-8 || Math.Abs(Bilinear(V, K, a, b)) > 1e-8) {
          throw new InvalidOperationException("Geometry: R and K were not simultaneously diagonalized");
        }
      }
    }
  }

  /// Rest phase per step of the direction-uniform state (the fluid's rest
  /// branch): R and K act on the uniform vector as 1 and KNeighbors.
  public double RestPhase(double m, double k) { return m + k * KNeighbors; }

  /// Effective mass (lattice units) of the rest branch: omega(p) ~ omega(0) +
  /// p^2 / (2 m_eff) for a small real-space wavevector p along x. Group
  /// velocity is p / m_eff, and a potential V(x) accelerates the fluid at
  /// -grad V / m_eff (sites per step^2). Computed from the walk's own
  /// dispersion (inverse iteration on the momentum-space step matrix).
  public double EffectiveMass(double m, double k) {
    const double p = 1e-2;
    double w0 = RestPhase(m, k);
    double[] kv = new double[Dims];
    kv[0] = p;
    double w1 = Branch(m, k, kv, w0, null, null);
    return p * p / (2 * (w1 - w0));
  }

  /// Rest-branch eigenvector at real-space wavevector kvec (lattice units),
  /// gauge-fixed so its overlap with the uniform vector is real and positive.
  /// Seeding a moving blob with it (times exp(i kvec . r)) puts the blob on a
  /// single branch, so it drifts at the branch group velocity.
  public void BranchVector(double m, double k, double[] kvec, double[] re, double[] im) {
    double meff = EffectiveMass(m, k);
    double p2 = 0;
    for (int a = 0; a < Dims; ++a) {
      p2 += kvec[a] * kvec[a];
    }
    Branch(m, k, kvec, RestPhase(m, k) + p2 / (2 * meff), re, im);
    double sr = 0, si = 0;
    for (int i = 0; i < D; ++i) {
      sr += re[i];
      si += im[i];
    }
    double mag = Math.Sqrt(sr * sr + si * si);
    if (mag <= 0) {
      return;
    }
    double cr = sr / mag, ci = -si / mag;  // multiply by conj(<u|b>)/|<u|b>|
    for (int i = 0; i < D; ++i) {
      double r = re[i] * cr - im[i] * ci, q = re[i] * ci + im[i] * cr;
      re[i] = r;
      im[i] = q;
    }
  }

  /// Group velocity (sites per step) of the rest branch at |p| along unit dir.
  public double GroupVelocity(double m, double k, double[] dir, double p) {
    double meff = EffectiveMass(m, k);
    const double h = 1e-4;
    double[] k1 = new double[Dims], k2 = new double[Dims];
    for (int a = 0; a < Dims; ++a) {
      k1[a] = (p + h) * dir[a];
      k2[a] = Math.Max(p - h, 0) * dir[a];
    }
    double w0 = RestPhase(m, k);
    double s1 = w0 + (p + h) * (p + h) / (2 * meff), s2 = w0 + Math.Max(p - h, 0) * Math.Max(p - h, 0) / (2 * meff);
    return (Branch(m, k, k1, s1, null, null) - Branch(m, k, k2, s2, null, null)) / ((p + h) - Math.Max(p - h, 0));
  }

  /// |p| whose exact branch group velocity along unit dir is v (sites per
  /// step, 0 <= v < 1), by bisection; inverts the full (non-quadratic)
  /// dispersion, so drift speeds stay accurate into the relativistic regime.
  public double MomentumForVelocity(double m, double k, double[] dir, double v) {
    if (v <= 0) {
      return 0;
    }
    double meff = EffectiveMass(m, k);
    double lo = 0, hi = Math.Min(1.5, 2 * meff * v / Math.Sqrt(Math.Max(1e-6, 1 - v * v)));
    while (GroupVelocity(m, k, dir, hi) < v && hi < 3) {
      hi *= 1.5;
    }
    for (int it = 0; it < 40; ++it) {
      double mid = 0.5 * (lo + hi);
      if (GroupVelocity(m, k, dir, mid) < v) {
        lo = mid;
      } else {
        hi = mid;
      }
    }
    return 0.5 * (lo + hi);
  }

  /// Eigenphase omega of the branch nearest exp(-i shiftPhase) of
  /// U(kvec) = S(kvec) C, C = Q diag(exp(-i lam)) Q^T, S = diag(exp(-i kvec . v_d)),
  /// by inverse iteration from the uniform vector. Optionally returns the
  /// eigenvector (unit norm).
  double Branch(double m, double k, double[] kvec, double shiftPhase, double[] outRe, double[] outIm) {
    double[] lam = new double[D];
    for (int l = 0; l < D; ++l) {
      lam[l] = m * LamR[l] + k * LamK[l];
    }
    double[,] ur = new double[D, D], ui = new double[D, D];
    for (int i = 0; i < D; ++i) {
      double[] v = ToReal(Dirs[i]);
      double ph = 0;
      for (int a = 0; a < Dims; ++a) {
        ph -= kvec[a] * v[a];
      }
      double sr = Math.Cos(ph), si = Math.Sin(ph);
      for (int j = 0; j < D; ++j) {
        double cr = 0, ci = 0;
        for (int l = 0; l < D; ++l) {
          double q = (double)Q[i * D + l] * Q[j * D + l];
          cr += q * Math.Cos(lam[l]);
          ci -= q * Math.Sin(lam[l]);
        }
        ur[i, j] = sr * cr - si * ci;
        ui[i, j] = sr * ci + si * cr;
      }
    }
    double shr = Math.Cos(shiftPhase), shi = -Math.Sin(shiftPhase);
    double[] yr = new double[D], yi = new double[D];
    for (int i = 0; i < D; ++i) {
      yr[i] = 1 / Math.Sqrt(D);
    }
    for (int it = 0; it < 30; ++it) {
      double[,] ar = (double[,])ur.Clone(), ai = (double[,])ui.Clone();
      for (int i = 0; i < D; ++i) {
        ar[i, i] -= shr * (1 + 1e-9);
        ai[i, i] -= shi * (1 + 1e-9);
      }
      ComplexSolve(ar, ai, yr, yi);
      double n = 0;
      for (int i = 0; i < D; ++i) {
        n += yr[i] * yr[i] + yi[i] * yi[i];
      }
      n = Math.Sqrt(n);
      for (int i = 0; i < D; ++i) {
        yr[i] /= n;
        yi[i] /= n;
      }
    }
    double lr = 0, li = 0;
    for (int i = 0; i < D; ++i) {
      double vr = 0, vi = 0;
      for (int j = 0; j < D; ++j) {
        vr += ur[i, j] * yr[j] - ui[i, j] * yi[j];
        vi += ur[i, j] * yi[j] + ui[i, j] * yr[j];
      }
      lr += yr[i] * vr + yi[i] * vi;
      li += yr[i] * vi - yi[i] * vr;
    }
    if (outRe != null) {
      Array.Copy(yr, outRe, D);
      Array.Copy(yi, outIm, D);
    }
    return -Math.Atan2(li, lr);
  }

  /// Solve (Ar + i Ai) x = b in place (b = (br, bi) -> x), partial pivoting.
  static void ComplexSolve(double[,] ar, double[,] ai, double[] br, double[] bi) {
    int n = br.Length;
    for (int c = 0; c < n; ++c) {
      int piv = c;
      double best = -1;
      for (int r = c; r < n; ++r) {
        double mag = ar[r, c] * ar[r, c] + ai[r, c] * ai[r, c];
        if (mag > best) {
          best = mag;
          piv = r;
        }
      }
      if (piv != c) {
        for (int k = 0; k < n; ++k) {
          double t = ar[c, k]; ar[c, k] = ar[piv, k]; ar[piv, k] = t;
          t = ai[c, k]; ai[c, k] = ai[piv, k]; ai[piv, k] = t;
        }
        double tb = br[c]; br[c] = br[piv]; br[piv] = tb;
        tb = bi[c]; bi[c] = bi[piv]; bi[piv] = tb;
      }
      double pr = ar[c, c], pi = ai[c, c], pd = pr * pr + pi * pi;
      for (int r = 0; r < n; ++r) {
        if (r == c) {
          continue;
        }
        // f = A[r,c] / A[c,c]
        double fr = (ar[r, c] * pr + ai[r, c] * pi) / pd, fi = (ai[r, c] * pr - ar[r, c] * pi) / pd;
        for (int k = c; k < n; ++k) {
          double xr = ar[c, k], xi = ai[c, k];
          ar[r, k] -= fr * xr - fi * xi;
          ai[r, k] -= fr * xi + fi * xr;
        }
        double yr0 = br[c], yi0 = bi[c];
        br[r] -= fr * yr0 - fi * yi0;
        bi[r] -= fr * yi0 + fi * yr0;
      }
    }
    for (int i = 0; i < n; ++i) {
      double pr = ar[i, i], pi = ai[i, i], pd = pr * pr + pi * pi;
      double xr = (br[i] * pr + bi[i] * pi) / pd, xi = (bi[i] * pr - br[i] * pi) / pd;
      br[i] = xr;
      bi[i] = xi;
    }
  }

  /// Primitive integer coordinates -> real-space position (lattice units).
  public double[] ToReal(int[] p) {
    double[] r = new double[Dims];
    for (int a = 0; a < Dims; ++a) {
      for (int b = 0; b < Dims; ++b) {
        r[b] += p[a] * Basis[a, b];
      }
    }
    return r;
  }

  public double[] ToReal(double[] p) {
    double[] r = new double[Dims];
    for (int a = 0; a < Dims; ++a) {
      for (int b = 0; b < Dims; ++b) {
        r[b] += p[a] * Basis[a, b];
      }
    }
    return r;
  }

  /// Real-space position (lattice units) -> fractional primitive coordinates.
  public double[] ToPrimitive(double[] r) {
    // Solve p * Basis = r  (row vector convention).
    double[,] A = new double[Dims, Dims];
    for (int a = 0; a < Dims; ++a) {
      for (int b = 0; b < Dims; ++b) {
        A[b, a] = Basis[a, b];
      }
    }
    return Solve(A, (double[])r.Clone());
  }

  static double Dot(double[] a, double[] b) {
    double s = 0;
    for (int i = 0; i < a.Length; ++i) {
      s += a[i] * b[i];
    }
    return s;
  }

  static double Quad(double[,] V, double[,] A, int j) {
    return Bilinear(V, A, j, j);
  }

  static double Bilinear(double[,] V, double[,] A, int a, int b) {
    int n = V.GetLength(0);
    double s = 0;
    for (int i = 0; i < n; ++i) {
      for (int k = 0; k < n; ++k) {
        s += V[i, a] * A[i, k] * V[k, b];
      }
    }
    return s;
  }

  /// Cyclic Jacobi eigenvalue algorithm for a real symmetric matrix; returns
  /// the eigenvectors as columns.
  static double[,] JacobiEigenvectors(double[,] S) {
    int n = S.GetLength(0);
    double[,] A = (double[,])S.Clone();
    double[,] V = new double[n, n];
    for (int i = 0; i < n; ++i) {
      V[i, i] = 1;
    }
    for (int sweep = 0; sweep < 100; ++sweep) {
      double off = 0;
      for (int p = 0; p < n; ++p) {
        for (int q = p + 1; q < n; ++q) {
          off += A[p, q] * A[p, q];
        }
      }
      if (off < 1e-30) {
        break;
      }
      for (int p = 0; p < n; ++p) {
        for (int q = p + 1; q < n; ++q) {
          if (Math.Abs(A[p, q]) < 1e-300) {
            continue;
          }
          double theta = (A[q, q] - A[p, p]) / (2 * A[p, q]);
          double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
          if (theta == 0) {
            t = 1;
          }
          double c = 1 / Math.Sqrt(t * t + 1);
          double s = t * c;
          for (int k = 0; k < n; ++k) {
            double akp = A[k, p], akq = A[k, q];
            A[k, p] = c * akp - s * akq;
            A[k, q] = s * akp + c * akq;
          }
          for (int k = 0; k < n; ++k) {
            double apk = A[p, k], aqk = A[q, k];
            A[p, k] = c * apk - s * aqk;
            A[q, k] = s * apk + c * aqk;
          }
          for (int k = 0; k < n; ++k) {
            double vkp = V[k, p], vkq = V[k, q];
            V[k, p] = c * vkp - s * vkq;
            V[k, q] = s * vkp + c * vkq;
          }
        }
      }
    }
    return V;
  }

  static double[] Solve(double[,] A, double[] b) {
    int n = b.Length;
    double[,] M = (double[,])A.Clone();
    for (int col = 0; col < n; ++col) {
      int piv = col;
      for (int r = col + 1; r < n; ++r) {
        if (Math.Abs(M[r, col]) > Math.Abs(M[piv, col])) {
          piv = r;
        }
      }
      for (int k = 0; k < n; ++k) {
        double tmp = M[col, k];
        M[col, k] = M[piv, k];
        M[piv, k] = tmp;
      }
      double tb = b[col];
      b[col] = b[piv];
      b[piv] = tb;
      for (int r = 0; r < n; ++r) {
        if (r == col) {
          continue;
        }
        double f = M[r, col] / M[col, col];
        for (int k = 0; k < n; ++k) {
          M[r, k] -= f * M[col, k];
        }
        b[r] -= f * b[col];
      }
    }
    double[] x = new double[n];
    for (int i = 0; i < n; ++i) {
      x[i] = b[i] / M[i, i];
    }
    return x;
  }
}
}
