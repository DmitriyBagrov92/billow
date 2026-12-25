# Billow — smoke as a gas

Real-time smoke for Unity (URP). Not sprites: a gas, simulated on a grid round the viewer and drawn by marching rays
through it.

- It **rolls along the ground, fills pits and stops at walls** — your world tells it what is solid.
- **Hot smoke climbs, cold smoke creeps.** It cools in a second or two, so a blast's smoke rises a few metres and hangs.
- It thins because **the wind carries it off and moving air mixes it away** — not on a timer. In still air it stays.
- **Bodies and blasts push the air**: walk through smoke and it parts and trails behind you.
- It is **lit from inside**: the sun, the sky and up to eight lamps light it through the smoke itself, so a cloud has
  a bright side and a dark heart, and a lamp in smoke is a glowing ball. Ground blocks the light.
- **No smoke, no cost**: nothing is computed or drawn until something smokes, and only the air round the smoke is.

MIT licence. Unity 6 (6000.0+), URP 17, compute shaders (tested on Metal).

| | |
|---|---|
| ![Cold smoke lying in a pit](Documentation~/images/pit.png) | Cold smoke let off on the floor of a pit: it spreads over the floor, stops at the walls and stays below the rim. The sun lights one side of each billow and the smoke shades itself. |
| ![Hot smoke rising, bent by the wind](Documentation~/images/plume.png) | Hot smoke from a source on the ground: it climbs on its own heat and a light wind leans it over and carries it off. |
| ![Smoke at night in the beams of two lamps](Documentation~/images/night.png) | Night, two spot lamps low over the ground shining into smoke thrown from two points: the lamps light it through the smoke itself — bright where the beams enter, dark behind. |

(The package itself in a bare test scene — a slab of ground, a sun or two lamps. Nothing is drawn in afterwards.)

## Install

Package Manager → *Add package from git URL*:

```
https://github.com/DmitriyBagrov92/billow.git
```

Then add **Billow Volume Feature** to your URP renderer (Renderer asset → Add Renderer Feature). Without it the smoke
still draws, but at full resolution, which costs several times more.

## Use

```csharp
using Billow;

// something that goes on smoking: call it every frame it does
Smoke.Emit(position, radius: 0.5f, velocity: Vector3.up * 1.5f, densityPerSecond: 6f, heat: 1.2f, colour: new Color(0.3f, 0.3f, 0.3f));

// one puff (it swells to its size in half a second)
Smoke.Puff(position, radius: 0.8f, density: 1.5f, heat: 0f, colour: dustColour);

// a blast: the air within 3 m is thrown outwards at up to 6 m/s
Smoke.Blast(position, radius: 3f, speed: 6f);

// a moving body: the air next to it moves with it
Smoke.Push(body.position, radius: 0.6f, velocity: body.velocity);

// the wind (m/s)
BillowWind.Set(new Vector3(1.2f, 0f, 0.4f));
```

`heat` 0 is cold (it hugs the ground), 1–2 is hot (it climbs). `colour` is the smoke's own colour — the light makes
its darks and lights; warm colours come out as earth-brown dust, neutral ones as grey smoke.

The volume (`SmokeVolume`) makes itself on first use and follows the main camera. To tune it, put a `SmokeVolume`
component in the scene yourself (the size of the window — `Blocks`, `Cell`, `Upres` — is read once, when it starts).

Call these as often as you like: what one source adds over the frames of a simulation step (24 a second) is taken
as one source, so the smoke is the same at any frame rate. A step takes up to 64 sources.

### Tell it what is solid

```csharp
sealed class MyGround : ISmokeSolids
{
    public int Version { get; private set; }   // change it when the ground changes
    public void Fill(NativeArray<byte> cells, Vector3 origin, Vector3Int size, float cell)
    {
        // cells[x + y * size.x + z * size.x * size.y]:
        // 255 solid, 128 air with ground somewhere above it (no sky, no wind, no sun), 0 air under the open sky
    }
}

SmokeVolume.Solids = new MyGround();
```

It is asked again whenever `Version` changes or the window moves (at most four times a second), for a box of
`size` cells of `cell` metres — a Burst job fills the default 96 × 48 × 96 in a fraction of a millisecond.

## Clouds

A layer of cloud a few kilometres up, drawn by marching rays through it — the same way as the smoke.

| | |
|---|---|
| ![Fair-weather cumulus at mid-morning](Documentation~/images/clouds-day.png) | Fair-weather cumulus at mid-morning (`Cover` 0.32): white where the sun reaches them, grey underneath, thinning into wisps at their edges; far ones sink into the haze over the curved horizon. |
| ![Clouds at sunset](Documentation~/images/clouds-sunset.png) | The same sky at sunset: the low sun lights them orange from below and behind. |

(In the game it was written for — the sky and the city are the game's.)

```csharp
var clouds = gameObject.AddComponent<BillowClouds>();
clouds.Cover = 0.35f;              // 0 clear … 1 a closed sky
clouds.Storm = 0f;                 // 1: towering, dark storm cloud
clouds.Wind = new Vector2(8f, 3f); // m/s at the clouds' height
clouds.Ground = 0f;                // the world height the layer is measured from
clouds.Flash(position, 1f);        // lightning inside a cloud
```

Add **Billow Clouds Feature** to the URP renderer. The clouds are lit by `RenderSettings.sun` and the scene's ambient
probe — move the sun, and they follow. Their shadow goes onto the ground through the sun's cookie (`SunCookie`, on by
default; your shaders need the `_LIGHT_COOKIES` keyword, URP's own Lit has it). `Occluder` puts a body high in the sky
(a station, a moon) into that shadow too; `CompositeDistance` lets the clouds cover things in the sky that are nearer
than the clouds themselves.

- **Where and what kind**: a weather map 90 km across, carried by the wind and drifting in time (`Evolve`), so
  clouds form and dissolve as they go; `Cover` thins or closes it, `Storm` makes them tall and dark.
- **Shape**: two tiling noises made on the GPU once — Perlin-Worley billows and finer Worley wisps that erode the
  edges — over a profile for each kind of cloud.
- **Light**: four steps toward the sun from every step through cloud, with light scattered many times inside
  (bright tops, grey bases, never black), forward glow round the sun, the sky's light from above.
- **Cost**: marched at a third of the resolution before the frame is begun, in long strides through clear air;
  laid over the sky only, by a triangle at the far plane (or at `CompositeDistance`).

## How it works

**The gas** (`Runtime/Resources/BillowGas.compute`). A box of air round the viewer, 24 × 12 × 24 m by default. The
flow — velocity and pressure — lives on a grid of 25 cm cells; the smoke itself is carried by that flow on a grid
twice as fine, so its billows are the simulation's own and nothing is drawn in afterwards. One step, 24 times a
second:

1. carry the smoke along the flow (semi-Lagrangian, with a MacCormack correction that keeps edges; corrected for
   the flow's divergence, so smoke is neither lost nor invented), mix it with the cleaner air round it, add the
   sources;
2. carry the flow along itself, brake it against the wind, add sources, bodies and blasts;
3. add buoyancy (hot smoke up, thick cold smoke down) and put back the swirl the grid smears out;
4. make the flow incompressible (Jacobi pressure solve) — this is what makes smoke roll, spread over the ground and
   go round things;
5. every other step, work out the light reaching each cell: the sun through the smoke towards it, the sky through
   the smoke above, each lamp through the smoke between — none of it through ground.

Only blocks of the window that hold smoke (or are within a metre of it) are computed; where the smoke is, is read
back from the GPU a few times a second.

**The picture** (`Runtime/Resources/BillowVolume.shader`, `BillowVolumeFeature`). Before the frame's main pass the
smoke is marched at a third of the resolution into a small texture: rays step through empty air in half-metre
strides and through smoke in fine ones, picking up the light worked out on the grid. The volume's box, drawn among
the transparent objects, lays that over the picture — each pixel taking the low-resolution texels at its own depth,
so there is no halo round what stands in the smoke. No extra pass is made over the finished frame (on tile-based
GPUs that would cost a store and reload of the whole frame).

## What it costs

Measured in the game it was written for (an Apple-silicon laptop at 3024 × 1964, a frame of about 10.7 ms without
smoke), by switching the smoke's drawing and its simulation off in turn within one run:

| Scene | Drawing | Simulation |
|---|---|---|
| No smoke | 0 | 0 |
| Smoke behind the camera (since 0.3.1) | 0 | < 0.1 ms |
| The camera inside a dust cloud | 0.4 ms | < 0.1 ms |
| A burning oil field | 0.6 ms | < 0.1 ms |
| A flamethrower's smoke filling the view | 1.2–1.5 ms | < 0.1 ms |
| A chain of six large blasts, smoke through the whole window | 1.4 ms | 0.7 ms |

Memory: about 110 MB of GPU textures at the default window, allocated on first smoke.

## Limits

- One window round one viewer: smoke further than half the window from the camera is not simulated, and smoke the
  viewer walks away from is dropped when it leaves the window.
- Wisps thinner than a smoke cell (12.5 cm) are not resolved — keep particles for a fuse's thread of smoke.
- The sun is blocked by ground overhead, not by the shadow map: smoke in the shadow of a building is still sunlit.
- Forward and Forward+ URP, render graph only (not the compatibility mode).
- A camera whose renderer lacks the feature, in a project where another camera has it (a real-time reflection probe,
  say), should not draw the smoke's box: it would lay over a picture marched for the other camera.

## Working on it

Clone the repository into a Unity project's `Packages` folder (`Packages/dev.billow.smoke`): it is then an embedded
package, editable, and its tests show in the Test Runner. (As a git dependency a package is read-only and its tests
are not run unless the project's manifest lists it under `testables`.)

## Tests

`Tests/Editor/SmokeVolumeTests.cs` runs the gas on the GPU with no scene round it and measures it: hot smoke climbs
and cold stays down; smoke is neither lost nor invented; the wind carries and clears it; ground stops it, a pit holds
it, and another ground takes over when the first is replaced; a blast and a body push it; a puff swells, thin smoke
fades without a jump; the same sources make the same smoke at 24 or 240 frames a second; the smoke stays where it is
in the world when the window follows the viewer; and with no smoke — or only smoke too far off to be in the window —
not a step is computed.
