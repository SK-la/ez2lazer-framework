// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Runtime.InteropServices;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Shaders.Types;

namespace osu.Framework.Graphics.Containers
{
    public partial class AtmosphereEffectContainer
    {
        private class AtmosphereEffectDrawNode : CompositeDrawableDrawNode
        {
            protected new AtmosphereEffectContainer Source => (AtmosphereEffectContainer)base.Source;

            private readonly AtmosphereBufferedDrawNode buffered;
            private readonly BufferedDrawNodeSharedData sharedData;
            private bool active;

            public AtmosphereEffectDrawNode(AtmosphereEffectContainer source, BufferedDrawNodeSharedData sharedData)
                : base(source)
            {
                this.sharedData = sharedData;
                buffered = new AtmosphereBufferedDrawNode(source, new CompositeDrawableDrawNode(source), sharedData);
            }

            public override void ApplyState()
            {
                base.ApplyState();
                active = Source.IsEffectActive;
                if (active)
                    buffered.ApplyState();
            }

            protected override void Draw(IRenderer renderer)
            {
                if (!active)
                {
                    // Release on the draw thread, after any older active draw nodes have finished.
                    sharedData.ReleaseBuffers();
                    base.Draw(renderer);
                    return;
                }

                buffered.Capture.Children = Children;
                DrawOther(buffered, renderer);
            }

            // Buffered children must never write their opaque interiors into the screen depth buffer.
            protected internal override bool CanDrawOpaqueInterior => true;

            protected override void DrawOpaqueInterior(IRenderer renderer)
            {
                if (active)
                    DrawOtherOpaqueInterior(buffered, renderer);
                else
                    base.DrawOpaqueInterior(renderer);
            }

            protected override void Dispose(bool isDisposing)
            {
                buffered.Dispose();
                base.Dispose(isDisposing);
            }
        }

        private class AtmosphereBufferedDrawNode : BufferedDrawNode
        {
            protected new AtmosphereEffectContainer Source => (AtmosphereEffectContainer)base.Source;
            public CompositeDrawableDrawNode Capture => (CompositeDrawableDrawNode)Child;

            private IShader shader = null!;
            private AtmosphereParameters parameters;
            private IUniformBuffer<AtmosphereParameters>? parametersBuffer;

            public AtmosphereBufferedDrawNode(AtmosphereEffectContainer source, CompositeDrawableDrawNode capture, BufferedDrawNodeSharedData sharedData)
                : base(source, capture, sharedData)
            {
            }

            public override void ApplyState()
            {
                base.ApplyState();
                shader = Source.Effect switch
                {
                    AtmosphereEffect.DesertHeat => Source.heatShader,
                    AtmosphereEffect.Underwater => Source.underwaterShader,
                    AtmosphereEffect.UnderwaterLightCurtain => Source.lightCurtainShader,
                    AtmosphereEffect.OvercastRain => Source.rainShader,
                    AtmosphereEffect.RisingParticles => Source.risingParticlesShader,
                    AtmosphereEffect.Fireflies => Source.firefliesShader,
                    AtmosphereEffect.RainOnWater => Source.rainOnWaterShader,
                    AtmosphereEffect.BlackHole => Source.blackHoleShader,
                    _ => Source.textureShader,
                };

                parameters.Time = (float)Source.AnimationTime;
                parameters.Intensity = Source.Intensity;
                parameters.Size = DrawRectangle.Size;
                parameters.Heat = new osuTK.Vector4(Source.DesertHeat.Amplitude, Source.DesertHeat.Scale, Source.DesertHeat.Tint, 0);
                parameters.Water = new osuTK.Vector4(Source.Underwater.Scale, Source.Underwater.Brightness, Source.Underwater.Tint, 0);
                parameters.Rain = new osuTK.Vector4(Source.OvercastRain.Density, Source.OvercastRain.Wind, Source.OvercastRain.Cloudiness, 0);
                parameters.Curtain = new osuTK.Vector4(Source.UnderwaterLightCurtain.Scale, Source.UnderwaterLightCurtain.Brightness,
                    Source.UnderwaterLightCurtain.Falloff, Source.UnderwaterLightCurtain.Sway);
                parameters.RisingMotion = new osuTK.Vector4(Source.RisingParticles.Density, Source.RisingParticles.SwayAmplitude,
                    Source.RisingParticles.MinSize, Source.RisingParticles.MaxSize);
                parameters.RisingAppearance = new osuTK.Vector4(Source.RisingParticles.BreathingAmplitude, Source.RisingParticles.ColourVariation,
                    Source.RisingParticles.ExtinguishRandomness, 0);
                parameters.RisingColour = toVector4(Source.RisingParticles.BaseColour);
                parameters.FireflyMotion = new osuTK.Vector4(Source.Fireflies.Density, Source.Fireflies.MovementRadius,
                    Source.Fireflies.MinSize, Source.Fireflies.MaxSize);
                parameters.FireflyAppearance = new osuTK.Vector4(Source.Fireflies.BreathingAmplitude, Source.Fireflies.ColourVariation, 0, 0);
                parameters.FireflyColour = toVector4(Source.Fireflies.BaseColour);
                parameters.RainOnWater = new osuTK.Vector4(Source.RainOnWater.Density, Source.RainOnWater.RippleSize, Source.RainOnWater.RefractionStrength, 0);
                parameters.BlackHole = new osuTK.Vector4(Source.BlackHole.Radius, Source.BlackHole.DiskWidth,
                    Source.BlackHole.DiskBrightness, Source.BlackHole.LensingStrength);
                parameters.BlackHolePosition = new osuTK.Vector4(Source.BlackHole.CentreX, Source.BlackHole.CentreY, 0, 0);
                parameters.BlackHoleOptions = new osuTK.Vector4(Source.BlackHole.AccretionDiskEnabled ? 1 : 0, 0, 0, 0);
            }

            private static osuTK.Vector4 toVector4(osuTK.Graphics.Color4 colour) => new osuTK.Vector4(colour.R, colour.G, colour.B, colour.A);

            protected override void DrawContents(IRenderer renderer)
            {
                UnbindTextureShader(renderer);
                parametersBuffer ??= renderer.CreateUniformBuffer<AtmosphereParameters>();
                parametersBuffer.Data = parameters;
                shader.BindUniformBlock("m_AtmosphereParameters", parametersBuffer);
                shader.Bind();
                renderer.DrawFrameBuffer(SharedData.MainBuffer, DrawRectangle, DrawColourInfo.Colour);
                shader.Unbind();
                BindTextureShader(renderer);
            }

            protected override void Dispose(bool isDisposing)
            {
                parametersBuffer?.Dispose();
                base.Dispose(isDisposing);
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal record struct AtmosphereParameters
        {
            public UniformVector2 Size;
            public UniformFloat Time;
            public UniformFloat Intensity;
            public UniformVector4 Heat;
            public UniformVector4 Water;
            public UniformVector4 Rain;
            public UniformVector4 Curtain;
            public UniformVector4 RisingMotion;
            public UniformVector4 RisingAppearance;
            public UniformVector4 RisingColour;
            public UniformVector4 FireflyMotion;
            public UniformVector4 FireflyAppearance;
            public UniformVector4 FireflyColour;
            public UniformVector4 RainOnWater;
            public UniformVector4 BlackHole;
            public UniformVector4 BlackHolePosition;
            public UniformVector4 BlackHoleOptions;
        }
    }
}
