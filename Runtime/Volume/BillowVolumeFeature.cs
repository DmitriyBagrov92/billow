using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace Billow
{
    /// <summary>
    /// Marches the smoke volume at a fraction of the screen's resolution (URP, render graph) — before the picture is
    /// begun, from the depth prepass — so that the volume's box, drawn among the transparent things, only has to lay
    /// the result over the picture. Add it to the renderer: without it the box marches the smoke itself at full
    /// resolution, which costs several times more. No pass is added while there is no smoke.
    /// </summary>
    public sealed class BillowVolumeFeature : ScriptableRendererFeature
    {
        [Tooltip("The smoke is marched at 1 / this of the screen's width and height.")]
        [Range(1, 4)] public int Downscale = 3;

        private MarchPass _pass;

        public override void Create()
        {
            // Before the opaque pass: no switch of render target in the middle of the picture. (URP makes a depth
            // prepass for a pass that asks for depth this early.)
            _pass = new MarchPass { renderPassEvent = RenderPassEvent.BeforeRenderingOpaques };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            var type = renderingData.cameraData.cameraType;
            if (type != CameraType.Game && type != CameraType.SceneView) return;
            // (Told every frame, before there is smoke: the first frame of a puff is then already drawn the cheap way.)
            SmokeVolume.DrawnByFeature();
            var volume = SmokeVolume.Instance;
            if (volume == null || !volume.HasSmoke) return;
            // (Smoke behind the camera: no march, and no depth prepass for it either.)
            if (!volume.InView(renderingData.cameraData.camera)) return;
            _pass.Volume = volume;
            _pass.Downscale = Mathf.Max(1, Downscale);
            _pass.ConfigureInput(ScriptableRenderPassInput.Depth);
            renderer.EnqueuePass(_pass);
        }

        private sealed class MarchPass : ScriptableRenderPass
        {
            public SmokeVolume Volume;
            public int Downscale;

            private static readonly int LowId = Shader.PropertyToID("_BillowLow"), LowSizeId = Shader.PropertyToID("_BillowLowSize");

            private sealed class Data
            {
                public Material Material;
                public Rect Scissor;
                public bool Scissored;
            }

            public MarchPass()
            {
                profilingSampler = new ProfilingSampler("Billow smoke");
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (Volume == null || Volume.Material == null) return;
                var resources = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (!resources.cameraDepthTexture.IsValid()) return;

                var full = cameraData.cameraTargetDescriptor;
                var low = new TextureDesc(Mathf.Max(1, full.width / Downscale), Mathf.Max(1, full.height / Downscale))
                {
                    colorFormat = GraphicsFormat.R16G16B16A16_SFloat, depthBufferBits = DepthBits.None, msaaSamples = MSAASamples.None,
                    clearBuffer = true, clearColor = Color.clear, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, name = "_BillowLow",
                };
                var lowTexture = renderGraph.CreateTexture(low);
                Volume.Material.SetVector(LowSizeId, new Vector4(low.width, low.height, 1f / low.width, 1f / low.height));

                // Only the part of the screen the smoke's box covers is marched.
                var covered = Volume.ScreenRect(cameraData.camera, out var whole);
                using (var builder = renderGraph.AddRasterRenderPass<Data>("Billow march", out var data, profilingSampler))
                {
                    data.Material = Volume.Material;
                    data.Scissored = !whole;
                    data.Scissor = new Rect(covered.x * low.width, covered.y * low.height, covered.width * low.width, covered.height * low.height);
                    builder.UseTexture(resources.cameraDepthTexture);
                    builder.SetRenderAttachment(lowTexture, 0, AccessFlags.Write);
                    builder.SetGlobalTextureAfterPass(lowTexture, LowId); // the box, drawn later among the transparents, reads it
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc((Data d, RasterGraphContext context) =>
                    {
                        if (d.Scissored) context.cmd.EnableScissorRect(d.Scissor);
                        context.cmd.DrawProcedural(Matrix4x4.identity, d.Material, 1, MeshTopology.Triangles, 3);
                        if (d.Scissored) context.cmd.DisableScissorRect();
                    });
                }
            }
        }
    }
}
