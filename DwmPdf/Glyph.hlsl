// Analytic quadratic ray intersections in normalized outline coordinates.
#define D2D_INPUT_COUNT 0
#define D2D_REQUIRES_SCENE_POSITION
#include "d2d1effecthelpers.hlsli"

float4 startControl[160];
float4 endDirection[160];
float4 bandEnds;
float2 bandMap;
float2 inverseX;
float2 inverseY;
float2 offset;
float evenOdd;
float4 ink;

float coverage(float2 samplePosition)
{
    float2 p = float2(dot(samplePosition, inverseX), dot(samplePosition, inverseY)) + offset;
    int band = clamp((int)floor((p.y - bandMap.x) * bandMap.y), 0, 3);
    int begin = band == 0 ? 0 : (int)bandEnds[max(0, band - 1)];
    int winding = 0;
    [loop] for (int i = begin; i < (int)bandEnds[band]; ++i)
    {
        float2 a = startControl[i].xy, b = startControl[i].zw, c = endDirection[i].xy;
        if (p.y < a.y || p.y >= c.y) continue;
        float dy = p.y - a.y;
        float halfB = b.y - a.y;
        float discr = halfB * halfB + (a.y - 2 * b.y + c.y) * dy;
        float t = dy == 0 ? 0 : dy / (halfB + sqrt(max(0, discr)));
        float x = lerp(lerp(a.x, b.x, t), lerp(b.x, c.x, t), t);
        if (x > p.x) winding += (int)endDirection[i].z;
    }
    return evenOdd > 0 ? (winding & 1) : (winding != 0);
}

D2D_PS_ENTRY(main)
{
    float2 p = D2DGetScenePosition().xy;
    float alpha = ink.a * 0.25 * (coverage(p + float2(-0.25, -0.25)) +
        coverage(p + float2(0.25, -0.25)) + coverage(p + float2(-0.25, 0.25)) +
        coverage(p + float2(0.25, 0.25)));
    return float4(ink.rgb * alpha, alpha);
}
