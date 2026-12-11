using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace Billow
{
    /// <summary>
    /// Draws <see cref="BillowClouds"/> (URP, render graph): marches the clouds at a fraction of the screen's
    /// resolution before the picture is begun (no switch of render target in the middle of it), then, after the sky,
    /// lays them over the sky only (and whatever is further than <see cref="BillowClouds.CompositeDistance"/>).
    /// Add it to the renderer. Nothing is added while there are no clouds.
    /// </summary>
    public sealed class BillowCloudsFeature : ScriptableRendererFeature
    {
        private MarchPass _march;
        private CompositePass _composite;

        private sealed class Frame : ContextItem
        {
            public TextureHandle Low;
            public override void Reset() => Low = TextureHandle.nullHandle;
        }

        public override void Create()
        {
            _march = new MarchPass { renderPassEvent = RenderPassEvent.BeforeRenderingOpaques };
            _composite = new CompositePass { renderPassEvent = RenderPassEvent.AfterRenderingSkybox };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            var type = renderingData.cameraData.cameraType;
            if (type != CameraType.Game && type != CameraType.SceneView) return;
            var clouds = BillowClouds.Instance;
            if (!BillowClouds.Draw || clouds == null || !clouds.Ready) return;
            _march.Clouds = _composite.Clouds = clouds;
            renderer.EnqueuePass(_march);
            renderer.EnqueuePass(_composite);
        }

        private sealed class MarchPass : ScriptableRenderPass
        {
            public BillowClouds Clouds;
            private static readonly int LowId = Shader.PropertyToID("_BillowCloudsLow");

            private sealed class Data { public Material Material; }

            public MarchPass() => profilingSampler = new ProfilingSampler("Billow clouds march");

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var cameraData = frameData.Get<UniversalCameraData>();
                var full = cameraData.cameraTargetDescriptor;
                var down = Mathf.Max(1, Clouds.Downscale);
                var desc = new TextureDesc(Mathf.Max(1, full.width / down), Mathf.Max(1, full.height / down))
                {
                    colorFormat = GraphicsFormat.R16G16B16A16_SFloat, depthBufferBits = DepthBits.None, msaaSamples = MSAASamples.None,
                    clearBuffer = false, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, name = "_BillowCloudsLow",
                };
                var low = renderGraph.CreateTexture(desc);
                frameData.Create<Frame>().Low = low;
                using var builder = renderGraph.AddRasterRenderPass<Data>("Billow clouds march", out var data, profilingSampler);
                data.Material = Clouds.Material;
                builder.SetRenderAttachment(low, 0, AccessFlags.Write);
                builder.SetGlobalTextureAfterPass(low, LowId);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc((Data d, RasterGraphContext context) =>
                    context.cmd.DrawProcedural(Matrix4x4.identity, d.Material, 0, MeshTopology.Triangles, 3));
            }
        }

        private sealed class CompositePass : ScriptableRenderPass
        {
            public BillowClouds Clouds;

            private sealed class Data
            {
                public Material Material;
            }

            public CompositePass() => profilingSampler = new ProfilingSampler("Billow clouds");

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (!frameData.Contains<Frame>()) return;
                var frame = frameData.Get<Frame>();
                var resources = frameData.Get<UniversalResourceData>();
                using var builder = renderGraph.AddRasterRenderPass<Data>("Billow clouds", out var data, profilingSampler);
                data.Material = Clouds.Material;
                builder.UseTexture(frame.Low);
                builder.SetRenderAttachment(resources.activeColorTexture, 0);
                builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc((Data d, RasterGraphContext context) =>
                    context.cmd.DrawProcedural(Matrix4x4.identity, d.Material, 1, MeshTopology.Triangles, 3));
            }
        }
    }
}
