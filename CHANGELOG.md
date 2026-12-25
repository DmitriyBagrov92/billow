# Changelog

## 0.3.1

Smoke out of the picture costs the picture nothing.

- **Smoke behind the camera is not marched**, and asks for no depth prepass (`SmokeVolume.InView`): it goes on being
  simulated, and is drawn from the first frame it is seen in. What is drawn is the same to the pixel.
- `BillowClouds` makes no garbage: it allocated three arrays a frame.
- 53 tests (one new).

## 0.3.0

- **Clouds** (`BillowClouds`, `BillowCloudsFeature`): a layer of cloud a few kilometres up round a curved Earth, marched
  like the smoke — at a fraction of the resolution before the picture is begun, laid over the sky after it.
  - Where there is cloud and what kind comes from a weather map that the wind carries and that drifts in time, so
    clouds form and dissolve as they pass; `Cover` (0 clear … 1 closed) and `Storm` (towering, dark) set it.
  - The shape is cut from two tiling noises made on the GPU once (Perlin-Worley billows, Worley wisps at the edges).
  - Lit by the scene's sun (a short march toward it, with light scattered many times inside: white tops, grey
    bases) and sky (the ambient probe), lit from inside by `Flash` (lightning).
  - Their shadow on the ground is the sun's cookie: a map seen from the sun, centred on the camera. A body high in
    the sky (`Occluder`: a station, a moon) shades the ground with them.
  - `CompositeDistance`: the clouds also cover things in the sky nearer than the clouds but further than this.

## 0.2.2

- **Its own test pyramid, run on every push** (`.github/workflows/test.yml`, a self-hosted Mac, `.github/run-tests.sh`;
  never on pull requests). 44 tests, no change to the package's code.

## 0.2.1

The gas shader compiles without warnings on Metal. Unity printed about thirty of them each time it compiled
`BillowGas.compute` for Metal (in the Editor, every Play session): "use of potentially uninitialized variable" for the
lookups (`SolidAt`, `SkyAt`, `VelAt`, `CurlMag`, `PressureAt`, `WindAt`, `Matter`) and "integer divides may be much
slower".

- The lookups read a clamped cell and then choose, one way out of each, instead of returning early before the read
  (the compiler could not see that every path set the result). What they return is unchanged.
- Integer divisions of texel coordinates are unsigned (`id / _Up`) or shifts (`_Flow / 4`, `_Flow / 2`, `_RegionMin / 2`).
- Speed: the same (a smoke bench of blasts, GPU median 25.4–25.7 ms against 25.7–25.8 ms before).

## 0.2.0

Smoke as a gas: a grid simulation round the viewer (flow in 25 cm cells, smoke in 12.5 cm cells), solids from the
host game, wind, bodies and blasts, light from the sun, the sky and lamps through the smoke, a low-resolution march
composited by depth. Nothing is computed while there is no smoke.

The lit flipbook sprites of 0.1.0 are gone: sprites, however well lit, do not move like smoke.
