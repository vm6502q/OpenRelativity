// Inspector for MetrixFluid: derived quantities, settings checks, and the
// offline Bake button (runs the solver in the Editor, with a cancellable
// progress bar, and assigns the result to MetrixFluid / MetrixFluidPlayback).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;

namespace Metrix.EditorTools {
[CustomEditor(typeof(MetrixFluid))]
public class MetrixFluidEditor : UnityEditor.Editor {
  public override void OnInspectorGUI() {
    DrawDefaultInspector();
    var f = (MetrixFluid)target;
    EditorGUILayout.Space();
    EditorGUILayout.LabelField("Derived", EditorStyles.boldLabel);
    EditorGUILayout.LabelField("Mass angle (Compton phase per step)", f.MassAngle.ToString("F4"));
    EditorGUILayout.LabelField("Compton period (steps)", f.ComptonPeriodSteps.ToString("F1"));
    EditorGUILayout.LabelField("Time step (fluid s)", f.StepSeconds.ToString("G4"));
    EditorGUILayout.LabelField("Frame interval (fluid s)", f.FrameSeconds.ToString("G4"));
    EditorGUILayout.LabelField("Baked duration (fluid s)", (f.FrameSeconds * Mathf.Max(f.frames - 1, 0)).ToString("G4"));
    EditorGUILayout.LabelField("Total solver steps", ((long)Mathf.Max(f.frames - 1, 0) * f.stepsPerFrame).ToString());

    var errors = new List<string>();
    var warnings = new List<string>();
    f.Validate(errors, warnings);
    foreach (var e in errors) {
      EditorGUILayout.HelpBox(e, MessageType.Error);
    }
    foreach (var w in warnings) {
      EditorGUILayout.HelpBox(w, MessageType.Warning);
    }
    using (new EditorGUI.DisabledScope(errors.Count > 0)) {
      if (GUILayout.Button("Bake")) {
        Bake(f);
      }
    }
  }

  static void Bake(MetrixFluid f) {
    string path = f.bakePath;
    if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/")) {
      UnityEngine.Debug.LogError("MetrixFluid: bakePath must be under Assets/ (e.g. Assets/MetrixBakes/fluid.bytes).");
      return;
    }
    if (!path.EndsWith(".bytes")) {
      path += ".bytes";
    }
    var sw = Stopwatch.StartNew();
    bool cancelled = false;
    try {
      foreach (float p in f.Bake(path)) {
        string msg = string.Format("Frame {0}/{1}  ({2:F0} s elapsed)", Mathf.RoundToInt(p * f.frames), f.frames,
                                   sw.Elapsed.TotalSeconds);
        if (EditorUtility.DisplayCancelableProgressBar("Metrix bake", msg, p)) {
          cancelled = true;
          break;  // disposing the iterator deletes the partial file
        }
      }
    } catch (Exception e) {
      cancelled = true;
      UnityEngine.Debug.LogException(e);
    } finally {
      EditorUtility.ClearProgressBar();
    }
    if (cancelled) {
      return;
    }
    AssetDatabase.ImportAsset(path);
    var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(path);
    Undo.RecordObject(f, "Metrix bake");
    f.bakedOutput = asset;
    EditorUtility.SetDirty(f);
    var playback = f.GetComponent<MetrixFluidPlayback>();
    if (playback != null) {
      Undo.RecordObject(playback, "Metrix bake");
      playback.bake = asset;
      EditorUtility.SetDirty(playback);
    }
    UnityEngine.Debug.Log(string.Format("Metrix bake: {0} frames in {1:F1} s -> {2}", f.frames, sw.Elapsed.TotalSeconds, path));
  }
}
}
