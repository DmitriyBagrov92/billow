// Billow — draws the gas by marching rays through it.
// Each pixel's ray is marched through the smoke's density inside the box where there is smoke, picking up the light
// that reaches each point (worked out on the grid by BillowGas.compute) and losing what the smoke hides.
//
// Pass 0 "Box": the box round the smoke, drawn among the transparent things. On its own it marches the smoke at full
// resolution (works with no setup, costs most). With BillowVolumeFeature in the renderer, pass 1 "March" has already
// marched it at a fraction of the resolution before the picture was begun, and the box only lays that over the
// picture (BILLOW_COMPOSITE) — each pixel taking the low-resolution texels that lie at its own depth, so there is no
// halo round what stands in the smoke. No extra render pass is made over the finished picture (on tile-based GPUs
// that would cost a store and reload of the whole frame).
Shader "Hidden/Billow/Volume"
{
    SubShader
    {
        Tags { "Queue" = "Transparent+100" "RenderType" = "Transparent" "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

        TEXTURE3D(_BillowSmoke);
        TEXTURE3D(_BillowLight);
        TEXTURE3D(_BillowOccupancy);   // where there is smoke at all: a texel a metre
        SAMPLER(sampler_linear_clamp);
        SAMPLER(sampler_point_clamp);
        float3 _BillowOrigin, _BillowExtent;         // the window, world space
        float3 _BillowRegionMin, _BillowRegionMax;   // where there is smoke, world space
        float _BillowSkip;
        float _BillowExtinction, _BillowStep, _BillowMaxSteps, _BillowPhase, _BillowExposure;
        float3 _BillowSunDir, _BillowSunColour;
        float3 _BillowNeutral, _BillowWarm;          // the smoke's colour at warmth 0 and 1

        float BillowHG(float c, float g)
        {
            float g2 = g * g;
            return (1.0 - g2) / (4.0 * 3.14159 * pow(max(1e-3, 1.0 + g2 - 2.0 * g * c), 1.5));
        }

        // The smoke along a ray from the eye, up to `reach` metres: premultiplied light, and how much it hides.
        half4 BillowMarch(float3 eye, float3 dir, float reach, float2 pixel)
        {
            float3 inv = 1.0 / (abs(dir) < 1e-6 ? 1e-6 : dir);
            float3 t0 = (_BillowRegionMin - eye) * inv, t1 = (_BillowRegionMax - eye) * inv;
            float3 tmin3 = min(t0, t1), tmax3 = max(t0, t1);
            float tNear = max(max(tmin3.x, tmin3.y), max(tmin3.z, 0.0));
            float tFar = min(min(min(tmax3.x, tmax3.y), tmax3.z), reach);
            if (tFar <= tNear) return 0;

            // Through empty air in half-metre strides (the occupancy grid, read smoothly, is zero only where there is no
            // smoke within half a metre); through smoke in fine steps.
            float jitter = frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
            float t = tNear + _BillowStep * jitter;
            float through = 1.0;
            float3 light = 0;
            float phaseSun = lerp(1.0, BillowHG(dot(dir, _BillowSunDir), _BillowPhase) * 4.0 * 3.14159, 0.7);
            for (int s = 0; s < (int)_BillowMaxSteps && t < tFar; s++)
            {
                float3 uvw = (eye + dir * t - _BillowOrigin) / _BillowExtent;
                if (SAMPLE_TEXTURE3D_LOD(_BillowOccupancy, sampler_linear_clamp, uvw, 0).r <= 0.0)
                {
                    t += _BillowSkip; // a whole number of fine steps: every ray keeps its own phase, no bands
                    continue;
                }

                float dt = min(_BillowStep, tFar - t);
                float4 smoke = SAMPLE_TEXTURE3D_LOD(_BillowSmoke, sampler_linear_clamp, uvw, 0);
                if (smoke.r > 0.002)
                {
                    float4 l = max(SAMPLE_TEXTURE3D_LOD(_BillowLight, sampler_linear_clamp, uvw, 0), 0.0);
                    float seg = exp(-smoke.r * _BillowExtinction * dt);
                    // the smoke's own colour: how bright, and how far from grey towards earth
                    float3 colour = lerp(_BillowNeutral, _BillowWarm, saturate(smoke.a / smoke.r)) * (smoke.b / smoke.r);
                    light += through * (1.0 - seg) * (_BillowSunColour * (phaseSun * l.a) + l.rgb) * colour;
                    through *= seg;
                    if (through < 0.01) break;
                }

                t += _BillowStep;
            }

            // (never a number the picture cannot take: what is drawn here goes through the bloom)
            light = min(max(light * _BillowExposure, 0.0), 64.0);
            return half4(light, saturate(1.0 - through));
        }

        float BillowEyeDepth(float2 uv)
        {
            return LinearEyeDepth(SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, sampler_point_clamp, uv, 0).r, _ZBufferParams);
        }

        TEXTURE2D(_BillowLow);
        float4 _BillowLowSize; // xy size, zw 1 / size

        // The low-resolution march at a pixel of the picture.
        half4 BillowComposite(float2 uv)
        {
            // No smoke in any of the four low-resolution texels round this pixel: nothing to lay over it.
            half4 smooth = SAMPLE_TEXTURE2D_LOD(_BillowLow, sampler_linear_clamp, uv, 0);
            if (smooth.a <= 0.0) return 0;

            // The four texels, and the scene's depth where each of them was marched.
            float2 at = uv * _BillowLowSize.xy - 0.5;
            float2 base = floor(at);
            float2 uv00 = (base + 0.5) * _BillowLowSize.zw;
            float2 uv10 = uv00 + float2(_BillowLowSize.z, 0.0);
            float2 uv01 = uv00 + float2(0.0, _BillowLowSize.w);
            float2 uv11 = uv00 + _BillowLowSize.zw;
            float depth = BillowEyeDepth(uv);
            float4 away = abs(float4(BillowEyeDepth(uv00), BillowEyeDepth(uv10), BillowEyeDepth(uv01), BillowEyeDepth(uv11)) - depth);
            // All four at this pixel's own depth: blend them. Otherwise an edge runs through here: take the one that is.
            if (all(away < 0.03 * depth)) return smooth;
            float2 best = uv00;
            float least = away.x;
            if (away.y < least) { least = away.y; best = uv10; }
            if (away.z < least) { least = away.z; best = uv01; }
            if (away.w < least) { best = uv11; }
            return SAMPLE_TEXTURE2D_LOD(_BillowLow, sampler_point_clamp, best, 0);
        }

        struct BillowScreen
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        BillowScreen BillowScreenVert(uint id : SV_VertexID)
        {
            BillowScreen o;
            o.positionCS = GetFullScreenTriangleVertexPosition(id);
            o.uv = GetFullScreenTriangleTexCoord(id);
            return o;
        }
        ENDHLSL

        Pass
        {
            Name "Box"
            Tags { "LightMode" = "UniversalForward" }
            Cull Front      // the far faces: drawn whether the camera is outside the box or inside
            ZTest Always
            ZWrite Off
            Blend One OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_local _ BILLOW_COMPOSITE

            struct V
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
            };

            V Vert(float4 positionOS : POSITION)
            {
                V o;
                o.positionWS = TransformObjectToWorld(positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                return o;
            }

            half4 Frag(V i) : SV_Target
            {
            #if defined(BILLOW_COMPOSITE)
                half4 low = BillowComposite(GetNormalizedScreenSpaceUV(i.positionCS));
                clip(low.a + low.r + low.g + low.b - 1e-5);
                return low;
            #else
                float3 dir = normalize(i.positionWS - _WorldSpaceCameraPos);
                float sceneEye = BillowEyeDepth(GetNormalizedScreenSpaceUV(i.positionCS));
                return BillowMarch(_WorldSpaceCameraPos, dir, sceneEye / max(1e-3, dot(dir, -UNITY_MATRIX_V[2].xyz)), i.positionCS.xy);
            #endif
            }
            ENDHLSL
        }

        Pass
        {
            Name "March"
            // Its own light mode: URP draws a pass without one as "SRPDefaultUnlit" for every renderer that uses the
            // shader — this pass, a full-screen one without blending, would then wipe the picture when the box is drawn.
            Tags { "LightMode" = "BillowMarch" }
            Cull Off
            ZTest Always
            ZWrite Off
            Blend Off

            HLSLPROGRAM
            #pragma vertex BillowScreenVert
            #pragma fragment Frag

            half4 Frag(BillowScreen i) : SV_Target
            {
                float raw = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, sampler_point_clamp, i.uv, 0).r;
                float3 world = ComputeWorldSpacePosition(i.uv, raw, UNITY_MATRIX_I_VP);
                float3 to = world - _WorldSpaceCameraPos;
                float reach = length(to);
                return BillowMarch(_WorldSpaceCameraPos, to / max(reach, 1e-4), reach, i.positionCS.xy);
            }
            ENDHLSL
        }
    }

    FallBack Off
}
