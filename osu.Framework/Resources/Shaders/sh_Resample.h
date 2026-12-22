#ifndef RESAMPLE_H
#define RESAMPLE_H

#include "sh_TextureWrapping.h"

highp float catmullRomWeight(highp float x)
{
    highp float ax = abs(x);

    if (ax < 1.0)
        return 1.5 * ax * ax * ax - 2.5 * ax * ax + 1.0;

    if (ax < 2.0)
        return -0.5 * ax * ax * ax + 2.5 * ax * ax - 4.0 * ax + 2.0;

    return 0.0;
}

highp float lanczos2Weight(highp float x)
{
    highp float ax = abs(x);

    if (ax < 1e-5)
        return 1.0;

    if (ax >= 2.0)
        return 0.0;

    highp float pix = 3.141592653589793 * ax;
    return (sin(pix) / pix) * (sin(pix * 0.5) / (pix * 0.5));
}

highp float resampleWeight(highp float x, int kernel)
{
    if (kernel == 2)
        return lanczos2Weight(x);

    return catmullRomWeight(x);
}

int wrapTexel(int coord, int mode, int rangeMin, int rangeMax)
{
    int range = max(rangeMax - rangeMin, 1);

    if (mode == 1)
        return clamp(coord, rangeMin, rangeMax - 1);

    if (mode == 3)
    {
        int wrapped = (coord - rangeMin) % range;
        if (wrapped < 0)
            wrapped += range;
        return wrapped + rangeMin;
    }

    return clamp(coord, rangeMin, rangeMax - 1);
}

lowp vec4 fetchWrappedTexel(texture2D resampleTexture, sampler resampleSampler, ivec2 texel, ivec2 texSize, vec4 texRect)
{
    ivec2 rectMin = ivec2(floor(texRect.xy * vec2(texSize) + vec2(0.5)));
    ivec2 rectMax = ivec2(floor(texRect.zw * vec2(texSize) + vec2(0.5)));
    rectMax = max(rectMax, rectMin + ivec2(1));

    if ((g_WrapModeS == 2 && (texel.x < rectMin.x || texel.x >= rectMax.x)) ||
        (g_WrapModeT == 2 && (texel.y < rectMin.y || texel.y >= rectMax.y)))
        return vec4(0.0);

    ivec2 wrapped = ivec2(
        wrapTexel(texel.x, g_WrapModeS, rectMin.x, rectMax.x),
        wrapTexel(texel.y, g_WrapModeT, rectMin.y, rectMax.y));

    wrapped = clamp(wrapped, ivec2(0), texSize - ivec2(1));
    return texelFetch(sampler2D(resampleTexture, resampleSampler), wrapped, 0);
}

lowp vec4 resampleTexture(vec2 wrappedCoord, vec4 texRect, texture2D resampleTexture, sampler resampleSampler, int kernel)
{
    if (g_WrapModeS == 2 && (wrappedCoord.x < texRect[0] || wrappedCoord.x > texRect[2]) ||
        g_WrapModeT == 2 && (wrappedCoord.y < texRect[1] || wrappedCoord.y > texRect[3]))
        return vec4(0.0);

    ivec2 texSize = textureSize(sampler2D(resampleTexture, resampleSampler), 0);
    highp vec2 pixel = wrappedCoord * vec2(texSize) - vec2(0.5);
    highp vec2 base = floor(pixel);
    highp vec2 f = pixel - base;

    lowp vec4 result = vec4(0.0);
    highp float weightSum = 0.0;

    for (int y = -1; y <= 2; y++)
    {
        highp float wy = resampleWeight(float(y) - f.y, kernel);

        for (int x = -1; x <= 2; x++)
        {
            highp float wx = resampleWeight(float(x) - f.x, kernel);
            highp float weight = wx * wy;
            result += weight * fetchWrappedTexel(resampleTexture, resampleSampler, ivec2(base) + ivec2(x, y), texSize, texRect);
            weightSum += weight;
        }
    }

    if (abs(weightSum) > 1e-5)
        result /= weightSum;

    return clamp(result, vec4(0.0), vec4(1.0));
}

lowp vec4 wrappedResampler(vec2 wrappedCoord, vec4 texRect, texture2D wrapTexture, sampler wrapSampler, int kernel)
{
    return resampleTexture(wrappedCoord, texRect, wrapTexture, wrapSampler, kernel);
}

#endif
