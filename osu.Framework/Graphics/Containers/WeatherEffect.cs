// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Graphics.Containers
{
    public enum WeatherEffect
    {
        None,
        DesertHeat,
        Underwater,
        OvercastRain,
        UnderwaterLightCurtain,
    }

    public enum WeatherEffectScope
    {
        Global,
        Gameplay,
        NonGameplay,
    }

    /// <summary>
    /// Finite heat distortion in screen pixels and wave scale, with warm tint in the normalized range (0–1).
    /// </summary>
    public readonly record struct DesertHeatSettings(float Amplitude, float Scale, float Tint)
    {
        public static DesertHeatSettings Default => new DesertHeatSettings(4, 1, 0.15f);
    }

    /// <summary>
    /// Finite caustic scale and light brightness, with underwater tint in the normalized range (0–1).
    /// </summary>
    public readonly record struct UnderwaterSettings(float Scale, float Brightness, float Tint)
    {
        public static UnderwaterSettings Default => new UnderwaterSettings(1, 0.65f, 0.3f);
    }

    /// <summary>
    /// Rain density and overcast darkening in the normalized range (0–1), with finite horizontal wind.
    /// </summary>
    public readonly record struct OvercastRainSettings(float Density, float Wind, float Cloudiness)
    {
        public static OvercastRainSettings Default => new OvercastRainSettings(0.45f, 0.2f, 0.4f);
    }

    /// <summary>
    /// Finite light curtain fold scale and brightness, positive downward falloff, and sway amplitude in the normalized range (0–1).
    /// </summary>
    public readonly record struct UnderwaterLightCurtainSettings(float Scale, float Brightness, float Falloff, float Sway)
    {
        public static UnderwaterLightCurtainSettings Default => new UnderwaterLightCurtainSettings(1, 0.5f, 2, 0.35f);
    }
}
