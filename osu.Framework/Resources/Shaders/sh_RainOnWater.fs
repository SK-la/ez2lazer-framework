#include "sh_Atmosphere.h"

highp float rippleRing(highp float distanceToImpact, highp float radius, highp float width)
{
    return 1.0 - smoothstep(width, width + 1.5, abs(distanceToImpact - radius));
}

void main(void)
{
    highp vec2 uv = atmosphereUv();
    highp vec2 pixel = uv * max(w_Size, vec2(1.0));
    highp float rippleSize = w_RainOnWater.y;
    highp float spacingSize = 96.0;
    highp vec2 spacing = vec2(spacingSize);
    highp vec2 cell = floor(pixel / spacing);
    highp float ringAmount = 0.0;
    highp float rippleHeight = 0.0;
    highp vec2 refraction = vec2(0.0);

    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            highp vec2 rippleCell = cell + vec2(float(x), float(y));
            highp float phase = w_Time * 0.55 + atmosphereHash(rippleCell + 51.7);
            highp float cycle = floor(phase);
            highp float age = fract(phase);
            highp float present = step(atmosphereHash(rippleCell + vec2(cycle, 4.9)), w_RainOnWater.x);
            highp vec2 centre = (vec2(0.2) + vec2(atmosphereHash(rippleCell + vec2(cycle, 11.2)),
                                                 atmosphereHash(rippleCell + vec2(cycle, 27.3))) * 0.6) * spacing;
            highp vec2 delta = fract(pixel / spacing) * spacing - centre - vec2(float(x), float(y)) * spacing;
            highp float distanceToImpact = length(delta);
            highp float radius = age * rippleSize;
            highp float ringWidth = max(1.5, rippleSize * (0.015 + w_RainOnWater.z * 0.05));
            highp float outerRing = rippleRing(distanceToImpact, radius, ringWidth);
            highp float middleRadius = radius - rippleSize * 0.18;
            highp float innerRadius = radius - rippleSize * 0.36;
            highp float middleRing = rippleRing(distanceToImpact, middleRadius, ringWidth) * step(rippleSize * 0.18, radius);
            highp float innerRing = rippleRing(distanceToImpact, innerRadius, ringWidth) * step(rippleSize * 0.36, radius);
            highp float fade = (1.0 - age) * present;
            outerRing *= fade;
            middleRing *= fade;
            innerRing *= fade;

            highp float wave = outerRing * 0.9 - middleRing * 0.62 + innerRing * 0.38;
            rippleHeight += wave;
            ringAmount = max(ringAmount, max(outerRing, max(middleRing, innerRing)));

            highp vec2 direction = delta / max(distanceToImpact, 1.0);
            highp float slope = outerRing * 0.9 - middleRing * 0.62 + innerRing * 0.38;
            refraction += direction * slope * w_RainOnWater.z * w_Intensity * 12.0;
        }
    }

    highp vec2 sampleUv = uv + refraction / max(w_Size, vec2(1.0));
    lowp vec4 colour = atmosphereSample(sampleUv);
    highp float amount = clamp(ringAmount * w_Intensity, 0.0, 1.0);
    highp float highlights = clamp(rippleHeight * w_Intensity, 0.0, 1.0);
    highp float troughs = clamp(-rippleHeight * w_Intensity, 0.0, 1.0);
    colour.rgb *= 1.0 - troughs * 0.2;
    colour.rgb = min(colour.rgb + vec3(0.17, 0.25, 0.29) * highlights * 0.5, vec3(1.0));
    colour.rgb = mix(colour.rgb, colour.rgb * vec3(0.9, 0.96, 0.98), amount * 0.15);
    o_Colour = getRoundedColor(colour, v_TexCoord);
}
