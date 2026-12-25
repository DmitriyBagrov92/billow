using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Billow
{
    /// <summary>
    /// Clouds: a layer of air a few kilometres up, marched like the smoke (BillowClouds.shader, drawn over the sky by
    /// <see cref="BillowCloudsFeature"/>). How much cloud and what kind comes from a weather map that the wind carries
    /// and that drifts in time, so clouds form and dissolve as they pass; their shape from two tiling noises. They are
    /// lit by the scene's sun and sky, can be lit from inside by a flash, and cast their shadow on the ground through
    /// the sun's cookie. Set <see cref="Cover"/> and <see cref="Storm"/> from the weather.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BillowClouds : MonoBehaviour
    {
        [Header("How much cloud")]
        [Range(0f, 1f)] public float Cover = 0.35f;
        [Tooltip("0 fair-weather clouds, 1 a storm: towering, dark, low.")] [Range(0f, 1f)] public float Storm;
        [Tooltip("Wind at the clouds' height, m/s (x east, y north).")] public Vector2 Wind = new Vector2(8f, 3f);
        [Tooltip("How fast clouds form and dissolve (noise units a second).")] public float Evolve = 0.0015f;

        [Header("The layer, metres")]
        [Tooltip("World height the layer is measured from.")] public float Ground;
        public float Bottom = 1400f, Top = 4200f;
        [Tooltip("Size of a weather feature (a field of clouds).")] public float WeatherScale = 11000f;
        public float ShapeScale = 9000f, DetailScale = 900f;
        [Range(0f, 1f)] public float DetailErode = 0.35f;

        [Header("The look")]
        [Tooltip("Extinction per metre of the thickest cloud.")] public float Density = 0.006f;
        public float Phase = 0.7f, BackPhase = 0.25f, Exposure = 1f;
        [Tooltip("How dark storm cloud is.")] [Range(0f, 1f)] public float Darken = 0.5f;
        public float SunGain = 3f, SkyGain = 1f;
        [Tooltip("Steps through the layer (far rays stride longer).")] public int Steps = 64;
        [Tooltip("Clouds this far fade a third of the way into the sky.")] public float Fade = 26000f;
        public float Reach = 70000f;
        [Tooltip("1 / this of the screen's width and height.")] [Range(1, 8)] public int Downscale = 3;

        [Header("The shadow on the ground (the sun's cookie)")]
        public bool SunCookie = true;
        public int ShadowSize = 256;
        [Tooltip("Metres covered by the shadow map round the camera.")] public float ShadowMetres = 3000f;
        [Range(0f, 1f)] public float ShadowStrength = 0.85f;

        [Tooltip("The clouds lie over everything at least this far from the camera (metres; 0 = only the sky). Things in the sky closer than the clouds' own distance but further than this (a station in orbit) are then hidden by them.")]
        public float CompositeDistance;

        /// <summary>A body high in the sky (a station, a moon) that also shades the ground: xyz world centre, w radius
        /// (metres). Its shadow goes into the shadow map with the clouds'. w = 0: none.</summary>
        public Vector4 Occluder;

        public static BillowClouds Instance { get; private set; }
        public static bool Draw = true;

        /// <summary>The material with the two passes (March, Composite).</summary>
        public Material Material => _material;
        /// <summary>How much sunlight the clouds let through, as seen from the sun (the cookie), and where it lies.</summary>
        public RenderTexture ShadowMap => _shadow;
        /// <summary>Where there is cloud and of what kind (r cover, g kind, b darkness), in the clouds' own frame.</summary>
        public RenderTexture WeatherMap => _weather;
        /// <summary>How far the wind has carried the clouds, metres.</summary>
        public Vector3 Offset => _offset;
        public bool Ready => _material != null;

        private const int ShapeRes = 128, DetailRes = 32, WeatherRes = 512;
        private const float WeatherMetres = 90000f;

        private ComputeShader _cs;
        private Material _material;
        private RenderTexture _shape, _detail, _weather, _shadow;
        private Vector3 _offset;
        private Vector4 _flash;
        private Color _flashColour = new Color(0.75f, 0.8f, 1f);
        private float _clock;
        private Light _cookieLight;
        private int _kShape, _kDetail, _kWeather, _kShadow;

        private static class Id
        {
            public static readonly int Shape = Shader.PropertyToID("_CloudShape"), Detail = Shader.PropertyToID("_CloudDetail");
            public static readonly int Weather = Shader.PropertyToID("_CloudWeather"), WeatherRect = Shader.PropertyToID("_CloudWeatherRect");
            public static readonly int Ground = Shader.PropertyToID("_CloudGround"), Bottom = Shader.PropertyToID("_CloudBottom");
            public static readonly int Top = Shader.PropertyToID("_CloudTop"), ShapeScale = Shader.PropertyToID("_CloudShapeScale");
            public static readonly int DetailScale = Shader.PropertyToID("_CloudDetailScale"), DetailErode = Shader.PropertyToID("_CloudDetailErode");
            public static readonly int Offset = Shader.PropertyToID("_CloudOffset"), Density = Shader.PropertyToID("_CloudDensity");
            public static readonly int SunDir = Shader.PropertyToID("_CloudSunDir"), SunColour = Shader.PropertyToID("_CloudSunColour");
            public static readonly int SkyTop = Shader.PropertyToID("_CloudSkyTop"), SkyBottom = Shader.PropertyToID("_CloudSkyBottom");
            public static readonly int Phase = Shader.PropertyToID("_CloudPhase"), Back = Shader.PropertyToID("_CloudBack");
            public static readonly int Steps = Shader.PropertyToID("_CloudSteps"), Fade = Shader.PropertyToID("_CloudFade");
            public static readonly int Reach = Shader.PropertyToID("_CloudReach"), Exposure = Shader.PropertyToID("_CloudExposure");
            public static readonly int Darken = Shader.PropertyToID("_CloudDarken"), Flash = Shader.PropertyToID("_CloudFlash");
            public static readonly int FlashColour = Shader.PropertyToID("_CloudFlashColour");
            public static readonly int NoiseOut = Shader.PropertyToID("_NoiseOut"), NoiseSize = Shader.PropertyToID("_NoiseSize");
            public static readonly int WeatherOut = Shader.PropertyToID("_WeatherOut"), WeatherSize = Shader.PropertyToID("_WeatherSize");
            public static readonly int WeatherMetres = Shader.PropertyToID("_WeatherSizeMetres"), Cover = Shader.PropertyToID("_Cover");
            public static readonly int Storm = Shader.PropertyToID("_Storm"), Evolve = Shader.PropertyToID("_Evolve");
            public static readonly int WeatherScale = Shader.PropertyToID("_WeatherScale"), Time = Shader.PropertyToID("_Time");
            public static readonly int ShadowOut = Shader.PropertyToID("_ShadowOut"), ShadowSize = Shader.PropertyToID("_ShadowSize");
            public static readonly int ShadowL2W = Shader.PropertyToID("_ShadowLightToWorld"), ShadowMetres = Shader.PropertyToID("_ShadowMetres");
            public static readonly int ShadowOffset = Shader.PropertyToID("_ShadowOffset"), Sun = Shader.PropertyToID("_SunDir");
            public static readonly int ShadowStrength = Shader.PropertyToID("_ShadowStrength");
            public static readonly int Occluder = Shader.PropertyToID("_Occluder");
            public static readonly int CompositeDistance = Shader.PropertyToID("_CloudCompositeDistance");
        }

        /// <summary>Lightning in the clouds at a world position; fades over a fraction of a second.</summary>
        public void Flash(Vector3 position, float strength)
        {
            _flash = new Vector4(position.x, position.y, position.z, Mathf.Max(_flash.w, strength));
        }

        private void OnEnable()
        {
            if (Instance != null && Instance != this) { enabled = false; return; }
            Instance = this;
        }

        private void OnDisable() => Shutdown();

        /// <summary>Lets go of the clouds' textures (done when the component is disabled; tests call it themselves).</summary>
        public void Shutdown()
        {
            if (Instance == this) Instance = null;
            if (_cookieLight != null && _cookieLight.cookie == _shadow) _cookieLight.cookie = null;
            Release(ref _shape); Release(ref _detail); Release(ref _weather); Release(ref _shadow);
            if (_material != null) Kill(_material);
            _material = null;
        }

        private static void Release(ref RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            Kill(rt);
            rt = null;
        }

        private static void Kill(Object o)
        {
            if (Application.isPlaying) Destroy(o);
            else DestroyImmediate(o);
        }

        private static RenderTexture Make(int w, int h, int d, RenderTextureFormat format, TextureWrapMode wrap, string name)
        {
            var rt = new RenderTexture(w, h, 0, format, RenderTextureReadWrite.Linear)
            {
                enableRandomWrite = true, wrapMode = wrap, filterMode = FilterMode.Bilinear, name = name,
                hideFlags = HideFlags.HideAndDontSave,
            };
            if (d > 1) { rt.dimension = TextureDimension.Tex3D; rt.volumeDepth = d; }
            rt.Create();
            return rt;
        }

        private bool Init()
        {
            if (_material != null) return true;
            _cs = Resources.Load<ComputeShader>("BillowClouds");
            var shader = Resources.Load<Shader>("BillowClouds");
            if (_cs == null || shader == null || !SystemInfo.supportsComputeShaders) return false;
            _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _kShape = _cs.FindKernel("ShapeNoise");
            _kDetail = _cs.FindKernel("DetailNoise");
            _kWeather = _cs.FindKernel("Weather");
            _kShadow = _cs.FindKernel("Shadow");

            _shape = Make(ShapeRes, ShapeRes, ShapeRes, RenderTextureFormat.ARGB32, TextureWrapMode.Repeat, "BillowCloudShape");
            _detail = Make(DetailRes, DetailRes, DetailRes, RenderTextureFormat.ARGB32, TextureWrapMode.Repeat, "BillowCloudDetail");
            _weather = Make(WeatherRes, WeatherRes, 1, RenderTextureFormat.ARGBHalf, TextureWrapMode.Clamp, "BillowCloudWeather");
            _shadow = Make(ShadowSize, ShadowSize, 1, RenderTextureFormat.ARGB32, TextureWrapMode.Clamp, "BillowCloudShadow");

            _cs.SetInt(Id.NoiseSize, ShapeRes);
            _cs.SetTexture(_kShape, Id.NoiseOut, _shape);
            _cs.Dispatch(_kShape, ShapeRes / 4, ShapeRes / 4, ShapeRes / 4);
            _cs.SetInt(Id.NoiseSize, DetailRes);
            _cs.SetTexture(_kDetail, Id.NoiseOut, _detail);
            _cs.Dispatch(_kDetail, DetailRes / 4, DetailRes / 4, DetailRes / 4);
            return true;
        }

        private void LateUpdate()
        {
            if (!Draw) return;
            var cam = Camera.main;
            Refresh(cam != null ? cam.transform.position : Vector3.zero, Time.deltaTime);
        }

        /// <summary>
        /// One frame of the clouds seen from <paramref name="eye"/>: the wind carries them on by <paramref name="dt"/>
        /// seconds, the weather map and the shadow map are worked out again. Called by the component every frame; tests
        /// call it themselves. False when the clouds cannot run here (no compute shaders).
        /// </summary>
        public bool Refresh(Vector3 eye, float dt)
        {
            if (!Init()) return false;
            _clock += dt;
            _offset += new Vector3(Wind.x, 0f, Wind.y) * dt;
            _flash.w *= Mathf.Exp(-dt * 9f);

            var cloudEye = eye - _offset;
            var rect = new Vector4(cloudEye.x - WeatherMetres * 0.5f, cloudEye.z - WeatherMetres * 0.5f, 1f / WeatherMetres, 1f / WeatherMetres);
            // snap the map to its texels: the clouds don't crawl as the camera moves
            var texel = WeatherMetres / WeatherRes;
            rect.x = Mathf.Floor(rect.x / texel) * texel;
            rect.y = Mathf.Floor(rect.y / texel) * texel;

            // the sun and the sky, from the scene
            var sun = RenderSettings.sun;
            var sunDir = sun != null ? -sun.transform.forward : Vector3.up;
            var sunColour = sun != null && sun.isActiveAndEnabled ? sun.color.linear * sun.intensity * SunGain : Color.black;
            var probe = RenderSettings.ambientProbe;
            var sky = _sky;
            probe.Evaluate(UpDown, sky);

            _targets[0] = _cs;
            _targets[1] = _material;
            foreach (var target in _targets)
            {
                Set(target, Id.Ground, Ground); Set(target, Id.Bottom, Bottom); Set(target, Id.Top, Top);
                Set(target, Id.ShapeScale, ShapeScale); Set(target, Id.DetailScale, DetailScale);
                Set(target, Id.DetailErode, DetailErode); Set(target, Id.Density, Density);
                SetV(target, Id.WeatherRect, rect); SetV(target, Id.Offset, _offset);
            }

            _material.SetTexture(Id.Shape, _shape);
            _material.SetTexture(Id.Detail, _detail);
            _material.SetTexture(Id.Weather, _weather);
            _material.SetVector(Id.SunDir, sunDir);
            _material.SetVector(Id.SunColour, sunColour);
            _material.SetVector(Id.SkyTop, sky[0] * SkyGain);
            _material.SetVector(Id.SkyBottom, Color.Lerp(sky[1], sky[0], 0.5f) * SkyGain);
            _material.SetFloat(Id.Phase, Phase);
            _material.SetFloat(Id.Back, BackPhase);
            _material.SetFloat(Id.Steps, Steps);
            _material.SetFloat(Id.Fade, Fade);
            _material.SetFloat(Id.Reach, Reach);
            _material.SetFloat(Id.Exposure, Exposure);
            _material.SetFloat(Id.Darken, Darken);
            _material.SetVector(Id.Flash, _flash);
            _material.SetVector(Id.FlashColour, _flashColour * 12f);
            _material.SetFloat(Id.CompositeDistance, CompositeDistance);

            // the weather map (cheap: once a frame)
            _cs.SetInt(Id.WeatherSize, WeatherRes);
            _cs.SetFloat(Id.WeatherMetres, WeatherMetres);
            _cs.SetFloat(Id.Cover, Cover);
            _cs.SetFloat(Id.Storm, Storm);
            _cs.SetFloat(Id.Evolve, Evolve);
            _cs.SetFloat(Id.WeatherScale, WeatherScale);
            _cs.SetFloat(Id.Time, _clock);
            _cs.SetTexture(_kWeather, Id.WeatherOut, _weather);
            _cs.Dispatch(_kWeather, WeatherRes / 8, WeatherRes / 8, 1);

            Shadow(sun, sunDir, eye);
            return true;
        }

        private static readonly Vector3[] UpDown = { Vector3.up, Vector3.down };
        private readonly Color[] _sky = new Color[2];
        private readonly object[] _targets = new object[2];

        private void Shadow(Light sun, Vector3 sunDir, Vector3 eye)
        {
            if (sun == null) return;
            var l2w = sun.transform.localToWorldMatrix;
            var local = (Vector2)sun.transform.worldToLocalMatrix.MultiplyPoint3x4(eye);
            var texel = ShadowMetres / ShadowSize;
            local = new Vector2(Mathf.Round(local.x / texel) * texel, Mathf.Round(local.y / texel) * texel);
            _cs.SetInt(Id.ShadowSize, ShadowSize);
            _cs.SetMatrix(Id.ShadowL2W, l2w);
            _cs.SetFloat(Id.ShadowMetres, ShadowMetres);
            _cs.SetVector(Id.ShadowOffset, local);
            _cs.SetVector(Id.Sun, sunDir);
            _cs.SetFloat(Id.ShadowStrength, ShadowStrength);
            _cs.SetVector(Id.Occluder, Occluder);
            _cs.SetTexture(_kShadow, Id.Weather, _weather);
            _cs.SetTexture(_kShadow, Id.Shape, _shape);
            _cs.SetTexture(_kShadow, Id.ShadowOut, _shadow);
            _cs.Dispatch(_kShadow, (ShadowSize + 7) / 8, (ShadowSize + 7) / 8, 1);

            if (!SunCookie) return;
            if (_cookieLight != sun && _cookieLight != null && _cookieLight.cookie == _shadow) _cookieLight.cookie = null;
            _cookieLight = sun;
            sun.cookie = _shadow;
            if (sun.TryGetComponent(out UniversalAdditionalLightData data) || (data = sun.gameObject.AddComponent<UniversalAdditionalLightData>()) != null)
            {
                data.lightCookieSize = new Vector2(ShadowMetres, ShadowMetres);
                data.lightCookieOffset = local;
            }
        }

        private static void Set(object target, int id, float v)
        {
            if (target is ComputeShader c) c.SetFloat(id, v);
            else ((Material)target).SetFloat(id, v);
        }

        private static void SetV(object target, int id, Vector4 v)
        {
            if (target is ComputeShader c) c.SetVector(id, v);
            else ((Material)target).SetVector(id, v);
        }
    }
}
