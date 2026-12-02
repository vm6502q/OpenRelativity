// Baked Metrix fluid: a sequence of sparse density frames.
//
// File layout (little-endian, saved as a .bytes asset so Unity imports it as a
// TextAsset):
//   int32 magic 'MTRB' (0x4252544D), int32 version (1)
//   int32 dims, int32 shape[3], int32 tileSize, float32 latticeSpacing
//   int32 frameCount, float32 frameSeconds (fluid time between frames)
//   int32 reserved (0)
//   per frame:
//     int32 tileCount, float32 maxDensity (quantization scale)
//     per tile: int32 tx, ty, tz, uint16 density[tileSize^dims]
//       (density = q / 65535 * maxDensity; site order x-major, then y, z)

using System;
using System.Collections.Generic;
using System.IO;

namespace Metrix {
public sealed class MetrixBakeHeader {
  public const int Magic = 0x4252544D;
  public const int Version = 1;
  public int Dims, TileSize, FrameCount;
  public int[] Shape = { 1, 1, 1 };
  public float LatticeSpacing, FrameSeconds;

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
    w.Write(0);
  }

  public static MetrixBakeHeader Read(BinaryReader r) {
    if (r.ReadInt32() != Magic) {
      throw new InvalidDataException("not a Metrix bake");
    }
    int v = r.ReadInt32();
    if (v != Version) {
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
    r.ReadInt32();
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
      for (int f = 0; f < Header.FrameCount; ++f) {
        frameOffsets[f] = r.BaseStream.Position;
        int n = r.ReadInt32();
        r.BaseStream.Seek(4 + (long)n * (12 + 2 * per), SeekOrigin.Current);
      }
    }
  }

  /// Decode one frame: tile key -> per-site density (already scaled).
  public void ReadFrame(int frame, Dictionary<long, float[]> outTiles, Func<int, int, int, long> key) {
    outTiles.Clear();
    using (var r = new BinaryReader(new MemoryStream(data))) {
      r.BaseStream.Seek(frameOffsets[frame], SeekOrigin.Begin);
      int n = r.ReadInt32();
      float scale = r.ReadSingle() / 65535f;
      int per = Header.SitesPerTile;
      for (int t = 0; t < n; ++t) {
        int tx = r.ReadInt32(), ty = r.ReadInt32(), tz = r.ReadInt32();
        var d = new float[per];
        for (int l = 0; l < per; ++l) {
          d[l] = r.ReadUInt16() * scale;
        }
        outTiles[key(tx, ty, tz)] = d;
      }
    }
  }
}
}
