// Baked Metrix fluid: a sequence of sparse density (and optionally velocity)
// frames.
//
// File layout (little-endian, saved as a .bytes asset so Unity imports it as a
// TextAsset):
//   int32 magic 'MTRB' (0x4252544D), int32 version (2; version 1 still reads)
//   int32 dims, int32 shape[3], int32 tileSize, float32 latticeSpacing
//   int32 frameCount, float32 frameSeconds (fluid time between frames)
//   int32 flags (bit 0: velocity channel; version 1 wrote 0 here)
//   per frame:
//     int32 tileCount, float32 maxDensity (quantization scale)
//     [velocity] float32 maxSpeed (quantization scale, world units / s)
//     per tile: int32 tx, ty, tz, uint16 density[tileSize^dims]
//       (density = q / 65535 * maxDensity; site order x-major, then y, z)
//       [velocity] int16 velocity[tileSize^dims][dims]
//         (component = q / 32767 * maxSpeed; lattice real-space axes, which
//          are local X(, Y, Z) in 1D/3D and local X, Z in 2D; 0 where the
//          quantized density is 0)

using System;
using System.Collections.Generic;
using System.IO;

namespace Metrix {
public sealed class MetrixBakeHeader {
  public const int Magic = 0x4252544D;
  public const int Version = 2;
  public const int FlagVelocity = 1;
  public int Dims, TileSize, FrameCount, Flags;
  public int[] Shape = { 1, 1, 1 };
  public float LatticeSpacing, FrameSeconds;

  public bool HasVelocity { get { return (Flags & FlagVelocity) != 0; } }

  public int SitesPerTile {
    get {
      int s = 1;
      for (int a = 0; a < Dims; ++a) {
        s *= TileSize;
      }
      return s;
    }
  }

  public void Write(BinaryWriter w) {
    w.Write(Magic);
    w.Write(Version);
    w.Write(Dims);
    for (int a = 0; a < 3; ++a) {
      w.Write(Shape[a]);
    }
    w.Write(TileSize);
    w.Write(LatticeSpacing);
    w.Write(FrameCount);
    w.Write(FrameSeconds);
    w.Write(Flags);
  }

  public static MetrixBakeHeader Read(BinaryReader r) {
    if (r.ReadInt32() != Magic) {
      throw new InvalidDataException("not a Metrix bake");
    }
    int v = r.ReadInt32();
    if (v != Version && v != 1) {
      throw new InvalidDataException("unsupported Metrix bake version " + v);
    }
    var h = new MetrixBakeHeader();
    h.Dims = r.ReadInt32();
    for (int a = 0; a < 3; ++a) {
      h.Shape[a] = r.ReadInt32();
    }
    h.TileSize = r.ReadInt32();
    h.LatticeSpacing = r.ReadSingle();
    h.FrameCount = r.ReadInt32();
    h.FrameSeconds = r.ReadSingle();
    h.Flags = r.ReadInt32();  // version 1: reserved, always 0
    return h;
  }
}

/// Random access to the frames of a bake held in memory.
public sealed class MetrixBakeReader {
  public readonly MetrixBakeHeader Header;
  readonly byte[] data;
  readonly long[] frameOffsets;

  public MetrixBakeReader(byte[] bytes) {
    data = bytes;
    using (var r = new BinaryReader(new MemoryStream(bytes))) {
      Header = MetrixBakeHeader.Read(r);
      frameOffsets = new long[Header.FrameCount];
      int per = Header.SitesPerTile;
      bool vel = Header.HasVelocity;
      long tileBytes = 12 + 2 * per + (vel ? 2L * per * Header.Dims : 0);
      for (int f = 0; f < Header.FrameCount; ++f) {
        frameOffsets[f] = r.BaseStream.Position;
        int n = r.ReadInt32();
        r.BaseStream.Seek((vel ? 8 : 4) + n * tileBytes, SeekOrigin.Current);
      }
    }
  }

  /// Decode one frame: tile key -> per-site density (already scaled).
  public void ReadFrame(int frame, Dictionary<long, float[]> outTiles, Func<int, int, int, long> key) {
    ReadFrame(frame, outTiles, null, key);
  }

  /// Decode one frame. If outVelocity is non-null and the bake has a velocity
  /// channel, it receives tile key -> per-site velocity, 3 floats per site in
  /// LOCAL axes (x, y, z), world units per fluid second.
  public void ReadFrame(int frame, Dictionary<long, float[]> outTiles, Dictionary<long, float[]> outVelocity,
                        Func<int, int, int, long> key) {
    outTiles.Clear();
    if (outVelocity != null) {
      outVelocity.Clear();
    }
    bool vel = Header.HasVelocity;
    int dims = Header.Dims;
    using (var r = new BinaryReader(new MemoryStream(data))) {
      r.BaseStream.Seek(frameOffsets[frame], SeekOrigin.Begin);
      int n = r.ReadInt32();
      float scale = r.ReadSingle() / 65535f;
      float vscale = vel ? r.ReadSingle() / 32767f : 0;
      int per = Header.SitesPerTile;
      for (int t = 0; t < n; ++t) {
        int tx = r.ReadInt32(), ty = r.ReadInt32(), tz = r.ReadInt32();
        var d = new float[per];
        for (int l = 0; l < per; ++l) {
          d[l] = r.ReadUInt16() * scale;
        }
        long k = key(tx, ty, tz);
        outTiles[k] = d;
        if (!vel) {
          continue;
        }
        if (outVelocity == null) {
          r.BaseStream.Seek(2L * per * dims, SeekOrigin.Current);
          continue;
        }
        var v = new float[3 * per];
        for (int l = 0; l < per; ++l) {
          for (int a = 0; a < dims; ++a) {
            // lattice real axis a -> local axis (2D lattice plane is local XZ)
            int la = (dims == 2 && a == 1) ? 2 : a;
            v[3 * l + la] = r.ReadInt16() * vscale;
          }
        }
        outVelocity[k] = v;
      }
    }
  }
}
}
