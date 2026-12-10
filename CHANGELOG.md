# Changelog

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
