#include "sh_Atmosphere.h"

void main(void)
{
    highp vec2 uv = atmosphereUv();
    highp vec2 pixel = uv * max(w_Size, vec2(1.0));
    highp float spacingX = 128.0;
    highp float height = max(w_Size.y, 1.0);
    highp float cellX = floor(pixel.x / spacingX);
    highp float riseSpeed = 82.0 * 0.35;
    highp vec3 particleGlow = vec3(0.0);
    for (int x = -1; x <= 1; x++)
    for (int lane = 0; lane < 8; lane++)
    {
        highp vec2 c = vec2(cellX + float(x), float(lane));
        highp float seed = atmosphereHash(c + 13.7);
        highp float present = step(atmosphereHash(c + 41.3), w_RisingMotion.x);
        highp float startY = mix(min(82.0, height), height, atmosphereHash(c + 7.1));
        highp float travel = mix(min(82.0, startY), startY, atmosphereHash(c + 5.3) * w_RisingAppearance.z);
        highp float distanceTravelled = mod(w_Time * riseSpeed + seed * travel, travel);
        highp float progress = distanceTravelled / travel;

        highp vec2 centre = vec2((cellX + float(x) + mix(0.25, 0.75, atmosphereHash(c + 2.8))) * spacingX,
                                 startY - distanceTravelled);
        centre.x += sin(w_Time * 1.6 + seed * 6.2831853) * w_RisingMotion.y;

        highp float randomSize = atmosphereHash(c + 23.1);
        highp float breath = sin(w_Time * 2.8 + seed * 6.2831853);
        highp float size = mix(w_RisingMotion.z, w_RisingMotion.w, randomSize) * (1.0 + breath * w_RisingAppearance.x * 0.28);
        highp float opacity = 1.0 - w_RisingAppearance.x * (0.5 - 0.5 * sin(w_Time * 2.1 + seed * 6.2831853));
        highp float lifecycleFade = smoothstep(0.0, 0.08, progress) * (1.0 - smoothstep(0.84, 1.0, progress));
        highp float glow = atmosphereParticleGlow(length(pixel - centre), size) * present * opacity * lifecycleFade;
        highp vec3 particleColour = atmosphereRandomColour(w_RisingColour.rgb, seed, w_RisingAppearance.y);
        particleGlow += particleColour * glow;
    }

    lowp vec4 colour = atmosphereSample(uv);
    colour.rgb = min(colour.rgb + particleGlow * w_RisingColour.a * w_Intensity, vec3(1.0));
    o_Colour = getRoundedColor(colour, v_TexCoord);
}
