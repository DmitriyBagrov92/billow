// Billow clouds — drawn by marching rays through the layer, the way the smoke is drawn.
//
// Pass 0 "March": before the picture is begun, every pixel of a small texture (a fraction of the screen) marches its
// ray through the cloud layer: in long strides through clear air, in fine steps through cloud, picking up sunlight
// (a short march toward the sun gives each step its shade) and the sky's light, and losing what the cloud hides.
// Pass 1 "Composite": after the sky, a full-screen triangle at the far plane lays that over the sky only — whatever
// stands in front (the ground, the city) keeps its pixels, so the clouds need no depth of their own.
Shader "Hidden/Billow/Clouds"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "BillowCloudsCommon.hlsl"

        float3 _CloudSunDir, _CloudSunColour;
        float3 _CloudSkyTop, _CloudSkyBottom;
        float _CloudPhase, _CloudBack, _CloudSteps, _CloudFade, _CloudReach, _CloudExposure;
        float _CloudDarken;
        float4 _CloudFlash;               // xyz world position, w strength
        float3 _CloudFlashColour;
        float _CloudCompositeDistance;      // metres; 0 = the far plane (the sky only)

        struct Screen
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Screen ScreenVert(uint id : SV_VertexID)
        {
            Screen o;
            o.positionCS = GetFullScreenTriangleVertexPosition(id, UNITY_RAW_FAR_CLIP_VALUE);
            o.uv = GetFullScreenTriangleTexCoord(id);
            return o;
        }

        // Sunlight reaching p through the cloud toward the sun (four steps, each twice the last).
        float SunThrough(float3 p, float3 eye)
        {
            float depth = 0, step = 60, t = 30;
            [unroll] for (int k = 0; k < 4; k++)
            {
                depth += CloudAt(p + _CloudSunDir * t, eye, false) * step;
                t += step * 1.5;
                step *= 2;
            }
            float e = depth * _CloudDensity;
            // light scattered many times inside a cloud goes further than the first time (Wrenninge's octaves): a thick
            // cloud is bright on its sunny side and grey, not black, in its heart
            return (exp(-e) + 0.6 * exp(-e * 0.4) + 0.36 * exp(-e * 0.16)) / 1.96;
        }

        half4 CloudMarch(float3 eye, float3 dir, float2 pixel)
        {
            float2 span = CloudLayerSpan(eye, dir, _CloudReach);
            if (span.y <= span.x) return 0;
            float len = span.y - span.x;
            int steps = (int)_CloudSteps;
            float fine = max(len / steps, 40.0);
            float jitter = frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
            float t = span.x + fine * jitter;
            float through = 1.0;
            float3 light = 0;
            float mu = dot(dir, _CloudSunDir);
            // forward glow round the sun (silver linings), capped: with the low sun behind a cloud the peak would blow out
            float phase = lerp(1.0, min(lerp(CloudHG(mu, _CloudPhase), CloudHG(mu, -_CloudBack), 0.25) * 4.0 * 3.14159, 4.0), 0.5);
            int clear = 4; // fine steps through clear air since the last cloud; from 4 on, stride
            [loop] for (int s = 0; s < steps * 2 && t < span.y; s++)
            {
                float3 p = eye + dir * t;
                // through clear air in strides of three steps, reading the cloud without its wisps; on meeting cloud,
                // back up and come in again in fine steps (else every ray enters at its own stride: stripes)
                if (CloudAt(p, eye, false) <= 0.0)
                {
                    t += fine * (clear >= 4 ? 3.0 : 1.0);
                    clear++;
                    continue;
                }

                if (clear >= 4)
                {
                    clear = 0;
                    t = max(span.x, t - fine * 2.0);
                    continue;
                }

                clear = 0;
                float d = CloudAt(p, eye, true);
                if (d > 0.002)
                {
                    float h = saturate((CloudHeight(p, eye) - _CloudBottom) / (_CloudTop - _CloudBottom));
                    float sun = SunThrough(p, eye);
                    // dark inside a thick cloud seen from the sunny side (the "powder" look of cumulus)
                    float powder = 1.0 - exp(-d * _CloudDensity * 400.0);
                    float4 w = CloudWeatherAt(p);
                    float dark = 1.0 - _CloudDarken * w.b;
                    float3 lum = _CloudSunColour * sun * phase * lerp(1.0, powder, 0.35) * dark
                               + lerp(_CloudSkyBottom, _CloudSkyTop, h) * (0.6 + 0.4 * dark);
                    float3 toFlash = p - _CloudFlash.xyz;
                    lum += _CloudFlashColour * _CloudFlash.w * exp(-length(toFlash) / 1500.0);
                    float seg = exp(-d * _CloudDensity * fine);
                    // far clouds fade into the sky behind them
                    float fade = exp(-t / _CloudFade);
                    light += through * (1.0 - seg) * lum * fade;
                    through = lerp(through, through * seg, fade);
                    if (through < 0.01) break;
                }

                t += fine;
            }

            light = min(max(light * _CloudExposure, 0.0), 64.0);
            return half4(light, saturate(1.0 - through));
        }
        ENDHLSL

        Pass
        {
            Name "March"
            Tags { "LightMode" = "BillowCloudsMarch" }
            Cull Off ZTest Always ZWrite Off Blend Off

            HLSLPROGRAM
            #pragma vertex ScreenVert
            #pragma fragment Frag

            half4 Frag(Screen i) : SV_Target
            {
                float3 far = ComputeWorldSpacePosition(i.uv, UNITY_RAW_FAR_CLIP_VALUE, UNITY_MATRIX_I_VP);
                float3 dir = normalize(far - _WorldSpaceCameraPos);
                return CloudMarch(_WorldSpaceCameraPos, dir, i.positionCS.xy);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Composite"
            Tags { "LightMode" = "BillowCloudsComposite" }
            Cull Off ZTest LEqual ZWrite Off
            Blend One OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma vertex CompositeVert
            #pragma fragment Frag

            TEXTURE2D(_BillowCloudsLow);

            // The triangle at the depth the clouds lie over: the far plane, or a set distance (things in the sky
            // further than that — a station — are covered too; the ground and the city in front are not).
            Screen CompositeVert(uint id : SV_VertexID)
            {
                Screen o = ScreenVert(id);
                if (_CloudCompositeDistance > 0.0)
                {
                    float4 clip = mul(UNITY_MATRIX_P, float4(0, 0, -_CloudCompositeDistance, 1));
                    o.positionCS.z = clip.z / clip.w;
                }
                return o;
            }

            half4 Frag(Screen i) : SV_Target
            {
                return SAMPLE_TEXTURE2D_LOD(_BillowCloudsLow, sampler_linear_clamp, i.uv, 0);
            }
            ENDHLSL
        }
    }

    FallBack Off
}
