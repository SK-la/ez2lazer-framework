// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics.Shaders;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Graphics.Containers
{
    /// <summary>
    /// Applies animated atmosphere to its children. Place around a background, a playfield, or the whole scene.
    /// Inactive effects draw children directly without allocating or rendering a framebuffer.
    /// </summary>
    /// <remarks>
    /// The caller supplies <see cref="IsGameplay"/>; the framework does not infer game-specific screen types.
    /// Input and child lifetimes are unchanged when atmosphere is switched. Set properties on the update thread.
    /// </remarks>
    public partial class AtmosphereEffectContainer : Container, IBufferedDrawable
    {
        private readonly BufferedDrawNodeSharedData sharedData = new BufferedDrawNodeSharedData(clipToRootNode: false);
        private IShader textureShader = null!;
        private IShader heatShader = null!;
        private IShader underwaterShader = null!;
        private IShader rainShader = null!;
        private IShader lightCurtainShader = null!;
        private IShader risingParticlesShader = null!;
        private IShader firefliesShader = null!;
        private IShader rainOnWaterShader = null!;
        private IShader blackHoleShader = null!;

        private AtmosphereEffect effect;

        public AtmosphereEffect Effect
        {
            get => effect;
            set
            {
                if (!Enum.IsDefined(value))
                    throw new ArgumentOutOfRangeException(nameof(value));

                if (effect == value)
                    return;

                effect = value;
                invalidateAtmosphere();
            }
        }

        private AtmosphereEffectScope scope;

        public AtmosphereEffectScope Scope
        {
            get => scope;
            set
            {
                if (!Enum.IsDefined(value))
                    throw new ArgumentOutOfRangeException(nameof(value));

                if (scope == value)
                    return;

                scope = value;
                invalidateAtmosphere();
            }
        }

        private bool isGameplay;

        /// <summary>
        /// Whether the caller's current scene is gameplay. Defaults to false.
        /// </summary>
        public bool IsGameplay
        {
            get => isGameplay;
            set
            {
                if (isGameplay == value)
                    return;

                isGameplay = value;
                invalidateAtmosphere();
            }
        }

        private float intensity = 1;

        /// <summary>
        /// Overall strength. Zero bypasses atmosphere completely.
        /// </summary>
        public float Intensity
        {
            get => intensity;
            set
            {
                ValidateFinite(value);
                if (intensity == value)
                    return;

                intensity = value;
                invalidateAtmosphere();
            }
        }

        private float animationSpeed = 1;

        /// <summary>
        /// Finite animation rate. Zero freezes at the current animation time; negative values reverse it.
        /// </summary>
        public float AnimationSpeed
        {
            get => animationSpeed;
            set
            {
                ValidateFinite(value);
                animationSpeed = value;
            }
        }

        private double? previewTime;

        /// <summary>
        /// Optional fixed time in seconds for reproducible previews. The value must be representable as a finite shader float.
        /// Null resumes animation.
        /// </summary>
        public double? PreviewTime
        {
            get => previewTime;
            set
            {
                if (value.HasValue && (!double.IsFinite(value.Value) || !float.IsFinite((float)value.Value)))
                    throw new ArgumentOutOfRangeException(nameof(value));

                previewTime = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private DesertHeatSettings desertHeat = DesertHeatSettings.Default;

        public DesertHeatSettings DesertHeat
        {
            get => desertHeat;
            set
            {
                ValidateFinite(value.Amplitude);
                ValidateFinite(value.Scale);
                ValidateFinite(value.Tint);
                desertHeat = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private UnderwaterSettings underwater = UnderwaterSettings.Default;

        public UnderwaterSettings Underwater
        {
            get => underwater;
            set
            {
                ValidateFinite(value.Scale);
                ValidateFinite(value.Brightness);
                ValidateFinite(value.Tint);
                underwater = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private OvercastRainSettings overcastRain = OvercastRainSettings.Default;

        public OvercastRainSettings OvercastRain
        {
            get => overcastRain;
            set
            {
                ValidateUnitInterval(value.Density);
                ValidateFinite(value.Wind);
                ValidateFinite(value.Cloudiness);
                overcastRain = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private UnderwaterLightCurtainSettings underwaterLightCurtain = UnderwaterLightCurtainSettings.Default;

        public UnderwaterLightCurtainSettings UnderwaterLightCurtain
        {
            get => underwaterLightCurtain;
            set
            {
                ValidateFinite(value.Scale);
                ValidateFinite(value.Brightness);
                ValidateFinite(value.Falloff);
                if (value.Falloff <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value.Falloff, "Falloff must be positive.");

                ValidateFinite(value.Sway);
                underwaterLightCurtain = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private RisingParticlesSettings risingParticles = RisingParticlesSettings.Default;

        /// <summary>
        /// Settings for particles that drift upward through the captured subtree.
        /// </summary>
        public RisingParticlesSettings RisingParticles
        {
            get => risingParticles;
            set
            {
                ValidateUnitInterval(value.Density);
                ValidateFinite(value.SwayAmplitude);
                validateParticleSizes(value.MinSize, value.MaxSize);
                ValidateFinite(value.BreathingAmplitude);
                ValidateUnitInterval(value.ExtinguishRandomness);
                ValidateColour(value.BaseColour);
                ValidateFinite(value.ColourVariation);
                risingParticles = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private FirefliesSettings fireflies = FirefliesSettings.Default;

        /// <summary>
        /// Settings for wandering, intermittently glowing fireflies.
        /// </summary>
        public FirefliesSettings Fireflies
        {
            get => fireflies;
            set
            {
                ValidateUnitInterval(value.Density);
                ValidateFinite(value.MovementRadius);
                validateParticleSizes(value.MinSize, value.MaxSize);
                ValidateFinite(value.BreathingAmplitude);
                ValidateColour(value.BaseColour);
                ValidateFinite(value.ColourVariation);
                fireflies = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private RainOnWaterSettings rainOnWater = RainOnWaterSettings.Default;

        /// <summary>
        /// Settings for expanding rain ripples and refraction over the captured water surface.
        /// </summary>
        public RainOnWaterSettings RainOnWater
        {
            get => rainOnWater;
            set
            {
                ValidateUnitInterval(value.Density);
                ValidateFinite(value.RippleSize);
                ValidateFinite(value.RefractionStrength);
                rainOnWater = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private BlackHoleSettings blackHole = BlackHoleSettings.Default;

        /// <summary>
        /// Settings for a centred black hole with an animated accretion disc and lensing distortion.
        /// </summary>
        public BlackHoleSettings BlackHole
        {
            get => blackHole;
            set
            {
                ValidateFinite(value.Radius);
                ValidateFinite(value.DiskWidth);
                ValidateFinite(value.DiskBrightness);
                ValidateFinite(value.LensingStrength);
                ValidateFinite(value.ResolutionScale);
                ValidateUnitInterval(value.CentreX);
                ValidateUnitInterval(value.CentreY);

                if (value.Radius < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value.Radius, "Radius must be non-negative.");

                if (value.DiskWidth < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value.DiskWidth, "DiskWidth must be non-negative.");

                if (value.DiskBrightness < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value.DiskBrightness, "DiskBrightness must be non-negative.");

                if (value.LensingStrength < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value.LensingStrength, "LensingStrength must be non-negative.");

                if (value.ResolutionScale < 0.5f || value.ResolutionScale > 1f)
                    throw new ArgumentOutOfRangeException(nameof(value), value.ResolutionScale, "ResolutionScale must be between 0.5 and 1.");

                blackHole = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        public bool IsEffectActive => Effect != AtmosphereEffect.None && Intensity > 0
                                                                   && (Scope == AtmosphereEffectScope.Global || (Scope == AtmosphereEffectScope.Gameplay) == IsGameplay);

        private double elapsedSeconds;
        internal double AnimationTime => PreviewTime ?? elapsedSeconds;

        IShader ITexturedShaderDrawable.TextureShader => textureShader;
        Color4 IBufferedDrawable.BackgroundColour => Color4.Transparent;
        DrawColourInfo? IBufferedDrawable.FrameBufferDrawColour => base.DrawColourInfo;
        Vector2 IBufferedDrawable.FrameBufferScale => Effect == AtmosphereEffect.BlackHole && BlackHole.Radius > 0 ? new Vector2(BlackHole.ResolutionScale) : Vector2.One;

        // When buffered, apply the container colour once at composition, rather than once per child and again at composition.
        public override DrawColourInfo DrawColourInfo => IsEffectActive ? new DrawColourInfo(Color4.White, base.DrawColourInfo.Blending) : base.DrawColourInfo;

        [BackgroundDependencyLoader]
        private void load(ShaderManager shaders)
        {
            textureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            heatShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.DESERT_HEAT);
            underwaterShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.UNDERWATER);
            rainShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.OVERCAST_RAIN);
            lightCurtainShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.UNDERWATER_LIGHT_CURTAIN);
            risingParticlesShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.RISING_PARTICLES);
            firefliesShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.FIREFLIES);
            rainOnWaterShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.RAIN_ON_WATER);
            blackHoleShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.BLACK_HOLE);
        }

        protected override void Update()
        {
            base.Update();

            if (!IsEffectActive)
                return;

            if (!PreviewTime.HasValue)
                elapsedSeconds += Math.Max(0, Time.Elapsed) / 1000 * AnimationSpeed;

            // Children may animate even when the atmosphere's own clock is paused.
            Invalidate(Invalidation.DrawNode);
        }

        private void invalidateAtmosphere() => Invalidate(Invalidation.DrawNode | Invalidation.Colour);

        internal static void ValidateFinite(float value)
        {
            if (!float.IsFinite(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Expected a finite value.");
        }

        /// <summary>
        /// Spawn-threshold parameters use <c>step(hash, value)</c> in the atmosphere shaders; outside [0, 1] the threshold is saturated.
        /// </summary>
        internal static void ValidateUnitInterval(float value)
        {
            ValidateFinite(value);

            if (value < 0f || value > 1f)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Expected a finite value in the unit interval [0, 1].");
        }

        private static void validateParticleSizes(float minSize, float maxSize)
        {
            ValidateFinite(minSize);
            ValidateFinite(maxSize);

            if (maxSize < minSize)
                throw new ArgumentOutOfRangeException(nameof(minSize), "MaxSize must be greater than or equal to MinSize.");
        }

        internal static void ValidateColour(Color4 colour)
        {
            ValidateFinite(colour.R);
            ValidateFinite(colour.G);
            ValidateFinite(colour.B);
            ValidateFinite(colour.A);
        }

        protected override DrawNode CreateDrawNode() => new AtmosphereEffectDrawNode(this, sharedData);

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);
            sharedData.Dispose();
        }
    }
}
