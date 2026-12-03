// MetrixFluidPlayback: plays a baked Metrix fluid back in world time and
// shows a density slice through OpenRelativity's own relativistic shaders.
//
// Time: fluid time advances by GameState.DeltaTimeWorld (the world-time
// increment, already rescaled by the player's time dilation) times
// playbackSpeed, like other OpenRelativity behaviours.
//
// Display (debug-grade by design; replace freely): one slice plane, split into
// chunksPerSide^2 child objects, each a RelativisticObject with its own
// material instance and position. OpenRelativity samples the background metric
// (conformalMap.GetMetric) once per object, at its position, and the shader
// adds the per-vertex player-acceleration (Rindler) metric. So chunk count is
// the curvature sampling resolution, between "one sample for the whole fluid"
// and "one per grid point", and chunkSubdivisions sets per-vertex detail. All
// chunks share one texture, rewritten when the frame changes.
//
// Velocity: if the bake has a velocity channel (MetrixFluid.bakeVelocity),
// SampleVelocity gives the fluid velocity at a world point, and FlowTexture
// holds the slice's in-plane velocity (RG float, world units per fluid
// second, along the slice's texture u and v axes), bound to the chunk
// materials as _MetrixFlow when their shader declares it. Multiply by
// playbackSpeed for the apparent on-screen rate.

using System;
using System.Collections.Generic;
using UnityEngine;
using OpenRelativity;

namespace Metrix {
public class MetrixFluidPlayback : MonoBehaviour {
  public enum SliceAxis { X, Y, Z }

  [Tooltip("Baked .bytes file from MetrixFluid")]
  public TextAsset bake;
  [Tooltip("Fluid seconds per world second")]
  public float playbackSpeed = 1;
  public bool loop = true;
  [Tooltip("Advance with GameState.DeltaTimeWorld (else Time.deltaTime)")]
  public bool useWorldTime = true;

  [Header("Display (debug-grade)")]
  [Tooltip("Slice normal, local space (2D fluids always use the XZ plane)")]
  public SliceAxis sliceNormal = SliceAxis.Y;
  [Tooltip("Slice offset from the grid center along the normal, local units")]
  public float sliceOffset = 0;
  public int textureResolution = 256;
  [Range(1, 16)]
  [Tooltip("Chunks per side; each chunk samples the background metric once")]
  public int chunksPerSide = 4;
  [Range(1, 64)]
  [Tooltip("Quads per chunk side (per-vertex relativistic transform detail)")]
  public int chunkSubdivisions = 8;
  [Tooltip("Template material; default: Relativity/Unlit/ColorOnly")]
  public Material material;
  [Tooltip("Density (0 = empty, 1 = initial peak) to color; alpha makes thin fluid transparent")]
  public Gradient colorMap;
  public float densityGain = 1;
  [Tooltip("Display exponent applied to relative density")]
  public float densityExponent = 0.5f;
  [Tooltip("With a velocity bake: maintain FlowTexture (in-plane slice velocity) and bind it as _MetrixFlow")]
  public bool flowTexture = true;

  public float FluidTime { get; set; }
  public int FrameCount { get { return reader == null ? 0 : reader.Header.FrameCount; } }
  public int ShownFrame { get { return shownFrame; } }
  public bool HasVelocity { get { return reader != null && reader.Header.HasVelocity; } }
  /// In-plane slice velocity (R = texture u axis, G = v axis), world units per fluid second; null without velocity.
  public Texture2D FlowTexture { get { return flowTex; } }

  MetrixBakeReader reader;
  MetrixGridMap map;
  GameState state;
  Texture2D tex;
  Color32[] pixels;
  long[] texelKey;
  int[] texelSite;
  readonly Dictionary<long, float[]> tiles = new Dictionary<long, float[]>();
  readonly Dictionary<long, float[]> velTiles = new Dictionary<long, float[]>();
  Texture2D flowTex;
  float[] flowData;
  int sliceU, sliceV;
  float refDensity = 1;
  int shownFrame = -1;
  int[] nt = { 1, 1, 1 }, tb = { 1, 1, 1 };
  readonly List<GameObject> chunks = new List<GameObject>();

  void Reset() { colorMap = DefaultGradient(); }

  static Gradient DefaultGradient() {
    var g = new Gradient();
    g.SetKeys(new[] { new GradientColorKey(new Color(0.05f, 0.1f, 0.4f), 0), new GradientColorKey(new Color(0.1f, 0.7f, 1f), 0.5f),
                      new GradientColorKey(Color.white, 1) },
              new[] { new GradientAlphaKey(0, 0), new GradientAlphaKey(0.6f, 0.15f), new GradientAlphaKey(1, 1) });
    return g;
  }

  long Key(int tx, int ty, int tz) { return ((long)tx * nt[1] + ty) * nt[2] + tz; }

  void Start() {
    if (bake == null) {
      Debug.LogWarning("MetrixFluidPlayback: no bake assigned.");
      enabled = false;
      return;
    }
    if (colorMap == null || colorMap.colorKeys.Length == 0) {
      colorMap = DefaultGradient();
    }
    state = FindAnyObjectByType<GameState>();
    reader = new MetrixBakeReader(bake.bytes);
    var h = reader.Header;
    int[] shape = new int[h.Dims];
    Array.Copy(h.Shape, shape, h.Dims);
    map = new MetrixGridMap(h.Dims, shape, h.LatticeSpacing);
    for (int a = 0; a < h.Dims; ++a) {
      nt[a] = h.Shape[a] / h.TileSize;
      tb[a] = h.TileSize;
    }
    // Reference density: the initial peak.
    reader.ReadFrame(0, tiles, Key);
    refDensity = 0;
    foreach (var d in tiles.Values) {
      foreach (float v in d) {
        refDensity = Mathf.Max(refDensity, v);
      }
    }
    if (refDensity <= 0) {
      refDensity = 1;
    }
    BuildDisplay();
    ShowFrame(0);
  }

  void Update() {
    if (reader == null || reader.Header.FrameCount == 0) {
      return;
    }
    float dt = (useWorldTime && state != null) ? state.DeltaTimeWorld : Time.deltaTime;
    FluidTime += dt * playbackSpeed;
    float fs = Mathf.Max(reader.Header.FrameSeconds, 1e-9f);
    int n = reader.Header.FrameCount;
    int f = Mathf.FloorToInt(FluidTime / fs);
    if (loop) {
      f = ((f % n) + n) % n;
    } else {
      f = Mathf.Clamp(f, 0, n - 1);
    }
    if (f != shownFrame) {
      ShowFrame(f);
    }
  }

  // Local-space axes of the slice: u, v in-plane, n normal.
  void SliceAxes(out int u, out int v, out int n) {
    if (map.Dims < 3 || sliceNormal == SliceAxis.Y) {
      u = 0;
      v = 2;
      n = 1;
    } else if (sliceNormal == SliceAxis.X) {
      u = 2;
      v = 1;
      n = 0;
    } else {
      u = 0;
      v = 1;
      n = 2;
    }
  }

  void BuildDisplay() {
    foreach (var c in chunks) {
      Destroy(c);
    }
    chunks.Clear();
    int res = Mathf.Clamp(textureResolution, 8, 4096);
    tex = new Texture2D(res, res, TextureFormat.RGBA32, false);
    tex.wrapMode = TextureWrapMode.Clamp;
    tex.filterMode = FilterMode.Bilinear;
    pixels = new Color32[res * res];

    int u, v, n;
    SliceAxes(out u, out v, out n);
    sliceU = u;
    sliceV = v;
    if (flowTexture && reader.Header.HasVelocity) {
      flowTex = new Texture2D(res, res, TextureFormat.RGFloat, false);
      flowTex.wrapMode = TextureWrapMode.Clamp;
      flowTex.filterMode = FilterMode.Bilinear;
      flowData = new float[2 * res * res];
    }
    Bounds b = map.LocalBounds();
    float u0 = b.min[u], v0 = b.min[v], su = Mathf.Max(b.size[u], 1e-6f), sv = Mathf.Max(b.size[v], 1e-6f);
    float nc = (map.Dims < 3 ? 0 : b.center[n]) + (map.Dims < 3 ? 0 : sliceOffset);

    // Texel -> lattice site (nearest primitive site), precomputed once.
    texelKey = new long[res * res];
    texelSite = new int[res * res];
    for (int j = 0; j < res; ++j) {
      for (int i = 0; i < res; ++i) {
        Vector3 p = Vector3.zero;
        p[u] = u0 + (i + 0.5f) / res * su;
        p[v] = v0 + (j + 0.5f) / res * sv;
        p[n] = nc;
        double[] q = map.PrimitiveOf(p);
        int[] s = new int[3];
        bool inside = true;
        for (int a = 0; a < 3; ++a) {
          s[a] = (int)Math.Round(q[a]);
          if (a < map.Dims && (s[a] < 0 || s[a] >= map.Shape[a])) {
            inside = false;
          }
          if (a >= map.Dims) {
            s[a] = 0;
          }
        }
        int idx = j * res + i;
        if (!inside) {
          texelKey[idx] = -1;
          continue;
        }
        texelKey[idx] = Key(s[0] / tb[0], s[1] / tb[1], s[2] / tb[2]);
        texelSite[idx] = ((s[0] % tb[0]) * tb[1] + (s[1] % tb[1])) * tb[2] + (s[2] % tb[2]);
      }
    }

    Material template = material;
    if (template == null) {
      Shader sh = Shader.Find("Relativity/Unlit/ColorOnly");
      template = new Material(sh != null ? sh : Shader.Find("Universal Render Pipeline/Unlit"));
      template.DisableKeyword("UV_IR_TEXTURES");
      template.SetFloat("_UVAndIRTextures", 0);
    }

    int cps = Mathf.Max(1, chunksPerSide), sub = Mathf.Max(1, chunkSubdivisions);
    for (int ci = 0; ci < cps; ++ci) {
      for (int cj = 0; cj < cps; ++cj) {
        float a0 = (float)ci / cps, a1 = (float)(ci + 1) / cps, b0 = (float)cj / cps, b1 = (float)(cj + 1) / cps;
        Vector3 center = Vector3.zero;
        center[u] = u0 + 0.5f * (a0 + a1) * su;
        center[v] = v0 + 0.5f * (b0 + b1) * sv;
        center[n] = nc;
        var go = new GameObject("MetrixChunk_" + ci + "_" + cj);
        go.transform.SetParent(transform, false);
        go.transform.localPosition = center;
        var mf = go.AddComponent<MeshFilter>();
        mf.sharedMesh = ChunkMesh(u, v, n, u0, v0, su, sv, nc, a0, a1, b0, b1, sub, center);
        var mr = go.AddComponent<MeshRenderer>();
        var mat = new Material(template);
        mat.mainTexture = tex;
        if (flowTex != null && mat.HasProperty("_MetrixFlow")) {
          mat.SetTexture("_MetrixFlow", flowTex);
        }
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        go.AddComponent<RelativisticObject>();
        chunks.Add(go);
      }
    }
  }

  static Mesh ChunkMesh(int u, int v, int n, float u0, float v0, float su, float sv, float nc, float a0, float a1,
                        float b0, float b1, int sub, Vector3 center) {
    int m = sub + 1;
    var verts = new Vector3[m * m];
    var uvs = new Vector2[m * m];
    for (int i = 0; i < m; ++i) {
      for (int j = 0; j < m; ++j) {
        float a = Mathf.Lerp(a0, a1, (float)i / sub), bb = Mathf.Lerp(b0, b1, (float)j / sub);
        Vector3 p = Vector3.zero;
        p[u] = u0 + a * su;
        p[v] = v0 + bb * sv;
        p[n] = nc;
        verts[i * m + j] = p - center;
        uvs[i * m + j] = new Vector2(a, bb);
      }
    }
    var tris = new int[sub * sub * 12]; // both faces
    int t = 0;
    for (int i = 0; i < sub; ++i) {
      for (int j = 0; j < sub; ++j) {
        int a = i * m + j, b = (i + 1) * m + j, c = (i + 1) * m + j + 1, d = i * m + j + 1;
        tris[t++] = a; tris[t++] = d; tris[t++] = c;
        tris[t++] = a; tris[t++] = c; tris[t++] = b;
        tris[t++] = a; tris[t++] = c; tris[t++] = d;
        tris[t++] = a; tris[t++] = b; tris[t++] = c;
      }
    }
    var mesh = new Mesh { name = "MetrixChunk" };
    mesh.indexFormat = verts.Length > 65000 ? UnityEngine.Rendering.IndexFormat.UInt32
                                            : UnityEngine.Rendering.IndexFormat.UInt16;
    mesh.vertices = verts;
    mesh.uv = uvs;
    mesh.triangles = tris;
    mesh.RecalculateNormals();
    mesh.RecalculateBounds();
    return mesh;
  }

  /// Rasterize one baked frame into the shared slice texture.
  public void ShowFrame(int f) {
    reader.ReadFrame(f, tiles, reader.Header.HasVelocity ? velTiles : null, Key);
    float inv = 1 / refDensity;
    var empty = (Color32)colorMap.Evaluate(0);
    for (int i = 0; i < pixels.Length; ++i) {
      long k = texelKey[i];
      float[] d;
      if (k < 0 || !tiles.TryGetValue(k, out d)) {
        pixels[i] = empty;
        if (flowData != null) {
          flowData[2 * i] = flowData[2 * i + 1] = 0;
        }
        continue;
      }
      float x = Mathf.Clamp01(d[texelSite[i]] * inv * densityGain);
      pixels[i] = colorMap.Evaluate(Mathf.Pow(x, densityExponent));
      float[] vel;
      if (flowData != null && velTiles.TryGetValue(k, out vel)) {
        flowData[2 * i] = vel[3 * texelSite[i] + sliceU];
        flowData[2 * i + 1] = vel[3 * texelSite[i] + sliceV];
      }
    }
    tex.SetPixels32(pixels);
    tex.Apply(false);
    if (flowTex != null) {
      flowTex.SetPixelData(flowData, 0);
      flowTex.Apply(false);
    }
    shownFrame = f;
  }

  bool SiteAt(Vector3 worldPos, out long key, out int site) {
    key = -1;
    site = 0;
    if (map == null) {
      return false;
    }
    double[] q = map.PrimitiveOf(transform.InverseTransformPoint(worldPos));
    int[] s = new int[3];
    for (int a = 0; a < 3; ++a) {
      s[a] = a < map.Dims ? (int)Math.Round(q[a]) : 0;
      if (a < map.Dims && (s[a] < 0 || s[a] >= map.Shape[a])) {
        return false;
      }
    }
    key = Key(s[0] / tb[0], s[1] / tb[1], s[2] / tb[2]);
    site = ((s[0] % tb[0]) * tb[1] + (s[1] % tb[1])) * tb[2] + (s[2] % tb[2]);
    return true;
  }

  /// Density at the nearest lattice site of the shown frame, relative to the initial peak (0 outside the fluid).
  public float SampleDensity(Vector3 worldPos) {
    long k;
    int site;
    float[] d;
    if (!SiteAt(worldPos, out k, out site) || !tiles.TryGetValue(k, out d)) {
      return 0;
    }
    return d[site] / refDensity;
  }

  /// World-space fluid velocity (world units per fluid second) at the nearest lattice site of the
  /// shown frame; zero outside the fluid or without a velocity bake.
  public Vector3 SampleVelocity(Vector3 worldPos) {
    long k;
    int site;
    float[] v;
    if (!SiteAt(worldPos, out k, out site) || !velTiles.TryGetValue(k, out v)) {
      return Vector3.zero;
    }
    return transform.TransformDirection(new Vector3(v[3 * site], v[3 * site + 1], v[3 * site + 2]));
  }

  void OnDestroy() {
    foreach (var c in chunks) {
      if (c != null) {
        Destroy(c);
      }
    }
    if (tex != null) {
      Destroy(tex);
    }
    if (flowTex != null) {
      Destroy(flowTex);
    }
  }
}
}
