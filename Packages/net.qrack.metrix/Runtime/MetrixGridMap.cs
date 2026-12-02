// Maps Metrix lattice sites (primitive integer coordinates) to the fluid
// object's local space and back. The grid's center site sits at the local
// origin. 3D: lattice real-space axes = local X, Y, Z. 2D: the lattice plane
// is the local XZ plane. 1D: local X.

using UnityEngine;
using Metrix.Core;

namespace Metrix {
public sealed class MetrixGridMap {
  public readonly Geometry Geo;
  public readonly int Dims;
  public readonly int[] Shape = { 1, 1, 1 };
  public readonly int[] Center = { 0, 0, 0 };
  public readonly float Spacing;

  public MetrixGridMap(int dims, int[] shape, float spacing) {
    Dims = dims;
    Geo = new Geometry(dims);
    Spacing = spacing;
    for (int a = 0; a < dims; ++a) {
      Shape[a] = shape[a];
      Center[a] = shape[a] / 2;
    }
  }

  /// Local-space position of primitive site (x, y, z).
  public Vector3 LocalOf(double x, double y, double z) {
    double[] p = { x - Center[0], y - Center[1], z - Center[2] };
    double[] pd = new double[Dims];
    for (int a = 0; a < Dims; ++a) {
      pd[a] = p[a];
    }
    double[] r = Geo.ToReal(pd);
    if (Dims == 1) {
      return new Vector3((float)(r[0] * Spacing), 0, 0);
    }
    if (Dims == 2) {
      return new Vector3((float)(r[0] * Spacing), 0, (float)(r[1] * Spacing));
    }
    return new Vector3((float)(r[0] * Spacing), (float)(r[1] * Spacing), (float)(r[2] * Spacing));
  }

  /// Fractional primitive coordinates (length 3; unused axes 0) of a local point.
  public double[] PrimitiveOf(Vector3 local) {
    double[] r;
    if (Dims == 1) {
      r = new double[] { local.x / Spacing };
    } else if (Dims == 2) {
      r = new double[] { local.x / Spacing, local.z / Spacing };
    } else {
      r = new double[] { local.x / Spacing, local.y / Spacing, local.z / Spacing };
    }
    double[] p = Geo.ToPrimitive(r);
    double[] o = { 0, 0, 0 };
    for (int a = 0; a < Dims; ++a) {
      o[a] = p[a] + Center[a];
    }
    return o;
  }

  /// Axis-aligned local bounds of the whole grid (a parallelepiped in
  /// general, since the close-packed primitive cell is sheared).
  public Bounds LocalBounds() {
    var b = new Bounds(LocalOf(0, 0, 0), Vector3.zero);
    for (int i = 0; i < 8; ++i) {
      double x = (i & 1) != 0 ? Shape[0] - 1 : 0;
      double y = (i & 2) != 0 ? Shape[1] - 1 : 0;
      double z = (i & 4) != 0 ? Shape[2] - 1 : 0;
      b.Encapsulate(LocalOf(x, y, z));
    }
    return b;
  }
}
}
