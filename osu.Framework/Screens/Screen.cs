// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Logging;
using osu.Framework.Timing;

namespace osu.Framework.Screens
{
    public partial class Screen : CompositeDrawable, IScreen
    {
        public bool ValidForResume { get; set; } = true;

        public bool ValidForPush { get; set; } = true;

        public sealed override bool RemoveWhenNotAlive => false;

        [Resolved]
        protected Game Game { get; private set; } = null!;

        public Screen()
        {
            RelativeSizeAxes = Axes.Both;
        }

        private const int glyph_presentation_frame_limit = 600;

        private int glyphPresentationHolds;
        private int glyphPresentationFrames;
        private bool awaitingFirstPresentation = true;

        /// <summary>
        /// The first draw waits until sprite text queued for this screen has glyphs resident on the GPU.
        /// </summary>
        internal bool IsAwaitingFirstPresentation => awaitingFirstPresentation;

        internal override bool SkipDraw => awaitingFirstPresentation;

        internal override bool UpdateSubTreeWhenNotPresent => awaitingFirstPresentation;

        internal void RetainGlyphPresentation() => glyphPresentationHolds++;

        internal void ReleaseGlyphPresentation()
        {
            if (glyphPresentationHolds > 0)
                glyphPresentationHolds--;
        }

        public override bool UpdateSubTree()
        {
            bool updated = base.UpdateSubTree();

            if (!awaitingFirstPresentation)
                return updated;

            if (glyphPresentationHolds == 0)
                awaitingFirstPresentation = false;
            else if (++glyphPresentationFrames >= glyph_presentation_frame_limit)
            {
                Logger.Log($"Showing {GetType().Name} with {glyphPresentationHolds} sprite texts still waiting for glyphs.", LoggingTarget.Performance);
                awaitingFirstPresentation = false;
            }

            return updated;
        }

        public override bool PropagatePositionalInputSubTree => !awaitingFirstPresentation && base.PropagatePositionalInputSubTree;

        public override bool PropagateNonPositionalInputSubTree => !awaitingFirstPresentation && base.PropagateNonPositionalInputSubTree;

        internal override void UpdateClock(IFrameBasedClock clock)
        {
            base.UpdateClock(clock);
            if (Parent != null && !(Parent is ScreenStack))
                throw new InvalidOperationException($"Screens must always be added to a {nameof(ScreenStack)} (attempted to add {GetType()} to {Parent.GetType()})");
        }

        public virtual void OnEntering(ScreenTransitionEvent e) { }

        public virtual bool OnExiting(ScreenExitEvent e) => false;

        public virtual void OnResuming(ScreenTransitionEvent e) { }

        public virtual void OnSuspending(ScreenTransitionEvent e) { }
    }
}
