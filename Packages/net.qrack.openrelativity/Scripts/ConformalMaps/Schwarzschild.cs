using System;
using UnityEngine;

namespace OpenRelativity.ConformalMaps {
public class Schwarzschild : ConformalMap {
  public bool isExterior { get; set; }

  // Monopole (scalar) evaporation channel. Default: the black-body law
  // (Hawking-order, ~1/M^2) with monopoleChannels massless scalar modes, which
  // respects the Second Law. use2019PowerLaw restores the original 2019
  // rule (dR/dt ~ 1/R).
  public bool doMonopoleEvaporate = true;
  public float monopoleChannels = 1.0f;
  public bool use2019PowerLaw = true;
  public bool doHawkingEvaporate = true;
  public float schwarzschildRadius = 0.5f;

  protected System.Random rng = new System.Random();

  virtual public void SetEffectiveRadius(Vector3 piw) {
    // Intentionally left blank as a virtual interface.
  }

  virtual public void ResetSchwarschildRadius() {
    // Intentionally left blank as a virtual interface.
  }

  protected float fold {
    get {
      // Can we actually back-track to perfect 0 folds on the basis of exterior
      // time? We don't know exactly how long the evaporation will take, in the
      // quantum limit. If the black hole is "hairless," shouldn't this only
      // depend on radius, rather than time?
      return (float)(Math.Log(schwarzschildRadius / state.planckLength) /
                     Math.Log(2));
    }
  }

  virtual protected void Start() {
    float dist = state.playerTransform.position.magnitude;
    isExterior = (dist > schwarzschildRadius);
    if (!isExterior) {
      // From the exterior Schwarzschild perspective, the player's coordinate
      // radius from origin (less than the coordinate distance from origin to
      // event horizon) corresponds with the interior time.
      state.playerTransform.position =
          state.SpeedOfLight * state.TotalTimeWorld *
          state.playerTransform.position.normalized;

      // Theoretically, "first-person" local time extends infinitely back into
      // the past and forward into the future, but the limit points for 0 Hubble
      // sphere radius at either extreme might have a finite total time between
      // the limit points.
      state.TotalTimeWorld = dist / state.SpeedOfLight;
      state.TotalTimePlayer = state.TotalTimeWorld;
    }
  }

  override public Comovement ComoveOptical(float properTDiff, Vector3 piw,
                                           Quaternion riw) {
    // Assume that the spatial component is in world coordinates, and the time
    // is a local time differential
    double tau = properTDiff;
    double rsCubeRoot = Math.Pow(schwarzschildRadius, 1 / 3.0);
    double r;
    double rho;
    if (isExterior) {
      r = piw.magnitude;
      rho = (2 * r * Math.Sqrt(r / rsCubeRoot)) / (3 * rsCubeRoot);
    } else {
      tau *= -1;
      // Interior convention (Start(), EnforceHorizon()): the timelike
      // Schwarzschild coordinate r is the clock, r = c * TotalTimeWorld,
      // running 0 -> r_s. The Lemaitre coordinate must then be the SAME
      // function of r as in the exterior branch, rho = (2/3) r^(3/2) /
      // r_s^(1/2), so that nR below returns r at tau = 0. (Previously rho = c*T
      // and r = (rho / (2 r_s^(1/3)))^(2/3), which is neither the inverse of
      // the exterior formula nor dimensionally consistent unless r_s = 1.)
      r = state.SpeedOfLight * state.TotalTimeWorld;
      rho = (2 * r * Math.Sqrt(r / rsCubeRoot)) / (3 * rsCubeRoot);
    }

    // Partial differential, finite difference approach:
    // double diffR = Mathf.Pow(2 * radius / (rho - tau), 1 / 3.0f);
    // r -= diffR;
    // Unless we have a really small and/or adaptive finite difference time
    // step, the above approximation fails close to the event horizon.

    // We can try the integral form, instead, with a major caveat...
    double nR = Math.Pow(
        schwarzschildRadius * Math.Pow(3.0 / 2 * (rho - tau), 2), 1 / 3.0);
    double diffR = nR - r;
    // The equation we derive this closed-form integral from has many roots.
    // Some of these roots are not admissible without the existence of complex
    // numbers. Some are valid (real) when rho > tau, and some are valid when
    // rho < tau. (The above is real only when rho > tau, so rho better be
    // greater than tau, in our inputs, at least.) This neglects the change in
    // "radius," the Schwarzschild radius, but we approximate that with a finite
    // difference loop, in the FixedUpdate() method.

    // Remember that differential geometry gives us coordinate systems that are
    // valid only over LOCAL regions, i.e. specifically NOT GLOBAL coordinate
    // systems. The coordinates are not "intrinsically" significant. "Intrinsic"
    // properties, i.e. intrinsic curvature, an intrinsic property of the
    // METRIC, is independent of coordinate systems.

    // All that said, the above should serve our purposes in the local region of
    // interest.

    // The integral isn't as "nice" for time, and we approximate to lowest
    // order:
    double diffT = Math.Log((schwarzschildRadius - r) / diffR);

    if (!isExterior) {
      double temp = diffT;
      diffT = diffR / state.SpeedOfLight;
      diffR = temp * state.SpeedOfLight;
    }

    Vector4 piw4 = piw + piw.normalized * (float)diffR;
    piw4.w = (float)diffT;

    return new Comovement { piw = piw4, riw = riw };
  }

  override public Vector3 GetRindlerAcceleration(Vector3 piw) {
    if (isExterior) {
      // Free-fall acceleration points INWARD (toward the hole), like
      // Physics.gravity, per ConformalMap's convention; consumers negate it to
      // get the resting (normal-force) proper acceleration. (It previously
      // pointed outward, the opposite convention to RindlerGravity, Kerr's
      // centrifugal frame-dragging term, and every consumer.)
      return -schwarzschildRadius * SRelativityUtil.cSqrd /
             (2 * piw.sqrMagnitude) * piw.normalized;
    }

    return Vector3.zero;
  }

  // The linear Rindler metric (ConformalMap.GetMetric) is exact only for a
  // uniform field: evaluated at absolute positions in a 1/r field, a(r) . r
  // has the wrong shape (it grows toward the hole). This uses the same
  // construction, time component (1 + Phi/c^2)^2, with the true Newtonian
  // potential Phi = -r_s c^2 / (2 r): the weak-field lapse. (The exact
  // 1 - r_s/r vanishes at the horizon, which would make the shader's inverse
  // of this matrix singular.) SetEffectiveRadius() lets Kerr and
  // Reissner-Nordstroem supply their effective radius.
  public override Matrix4x4 GetMetric(Vector3 piw) {
    float r = piw.magnitude;
    if (!isExterior || (r <= SRelativityUtil.FLT_EPSILON)) {
      return base.GetMetric(piw);
    }

    SetEffectiveRadius(piw);
    float linFac = 1 - schwarzschildRadius / (2 * r);
    ResetSchwarschildRadius();

    // Points deeper than r_s / 2 (only reachable by objects, while the player is
    // outside) keep a small positive lapse, so the matrix stays invertible.
    linFac = Mathf.Max(linFac, Mathf.Sqrt(SRelativityUtil.FLT_EPSILON));

    return new Matrix4x4(new Vector4(-1, 0, 0, 0), new Vector4(0, -1, 0, 0),
                         new Vector4(0, 0, -1, 0),
                         new Vector4(0, 0, 0, linFac * linFac));
  }

  public override Vector3 GetFreeFallVelocity(Vector3 piw) {
    if (!isExterior) {
      return Vector3.zero;
    }

    float r = piw.magnitude;

    return -state.SpeedOfLight * Mathf.Sqrt(schwarzschildRadius / r) *
           (piw / r);
  }

  public void EnforceHorizon() {
    // Interior time runs over the same span as the radius (divided by c), per
    // Start(); compare like with like. (Previously compared a time against a
    // length, which froze at the wrong moment whenever c != 1.)
    float horizonTime = schwarzschildRadius / state.SpeedOfLight;
    if (!isExterior && (state.TotalTimeWorld >= horizonTime)) {
      state.TotalTimeWorld = horizonTime;
      state.isMovementFrozen = true;
    }
  }

  virtual protected float deltaRadius {
    get {
      // This is speculative, but it can simply be turned off, in the editor.
      // This attempts to simulate black hole evaporation at a rate inversely
      // proportional to Schwarzschild radius. It's not properly Hawking
      // radition, but this could be easily modified to approximate that
      // instead.
      double r = SRelativityUtil.EffectiveRaditiativeRadius(
          schwarzschildRadius, state.gravityBackgroundPlanckTemperature);

      double diffR = 0;
      if (doMonopoleEvaporate) {
        if (r > state.planckLength) {
          diffR = use2019PowerLaw
                      ? SRelativityUtil.MonopoleHorizonRadiusDecay(
                            state.DeltaTimeWorld, r, monopoleChannels)
                      : SRelativityUtil.SchwarzschildRadiusDecay(
                            state.DeltaTimeWorld, r);
        } else {
          diffR = -state.DeltaTimeWorld * state.planckLength /
                  (2 * state.planckTime);
        }
      }

      if (doHawkingEvaporate) {
        diffR += SRelativityUtil.HawkingSchwarzschildRadiusDecay(
            state.DeltaTimeWorld, r);
      }

      if (!isExterior) {
        diffR = -diffR;
      }

      if ((schwarzschildRadius + diffR) < 0) {
        diffR = -schwarzschildRadius;
      }

      return (float)diffR;
    }
  }

  virtual protected void Update() {
    EnforceHorizon();

    if (schwarzschildRadius <= 0) {
      schwarzschildRadius = 0;
      return;
    }

    if (state.isMovementFrozen ||
        (!doMonopoleEvaporate && !doHawkingEvaporate)) {
      return;
    }

    float deltaT = state.FixedDeltaTimeWorld;
    float powf = Mathf.Pow(2, fold);
    float deltaF =
        (float)((isExterior ? -deltaT : deltaT) / (state.planckTime * powf));
    float deltaR = powf * deltaF * (float)rng.NextDouble() / 2;
    float thermoDeltaR = deltaRadius;

    schwarzschildRadius +=
        (isExterior != (deltaR > thermoDeltaR)) ? thermoDeltaR : deltaR;

    if (schwarzschildRadius < 0) {
      schwarzschildRadius = 0;
    }
  }
}
}
