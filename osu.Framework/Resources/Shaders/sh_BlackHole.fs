#include "sh_Atmosphere.h"

void main(void)
{
    highp vec2 uv = atmosphereUv();
    highp vec2 size = max(w_Size, vec2(1.0));
    highp float aspect = size.x / size.y;
    highp float minimumDimension = min(size.x, size.y);
    highp float radius = w_BlackHole.x / minimumDimension;
    highp vec2 centre = clamp(w_BlackHolePosition.xy, vec2(0.0), vec2(1.0));
    lowp vec4 source = atmosphereSample(uv);
    lowp float originalAlpha = source.a;

    if (radius <= 0.0)
    {
        o_Colour = getRoundedColor(source, v_TexCoord);
        return;
    }

    // Trace each pixel through a compact Schwarzschild-like field and accumulate disk emission along the ray.
    highp float cameraDistance = 6.0;
    highp float focalLength = cameraDistance * radius * 0.4;
    highp float horizon = 1.0;
    highp vec3 rayPosition = vec3(0.0, 0.0, cameraDistance);
    highp vec3 rayDirection = normalize(vec3((uv - centre) * vec2(aspect, 1.0), -focalLength));
    highp float stepSize = 0.1;
    highp float diskThickness = max(w_BlackHole.y / max(w_BlackHole.x, 1.0) * 0.42, 0.012);
    highp float diskInnerRadius = horizon * 1.12;
    highp float diskOuterRadius = 5.0;
    highp float diskEdge = max(diskOuterRadius * 0.18, diskThickness * 2.0);
    highp float diskLight = 0.0;
    highp vec3 diskColour = vec3(0.0);
    bool captured = false;

    for (int i = 0; i < 100; i++)
    {
        highp float distanceSquared = dot(rayPosition, rayPosition);
        highp float distanceFromCentre = sqrt(distanceSquared);
        if (distanceFromCentre < horizon)
        {
            captured = true;
            break;
        }

        highp vec3 angularMomentum = cross(rayPosition, rayDirection);
        highp float angularMomentumSquared = dot(angularMomentum, angularMomentum);
        highp float distanceToFifth = distanceSquared * distanceSquared * distanceFromCentre;
        highp vec3 acceleration = -1.5 * angularMomentumSquared * rayPosition / max(distanceToFifth, 0.0001);
        rayDirection = normalize(rayDirection + acceleration * w_BlackHole.w * stepSize);
        rayPosition += rayDirection * stepSize;

        // The same thin disk is sampled on every crossing, producing a connected front and lensed far side.
        if (w_BlackHoleOptions.x > 0.5)
        {
        highp float diskRadius = length(vec2(rayPosition.x, rayPosition.z));
        highp float planeProfile = exp(-pow(rayPosition.y / diskThickness, 2.0) * 1.35);
        highp float innerFade = smoothstep(diskInnerRadius, diskInnerRadius + diskEdge, diskRadius);
        highp float outerFade = 1.0 - smoothstep(diskOuterRadius - diskEdge, diskOuterRadius, diskRadius);
        highp float density = planeProfile * innerFade * outerFade;
        if (density > 0.001)
        {
            highp float angle = atan(rayPosition.z, rayPosition.x);
            highp float noise = atmosphereNoise(vec2(diskRadius * 5.0 + w_Time * 0.025, angle * 2.0 - w_Time * 0.08));
            highp float flow = 0.62 + 0.25 * sin(angle * 7.0 - w_Time * 1.7 + noise * 4.0) + noise * 0.13;
            highp float approachingSide = clamp(0.5 + 0.5 * rayPosition.x / max(diskOuterRadius, 0.0001), 0.0, 1.0);
            highp float beaming = 0.38 + 1.35 * pow(approachingSide, 2.2);
            highp float temperature = 1.0 - smoothstep(diskInnerRadius, diskOuterRadius, diskRadius);
            highp vec3 currentColour = mix(vec3(1.0, 0.12, 0.015), vec3(1.0, 0.94, 0.7), temperature);
            highp float currentLight = density * max(flow, 0.0) * beaming;
            if (currentLight > diskLight)
            {
                diskLight = currentLight;
                diskColour = currentColour;
            }
        }
        }

        if (rayPosition.z < -cameraDistance && rayDirection.z < 0.0)
            break;
    }

    if (captured)
        source.rgb = vec3(0.0);
    else
    {
        highp float projectedZ = max(-rayDirection.z, 0.12);
        highp vec2 backgroundDelta = rayDirection.xy / projectedZ * focalLength;
        source = atmosphereSample(centre + backgroundDelta / vec2(aspect, 1.0));
        source.a = originalAlpha;
    }

    highp float emission = diskLight * w_BlackHole.z * w_Intensity;
    source.rgb = min(source.rgb + diskColour * emission * source.a, vec3(1.0));
    o_Colour = getRoundedColor(source, v_TexCoord);
}
