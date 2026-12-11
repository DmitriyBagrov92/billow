#ifndef BILLOW_CLOUDS_COMMON
#define BILLOW_CLOUDS_COMMON

// Billow clouds — what a cloud is, shared by the compute (noise, weather, the shadow on the ground) and the march.
//
// A layer of air round a curved Earth, _CloudBottom.._CloudTop metres above _CloudGround. How much cloud there is,
// and what kind, comes from the weather map (r cover, g kind: 0 a thin sheet, 1 a towering storm cloud, b how dark);
// its shape from two tiling noises — billows (Perlin-Worley) eroded at the edges by finer Worley wisps. The wind
// carries all of it; the weather map's own noise drifts in time, so clouds form and dissolve as they go.

Texture3D<float4> _CloudShape;     // r Perlin-Worley, gba Worley at 2, 4, 8 times the frequency
Texture3D<float4> _CloudDetail;    // rgb Worley at three frequencies
Texture2D<float4> _CloudWeather;   // r cover, g kind, b darkness
SamplerState sampler_linear_repeat;
SamplerState sampler_linear_clamp;

float _CloudGround;                // world height of the ground the layer is measured from
float _CloudBottom, _CloudTop;     // the layer, metres above the ground
float _CloudShapeScale, _CloudDetailScale; // metres per tile of the two noises
float _CloudDetailErode;
float4 _CloudWeatherRect;          // xy world min, zw 1 / size
float3 _CloudOffset;               // how far the wind has carried the clouds, metres
float _CloudDensity;               // extinction per metre of the thickest cloud

#define BILLOW_EARTH 6360000.0

float CloudRemap(float v, float a, float b, float c, float d)
{
    return c + (v - a) / (b - a) * (d - c);
}

// Height above the ground at world point p, on the curved Earth below the camera's column.
float CloudHeight(float3 p, float3 eye)
{
    float3 centre = float3(eye.x, _CloudGround - BILLOW_EARTH, eye.z);
    return length(p - centre) - BILLOW_EARTH;
}

float4 CloudWeatherAt(float3 p)
{
    float2 uv = (p.xz - _CloudOffset.xz - _CloudWeatherRect.xy) * _CloudWeatherRect.zw;
    return _CloudWeather.SampleLevel(sampler_linear_clamp, uv, 0);
}

// The cloud's profile over the layer's height (0 bottom, 1 top) for its kind: sheets are thin and low, storm clouds
// fill the layer; all are rounded at the bottom and thin out at their top.
float CloudProfile(float h, float kind)
{
    float top = lerp(0.22, 1.0, kind);
    float bottom = saturate(CloudRemap(h, 0.0, 0.08, 0.0, 1.0));
    float upper = saturate(CloudRemap(h, top * 0.55, top, 1.0, 0.0));
    return bottom * upper;
}

// How thick the cloud is at p (0..1); detail erodes its edges into wisps (off for the light and shadow marches).
// (One way out, no early returns: Metal's compiler warns of "potentially uninitialized" values otherwise.)
float CloudAt(float3 p, float3 eye, bool detail)
{
    float hm = CloudHeight(p, eye);
    float h = (hm - _CloudBottom) / (_CloudTop - _CloudBottom);
    float base = 0.0;
    if (h > 0.0 && h < 1.0)
    {
        float4 w = CloudWeatherAt(p);
        float profile = CloudProfile(h, w.g);
        if (w.r > 0.002 && profile > 0.0)
        {
            float3 q = (p - _CloudOffset) / _CloudShapeScale;
            float4 s = _CloudShape.SampleLevel(sampler_linear_repeat, q, 0);
            float low = dot(s.gba, float3(0.625, 0.25, 0.125));
            base = CloudRemap(s.r, low - 1.0, 1.0, 0.0, 1.0) * profile;
            base = saturate(CloudRemap(base, 1.0 - w.r, 1.0, 0.0, 1.0));
            if (detail && base > 0.0)
            {
                float3 dq = (p - _CloudOffset * 1.4) / _CloudDetailScale;
                float3 d = _CloudDetail.SampleLevel(sampler_linear_repeat, dq, 0).rgb;
                float fine = dot(d, float3(0.625, 0.25, 0.125));
                // wispy at the bottom, billowy above
                fine = lerp(fine, 1.0 - fine, saturate(h * 6.0));
                base = saturate(CloudRemap(base, fine * _CloudDetailErode, 1.0, 0.0, 1.0));
            }
        }
    }

    return base;
}

// Where a ray from the eye is inside the layer: [near, far], far < near when it never is.
float2 CloudLayerSpan(float3 eye, float3 dir, float reach)
{
    float3 centre = float3(eye.x, _CloudGround - BILLOW_EARTH, eye.z);
    float3 o = eye - centre;
    float b = dot(o, dir);
    float c0 = dot(o, o);
    float rIn = BILLOW_EARTH + _CloudBottom, rOut = BILLOW_EARTH + _CloudTop;
    float hIn = b * b - (c0 - rIn * rIn);
    float hOut = b * b - (c0 - rOut * rOut);
    float sIn = sqrt(max(hIn, 0.0));
    float sOut = sqrt(max(hOut, 0.0));
    float eyeH = sqrt(c0) - BILLOW_EARTH;
    // leaving through the bottom shell going down (in front of the eye), else through the top one
    float downOut = (hIn > 0.0 && -b - sIn > 0.0) ? -b - sIn : -b + sOut;
    float near = 0.0, far = -1.0;
    if (hOut >= 0.0)
    {
        if (eyeH < _CloudBottom)
        {
            // below the layer: from the bottom shell up to the top shell
            near = -b + sIn;
            far = hIn >= 0.0 ? -b + sOut : -1.0;
        }
        else if (eyeH < _CloudTop)
        {
            near = 0.0;
            far = downOut;
        }
        else
        {
            near = -b - sOut;
            far = downOut;
        }
    }

    float2 span = float2(max(near, 0.0), min(far, reach));
    return far < 0.0 ? float2(1, 0) : span;
}

float CloudHG(float c, float g)
{
    float g2 = g * g;
    return (1.0 - g2) / (4.0 * 3.14159 * pow(max(1e-3, 1.0 + g2 - 2.0 * g * c), 1.5));
}

#endif
