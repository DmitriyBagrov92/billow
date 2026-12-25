using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace Billow.Tests
{
    /// <summary>
    /// The gas itself, run on the GPU in a small window with no scene round it: hot smoke rises and cold smoke stays
    /// down; smoke is neither lost nor invented; the wind carries it; the ground stops it and a pit holds it; a blast
    /// and a moving body push it; a puff swells, thin smoke fades; and with no smoke nothing is computed.
    /// </summary>
    public class SmokeVolumeTests
    {
        private const float Frame = 1f / 48f;

        private GameObject _go, _viewer;
        private SmokeVolume _volume;
        private float _now;

        [SetUp]
        public void SetUp()
        {
            if (!SystemInfo.supportsComputeShaders) Assert.Ignore("no compute shaders on this machine");
            SmokeVolume.Solids = null;
            SmokeVolume.Simulate = SmokeVolume.Draw = true;
            BillowWind.Set(Vector3.zero);
            _viewer = new GameObject("Viewer");
            _viewer.transform.position = new Vector3(0f, 3f, 0f);
            _go = new GameObject("Smoke");
            _volume = _go.AddComponent<SmokeVolume>();
            _volume.Blocks = new Vector3Int(6, 5, 6); // 12 x 10 x 12 m
            _volume.Initialise();
            _volume.Viewer = _viewer.transform;
            _now = 0f;
        }

        [TearDown]
        public void TearDown()
        {
            if (_volume != null) _volume.Shutdown();
            Object.DestroyImmediate(_go);
            Object.DestroyImmediate(_viewer);
            SmokeVolume.Solids = null;
            BillowWind.Set(Vector3.zero);
        }

        /// <summary>Runs the volume for a while, a frame at a time; <paramref name="each"/> is called before every frame.</summary>
        private void Run(float seconds, System.Action each = null, float frame = Frame)
        {
            for (var t = 0f; t < seconds - frame * 0.5f; t += frame)
            {
                each?.Invoke();
                _volume.Tick(frame, _now);
                _now += frame;
                AsyncGPUReadback.WaitAllRequests(); // (in a game the answers arrive by themselves a few frames later)
            }
        }

        /// <summary>A source that smokes for <paramref name="seconds"/>, then stops.</summary>
        private void Smoke(Vector3 at, float seconds, float heat, float radius = 0.6f, float rate = 6f, Vector3 velocity = default)
        {
            Run(seconds, () => _volume.Add(at, radius, velocity, rate * Frame, heat, 0.3f, 0f, Color.gray));
        }

        private static readonly Vector3 Middle = new Vector3(0f, 4f, 0f);

        // ---------------------------------------------------------------- smoke nobody sees is not marched

        [Test]
        public void SmokeIsInView_AheadOrRoundTheCamera_NotBehindOrAsideOfIt()
        {
            var camera = _viewer.AddComponent<Camera>();
            camera.enabled = false;
            Smoke(Middle, 1f, 0.7f);
            Assert.IsTrue(_volume.HasSmoke);

            bool Seen(Vector3 from, Vector3 along)
            {
                camera.transform.SetPositionAndRotation(from, Quaternion.LookRotation(along));
                return _volume.InView(camera);
            }

            Assert.IsTrue(Seen(Middle + Vector3.back * 30f, Vector3.forward), "ahead");
            Assert.IsTrue(Seen(Middle, Vector3.forward), "the camera is in it");
            Assert.IsFalse(Seen(Middle + Vector3.back * 30f, Vector3.back), "behind");
            Assert.IsFalse(Seen(Middle + Vector3.back * 30f, Vector3.right), "aside");
        }

        // ---------------------------------------------------------------- hot smoke rises, cold smoke stays down

        [Test]
        public void TheHotterTheSmoke_TheHigherItClimbs()
        {
            var rise = new float[3];
            var heats = new[] { 0f, 0.7f, 1.6f };
            for (var i = 0; i < heats.Length; i++)
            {
                if (i > 0)
                {
                    TearDown();
                    SetUp();
                }

                Smoke(Middle, 0.5f, heats[i]);
                Run(3f);
                rise[i] = _volume.Measure().Centre.y - Middle.y;
            }

            var report = $"after 3.5 s cold smoke is {rise[0]:0.00} m up, warm {rise[1]:0.00} m, hot {rise[2]:0.00} m";
            // (Smoke cools in a second or two and the air soon stills: it climbs a little and hangs, it does not fly off.)
            Assert.Less(rise[0], 0.08f, report);
            Assert.Greater(rise[1], rise[0] + 0.08f, report);
            Assert.Greater(rise[2], rise[1] + 0.08f, report);
        }

        // ---------------------------------------------------------------- neither lost nor invented

        [TestCase(0.4f)]
        [TestCase(0.8f)]
        [TestCase(1.2f)]
        public void InStillAir_SmokeIsNeitherLostNorInvented(float radius)
        {
            _volume.Haze = 0f; // (the fading of thin smoke is a loss by design: off here)
            Smoke(Middle, 0.5f, 0.6f, radius);
            Run(0.5f);
            var early = _volume.Measure().Mass;
            Run(4f);
            var late = _volume.Measure().Mass;
            Assert.Greater(early, 0f);
            Assert.That(late / early, Is.InRange(0.7f, 1.15f), $"{early:0.000} at 1 s, {late:0.000} at 5 s");
        }

        // ---------------------------------------------------------------- the wind

        private static readonly Vector3[] Winds = { new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, -1f), new Vector3(-0.7f, 0f, 0.7f) };

        [Test]
        public void TheWindCarriesSmokeDownwind([ValueSource(nameof(Winds))] Vector3 wind)
        {
            BillowWind.Set(wind.normalized * 1.5f);
            Smoke(Middle, 0.5f, 0.3f);
            Run(2f);
            var moved = _volume.Measure().Centre - Middle;
            var along = Vector3.Dot(moved, wind.normalized);
            var across = Vector3.Cross(moved, wind.normalized).y;
            Assert.Greater(along, 1f, $"carried {along:0.00} m downwind in 2.5 s of a 1.5 m/s wind");
            Assert.Less(Mathf.Abs(across), along * 0.6f, $"and {across:0.00} m across it");
        }

        [Test]
        public void InStillAir_SmokeStaysWhereItIs()
        {
            Smoke(Middle, 0.5f, 0f);
            Run(2f);
            var moved = _volume.Measure().Centre - Middle;
            Assert.Less(new Vector2(moved.x, moved.z).magnitude, 0.4f);
        }

        [Test]
        public void TheWind_ClearsTheSmokeAway_AndStillAirKeepsIt()
        {
            _volume.Haze = 0f;
            Smoke(Middle, 0.5f, 0.2f);
            Run(0.5f);
            var before = _volume.Measure().Mass;
            Run(6f);
            var still = _volume.Measure().Mass;
            BillowWind.Set(new Vector3(5f, 0f, 0f));
            Run(6f);
            var blown = _volume.Measure().Mass;
            Assert.Greater(still, before * 0.7f, "six seconds of still air leave the smoke");
            Assert.Less(blown, before * 0.25f, $"six seconds of a 5 m/s wind take it out of the window ({before:0.000} → {still:0.000} → {blown:0.000})");
        }

        // ---------------------------------------------------------------- the ground

        /// <summary>Ground up to 4 m, with a pit 4 x 4 m down to 1 m in the middle.</summary>
        private sealed class Pit : ISmokeSolids
        {
            public const float Top = 4f, Bottom = 1f, Half = 2f;
            public int Version => 1;

            public void Fill(NativeArray<byte> cells, Vector3 origin, Vector3Int size, float cell)
            {
                for (var z = 0; z < size.z; z++)
                for (var y = 0; y < size.y; y++)
                for (var x = 0; x < size.x; x++)
                {
                    var p = origin + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * cell;
                    var inPit = Mathf.Abs(p.x) < Half && Mathf.Abs(p.z) < Half;
                    var solid = p.y < (inPit ? Bottom : Top);
                    cells[(z * size.y + y) * size.x + x] = solid ? (byte)255 : (byte)0;
                }
            }
        }

        [Test]
        public void ColdSmokeBlownAtThePitsWall_StaysInThePit_AndNoneGetsIntoTheGround()
        {
            SmokeVolume.Solids = new Pit();
            // Thrown sideways at 3 m/s, a metre and a half from the wall: with no wall it would be through it in a second.
            Run(1f, () => _volume.Add(new Vector3(0.5f, 1.8f, 0f), 0.7f, Vector3.right * 3f, 8f * Frame, 0f, 0.7f, 0f, Color.gray));
            Run(4f);
            var m = _volume.Measure();
            var report = $"the smoke lies from {m.Min} to {m.Max}, its middle at {m.Centre}";
            Assert.Greater(m.Mass, 0.05f, report);
            Assert.Less(m.Centre.y, Pit.Top - 0.5f, "it has stayed down in the pit: " + report);
            Assert.Greater(m.Min.x, -Pit.Half - 0.3f, "no smoke in the pit's walls: " + report);
            Assert.Less(m.Max.x, Pit.Half + 0.3f, report);
            Assert.Greater(m.Min.z, -Pit.Half - 0.3f, report);
            Assert.Less(m.Max.z, Pit.Half + 0.3f, report);
            Assert.Greater(m.Min.y, Pit.Bottom - 0.3f, "nor under its floor: " + report);
            Assert.AreEqual(0f, _volume.DensityAt(new Vector3(3.5f, 2f, 0f)), "none inside the ground beside the pit");
        }

        [Test]
        public void HotSmokeThrownUp_ClimbsOutOfThePit()
        {
            SmokeVolume.Solids = new Pit();
            Smoke(new Vector3(0f, 1.8f, 0f), 1.5f, 1.6f, 0.7f, 8f, Vector3.up * 3f); // as a blast throws it
            Run(5f);
            var m = _volume.Measure();
            Assert.Greater(m.Max.y, Pit.Top + 0.5f, $"its top is at {m.Max.y:0.0} m, the rim at {Pit.Top} m");
            Assert.AreEqual(0f, _volume.DensityAt(new Vector3(3.5f, 2f, 0f)), "and none inside the ground");
        }

        // ---------------------------------------------------------------- pushed by a blast, by a body

        [Test]
        public void ABlast_ThrowsTheSmokeOutwards()
        {
            float Spread(bool blast)
            {
                Smoke(Middle, 0.5f, 0f, 0.8f);
                Run(0.5f);
                if (blast) Run(0.1f, () => _volume.Add(Middle, 2.5f, Vector3.zero, 0f, 0f, 0f, 8f, Color.black));
                Run(1f);
                var m = _volume.Measure();
                return (m.Max - m.Min).magnitude;
            }

            var calm = Spread(false);
            TearDown();
            SetUp();
            var blasted = Spread(true);
            Assert.Greater(blasted, calm * 1.3f, $"the cloud is {calm:0.0} m across left alone, {blasted:0.0} m after a blast in its middle");
        }

        [Test]
        public void AMovingBody_TakesSmokeWithIt()
        {
            float Carried(bool body)
            {
                Smoke(Middle, 0.5f, 0f, 1f);
                Run(0.5f);
                var start = _volume.Measure().Centre.x;
                var t = 0f;
                Run(1.5f, () =>
                {
                    t += Frame;
                    if (body) _volume.Add(Middle + Vector3.right * (-1.5f + 3f * t / 1.5f), 0.7f, Vector3.right * 2f, 0f, 0f, 1f, 0f, Color.black);
                });
                return _volume.Measure().Centre.x - start;
            }

            var alone = Carried(false);
            TearDown();
            SetUp();
            var pushed = Carried(true);
            Assert.Greater(pushed, alone + 0.15f, $"the smoke's middle moves {alone:0.00} m by itself, {pushed:0.00} m with a body walking through it");
        }

        // ---------------------------------------------------------------- appearing and going

        [Test]
        public void APuff_Swells_ItDoesNotAppearWhole()
        {
            _volume.Haze = 0f;
            _volume.AddPuff(Middle, 0.8f, Vector3.zero, 2f, 0f, 0.3f, Color.gray);
            Run(0.12f);
            var early = _volume.Measure();
            Run(1f);
            var whole = _volume.Measure();
            Assert.Greater(early.Mass, 0f, "it has begun");
            Assert.Less(early.Mass, whole.Mass * 0.5f, $"{early.Mass:0.000} of {whole.Mass:0.000} is there after an eighth of a second");
            Assert.Less((early.Max - early.Min).magnitude, (whole.Max - whole.Min).magnitude, "and it is smaller");
        }

        [Test]
        public void ThinSmoke_FadesAway_WithoutAJump()
        {
            Smoke(Middle, 0.3f, 0f, 0.6f, 0.2f); // thinner than the haze threshold: smoke that has all but mixed away
            Run(0.3f);
            var last = _volume.Measure().Thickest;
            Assert.Greater(last, 0f);
            Assert.Less(last, _volume.Haze, "thin smoke");
            var first = last;
            var gone = -1f;
            for (var t = 0f; t < 12f && gone < 0f; t += 0.25f)
            {
                Run(0.25f);
                var now = _volume.Measure().Thickest;
                Assert.LessOrEqual(now, last * 1.15f + 1e-4f, "it does not thicken (but for the little the air squeezes it)");
                Assert.LessOrEqual(last - now, first * 0.5f, $"no jump: {last:0.0000} → {now:0.0000} in a quarter of a second");
                last = now;
                if (now <= 0f) gone = t;
            }

            Assert.GreaterOrEqual(gone, 0f, "it is gone within twelve seconds");
        }

        // ---------------------------------------------------------------- no smoke, no work

        [Test]
        public void WithNoSmoke_NothingIsComputed_AndWhenTheSmokeHasGoneItStopsAgain()
        {
            Run(1f);
            Assert.AreEqual(0, _volume.Steps, "no smoke yet: not a step");
            Assert.IsFalse(_volume.Awake_);
            Assert.IsFalse(_volume.HasSmoke);

            BillowWind.Set(new Vector3(5f, 0f, 0f));
            Smoke(Middle, 0.3f, 0f, 0.6f, 2f);
            Assert.IsTrue(_volume.Awake_);
            Assert.Greater(_volume.Steps, 0);
            for (var t = 0f; t < 40f && _volume.Awake_; t += 1f) Run(1f);
            Assert.IsFalse(_volume.Awake_, "the wind has taken the smoke: asleep again");
            var steps = _volume.Steps;
            Run(1f);
            Assert.AreEqual(steps, _volume.Steps, "and not a step more");
        }

        [Test]
        public void OnlyTheAirRoundTheSmoke_IsComputed()
        {
            Smoke(Middle, 0.5f, 0f, 0.5f);
            Run(1f);
            var (min, max) = _volume.Region;
            var blocks = (max.x - min.x) * (max.y - min.y) * (max.z - min.z);
            Assert.Greater(blocks, 0);
            Assert.LessOrEqual(blocks, 27, $"a puff a metre across keeps {blocks} of the window's {6 * 5 * 6} blocks busy");
        }

        // ---------------------------------------------------------------- the window follows the viewer

        private static readonly Vector3[] Jumps =
        {
            new Vector3(0f, 0f, 30f), new Vector3(0f, 0f, -30f), new Vector3(0f, 20f, 0f), new Vector3(0f, -20f, 0f), new Vector3(30f, 0f, 0f), new Vector3(-30f, 20f, 30f),
        };

        [Test]
        public void WhenTheViewerJumpsFarAway_TheSmokeLeftBehindIsDropped_AndNewSmokeCanBeMade([ValueSource(nameof(Jumps))] Vector3 jump)
        {
            Smoke(Middle, 0.5f, 0f);
            Assert.Greater(_volume.Measure().Mass, 0f);
            _viewer.transform.position += jump; // further than the window is wide: none of the smoke is in it any more
            Run(1.5f);                           // (an error logged by a step fails the test)
            Assert.AreEqual(0f, _volume.Measure().Mass, "the smoke left behind is out of the window");
            Assert.IsFalse(_volume.HasSmoke);
            Assert.IsFalse(_volume.Awake_, "nothing to simulate: asleep");
            var there = Middle + jump;
            Smoke(there, 0.5f, 0f);
            var m = _volume.Measure();
            Assert.Greater(m.Mass, 0f, "smoke where the viewer is now");
            Assert.Less((m.Centre - there).magnitude, 0.5f);
        }

        private static readonly Vector3[] Walks =
        {
            new Vector3(3.1f, 0f, 0f), new Vector3(-4f, 0f, 0f), new Vector3(0f, 0f, 4f), new Vector3(4f, 0f, -4f), new Vector3(0f, -3.5f, 0f),
        };

        [Test]
        public void WhenTheViewerWalksOn_TheSmokeStaysWhereItWasInTheWorld([ValueSource(nameof(Walks))] Vector3 walk)
        {
            _volume.Haze = 0f;
            Smoke(Middle, 0.5f, 0f, 1f);
            Run(0.5f);
            var before = _volume.Measure();
            var (min0, max0) = _volume.Region;
            _viewer.transform.position += walk; // more than a block and a half: the window moves, the smoke is still well inside it
            Run(1f);
            var after = _volume.Measure();
            var (min1, max1) = _volume.Region;
            var report = $"mass {before.Mass:0.000} → {after.Mass:0.000}, middle {before.Centre} → {after.Centre}, blocks {min0}..{max0} → {min1}..{max1}";
            Debug.Log("[SmokeWalk] " + walk + ": " + report);
            Assert.AreNotEqual(min0, min1, "the window has moved: " + report);
            Assert.That(after.Mass / before.Mass, Is.InRange(0.85f, 1.1f), report);
            Assert.Less((after.Centre - before.Centre).magnitude, 0.3f, report);
            Assert.Less(Mathf.Abs((after.Max - after.Min).x - (before.Max - before.Min).x), 0.8f, "as wide as it was: " + report);
            Assert.Less(Mathf.Abs((after.Max - after.Min).z - (before.Max - before.Min).z), 0.8f, report);
        }

        [Test]
        public void ABodyOrABlastInCleanAir_DoesNotWakeTheGas([Values(0f, 6f)] float radial)
        {
            Run(1f, () => _volume.Add(Middle, 0.6f, Vector3.right * 3f, 0f, 0f, 1f, radial, Color.black));
            Assert.IsFalse(_volume.Awake_, "no smoke: a body walking about, a blast, compute nothing");
            Assert.AreEqual(0, _volume.Steps);
            Assert.IsFalse(_volume.HasSmoke);
        }

        private static readonly Vector3[] FarAway = { new Vector3(20f, 4f, 0f), new Vector3(0f, 4f, -25f), new Vector3(0f, 30f, 0f), new Vector3(-15f, 4f, 15f) };

        [Test]
        public void SmokeTooFarFromTheViewerToBeInTheWindow_DoesNotWakeTheGas([ValueSource(nameof(FarAway))] Vector3 at)
        {
            _volume.AddPuff(at, 0.8f, Vector3.zero, 2f, 0f, 0.3f, Color.gray);
            Run(2f, () => _volume.Add(at, 0.6f, Vector3.zero, 6f * Frame, 0.5f, 0.3f, 0f, Color.gray));
            Assert.IsFalse(_volume.Awake_, "a fire burning out of the window is not simulated: nothing wakes for it");
            Assert.AreEqual(0, _volume.Steps);
        }

        [Test]
        public void SmokeTooFarAway_DoesNotKeepTheGasAwake_WhenTheNearSmokeHasGone()
        {
            BillowWind.Set(new Vector3(5f, 0f, 0f));
            var far = new Vector3(0f, 4f, 25f);
            Smoke(Middle, 0.3f, 0f, 0.6f, 2f);
            Assert.IsTrue(_volume.Awake_);
            for (var t = 0f; t < 40f && _volume.Awake_; t += 1f) Run(1f, () => _volume.Add(far, 0.6f, Vector3.zero, 6f * Frame, 0.5f, 0.3f, 0f, Color.gray));
            Assert.IsFalse(_volume.Awake_, "the near smoke has blown away; the far fire goes on, and the gas sleeps");
        }

        // ---------------------------------------------------------------- however fast the frames come

        /// <summary>Forty fires at once, for half a second, at a frame rate: how much smoke there is afterwards.</summary>
        private float FortyFires(float frame)
        {
            _volume.Haze = 0f;
            Run(0.5f, () =>
            {
                for (var i = 0; i < 40; i++)
                    _volume.Add(new Vector3(-3.5f + i % 8, 3f + i / 8 * 0.9f, i % 3 - 1f), 0.4f, Vector3.zero, 4f * frame, 0.2f, 0.3f, 0f, Color.gray);
            }, frame);
            Run(0.25f);
            return _volume.Measure().Mass;
        }

        [TestCase(60)]
        [TestCase(144)]
        [TestCase(240)]
        public void ManySourcesAtOnce_MakeAsMuchSmoke_AtAnyFrameRate(int fps)
        {
            var slow = FortyFires(1f / 24f);
            TearDown();
            SetUp();
            var fast = FortyFires(1f / fps);
            Assert.Greater(slow, 0.5f);
            Assert.That(fast / slow, Is.InRange(0.85f, 1.15f), $"forty fires make {slow:0.00} of smoke at 24 frames a second, {fast:0.00} at {fps}");
        }

        /// <summary>Thirty puffs at once: how much smoke there is when they have swollen.</summary>
        private float ThirtyPuffs(float frame)
        {
            _volume.Haze = 0f;
            for (var i = 0; i < 30; i++)
                _volume.AddPuff(new Vector3(-3.5f + i % 8, 3f + i / 8 * 1.2f, i % 3 - 1f), 0.5f, Vector3.zero, 1.5f, 0f, 0.3f, Color.gray);
            Run(1f, null, frame);
            return _volume.Measure().Mass;
        }

        [TestCase(60)]
        [TestCase(144)]
        [TestCase(240)]
        public void ManyPuffsAtOnce_AllArrive_AtAnyFrameRate(int fps)
        {
            var slow = ThirtyPuffs(1f / 24f);
            TearDown();
            SetUp();
            var fast = ThirtyPuffs(1f / fps);
            Assert.Greater(slow, 0.5f);
            Assert.That(fast / slow, Is.InRange(0.85f, 1.15f), $"thirty puffs make {slow:0.00} of smoke at 24 frames a second, {fast:0.00} at {fps}");
        }

        // ---------------------------------------------------------------- another ground

        /// <summary>Ground everywhere beyond a plane across x.</summary>
        private sealed class Wall : ISmokeSolids
        {
            private readonly float _from;
            public Wall(float from) => _from = from;
            public int Version => 1;

            public void Fill(NativeArray<byte> cells, Vector3 origin, Vector3Int size, float cell)
            {
                for (var z = 0; z < size.z; z++)
                for (var y = 0; y < size.y; y++)
                for (var x = 0; x < size.x; x++)
                    cells[(z * size.y + y) * size.x + x] = origin.x + (x + 0.5f) * cell > _from ? (byte)255 : (byte)0;
            }
        }

        [TestCase("none")]
        [TestCase("a wall further off")]
        [TestCase("a wall further off, then none")]
        public void WhenTheGroundIsReplacedByAnother_TheSmokeFollowsTheNewOne(string then)
        {
            _volume.Haze = 0f; // (how far the thinnest of it has got is what is measured)
            void Blow() => Run(1.5f, () => _volume.Add(Middle, 0.6f, Vector3.right * 4f, 6f * Frame, 0f, 0.8f, 0f, Color.gray));

            SmokeVolume.Solids = new Wall(1f);
            Blow();
            Assert.Less(_volume.Measure().Max.x, 1.3f, "a wall at 1 m stops the smoke blown at it");
            if (then != "none")
            {
                SmokeVolume.Solids = new Wall(2f); // (counts its changes from the same number as the first)
                Blow();
                var reached = _volume.Measure().Max.x;
                Assert.Greater(reached, 1.7f, "the first wall has gone");
                Assert.Less(reached, 2.3f, "and the second stops the smoke");
            }

            if (then != "a wall further off")
            {
                SmokeVolume.Solids = null;
                Blow();
                Blow();
                Assert.Greater(_volume.Measure().Max.x, 2.6f, "no ground: the smoke goes on");
            }
        }
    }
}
