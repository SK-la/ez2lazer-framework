#ifndef ATMOSPHERE_H
#define ATMOSPHERE_H

#undef HIGH_PRECISION_VERTEX
#define HIGH_PRECISION_VERTEX

#include "sh_Utils.h"
#include "sh_Masking.h"

layout(location = 2) in highp vec2 v_TexCoord;

layout(std140, set = 0, binding = 0) uniform m_AtmosphereParameters
{
    highp vec2 w_Size;
    highp float w_Time;
    highp float w_Intensity;
    highp vec4 w_Heat;
    highp vec4 w_Water;
    highp vec4 w_Rain;
    highp vec4 w_Curtain;
    highp vec4 w_RisingMotion;
    highp vec4 w_RisingAppearance;
    highp vec4 w_RisingColour;
    highp vec4 w_FireflyMotion;
    highp vec4 w_FireflyAppearance;
    highp vec4 w_FireflyColour;
    highp vec4 w_RainOnWater;
    highp vec4 w_BlackHole;
    highp vec4 w_BlackHolePosition;
    highp vec4 w_BlackHoleOptions;
};

layout(set = 1, binding = 0) uniform lowp texture2D m_Texture;
layout(set = 1, binding = 1) uniform lowp sampler m_Sampler;
layout(location = 0) out vec4 o_Colour;

highp vec2 atmosphereUv()
{
    // Using the signed texture rectangle also handles framebuffer Y inversion.
    return (v_TexCoord - v_TexRect.xy) / (v_TexRect.zw - v_TexRect.xy);
}

lowp vec4 atmosphereSample(highp vec2 uv)
{
    highp vec2 halfTexel = 0.5 / vec2(textureSize(sampler2D(m_Texture, m_Sampler), 0));
    highp vec2 coord = mix(v_TexRect.xy, v_TexRect.zw, uv);
    return texture(sampler2D(m_Texture, m_Sampler), clamp(coord, min(v_TexRect.xy, v_TexRect.zw) + halfTexel, max(v_TexRect.xy, v_TexRect.zw) - halfTexel));
}

highp float atmosphereHash(highp vec2 p)
{
    p = fract(p * vec2(123.34, 345.45));
    p += dot(p, p + 34.345);
    return fract(p.x * p.y);
}

highp float atmosphereNoise(highp vec2 p)
{
    highp vec2 cell = floor(p);
    highp vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(atmosphereHash(cell), atmosphereHash(cell + vec2(1.0, 0.0)), f.x),
               mix(atmosphereHash(cell + vec2(0.0, 1.0)), atmosphereHash(cell + vec2(1.0)), f.x), f.y);
}

highp vec3 atmosphereRandomColour(highp vec3 baseColour, highp float seed, highp float variation)
{
    highp vec3 randomColour = vec3(atmosphereHash(vec2(seed, 1.0)),
                                   atmosphereHash(vec2(seed, 2.0)),
                                   atmosphereHash(vec2(seed, 3.0)));
    return mix(baseColour, randomColour, variation);
}

highp float atmosphereParticleGlow(highp float distanceToCentre, highp float size)
{
    return exp(-distanceToCentre / max(size * 0.75, 0.5));
}

#endif
