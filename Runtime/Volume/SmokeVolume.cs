using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace Billow
{
    /// <summary>What is solid, for the smoke: the game fills the flow grid's cells from its own world.</summary>
    public interface ISmokeSolids
    {
        /// <summary>Changes whenever the ground has changed (the volume then asks again).</summary>
        int Version { get; }

        /// <summary>
        /// Fills <paramref name="cells"/> (x + y·size.x + z·size.x·size.y) for the box at <paramref name="origin"/>:
        /// 255 solid, 128 air with ground somewhere above it, 0 air under the open sky.
        /// </summary>
        void Fill(Unity.Collections.NativeArray<byte> cells, Vector3 origin, Vector3Int size, float cell);
    }

    /// <summary>
    /// Smoke as a gas: a box of air round the viewer in which smoke is carried by a simulated flow (BillowGas.compute)
    /// and drawn by marching rays through it (BillowVolume.shader). It rolls along the ground, fills pits, rises when
    /// hot, is blown and thinned by the wind, and is pushed by bodies and blasts. Nothing is computed or drawn while
    /// there is no smoke. Feed it through <see cref="Smoke"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class SmokeVolume : MonoBehaviour
    {
        public const int Block = 8; // flow cells in a block: the region is whole blocks

        [Header("The window (blocks of 8 flow cells)")]
        public Vector3Int Blocks = new Vector3Int(12, 6, 12);
        [Tooltip("Size of a flow cell, metres.")] public float Cell = 0.25f;
        [Tooltip("The smoke's own grid is this many times finer than the flow's.")] public int Upres = 2;
        [Tooltip("How far above the viewer the window's middle is, metres.")] public float Lift = 2f;

        [Header("The gas")]
        public int PressureIterations = 12;
        public float Buoyancy = 2.2f, Weight = 0.12f, Vorticity = 7f;
        public float HeatHalfLife = 1.2f, VelocityKeep = 0.985f; // smoke cools in a second or two: it climbs a few metres, then hangs
        public float Mix = 0.6f, Gust = 0.6f, WindPull = 0.6f;
        [Tooltip("How much even still air stirs, m/s: thin smoke fades out in a closed room too.")] public float StillMix = 0.5f;
        public float NoiseSpeed = 0.15f, NoiseScale = 2.2f, EmitTurbulence = 0.7f;
        [Tooltip("Smoke thinner than this is gone: far below what can be seen, so nothing pops out.")] public float Cutoff = 0.0006f;
        [Tooltip("Smoke thinner than this goes on thinning by itself (it has mixed away): it fades out smoothly.")] public float Haze = 0.05f;
        [Tooltip("How much of the thinnest haze is left after a second.")] public float HazeLeftAfterASecond = 0.15f;
        [Tooltip("A puff swells to its size over this long instead of appearing whole.")] public float PuffSeconds = 0.45f;

        [Header("The look")]
        public float Extinction = 40f;
        public float Phase = 0.55f, Exposure = 1f;
        public Color Neutral = new Color(0.95f, 0.95f, 0.95f), Warm = new Color(1.2f, 0.98f, 0.72f);
        [Tooltip("How strongly lamps light the smoke.")] public float LampGain = 0.35f;
        public float SunGain = 1f, AmbientGain = 1f;
        public int MaxSteps = 96;

        private const float StepSeconds = 1f / 24f;
        private const int MaxSources = 64, MaxLamps = 8;

        [StructLayout(LayoutKind.Sequential)]
        private struct Source
        {
            public Vector3 Pos;
            public float Radius;
            public Vector3 Vel;
            public float Density;
            public float Heat;
            public float Push;
            public float Radial;
            public float Brightness;
            public float Warmth;
            public Vector3 Pad;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Lamp
        {
            public Vector3 Pos;
            public float Range;
            public Vector3 Colour;
            public float Cone;
            public Vector3 Dir;
            public float Pad;
        }

        public static SmokeVolume Instance { get; private set; }
        /// <summary>Dev switches, to measure what each half costs: stop stepping the gas, stop drawing it.</summary>
        public static bool Simulate = true, Draw = true;
        /// <summary>The game's ground (set by the game; none = nothing is solid).</summary>
        public static ISmokeSolids Solids
        {
            get => _solids;
            set
            {
                if (ReferenceEquals(_solids, value)) return;
                _solids = value;
                _solidsChanges++; // another ground (or none): what the volume holds is of the old one, whatever its Version says
            }
        }

        private static ISmokeSolids _solids;
        private static int _solidsChanges;

        /// <summary>Whether there is smoke being simulated.</summary>
        public bool Awake_ => _awake;
        /// <summary>Steps simulated since the start (dev tools, tests).</summary>
        public int Steps { get; private set; }
        /// <summary>The region being simulated, in blocks: [min, max).</summary>
        public (Vector3Int min, Vector3Int max) Region => (_regionMin, _regionMax);
        public Vector3 Origin => _origin;
        public Vector3 Extent => new Vector3(Blocks.x, Blocks.y, Blocks.z) * (Block * Cell);
        /// <summary>The thickest smoke found by the last look at the grid.</summary>
        public float Thickest { get; private set; }
        /// <summary>The material that draws the volume (its three passes: Box, March, Composite).</summary>
        public Material Material => _material;
        /// <summary>Whether there is smoke to draw this frame.</summary>
        public bool HasSmoke => Draw && _awake && !NoRegion;

        /// <summary>No block of the window is being simulated.</summary>
        private bool NoRegion => _regionMax.x <= _regionMin.x || _regionMax.y <= _regionMin.y || _regionMax.z <= _regionMin.z;

        private bool _compositing;
        private Vector3 _presentLo, _presentHi;

        /// <summary>
        /// Called by <see cref="BillowVolumeFeature"/> every frame it is in a camera's renderer, smoke or no smoke: the
        /// smoke is marched by it at low resolution, and the volume's box only lays the result over the picture.
        /// (Decided once a frame, for every camera: a material's keyword switched camera by camera does not reach the
        /// draw calls in a built player.)
        /// </summary>
        public static void DrawnByFeature() => _featureFrame = Time.frameCount;

        private static int _featureFrame = -10;

        /// <summary>
        /// The part of a camera's screen the smoke's box covers (0..1 from the bottom left), a little enlarged.
        /// <paramref name="whole"/> when it is all of it (the camera is in or near the box).
        /// </summary>
        public Rect ScreenRect(Camera camera, out bool whole)
        {
            whole = true;
            Vector3 lo = _presentLo, hi = _presentHi;
            var view = camera.worldToCameraMatrix;
            var projection = camera.projectionMatrix;
            float x0 = 1f, y0 = 1f, x1 = 0f, y1 = 0f;
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? lo.x : hi.x, (i & 2) == 0 ? lo.y : hi.y, (i & 4) == 0 ? lo.z : hi.z);
                var inView = view.MultiplyPoint3x4(corner);
                if (inView.z > -camera.nearClipPlane * 2f) return new Rect(0f, 0f, 1f, 1f); // a corner beside or behind the eye: no simple rectangle
                var clip = projection * new Vector4(inView.x, inView.y, inView.z, 1f);
                float sx = clip.x / clip.w * 0.5f + 0.5f, sy = clip.y / clip.w * 0.5f + 0.5f;
                x0 = Mathf.Min(x0, sx);
                y0 = Mathf.Min(y0, sy);
                x1 = Mathf.Max(x1, sx);
                y1 = Mathf.Max(y1, sy);
            }

            const float margin = 0.01f;
            x0 = Mathf.Clamp01(x0 - margin);
            y0 = Mathf.Clamp01(y0 - margin);
            x1 = Mathf.Clamp01(x1 + margin);
            y1 = Mathf.Clamp01(y1 + margin);
            if (x1 <= x0 || y1 <= y0) return new Rect(0f, 0f, 0f, 0f);
            whole = x0 <= 0f && y0 <= 0f && x1 >= 1f && y1 >= 1f;
            return new Rect(x0, y0, x1 - x0, y1 - y0);
        }

        /// <summary>Whether any of the smoke's box is in front of a camera: smoke behind it is simulated, not marched.</summary>
        public bool InView(Camera camera)
        {
            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            var box = new Bounds();
            box.SetMinMax(_presentLo, _presentHi);
            return GeometryUtility.TestPlanesAABB(_planes, box);
        }

        private readonly Plane[] _planes = new Plane[6];
        private ComputeShader _gas;
        private Material _material;
        private MeshRenderer _box;
        private Vector3Int _flow, _smoke;
        private RenderTexture _smokeA, _smokeB, _smokeHat, _velA, _velB, _curl, _pressureA, _pressureB, _div, _light, _occupancy, _occupancyRaw;
        private RenderTexture _lightSpare, _occupancySpare; // to shift those into, when the window moves
        private Texture3D _solid;
        private Unity.Collections.NativeArray<byte> _solidCells;
        private int _solidVersion = int.MinValue;
        private bool _solidDirty = true, _solidAtOnce;
        private int _solidsSeen = -1;
        private float _solidAt;
        private ComputeBuffer _sourceBuffer, _lampBuffer;
        private readonly List<Source> _pending = new List<Source>(MaxSources);
        private readonly Source[] _sourceData = new Source[MaxSources];
        private readonly Lamp[] _lampData = new Lamp[MaxLamps];
        private int _lampCount;
        private float _lampsAt = -10f;
        private Light _sun;
        private Vector3 _origin;
        private Vector3Int _regionMin, _regionMax;
        private Vector3Int _sourceMin, _sourceMax;
        private Vector3 _drawLo, _drawHi; // the box that is drawn, world space: the metres that hold smoke
        private float _sourceTime = -10f;
        private bool _awake, _reading;
        private float _time, _carry;
        private int _sinceLook;
        private Transform _viewer;
        private float _now;

        private static readonly int SmokeId = Shader.PropertyToID("_BillowSmoke"), LightId = Shader.PropertyToID("_BillowLight");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Forget()
        {
            Instance = null;
            Solids = null;
            _solidsChanges = 0;
            _featureFrame = -10;
            Simulate = Draw = true;
        }

        /// <summary>The volume of the scene, made on first use.</summary>
        public static SmokeVolume Ensure()
        {
            if (Instance != null) return Instance;
            if (!Application.isPlaying) return null;
            var go = new GameObject("[Billow] Smoke");
            return go.AddComponent<SmokeVolume>();
        }

        private void Awake() => Initialise();

        /// <summary>Sets the volume up (Awake does it; a test in edit mode, where Awake is not called, calls it itself).</summary>
        public void Initialise()
        {
            if (_gas != null) return;
            if (Instance != null && Instance != this)
            {
                if (Application.isPlaying) Destroy(this);
                return;
            }

            Instance = this;
            _gas = Resources.Load<ComputeShader>("BillowGas");
            var shader = Resources.Load<Shader>("BillowVolume");
            if (_gas == null || shader == null || !SystemInfo.supportsComputeShaders)
            {
                Debug.LogWarning("[Billow] No compute shaders (or the package's Resources are missing): no smoke.");
                enabled = false;
                return;
            }

            _flow = Blocks * Block;
            _smoke = _flow * Upres;
            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _sourceBuffer = new ComputeBuffer(MaxSources, 64);
            _lampBuffer = new ComputeBuffer(MaxLamps, 48);

            var box = new GameObject("Smoke box") { hideFlags = HideFlags.DontSave };
            box.transform.SetParent(transform, false);
            box.AddComponent<MeshFilter>().sharedMesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            _box = box.AddComponent<MeshRenderer>();
            _box.sharedMaterial = _material;
            _box.shadowCastingMode = ShadowCastingMode.Off;
            _box.receiveShadows = false;
            _box.lightProbeUsage = LightProbeUsage.Off;
            _box.enabled = false;
            _onLook = Looked;
        }

        private void OnDestroy() => Shutdown();

        /// <summary>Lets go of everything (OnDestroy does it; a test in edit mode, where OnDestroy is not called, calls it itself).</summary>
        public void Shutdown()
        {
            if (_gas == null) return;
            _gas = null;
            _awake = false;
            _kernels = false;
            if (_box != null) Kill(_box.gameObject);
            if (Instance == this) Instance = null;
            Release();
            _sourceBuffer?.Release();
            _lampBuffer?.Release();
            if (_material != null) Kill(_material);
        }

        private static void Kill(Object o)
        {
            if (Application.isPlaying) Destroy(o);
            else DestroyImmediate(o);
        }

        private RenderTexture Grid(Vector3Int size, RenderTextureFormat format)
        {
            var rt = new RenderTexture(size.x, size.y, 0, format, RenderTextureReadWrite.Linear)
            {
                dimension = TextureDimension.Tex3D, volumeDepth = size.z, enableRandomWrite = true, filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
            };
            rt.Create();
            return rt;
        }

        private void Allocate()
        {
            if (_smokeA != null) return;
            _smokeA = Grid(_smoke, RenderTextureFormat.ARGBHalf);
            _smokeB = Grid(_smoke, RenderTextureFormat.ARGBHalf);
            _smokeHat = Grid(_smoke, RenderTextureFormat.ARGBHalf);
            _velA = Grid(_flow, RenderTextureFormat.ARGBHalf);
            _velB = Grid(_flow, RenderTextureFormat.ARGBHalf);
            _curl = Grid(_flow, RenderTextureFormat.ARGBHalf);
            _pressureA = Grid(_flow, RenderTextureFormat.RHalf);
            _pressureB = Grid(_flow, RenderTextureFormat.RHalf);
            _div = Grid(_flow, RenderTextureFormat.RHalf);
            _light = Grid(new Vector3Int(_flow.x / 2, _flow.y / 2, _flow.z / 2), RenderTextureFormat.ARGBHalf); // light is smooth: half the flow's grid
            _occupancy = Grid(Blocks * 2, RenderTextureFormat.RFloat); // a texel a metre
            _occupancyRaw = Grid(Blocks * 2, RenderTextureFormat.RFloat);
            _lightSpare = Grid(new Vector3Int(_flow.x / 2, _flow.y / 2, _flow.z / 2), RenderTextureFormat.ARGBHalf);
            _occupancySpare = Grid(Blocks * 2, RenderTextureFormat.RFloat);
            _solid = new Texture3D(_flow.x, _flow.y, _flow.z, TextureFormat.R8, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            _solidCells = new Unity.Collections.NativeArray<byte>(_flow.x * _flow.y * _flow.z, Unity.Collections.Allocator.Persistent);
            _solid.SetPixelData(_solidCells, 0);
            _solid.Apply(false);
        }

        private void Release()
        {
            foreach (var rt in new[] { _smokeA, _smokeB, _smokeHat, _velA, _velB, _curl, _pressureA, _pressureB, _div, _light, _occupancy, _occupancyRaw, _lightSpare, _occupancySpare })
            {
                if (rt == null) continue;
                rt.Release();
                Kill(rt);
            }

            _smokeA = null;
            if (_solid != null) Kill(_solid);
            if (_solidCells.IsCreated) _solidCells.Dispose();
        }

        /// <summary>What the smoke is seen from and kept round (the main camera, if none is set).</summary>
        public Transform Viewer
        {
            get => _viewer;
            set => _viewer = value;
        }

        /// <summary>All the smoke there is, measured (tests, dev tools: it waits for the GPU).</summary>
        public struct Measurement
        {
            /// <summary>Density summed over the smoke's cells, times a cell's volume: "cubic metres of smoke at density 1".</summary>
            public float Mass;
            /// <summary>Where the middle of the smoke is, world space.</summary>
            public Vector3 Centre;
            /// <summary>The box round all smoke thicker than the cutoff, world space.</summary>
            public Vector3 Min, Max;
            public float Thickest;
        }

        /// <summary>The smoke's density at a point (tests, dev tools: it waits for the GPU).</summary>
        public float DensityAt(Vector3 world)
        {
            if (!_awake || _smokeA == null) return 0f;
            var at = (world - _origin) / (Cell / Upres);
            int x = Mathf.FloorToInt(at.x), y = Mathf.FloorToInt(at.y), z = Mathf.FloorToInt(at.z);
            if (x < 0 || y < 0 || z < 0 || x >= _smoke.x || y >= _smoke.y || z >= _smoke.z) return 0f;
            var request = AsyncGPUReadback.Request(_smokeA, 0, x, 1, y, 1, z, 1, TextureFormat.RGBAHalf);
            request.WaitForCompletion();
            return request.hasError ? 0f : Mathf.HalfToFloat(request.GetData<ushort>(0)[0]);
        }

        public Measurement Measure()
        {
            var result = new Measurement();
            if (!_awake || _smokeA == null || NoRegion) return result;
            var up = Block * Upres;
            Vector3Int lo = _regionMin * up, size = (_regionMax - _regionMin) * up;
            var request = AsyncGPUReadback.Request(_smokeA, 0, lo.x, size.x, lo.y, size.y, lo.z, size.z, TextureFormat.RGBAHalf);
            request.WaitForCompletion();
            if (request.hasError) return result;
            var cell = Cell / Upres;
            double mass = 0, cx = 0, cy = 0, cz = 0;
            Vector3Int min = size, max = Vector3Int.zero;
            for (var z = 0; z < size.z; z++)
            {
                var layer = request.GetData<ushort>(z);
                for (var y = 0; y < size.y; y++)
                for (var x = 0; x < size.x; x++)
                {
                    var bits = layer[(y * size.x + x) * 4];
                    if (bits == 0) continue;
                    var d = Mathf.HalfToFloat(bits);
                    if (d <= 0f) continue;
                    mass += d;
                    cx += d * x;
                    cy += d * y;
                    cz += d * z;
                    if (d > result.Thickest) result.Thickest = d;
                    if (d <= Cutoff) continue;
                    min = Vector3Int.Min(min, new Vector3Int(x, y, z));
                    max = Vector3Int.Max(max, new Vector3Int(x + 1, y + 1, z + 1));
                }
            }

            if (mass <= 0) return result;
            var corner = _origin + (Vector3)lo * cell;
            result.Mass = (float)(mass * cell * cell * cell);
            result.Centre = corner + new Vector3((float)(cx / mass) + 0.5f, (float)(cy / mass) + 0.5f, (float)(cz / mass) + 0.5f) * cell;
            result.Min = corner + (Vector3)min * cell;
            result.Max = corner + (Vector3)max * cell;
            return result;
        }

        // ---------------------------------------------------------------- feeding it

        /// <summary>Adds a source for the next step. <paramref name="density"/> is what it adds at its centre.</summary>
        public void Add(Vector3 position, float radius, Vector3 velocity, float density, float heat, float push, float radial, Color colour)
        {
            var brightness = 0.3f * colour.r + 0.59f * colour.g + 0.11f * colour.b;
            Add(new Source
            {
                Pos = position, Radius = radius, Vel = velocity, Density = density, Heat = heat, Push = push, Radial = radial,
                Brightness = brightness, Warmth = Mathf.Clamp01((colour.r - colour.b) / Mathf.Max(brightness, 0.05f) * 1.5f),
            });
        }

        /// <summary>False when it could not be taken (the step's sources are full).</summary>
        private bool Add(Source source)
        {
            if (!enabled) return false;
            // A source smaller than the smoke's cells is drawn as large as a cell and a half, with as much smoke in all.
            var least = Cell / Upres * 1.5f;
            if (source.Density > 0f && source.Radius < least)
            {
                var shrink = source.Radius / least;
                source.Density *= shrink * shrink * shrink;
                source.Radius = least;
            }

            source.Radius = Mathf.Max(source.Radius, 0.01f);
            // The gas steps 24 times a second and a game calls every frame: what one source adds over the frames of a
            // step is one entry, not one a frame (or at a high frame rate a few fires would fill the step's list, and
            // the rest of the smoke would be lost).
            if (source.Radial == 0f)
            {
                for (var i = _pending.Count - 1; i >= 0; i--)
                {
                    var other = _pending[i];
                    if (other.Radial != 0f || other.Density > 0f != source.Density > 0f) continue;
                    if (other.Heat != source.Heat || other.Push != source.Push || other.Brightness != source.Brightness || other.Warmth != source.Warmth) continue;
                    if (Mathf.Abs(other.Radius - source.Radius) > 0.15f * source.Radius) continue;
                    if ((other.Pos - source.Pos).sqrMagnitude > 0.25f * source.Radius * source.Radius) continue;
                    var all = other.Density + source.Density;
                    other.Pos = all > 0f ? Vector3.Lerp(other.Pos, source.Pos, source.Density / all) : source.Pos;
                    other.Vel = source.Vel;
                    other.Radius = Mathf.Max(other.Radius, source.Radius);
                    other.Density = all;
                    _pending[i] = other;
                    return true;
                }
            }

            if (_pending.Count >= MaxSources) return false;
            _pending.Add(source);
            return true;
        }

        private struct Swelling
        {
            public Source Source;
            public float Left; // share of its smoke still to come
        }

        private readonly List<Swelling> _swelling = new List<Swelling>(32);

        /// <summary>A puff: not all at once, but swelling to its size over <see cref="PuffSeconds"/>.</summary>
        public void AddPuff(Vector3 position, float radius, Vector3 velocity, float density, float heat, float push, Color colour)
        {
            if (!enabled || _swelling.Count >= 32) return;
            var brightness = 0.3f * colour.r + 0.59f * colour.g + 0.11f * colour.b;
            _swelling.Add(new Swelling
            {
                Source = new Source
                {
                    Pos = position, Radius = Mathf.Max(radius, 0.01f), Vel = velocity, Density = density, Heat = heat, Push = push,
                    Brightness = brightness, Warmth = Mathf.Clamp01((colour.r - colour.b) / Mathf.Max(brightness, 0.05f) * 1.5f),
                },
                Left = 1f,
            });
        }

        private void Swell(float deltaTime)
        {
            for (var i = _swelling.Count - 1; i >= 0; i--)
            {
                var puff = _swelling[i];
                var share = Mathf.Min(puff.Left, deltaTime / Mathf.Max(0.02f, PuffSeconds));
                var grown = 1f - puff.Left + share;
                var s = puff.Source;
                s.Radius *= Mathf.Lerp(0.4f, 1f, grown);
                s.Density *= share;
                if (!Add(s)) continue; // no room this step: it swells on the next
                puff.Left -= share;
                if (puff.Left <= 1e-4f) _swelling.RemoveAt(i);
                else _swelling[i] = puff;
            }
        }

        // ---------------------------------------------------------------- the frame

        private void Update()
        {
            Tick(Time.deltaTime, Time.time);
        }

        /// <summary>One frame of the volume (called by Update; tests call it themselves).</summary>
        public void Tick(float deltaTime, float now)
        {
            _now = now;
            if (_viewer == null)
            {
                var camera = Camera.main;
                if (camera == null) return;
                _viewer = camera.transform;
            }

            if (!_awake && _pending.Count == 0 && _swelling.Count == 0) return; // no smoke: nothing to do

            var size = Block * Cell;
            var wanted = _viewer.position + Vector3.up * Lift - Extent * 0.5f;
            var snapped = new Vector3(Mathf.Round(wanted.x / size) * size, Mathf.Round(wanted.y / size) * size, Mathf.Round(wanted.z / size) * size);
            if (!_awake)
            {
                // Asleep: only smoke that would be in the window wakes the gas (not a fire too far off to be simulated,
                // nor a body or a blast in clean air: there is nothing for them to push).
                if (!SmokeComingInto(snapped))
                {
                    _pending.Clear();
                    _swelling.Clear();
                    return;
                }

                Allocate();
                WakeAt(snapped);
            }
            else if ((snapped - _origin).sqrMagnitude > 1e-4f)
            {
                // Follow the viewer only when it has gone more than a block and a half from the middle: not every 2 m.
                var off = wanted - _origin;
                if (Mathf.Abs(off.x) > size * 1.5f || Mathf.Abs(off.y) > size * 1.5f || Mathf.Abs(off.z) > size * 1.5f) ShiftTo(snapped);
            }

            IncludeSources(now);
            if (NoRegion && _swelling.Count == 0)
            {
                // Nothing in the window (the smoke was left behind by a jump, or what woke the gas has gone).
                _pending.Clear();
                Sleep();
                return;
            }

            RefreshSolids(now);
            GatherLights(now);

            _carry += deltaTime;
            var steps = 0;
            while (_carry >= StepSeconds && steps < 2)
            {
                _carry -= StepSeconds;
                if (_swelling.Count > 0)
                {
                    Swell(StepSeconds); // (by the step, not by the frame: a puff is one source a step)
                    IncludeSources(now);
                }

                if (Simulate) Step();
                else _pending.Clear();
                steps++;
            }

            if (_carry > StepSeconds * 2f) _carry = 0f; // a long frame: do not try to catch up
            Present();
        }

        /// <summary>Whether any source or puff waiting would put smoke into a window with this corner.</summary>
        private bool SmokeComingInto(Vector3 origin)
        {
            var far = origin + Extent;
            for (var i = 0; i < _pending.Count; i++)
            {
                var s = _pending[i];
                if (s.Density > 0f && Touches(s.Pos, s.Radius, origin, far)) return true;
            }

            for (var i = 0; i < _swelling.Count; i++)
            {
                var s = _swelling[i].Source;
                if (s.Density > 0f && Touches(s.Pos, s.Radius, origin, far)) return true;
            }

            return false;
        }

        private static bool Touches(Vector3 at, float radius, Vector3 lo, Vector3 hi) =>
            at.x + radius > lo.x && at.y + radius > lo.y && at.z + radius > lo.z && at.x - radius < hi.x && at.y - radius < hi.y && at.z - radius < hi.z;

        private void WakeAt(Vector3 origin)
        {
            _origin = origin;
            _regionMin = _regionMax = Vector3Int.zero;
            _drawLo = _drawHi = Vector3.zero;
            _sourceMin = Blocks;
            _sourceMax = Vector3Int.zero;
            _awake = true;
            _solidDirty = _solidAtOnce = true;
            _carry = StepSeconds; // the first step at once
            Bind();
            Clear();
        }

        private void Clear()
        {
            var k = _gas.FindKernel("ClearSmoke");
            foreach (var rt in new[] { _smokeA, _smokeB, _smokeHat })
            {
                _gas.SetTexture(k, "_SmokeOut", rt);
                _gas.Dispatch(k, _smoke.x / 8, _smoke.y / 8, _smoke.z / 8);
            }

            // A new render texture holds whatever was in memory: the light and the swirl are read before every cell of
            // them has been worked out (one bad number there, and the bloom spreads it over the whole picture).
            foreach (var rt in new[] { _light, _curl, _lightSpare })
            {
                _gas.SetTexture(k, "_SmokeOut", rt);
                _gas.Dispatch(k, Mathf.CeilToInt(rt.width / 8f), Mathf.CeilToInt(rt.height / 8f), Mathf.CeilToInt(rt.volumeDepth / 8f));
            }

            k = _gas.FindKernel("ClearFlow");
            _gas.SetTexture(k, "_VelOut", _velA);
            _gas.SetTexture(k, "_PressureOut", _pressureA);
            _gas.Dispatch(k, Blocks.x, Blocks.y, Blocks.z);
            _gas.SetTexture(k, "_VelOut", _velB);
            _gas.SetTexture(k, "_PressureOut", _pressureB);
            _gas.Dispatch(k, Blocks.x, Blocks.y, Blocks.z);
            k = _gas.FindKernel("Occupancy");
            _gas.SetTexture(k, "_SmokeIn", _smokeA);
            _gas.SetTexture(k, "_OccupancyOut", _occupancyRaw);
            _gas.Dispatch(k, Mathf.CeilToInt(Blocks.x / 2f), Mathf.CeilToInt(Blocks.y / 2f), Mathf.CeilToInt(Blocks.z / 2f));
        }

        private void Sleep()
        {
            _awake = false;
            _reading = false;
            _regionMin = _regionMax = Vector3Int.zero;
            if (_box != null) _box.enabled = false;
        }

        /// <summary>The window moves with the viewer by whole blocks: everything in it is moved the other way.</summary>
        private void ShiftTo(Vector3 origin)
        {
            var size = Block * Cell;
            var blocks = new Vector3Int(Mathf.RoundToInt((origin.x - _origin.x) / size), Mathf.RoundToInt((origin.y - _origin.y) / size), Mathf.RoundToInt((origin.z - _origin.z) / size));
            if (blocks == Vector3Int.zero) return;
            Bind();
            var k = _gas.FindKernel("ShiftSmoke");
            var cells = blocks * (Block * Upres);
            _gas.SetInts("_Shift", cells.x, cells.y, cells.z);
            _gas.SetTexture(k, "_SmokeIn", _smokeA);
            _gas.SetTexture(k, "_SmokeOut", _smokeB);
            _gas.Dispatch(k, _smoke.x / 8, _smoke.y / 8, _smoke.z / 8);
            (_smokeA, _smokeB) = (_smokeB, _smokeA);
            k = _gas.FindKernel("ShiftFlow");
            cells = blocks * Block;
            _gas.SetInts("_Shift", cells.x, cells.y, cells.z);
            _gas.SetTexture(k, "_VelIn", _velA);
            _gas.SetTexture(k, "_VelOut", _velB);
            _gas.SetTexture(k, "_PressureOut", _pressureA);
            _gas.Dispatch(k, Blocks.x, Blocks.y, Blocks.z);
            (_velA, _velB) = (_velB, _velA);
            // The light on the smoke and the map of where smoke is move with it: left where they were, the next step
            // would take the smoke for clean air and wipe it, and the picture would be lit from 4 m aside meanwhile.
            k = _gas.FindKernel("ShiftLight");
            cells = blocks * (Block / 2);
            _gas.SetInts("_Shift", cells.x, cells.y, cells.z);
            _gas.SetTexture(k, "_LightIn", _light);
            _gas.SetTexture(k, "_LightOut", _lightSpare);
            _gas.Dispatch(k, Blocks.x, Blocks.y, Blocks.z);
            (_light, _lightSpare) = (_lightSpare, _light);
            k = _gas.FindKernel("ShiftOccupancy");
            cells = blocks * 2;
            _gas.SetInts("_Shift", cells.x, cells.y, cells.z);
            int ox = Mathf.CeilToInt(Blocks.x / 2f), oy = Mathf.CeilToInt(Blocks.y / 2f), oz = Mathf.CeilToInt(Blocks.z / 2f);
            _gas.SetTexture(k, "_OccupancyIn", _occupancyRaw);
            _gas.SetTexture(k, "_OccupancyOut", _occupancySpare);
            _gas.Dispatch(k, ox, oy, oz);
            (_occupancyRaw, _occupancySpare) = (_occupancySpare, _occupancyRaw);
            _gas.SetTexture(k, "_OccupancyIn", _occupancy);
            _gas.SetTexture(k, "_OccupancyOut", _occupancySpare);
            _gas.Dispatch(k, ox, oy, oz);
            (_occupancy, _occupancySpare) = (_occupancySpare, _occupancy);

            _origin = origin;
            _regionMin = Clamp(_regionMin - blocks);
            _regionMax = Clamp(_regionMax - blocks);
            if (NoRegion) _regionMin = _regionMax = Vector3Int.zero; // all of it has been left behind
            _sourceMin = Clamp(_sourceMin - blocks);
            _sourceMax = Clamp(_sourceMax - blocks);
            _solidDirty = _solidAtOnce = true; // (the ground of the old window would stop, and wipe, the smoke of the new)
            _reading = false; // what is being read back is of the old window
        }

        private Vector3Int Clamp(Vector3Int blocks) =>
            new Vector3Int(Mathf.Clamp(blocks.x, 0, Blocks.x), Mathf.Clamp(blocks.y, 0, Blocks.y), Mathf.Clamp(blocks.z, 0, Blocks.z));

        /// <summary>The region grows to hold this frame's sources (with a block to spare all round).</summary>
        private void IncludeSources(float now)
        {
            if (_pending.Count == 0) return;
            var size = Block * Cell;
            if (now - _sourceTime > 1f)
            {
                _sourceMin = Blocks;
                _sourceMax = Vector3Int.zero;
            }

            for (var i = _pending.Count - 1; i >= 0; i--)
            {
                var s = _pending[i];
                var reach = s.Radius + (s.Radial != 0f ? Mathf.Abs(s.Radial) * 0.3f : 0f);
                reach += 1f; // a metre to spare: the smoke moves before the next look at the grid
                var lo = (s.Pos - Vector3.one * reach - _origin) / size;
                var hi = (s.Pos + Vector3.one * reach - _origin) / size;
                var min = new Vector3Int(Mathf.FloorToInt(lo.x), Mathf.FloorToInt(lo.y), Mathf.FloorToInt(lo.z));
                var max = new Vector3Int(Mathf.FloorToInt(hi.x) + 1, Mathf.FloorToInt(hi.y) + 1, Mathf.FloorToInt(hi.z) + 1);
                if (max.x <= 0 || max.y <= 0 || max.z <= 0 || min.x >= Blocks.x || min.y >= Blocks.y || min.z >= Blocks.z)
                {
                    _pending.RemoveAt(i); // outside the window: too far from the viewer to matter
                    continue;
                }

                // A body moving through clean air need not wake the gas.
                if (s.Density <= 0f && s.Radial == 0f && !Overlaps(min, max))
                {
                    _pending.RemoveAt(i);
                    continue;
                }

                _sourceMin = Vector3Int.Min(_sourceMin, Clamp(min));
                _sourceMax = Vector3Int.Max(_sourceMax, Clamp(max));
                _sourceTime = now;
                if (s.Density > 0f) Drawn(s.Pos - Vector3.one * (s.Radius + 1f), s.Pos + Vector3.one * (s.Radius + 1f));
            }

            Union(_sourceMin, _sourceMax);
        }

        private void Drawn(Vector3 lo, Vector3 hi)
        {
            if (_drawHi.x <= _drawLo.x)
            {
                _drawLo = lo;
                _drawHi = hi;
                return;
            }

            _drawLo = Vector3.Min(_drawLo, lo);
            _drawHi = Vector3.Max(_drawHi, hi);
        }

        private bool Overlaps(Vector3Int min, Vector3Int max) =>
            !NoRegion && min.x < _regionMax.x && max.x > _regionMin.x && min.y < _regionMax.y && max.y > _regionMin.y && min.z < _regionMax.z && max.z > _regionMin.z;

        private void Union(Vector3Int min, Vector3Int max)
        {
            if (max.x <= min.x || max.y <= min.y || max.z <= min.z) return;
            if (NoRegion)
            {
                _regionMin = min;
                _regionMax = max;
                return;
            }

            _regionMin = Vector3Int.Min(_regionMin, min);
            _regionMax = Vector3Int.Max(_regionMax, max);
        }

        private void RefreshSolids(float now)
        {
            var solids = Solids;
            if (_solidsSeen != _solidsChanges)
            {
                _solidsSeen = _solidsChanges;
                _solidDirty = _solidAtOnce = true;
            }

            if (solids != null && solids.Version != _solidVersion) _solidDirty = true;
            // The ground as it changes: four times a second is enough. A new window or another ground: at once.
            if (!_solidDirty || !_solidAtOnce && now - _solidAt < 0.25f && _solidVersion != int.MinValue) return;
            _solidDirty = _solidAtOnce = false;
            _solidAt = now;
            if (solids == null)
            {
                for (var i = 0; i < _solidCells.Length; i++) _solidCells[i] = 0;
            }
            else
            {
                _solidVersion = solids.Version;
                solids.Fill(_solidCells, _origin, _flow, Cell);
            }

            _solid.SetPixelData(_solidCells, 0);
            _solid.Apply(false);
        }

        private void GatherLights(float now)
        {
            if (now - _lampsAt < 0.25f) return;
            _lampsAt = now;
            _sun = RenderSettings.sun;
            var centre = _origin + Extent * 0.5f;
            var reach = Extent.magnitude * 0.5f;
            _lampCount = 0;
            var lights = FindObjectsByType<Light>(FindObjectsSortMode.None);
            for (var i = 0; i < lights.Length; i++)
            {
                var light = lights[i];
                if (!light.isActiveAndEnabled || light.intensity <= 0f) continue;
                if (light.type == LightType.Directional)
                {
                    if (_sun == null || !_sun.isActiveAndEnabled || light.intensity > _sun.intensity && light != _sun && RenderSettings.sun == null) _sun = light;
                    continue;
                }

                if (light.type != LightType.Point && light.type != LightType.Spot) continue;
                var away = (light.transform.position - centre).magnitude;
                if (away > reach + light.range) continue;
                var lamp = new Lamp
                {
                    Pos = light.transform.position, Range = light.range,
                    Colour = new Vector3(light.color.r, light.color.g, light.color.b) * (light.intensity * LampGain),
                    Cone = light.type == LightType.Spot ? Mathf.Cos(light.spotAngle * 0.5f * Mathf.Deg2Rad) : -1f, Dir = light.transform.forward,
                };
                if (_lampCount < MaxLamps)
                {
                    _lampData[_lampCount++] = lamp;
                    continue;
                }

                // Full: the weakest gives way to a stronger one.
                var weakest = 0;
                for (var k = 1; k < MaxLamps; k++)
                {
                    if (_lampData[k].Colour.sqrMagnitude < _lampData[weakest].Colour.sqrMagnitude) weakest = k;
                }

                if (lamp.Colour.sqrMagnitude > _lampData[weakest].Colour.sqrMagnitude) _lampData[weakest] = lamp;
            }

            _lampBuffer.SetData(_lampData);
        }

        private void Bind()
        {
            _gas.SetInts("_Flow", _flow.x, _flow.y, _flow.z);
            _gas.SetInts("_Smoke", _smoke.x, _smoke.y, _smoke.z);
            _gas.SetInt("_Up", Upres);
            _gas.SetFloat("_Cell", Cell);
            _gas.SetFloat("_SmokeCell", Cell / Upres);
            _gas.SetVector("_Origin", _origin);
        }

        // Kernels and property names, looked up once: a step makes some thirty dispatches, thirty times a second.
        private int _kAdvectSmoke, _kSharpen, _kAdvect, _kCurl, _kForces, _kDivergence, _kJacobi, _kProject, _kLight, _kOccupancy, _kDilate;
        private bool _kernels;

        private static class P
        {
            public static readonly int Solid = Shader.PropertyToID("_Solid"), Sources = Shader.PropertyToID("_Sources"), Lamps = Shader.PropertyToID("_Lamps");
            public static readonly int VelIn = Shader.PropertyToID("_VelIn"), VelOut = Shader.PropertyToID("_VelOut");
            public static readonly int SmokeIn = Shader.PropertyToID("_SmokeIn"), SmokeOut = Shader.PropertyToID("_SmokeOut"), SmokeHat = Shader.PropertyToID("_SmokeHat");
            public static readonly int CurlIn = Shader.PropertyToID("_CurlIn"), CurlOut = Shader.PropertyToID("_CurlOut");
            public static readonly int PressureIn = Shader.PropertyToID("_PressureIn"), PressureOut = Shader.PropertyToID("_PressureOut");
            public static readonly int DivIn = Shader.PropertyToID("_DivIn"), DivOut = Shader.PropertyToID("_DivOut");
            public static readonly int LightOut = Shader.PropertyToID("_LightOut"), OccupancyIn = Shader.PropertyToID("_OccupancyIn"), OccupancyOut = Shader.PropertyToID("_OccupancyOut");
            public static readonly int RegionMin = Shader.PropertyToID("_RegionMin"), RegionMax = Shader.PropertyToID("_RegionMax");
            public static readonly int Dt = Shader.PropertyToID("_Dt"), Time = Shader.PropertyToID("_Time"), HeatKeep = Shader.PropertyToID("_HeatKeep"), VelKeep = Shader.PropertyToID("_VelKeep");
            public static readonly int Buoyancy = Shader.PropertyToID("_Buoyancy"), Weight = Shader.PropertyToID("_Weight"), Vorticity = Shader.PropertyToID("_Vorticity");
            public static readonly int Wind = Shader.PropertyToID("_Wind"), WindPull = Shader.PropertyToID("_WindPull"), Gust = Shader.PropertyToID("_Gust"), Mix = Shader.PropertyToID("_Mix");
            public static readonly int NoiseSpeed = Shader.PropertyToID("_NoiseSpeed"), NoiseScale = Shader.PropertyToID("_NoiseScale"), EmitTurbulence = Shader.PropertyToID("_EmitTurbulence");
            public static readonly int Cutoff = Shader.PropertyToID("_Cutoff"), SourceCount = Shader.PropertyToID("_SourceCount"), LampCount = Shader.PropertyToID("_LampCount");
            public static readonly int SunDir = Shader.PropertyToID("_SunDir"), Extinction = Shader.PropertyToID("_Extinction"), Ambient = Shader.PropertyToID("_Ambient");
            public static readonly int Haze = Shader.PropertyToID("_Haze"), HazeKeep = Shader.PropertyToID("_HazeKeep");
            public static readonly int CameraPos = Shader.PropertyToID("_CameraPos"), Phase = Shader.PropertyToID("_Phase"), StillMix = Shader.PropertyToID("_StillMix");
        }

        /// <summary>CPU time the last step took to issue, ms (dev tools).</summary>
        public float StepCpuMs { get; private set; }
        private readonly System.Diagnostics.Stopwatch _watch = new System.Diagnostics.Stopwatch();

        private void Step()
        {
            var count = Mathf.Min(_pending.Count, MaxSources);
            for (var i = 0; i < count; i++) _sourceData[i] = _pending[i];
            _pending.Clear();
            if (NoRegion) return;
            _watch.Restart();
            if (!_kernels)
            {
                _kernels = true;
                _kAdvectSmoke = _gas.FindKernel("AdvectSmoke");
                _kSharpen = _gas.FindKernel("Sharpen");
                _kAdvect = _gas.FindKernel("Advect");
                _kCurl = _gas.FindKernel("Curl");
                _kForces = _gas.FindKernel("Forces");
                _kDivergence = _gas.FindKernel("Divergence");
                _kJacobi = _gas.FindKernel("Jacobi");
                _kProject = _gas.FindKernel("Project");
                _kLight = _gas.FindKernel("Light");
                _kOccupancy = _gas.FindKernel("Occupancy");
                _kDilate = _gas.FindKernel("Dilate");
            }

            _sourceBuffer.SetData(_sourceData, 0, 0, Mathf.Max(count, 1));
            var min = _regionMin * Block;
            var max = _regionMax * Block;
            var groups = _regionMax - _regionMin;
            int gx = groups.x, gy = groups.y, gz = groups.z;
            Bind();
            _gas.SetInts(P.RegionMin, min.x, min.y, min.z);
            _gas.SetInts(P.RegionMax, max.x, max.y, max.z);
            _gas.SetFloat(P.Dt, StepSeconds);
            _gas.SetFloat(P.Time, _time);
            _gas.SetFloat(P.HeatKeep, Mathf.Pow(0.5f, StepSeconds / Mathf.Max(0.05f, HeatHalfLife)));
            _gas.SetFloat(P.VelKeep, VelocityKeep);
            _gas.SetFloat(P.Buoyancy, Buoyancy);
            _gas.SetFloat(P.Weight, Weight);
            _gas.SetFloat(P.Vorticity, Vorticity);
            _gas.SetVector(P.Wind, BillowWind.Velocity);
            _gas.SetFloat(P.WindPull, WindPull);
            _gas.SetFloat(P.Gust, Gust);
            _gas.SetFloat(P.Mix, Mix);
            _gas.SetFloat(P.NoiseSpeed, NoiseSpeed);
            _gas.SetFloat(P.NoiseScale, NoiseScale);
            _gas.SetFloat(P.EmitTurbulence, EmitTurbulence);
            _gas.SetFloat(P.Cutoff, Cutoff);
            _gas.SetFloat(P.StillMix, StillMix);
            _gas.SetFloat(P.Haze, Haze);
            _gas.SetFloat(P.HazeKeep, Mathf.Pow(Mathf.Clamp(HazeLeftAfterASecond, 0.001f, 1f), StepSeconds));
            _gas.SetInt(P.SourceCount, count);
            int ox = Mathf.CeilToInt(Blocks.x / 2f), oy = Mathf.CeilToInt(Blocks.y / 2f), oz = Mathf.CeilToInt(Blocks.z / 2f);

            // ---- where smoke is or may be this step (last step's smoke, a metre wider, plus this step's sources),
            // and how the flow spreads: the smoke's passes skip clean air and need not work the spreading out again
            _gas.SetBuffer(_kDilate, P.Sources, _sourceBuffer);
            _gas.SetTexture(_kDilate, P.OccupancyIn, _occupancyRaw);
            _gas.SetTexture(_kDilate, P.OccupancyOut, _occupancy);
            _gas.Dispatch(_kDilate, ox, oy, oz);
            _gas.SetTexture(_kDivergence, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kDivergence, P.Solid, _solid);
            _gas.SetTexture(_kDivergence, P.VelIn, _velA);
            _gas.SetTexture(_kDivergence, P.DivOut, _div);
            _gas.Dispatch(_kDivergence, gx, gy, gz);

            // ---- the smoke, carried by the flow as it was
            _gas.SetTexture(_kAdvectSmoke, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kAdvectSmoke, P.DivIn, _div);
            _gas.SetTexture(_kSharpen, P.DivIn, _div);
            _gas.SetTexture(_kAdvectSmoke, P.Solid, _solid);
            _gas.SetBuffer(_kAdvectSmoke, P.Sources, _sourceBuffer);
            _gas.SetTexture(_kAdvectSmoke, P.VelIn, _velA);
            _gas.SetTexture(_kAdvectSmoke, P.SmokeIn, _smokeA);
            _gas.SetTexture(_kAdvectSmoke, P.SmokeOut, _smokeHat);
            _gas.Dispatch(_kAdvectSmoke, gx * Upres, gy * Upres, gz * Upres);
            _gas.SetTexture(_kSharpen, P.Solid, _solid);
            _gas.SetTexture(_kSharpen, P.VelIn, _velA);
            _gas.SetTexture(_kSharpen, P.SmokeIn, _smokeA);
            _gas.SetTexture(_kSharpen, P.SmokeHat, _smokeHat);
            _gas.SetTexture(_kSharpen, P.SmokeOut, _smokeB);
            _gas.Dispatch(_kSharpen, gx * Upres, gy * Upres, gz * Upres);

            // ---- the flow (worked out only near smoke)
            _gas.SetTexture(_kAdvect, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kCurl, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kForces, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kJacobi, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kProject, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kAdvect, P.Solid, _solid);
            _gas.SetBuffer(_kAdvect, P.Sources, _sourceBuffer);
            _gas.SetTexture(_kAdvect, P.VelIn, _velA);
            _gas.SetTexture(_kAdvect, P.VelOut, _velB);
            _gas.Dispatch(_kAdvect, gx, gy, gz);
            (_velA, _velB) = (_velB, _velA);
            (_smokeA, _smokeB) = (_smokeB, _smokeA);
            if (Vorticity > 0f)
            {
                _gas.SetTexture(_kCurl, P.Solid, _solid);
                _gas.SetTexture(_kCurl, P.VelIn, _velA);
                _gas.SetTexture(_kCurl, P.CurlOut, _curl);
                _gas.Dispatch(_kCurl, gx, gy, gz);
            }

            _gas.SetTexture(_kForces, P.Solid, _solid);
            _gas.SetTexture(_kForces, P.VelIn, _velA);
            _gas.SetTexture(_kForces, P.SmokeIn, _smokeA);
            _gas.SetTexture(_kForces, P.CurlIn, _curl);
            _gas.SetTexture(_kForces, P.VelOut, _velB);
            _gas.Dispatch(_kForces, gx, gy, gz);
            (_velA, _velB) = (_velB, _velA);

            _gas.SetTexture(_kDivergence, P.Solid, _solid);
            _gas.SetTexture(_kDivergence, P.VelIn, _velA);
            _gas.SetTexture(_kDivergence, P.DivOut, _div);
            _gas.Dispatch(_kDivergence, gx, gy, gz);
            _gas.SetTexture(_kJacobi, P.Solid, _solid);
            _gas.SetTexture(_kJacobi, P.DivIn, _div);
            for (var i = 0; i < PressureIterations; i++)
            {
                _gas.SetTexture(_kJacobi, P.PressureIn, _pressureA);
                _gas.SetTexture(_kJacobi, P.PressureOut, _pressureB);
                _gas.Dispatch(_kJacobi, gx, gy, gz);
                (_pressureA, _pressureB) = (_pressureB, _pressureA);
            }

            _gas.SetTexture(_kProject, P.Solid, _solid);
            _gas.SetTexture(_kProject, P.VelIn, _velA);
            _gas.SetTexture(_kProject, P.PressureIn, _pressureA);
            _gas.SetTexture(_kProject, P.VelOut, _velB);
            _gas.Dispatch(_kProject, gx, gy, gz);
            (_velA, _velB) = (_velB, _velA);

            // ---- where the smoke is now, a texel a metre
            _gas.SetTexture(_kOccupancy, P.SmokeIn, _smokeA);
            _gas.SetTexture(_kOccupancy, P.OccupancyOut, _occupancyRaw);
            _gas.Dispatch(_kOccupancy, ox, oy, oz);

            _time += StepSeconds;
            Steps++;
            if (++_sinceLook >= 4 && !_reading) Look();
            if ((Steps & 1) == 0)
            {
                StepCpuMs = (float)_watch.Elapsed.TotalMilliseconds;
                return; // the light changes slowly: every other step is enough
            }

            // ---- the light on the smoke
            var sunOn = _sun != null && _sun.isActiveAndEnabled;
            var ambient = RenderSettings.ambientMode == AmbientMode.Flat ? RenderSettings.ambientLight : RenderSettings.ambientSkyColor;
            _gas.SetVector(P.SunDir, sunOn ? -_sun.transform.forward : Vector3.up);
            _gas.SetFloat(P.Extinction, Extinction);
            _gas.SetVector(P.Ambient, new Vector3(ambient.r, ambient.g, ambient.b) * AmbientGain);
            _gas.SetVector(P.CameraPos, _viewer != null ? _viewer.position : Vector3.zero);
            _gas.SetFloat(P.Phase, Phase);
            _gas.SetInt(P.LampCount, _lampCount);
            _gas.SetTexture(_kLight, P.Solid, _solid);
            _gas.SetBuffer(_kLight, P.Lamps, _lampBuffer);
            _gas.SetTexture(_kLight, P.SmokeIn, _smokeA);
            _gas.SetTexture(_kLight, P.OccupancyIn, _occupancy);
            _gas.SetTexture(_kLight, P.LightOut, _light);
            _gas.Dispatch(_kLight, gx, gy, gz); // (4 threads a side on a grid half the flow's: a group a block, as for the flow)
            StepCpuMs = (float)_watch.Elapsed.TotalMilliseconds;
        }

        /// <summary>Asks the GPU where the smoke is now (answered a few frames later): the region follows it.</summary>
        private void Look()
        {
            _sinceLook = 0;
            _reading = true;
            _lookOrigin = _origin;
            var metres = Blocks * 2;
            AsyncGPUReadback.Request(_occupancy, 0, 0, metres.x, 0, metres.y, 0, metres.z, TextureFormat.RFloat, _onLook);
        }

        private System.Action<AsyncGPUReadbackRequest> _onLook; // (kept: a new delegate six times a second is garbage)
        private Vector3 _lookOrigin;

        private void Looked(AsyncGPUReadbackRequest request)
        {
            {
                if (this == null || _gas == null || !_reading || _lookOrigin != _origin) return;
                _reading = false;
                if (request.hasError) return;
                var metres = Blocks * 2;
                Vector3Int min = Blocks, max = Vector3Int.zero;
                Vector3Int low = metres, high = Vector3Int.zero;
                var thickest = 0f;
                for (var z = 0; z < metres.z; z++)
                {
                    var layer = request.GetData<float>(z);
                    for (var y = 0; y < metres.y; y++)
                    for (var x = 0; x < metres.x; x++)
                    {
                        var d = layer[y * metres.x + x];
                        if (d > thickest) thickest = d;
                        if (d <= 0f) continue;
                        var block = new Vector3Int(x / 2, y / 2, z / 2);
                        min = Vector3Int.Min(min, block);
                        max = Vector3Int.Max(max, block + Vector3Int.one);
                        low = Vector3Int.Min(low, new Vector3Int(x, y, z));
                        high = Vector3Int.Max(high, new Vector3Int(x + 1, y + 1, z + 1));
                    }
                }

                Thickest = thickest;
                // What was read is the smoke a metre wider already: the blocks that hold it are the region, the metres
                // that hold it (and one more: it moves before the next look) are what is drawn.
                _regionMin = _regionMax = Vector3Int.zero;
                _drawLo = _drawHi = Vector3.zero;
                if (max.x > min.x)
                {
                    Union(Clamp(min), Clamp(max));
                    var metre = Block * Cell * 0.5f;
                    Drawn(_origin + (Vector3)(low - Vector3Int.one) * metre, _origin + (Vector3)(high + Vector3Int.one) * metre);
                }

                if (_now - _sourceTime < 1f)
                {
                    Union(_sourceMin, _sourceMax);
                    var block = Block * Cell;
                    Drawn(_origin + (Vector3)_sourceMin * block, _origin + (Vector3)_sourceMax * block);
                }
                if (NoRegion && _pending.Count == 0 && _swelling.Count == 0) Sleep();
            }
        }

        /// <summary>Hands the smoke to the shader that draws it.</summary>
        private void Present()
        {
            if (!Draw || !_awake || NoRegion)
            {
                _box.enabled = false;
                return;
            }

            var size = Block * Cell;
            Vector3 lo = _origin + (Vector3)_regionMin * size, hi = _origin + (Vector3)_regionMax * size;
            if (_drawHi.x > _drawLo.x)
            {
                lo = Vector3.Max(lo, _drawLo);
                hi = Vector3.Min(hi, _drawHi);
            }

            _presentLo = lo;
            _presentHi = hi;
            // With the renderer feature the smoke has been marched at low resolution: the box only lays that over the picture.
            var composite = Time.frameCount - _featureFrame <= 2;
            if (composite != _compositing)
            {
                _compositing = composite;
                if (composite) _material.EnableKeyword("BILLOW_COMPOSITE");
                else _material.DisableKeyword("BILLOW_COMPOSITE");
            }

            _box.enabled = true;
            _box.transform.SetPositionAndRotation((lo + hi) * 0.5f, Quaternion.identity);
            _box.transform.localScale = hi - lo;
            var sunOn = _sun != null && _sun.isActiveAndEnabled;
            _material.SetTexture(SmokeId, _smokeA);
            _material.SetTexture(LightId, _light);
            _material.SetTexture("_BillowOccupancy", _occupancy);
            _material.SetVector("_BillowOrigin", _origin);
            _material.SetVector("_BillowExtent", Extent);
            _material.SetVector("_BillowRegionMin", lo);
            _material.SetVector("_BillowRegionMax", hi);
            _material.SetFloat("_BillowExtinction", Extinction);
            var fine = Cell / Upres * 1.5f;
            _material.SetFloat("_BillowStep", fine);
            _material.SetFloat("_BillowSkip", Mathf.Max(1f, Mathf.Floor(0.5f / fine)) * fine);
            _material.SetFloat("_BillowMaxSteps", MaxSteps);
            _material.SetFloat("_BillowPhase", Phase);
            _material.SetFloat("_BillowExposure", Exposure);
            _material.SetVector("_BillowSunDir", sunOn ? -_sun.transform.forward : Vector3.up);
            _material.SetVector("_BillowSunColour", sunOn ? new Vector3(_sun.color.r, _sun.color.g, _sun.color.b) * (_sun.intensity * SunGain) : Vector3.zero);
            _material.SetVector("_BillowNeutral", new Vector3(Neutral.r, Neutral.g, Neutral.b));
            _material.SetVector("_BillowWarm", new Vector3(Warm.r, Warm.g, Warm.b));
        }
    }

    /// <summary>How a game makes smoke: sources, puffs, blasts and bodies that push the air.</summary>
    public static class Smoke
    {
        /// <summary>
        /// A source that goes on smoking: call it every frame it does. <paramref name="densityPerSecond"/> is how fast
        /// smoke builds at its centre; <paramref name="heat"/> 0 = cold (creeps), 1-2 = hot (rises);
        /// <paramref name="colour"/> the smoke's own colour (the light makes its darks and lights);
        /// <paramref name="push"/> how far the air there takes the source's velocity, 0..1.
        /// </summary>
        public static void Emit(Vector3 position, float radius, Vector3 velocity, float densityPerSecond, float heat, Color colour, float push = 0.5f)
        {
            var volume = SmokeVolume.Ensure();
            if (volume != null) volume.Add(position, radius, velocity, densityPerSecond * Time.deltaTime, heat, push, 0f, colour);
        }

        /// <summary>One puff, all at once: <paramref name="density"/> at its centre.</summary>
        public static void Puff(Vector3 position, float radius, float density, float heat, Color colour, Vector3 velocity = default, float push = 0.3f)
        {
            var volume = SmokeVolume.Ensure();
            if (volume != null) volume.AddPuff(position, radius, velocity, density, heat, push, colour);
        }

        /// <summary>A blast: the air within <paramref name="radius"/> is thrown outwards at up to <paramref name="speed"/> m/s.</summary>
        public static void Blast(Vector3 position, float radius, float speed)
        {
            var volume = SmokeVolume.Ensure();
            if (volume != null) volume.Add(position, radius, Vector3.zero, 0f, 0f, 0f, speed, Color.black);
        }

        /// <summary>A moving body: the air within <paramref name="radius"/> of it moves with it. Call it every frame it moves.</summary>
        public static void Push(Vector3 position, float radius, Vector3 velocity)
        {
            var volume = SmokeVolume.Instance; // a body alone does not start the gas
            if (volume != null && volume.Awake_) volume.Add(position, radius, velocity, 0f, 0f, 1f, 0f, Color.black);
        }
    }
}
