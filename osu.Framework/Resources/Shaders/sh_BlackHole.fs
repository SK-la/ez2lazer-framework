#include "sh_Atmosphere.h"

void main(void)
{
    highp vec2 uv = atmosphereUv();
    highp vec2 size = max(w_Size, vec2(1.0));
    highp float aspect = size.x / size.y;
    highp float minimumDimension = min(size.x, size.y);
    highp float radius = w_BlackHole.x / minimumDimension;
    lowp vec4 colour = atmosphereSample(uv);

    if (radius > 0.0)
    {
        highp vec2 delta = (uv - vec2(0.5)) * vec2(aspect, 1.0);
        highp float distanceToCentre = length(delta);
        highp vec2 direction = delta / max(distanceToCentre, 0.0001);

        // Bend nearby light away from the event horizon while leaving distant pixels untouched.
        highp float lensFade = 1.0 - smoothstep(radius * 1.1, radius * 4.0, distanceToCentre);
        highp float lens = w_BlackHole.w * radius * radius / max(distanceToCentre, radius) * lensFade * w_Intensity;
        highp float bend = w_BlackHole.w * 0.6 * radius / max(distanceToCentre, radius) * lensFade * w_Intensity;
        highp float bendSin = sin(bend);
        highp float bendCos = cos(bend);
        highp vec2 bentDelta = vec2(delta.x * bendCos - delta.y * bendSin, delta.x * bendSin + delta.y * bendCos);
        highp vec2 sampleDelta = bentDelta + direction * lens;
        highp vec2 sampleUv = vec2(0.5) + sampleDelta / vec2(aspect, 1.0);
        colour = atmosphereSample(sampleUv);

        // The event horizon absorbs the captured scene but keeps its alpha unchanged.
        highp float shadow = 1.0 - smoothstep(radius * 0.82, radius * 1.08, distanceToCentre);
        colour.rgb = mix(colour.rgb, vec3(0.0), clamp(shadow * w_Intensity, 0.0, 1.0));

        // A warm, rotating accretion disc gives the black hole a readable silhouette.
        highp float diskRadius = radius + w_BlackHole.y / minimumDimension * 0.45;
        highp float diskWidth = max(w_BlackHole.y / minimumDimension, 0.5 / minimumDimension);
        highp float ring = 1.0 - smoothstep(diskWidth * 0.35, diskWidth * 1.5, abs(distanceToCentre - diskRadius));
        ring *= smoothstep(radius * 0.9, radius * 1.1, distanceToCentre);
        highp float angle = atan(delta.y, delta.x);
        highp float lensedAngle = angle + bend;
        highp float turbulence = atmosphereNoise(vec2(angle * 3.0, distanceToCentre * minimumDimension / 32.0));
        highp float variation = 0.55 + 0.45 * sin(lensedAngle * 2.0 - w_Time * 1.7 + turbulence * 3.0);
        highp float colourMix = 0.5 + 0.5 * sin(lensedAngle - w_Time * 0.9);
        highp vec3 diskColour = mix(vec3(1.0, 0.18, 0.02), vec3(1.0, 0.82, 0.25), colourMix);
        colour.rgb = min(colour.rgb + diskColour * ring * variation * w_BlackHole.z * w_Intensity, vec3(1.0));
    }

    o_Colour = getRoundedColor(colour, v_TexCoord);
}
