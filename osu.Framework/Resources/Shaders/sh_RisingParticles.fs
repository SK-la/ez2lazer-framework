#include "sh_Weather.h"

void main(void)
{
    highp vec2 uv = weatherUv();
    highp vec2 pixel = uv * max(w_Size, vec2(1.0));
    highp vec2 spacing = vec2(128.0, 82.0);
    highp vec2 cell = floor(pixel / spacing);
    highp vec2 local = fract(pixel / spacing) * spacing;
    highp vec3 particleGlow = vec3(0.0);
    for (int y = -1; y <= 1; y++)
    for (int x = -1; x <= 1; x++)
    {
        highp vec2 offset = vec2(float(x), float(y));
        highp vec2 c = cell + offset;
        highp float seed = weatherHash(c + 13.7);
        highp float present = step(weatherHash(c + 41.3), w_RisingMotion.x);

        highp vec2 centre = vec2(mix(0.25, 0.75, weatherHash(c + 2.8)) * spacing.x,
                                 fract(weatherHash(c + 7.1) - w_Time * 0.35) * spacing.y);
        centre.x += sin(w_Time * 1.6 + seed * 6.2831853) * w_RisingMotion.y;

        highp float randomSize = weatherHash(c + 23.1);
        highp float breath = sin(w_Time * 2.8 + seed * 6.2831853);
        highp float size = mix(w_RisingMotion.z, w_RisingMotion.w, randomSize) * (1.0 + breath * w_RisingAppearance.x * 0.28);
        highp float opacity = 1.0 - w_RisingAppearance.x * (0.5 - 0.5 * sin(w_Time * 2.1 + seed * 6.2831853));
        highp float glow = weatherParticleGlow(length(local - (centre + offset * spacing)), size) * present * opacity;
        highp vec3 particleColour = weatherRandomColour(w_RisingColour.rgb, seed, w_RisingAppearance.y);
        particleGlow += particleColour * glow;
    }

    lowp vec4 colour = weatherSample(uv);
    colour.rgb = min(colour.rgb + particleGlow * w_RisingColour.a * w_Intensity, vec3(1.0));
    o_Colour = getRoundedColor(colour, v_TexCoord);
}
