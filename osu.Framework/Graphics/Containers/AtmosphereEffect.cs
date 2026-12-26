// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osuTK.Graphics;

namespace osu.Framework.Graphics.Containers
{
    public enum AtmosphereEffect
    {
        None,
        DesertHeat,
        Underwater,
        OvercastRain,
        UnderwaterLightCurtain,
        RisingParticles,
        Fireflies,
        RainOnWater,
        BlackHole,
    }

    public enum AtmosphereEffectScope
    {
        Global,
        Gameplay,
        NonGameplay,
    }

    /// <summary>
    /// Heat distortion strength in screen pixels, caustic scale, and warm-channel mix weight.
    /// </summary>
    public readonly record struct DesertHeatSettings(float Amplitude, float Scale, float Tint)
    {
        public static DesertHeatSettings Default => new DesertHeatSettings(4, 1, 0.15f);
    }

    /// <summary>
    /// Caustic pattern scale, highlight brightness, and underwater colour mix weight.
    /// </summary>
    public readonly record struct UnderwaterSettings(float Scale, float Brightness, float Tint)
    {
        public static UnderwaterSettings Default => new UnderwaterSettings(1, 0.65f, 0.3f);
    }

    /// <summary>
    /// <see cref="Density"/> is a unit-interval spawn threshold for rain streaks.
    /// <see cref="Wind"/> shifts streaks horizontally. <see cref="Cloudiness"/> scales desaturation and dimming.
    /// </summary>
    public readonly record struct OvercastRainSettings(float Density, float Wind, float Cloudiness)
    {
        public static OvercastRainSettings Default => new OvercastRainSettings(0.45f, 0.2f, 0.4f);
    }

    /// <summary>
    /// Light curtain fold scale, brightness, downward <see cref="Falloff"/> exponent, and horizontal sway weight.
    /// <see cref="Falloff"/> must be positive.
    /// </summary>
    public readonly record struct UnderwaterLightCurtainSettings(float Scale, float Brightness, float Falloff, float Sway)
    {
        public static UnderwaterLightCurtainSettings Default => new UnderwaterLightCurtainSettings(1, 0.5f, 2, 0.35f);
    }

    /// <summary>
    /// <see cref="Density"/> is a unit-interval cell occupancy threshold.
    /// <see cref="SwayAmplitude"/>, <see cref="MinSize"/> and <see cref="MaxSize"/> are in screen pixels.
    /// <see cref="BreathingAmplitude"/> scales the breathing modulation. <see cref="ExtinguishRandomness"/> controls the random travel distance before a particle fades out and reappears. <see cref="ColourVariation"/> mixes <see cref="BaseColour"/> toward procedural variation.
    /// </summary>
    public readonly record struct RisingParticlesSettings(
        float Density,
        float SwayAmplitude,
        float MinSize,
        float MaxSize,
        float BreathingAmplitude,
        Color4 BaseColour,
        float ColourVariation)
    {
        public float ExtinguishRandomness { get; init; } = 1;

        public RisingParticlesSettings(float Density, float SwayAmplitude, float MinSize, float MaxSize, float BreathingAmplitude, Color4 BaseColour, float ColourVariation, float ExtinguishRandomness)
            : this(Density, SwayAmplitude, MinSize, MaxSize, BreathingAmplitude, BaseColour, ColourVariation)
        {
            this.ExtinguishRandomness = ExtinguishRandomness;
        }

        public static RisingParticlesSettings Default => new RisingParticlesSettings(0.35f, 16, 1, 3.5f, 0.3f, new Color4(0.65f, 0.9f, 0.72f, 0.8f), 0.15f, 1);
    }

    /// <summary>
    /// <see cref="Density"/> is a unit-interval cell occupancy threshold.
    /// <see cref="MovementRadius"/>, <see cref="MinSize"/> and <see cref="MaxSize"/> are in screen pixels.
    /// </summary>
    public readonly record struct FirefliesSettings(float Density, float MovementRadius, float MinSize, float MaxSize, float BreathingAmplitude, Color4 BaseColour, float ColourVariation)
    {
        public static FirefliesSettings Default => new FirefliesSettings(0.15f, 24, 1, 3.5f, 0.7f, new Color4(0.95f, 1, 0.45f, 1), 0.2f);
    }

    /// <summary>
    /// <see cref="Density"/> is a unit-interval ripple spawn threshold. <see cref="RippleSize"/> is the expanding radius in screen pixels.
    /// </summary>
    public readonly record struct RainOnWaterSettings(float Density, float RippleSize, float RefractionStrength)
    {
        public static RainOnWaterSettings Default => new RainOnWaterSettings(0.35f, 60, 0.35f);
    }

    /// <summary>
    /// Black hole event-horizon radius and accretion-disc appearance in screen pixels, followed by gravitational lensing strength.
    /// All values must be non-negative. A zero <see cref="Radius"/> disables the effect while keeping the selected effect stable for tuning.
    /// A zero <see cref="DiskBrightness"/> hides the disc while retaining the event horizon and background lensing.
    /// <see cref="CentreX"/> and <see cref="CentreY"/> locate the lens in normalized container coordinates.
    /// <see cref="ResolutionScale"/> controls the buffered sampling resolution from 0.5 to 1.0.
    /// </summary>
    public readonly record struct BlackHoleSettings(float Radius, float DiskWidth, float DiskBrightness, float LensingStrength, float CentreX = 0.5f, float CentreY = 0.5f, bool AccretionDiskEnabled = true)
    {
        public float ResolutionScale { get; init; } = 0.75f;

        public static BlackHoleSettings Default => new BlackHoleSettings(120, 24, 1.4f, 0.6f);
    }
}
