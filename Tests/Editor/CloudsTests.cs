using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Billow.Tests
{
    /// <summary>
    /// The clouds, worked out on the GPU with no scene round them: with no cloud all the sunlight reaches the ground, a
    /// closed sky shades it and more cover shades it more; a body in the sky shades the ground under it and nowhere else;
    /// clouds form and dissolve as time goes on (and stay put when they are told not to); the same settings make the same
    /// clouds.
    /// </summary>
    public class CloudsTests
    {
        private GameObject _go, _sunGo;
        private BillowClouds _clouds;
        private Light _oldSun;

        [SetUp]
        public void SetUp()
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("no compute shaders on this machine");
            _oldSun = RenderSettings.sun;
            _sunGo = new GameObject("Sun");
            var sun = _sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1f;
            sun.transform.rotation = Quaternion.LookRotation(-new Vector3(0.3f, 0.8f, 0.2f).normalized);
            RenderSettings.sun = sun;
            _clouds = MakeClouds(out _go);
        }

        private static BillowClouds MakeClouds(out GameObject go)
        {
            go = new GameObject("Clouds");
            var c = go.AddComponent<BillowClouds>();
            c.SunCookie = false;
            c.Wind = Vector2.zero;
            return c;
        }

        [TearDown]
        public void TearDown()
        {
            if (_clouds != null) _clouds.Shutdown();
            Object.DestroyImmediate(_go);
            Object.DestroyImmediate(_sunGo);
            RenderSettings.sun = _oldSun;
        }

        private static float[] Read(RenderTexture rt)
        {
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false);
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            RenderTexture.active = was;
            var r = tex.GetPixels().Select(p => p.r).ToArray();
            Object.DestroyImmediate(tex);
            return r;
        }

        private float[] ShadowAt(float cover)
        {
            _clouds.Cover = cover;
            Assert.IsTrue(_clouds.Refresh(Vector3.zero, 0.02f));
            return Read(_clouds.ShadowMap);
        }

        [Test]
        public void NoCloud_LetsAllTheSunlightThrough()
        {
            Assert.That(ShadowAt(0f).Min(), Is.GreaterThan(0.99f));
        }

        [Test]
        public void MoreCover_ShadesTheGroundMore_AndAClosedSkyShadesMostOfIt()
        {
            var fair = ShadowAt(0.3f).Average();
            var half = ShadowAt(0.6f).Average();
            var closed = ShadowAt(1f).Average();
            Assert.That(fair, Is.GreaterThan(half + 0.05f));
            Assert.That(half, Is.GreaterThan(closed + 0.05f));
            Assert.That(closed, Is.LessThan(0.5f));
        }

        [TestCase(0.2f)]
        [TestCase(0.5f)]
        [TestCase(0.8f)]
        public void Cover_IsTheShareOfTheSkyUnderCloud(float cover)
        {
            _clouds.Cover = cover;
            _clouds.Refresh(Vector3.zero, 0.02f);
            var share = Read(_clouds.WeatherMap).Count(v => v > 0.05f) / (float)(_clouds.WeatherMap.width * _clouds.WeatherMap.height);
            Assert.That(share, Is.EqualTo(cover).Within(0.12f));
        }

        [Test]
        public void ABodyInTheSky_ShadesTheGroundUnderIt_AndNowhereElse()
        {
            var sun = -RenderSettings.sun.transform.forward;
            var centre = sun * 1500f;
            _clouds.Occluder = new Vector4(centre.x, centre.y, centre.z, 130f);
            var map = ShadowAt(0f);
            var size = _clouds.ShadowMap.width;
            var middle = map[size / 2 + size / 2 * size];
            Assert.That(middle, Is.LessThan(0.1f), "under it: its shadow");
            Assert.That(map[0], Is.GreaterThan(0.99f), "a corner of the map, 1.5 km away: sunlit");
            var shaded = map.Count(v => v < 0.5f) / (float)map.Length;
            var expected = Mathf.PI * 130f * 130f / (_clouds.ShadowMetres * _clouds.ShadowMetres);
            Assert.That(shaded, Is.EqualTo(expected).Within(expected * 0.35f), "a shadow its own size");
        }

        [Test]
        public void CloudsFormAndDissolve_OverTime_UnlessTheyAreToldToStay()
        {
            _clouds.Cover = 0.5f;
            _clouds.Refresh(Vector3.zero, 0.02f);
            var before = Read(_clouds.WeatherMap);
            _clouds.Evolve = 0f;
            _clouds.Refresh(Vector3.zero, 600f);
            var still = Read(_clouds.WeatherMap);
            Assert.That(before.Zip(still, (a, b) => Mathf.Abs(a - b)).Max(), Is.LessThan(1e-3f), "no evolution: the same clouds");
            _clouds.Evolve = 0.0015f;
            _clouds.Refresh(Vector3.zero, 600f);
            var later = Read(_clouds.WeatherMap);
            Assert.That(before.Zip(later, (a, b) => Mathf.Abs(a - b)).Average(), Is.GreaterThan(0.05f), "ten minutes on, other clouds");
        }

        [Test]
        public void TheSameSettings_MakeTheSameClouds()
        {
            var a = ShadowAt(0.5f);
            var other = MakeClouds(out var go);
            try
            {
                other.Cover = 0.5f;
                other.Refresh(Vector3.zero, 0.02f);
                var b = Read(other.ShadowMap);
                Assert.That(a.Zip(b, (x, y) => Mathf.Abs(x - y)).Max(), Is.LessThan(1e-4f));
            }
            finally
            {
                other.Shutdown();
                Object.DestroyImmediate(go);
            }
        }
    }
}
