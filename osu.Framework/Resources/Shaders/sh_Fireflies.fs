#include "sh_Atmosphere.h"

void main(void)
{
    highp vec2 uv = atmosphereUv();
    highp vec2 pixel = uv * max(w_Size, vec2(1.0));
    highp float spacingSize = 96.0;
    highp vec2 spacing = vec2(spacingSize);
    highp vec2 cell = floor(pixel / spacing);
    highp vec2 local = fract(pixel / spacing) * spacing;
    highp vec3 particleGlow = vec3(0.0);
    for (int y = -1; y <= 1; y++)
    for (int x = -1; x <= 1; x++)
    {
        highp vec2 offset = vec2(float(x), float(y));
        highp vec2 c = cell + offset;
        highp float seed = atmosphereHash(c + 37.2);
        highp float present = step(atmosphereHash(c + 19.6), w_FireflyMotion.x);
        highp float radius = w_FireflyMotion.y;
        highp float phase = seed * 6.2831853;

        highp vec2 centre = spacing * 0.5 + radius * 0.72 * vec2(
            sin(w_Time * (0.55 + seed * 0.3) + phase),
            sin(w_Time * (0.43 + seed * 0.27) + phase * 1.7));

        highp float randomSize = atmosphereHash(c + 8.4);
        highp float breath = sin(w_Time * (1.2 + seed * 1.3) + phase);
        highp float blink = 0.35 + 0.65 * pow(0.5 + 0.5 * sin(w_Time * (0.8 + seed * 0.5) + phase * 0.73), 3.0);
        highp float opacity = mix(1.0, blink, w_FireflyAppearance.x);
        highp float size = mix(w_FireflyMotion.z, w_FireflyMotion.w, randomSize) * (1.0 + breath * w_FireflyAppearance.x * 0.22);
        highp float glow = atmosphereParticleGlow(length(local - (centre + offset * spacing)), size) * present * opacity;
        highp vec3 particleColour = atmosphereRandomColour(w_FireflyColour.rgb, seed, w_FireflyAppearance.y);
        particleGlow += particleColour * glow;
    }

    lowp vec4 colour = atmosphereSample(uv);
    colour.rgb = min(colour.rgb + particleGlow * w_FireflyColour.a * w_Intensity, vec3(1.0));
    o_Colour = getRoundedColor(colour, v_TexCoord);
}
