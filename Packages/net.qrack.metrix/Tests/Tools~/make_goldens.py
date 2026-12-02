#!/usr/bin/env python3
# make_goldens.py -- golden reference files for the C# Metrix core, from
# metrix.py's dense walk at complex128 (pyqrack-examples, misc/fluids).
#
# Format (little-endian): int32 magic 0x4D545258 ('MTRX'), int32 dims,
# int32 shape[3] (unused = 1), int32 D, int32 steps, int32 nInit,
# float32 init[nInit] (re, im interleaved; full grid, x-major), int32 nFinal,
# float32 final[nFinal]. Case parameters live in the C# test code, which
# must match the ones here.

import math
import os
import struct
import sys

import numpy as np

import metrix as mx
import viscous_walk as vw

OUT = sys.argv[1] if len(sys.argv) > 1 else "golden"
os.makedirs(OUT, exist_ok=True)


def write(name, dims, shape, D, steps, init, final):
    sh = list(shape) + [1] * (3 - len(shape))
    with open(os.path.join(OUT, name + ".bytes"), "wb") as f:
        f.write(struct.pack("<7i", 0x4D545258, dims, *sh, D, steps))
        for arr in (init, final):
            a = np.asarray(arr, np.complex128).reshape(-1)
            fl = np.empty(2 * a.size, np.float32)
            fl[0::2] = a.real
            fl[1::2] = a.imag
            f.write(struct.pack("<i", fl.size))
            f.write(fl.tobytes())
    print(f"{name}: dims={dims} shape={shape} steps={steps}")


C128 = np.complex128

# A/B: site-dependent mass and potential, point source (as check_sparse)
for name, shape, steps in (("fields2d", (64, 64), 30), ("fields3d", (24, 24, 24), 11)):
    lat = mx.Lattice(shape, dtype=C128)
    X = lat.x
    lat.m[:] = 0.3 + 0.1 * np.sin(X[0] / 4.0)
    lat.k[:] = 0.2
    lat.V[:] = 0.05 * np.cos(sum(X) / 6.0)
    rng = np.random.default_rng(5)
    psi = np.zeros(shape + (lat.D,), C128)
    c = tuple(L // 2 for L in shape)
    psi[c] = rng.normal(size=lat.D) + 1j * rng.normal(size=lat.D)
    psi /= np.linalg.norm(psi)
    a = psi.copy()
    for _ in range(steps):
        a = mx.step1(lat, a)
    write(name, len(shape), shape, lat.D, steps, psi, a)

# C: pressure, bump on uniform k = 0 background (compress.py)
L, m, g = 3000, 0.3, 0.01
lat = mx.Lattice((L,), dtype=C128)
lat.m[:] = m
x = lat.x[0].astype(float)
amp = np.sqrt(1 + 0.05 * np.exp(-((x - L // 2) ** 2) / (2 * 40.0 ** 2)))
psi = (np.stack([amp, amp], -1) / math.sqrt(2)).astype(C128)
psi /= np.linalg.norm(psi)
a = psi.copy()
for _ in range(400):
    a = mx.step1(lat, a)
    a *= np.exp(-1j * g * L * (np.abs(a) ** 2).sum(-1))[:, None]
write("pressure1d", 1, (L,), 2, 400, psi, a)

# D: viscosity, breathing packet in a harmonic trap (viscous_walk.py)
L, kappa, alpha, ktrap = 800, 0.1, 0.05, 1e-5
lat = mx.Lattice((L,), dtype=C128)
lat.m[:] = m
x = lat.x[0].astype(float)
lat.V[:] = 0.5 * ktrap * (x - L // 2) ** 2
ks, w, up, dn = vw.branch_vectors(L, m)
env = np.exp(-(ks ** 2) * 100.0) * np.exp(-1j * ks * (L // 2))
psi = np.fft.ifft(env[:, None] * up, axis=0)
psi /= np.linalg.norm(psi)
a = psi.copy()
rbar = (np.abs(a) ** 2).sum(-1)
for _ in range(3000):
    a = mx.step1(lat, a)
    r = (np.abs(a) ** 2).sum(-1)
    new = (1 - alpha) * rbar + alpha * r
    a *= np.exp(-1j * kappa * L * (new - rbar))[:, None]
    rbar = new
write("viscosity1d", 1, (L,), 2, 3000, psi, a)

# E: tunneling surgery, step barrier forbidden at the packet energy (no_tunnel.py)
L, width = 600, 6
c = L // 2
lat = mx.Lattice((L,), dtype=C128)
bar = (lat.x[0] >= c) & (lat.x[0] < c + width)
lat.m[:] = np.where(bar, math.pi / 2, m)
ks, w, up, dn = vw.branch_vectors(L, m)
env = np.exp(-((ks - 0.6) ** 2) * 625.0) * np.exp(-1j * ks * (L // 4))
psi = np.fft.ifft(env[:, None] * up, axis=0)
psi /= np.linalg.norm(psi)
a = psi.copy()
for _ in range(300):
    a = mx.step1(lat, a)
write("surgery1d", 1, (L,), 2, 300, psi, a)
