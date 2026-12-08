// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.IO.Stores;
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

        // The first filter often binds text in UpdateAfterChildren, one update after this screen starts.
        // Keep the unpaced fill open briefly so that text can register before pacing resumes.
        private const double first_presentation_settle_milliseconds = 100;

        private static int awaitingFirstPresentationCount;

        private int glyphPresentationHolds;
        private int glyphPresentationFrames;
        private long awaitingSince;
        private bool notedAwaiting;

        /// <summary>
        /// Sprite text on this screen is still in its first glyph fill.
        /// The screen keeps drawing. Uploads stay unpaced until the fill finishes,
        /// so chrome that is already on screen cannot slice that fill into a multi-second blank.
        /// </summary>
        internal bool IsAwaitingFirstPresentation { get; private set; } = true;

        internal static bool AnyAwaitingFirstPresentation => Volatile.Read(ref awaitingFirstPresentationCount) > 0;

        internal override bool UpdateSubTreeWhenNotPresent => IsAwaitingFirstPresentation;

        internal void RetainGlyphPresentation() => glyphPresentationHolds++;

        internal void ReleaseGlyphPresentation()
        {
            if (glyphPresentationHolds > 0)
                glyphPresentationHolds--;
        }

        public override bool UpdateSubTree()
        {
            if (IsAwaitingFirstPresentation && LoadState >= LoadState.Ready)
                noteAwaiting();

            bool updated = base.UpdateSubTree();

            if (!IsAwaitingFirstPresentation)
                return updated;

            if (glyphPresentationHolds == 0)
            {
                if (notedAwaiting && Stopwatch.GetElapsedTime(awaitingSince).TotalMilliseconds >= first_presentation_settle_milliseconds)
                    finishFirstPresentation(false);
            }
            else if (++glyphPresentationFrames >= glyph_presentation_frame_limit)
                finishFirstPresentation(true);

            return updated;
        }

        private void noteAwaiting()
        {
            if (notedAwaiting)
                return;

            notedAwaiting = true;
            awaitingSince = Stopwatch.GetTimestamp();

            if (Interlocked.Increment(ref awaitingFirstPresentationCount) == 1)
                FontStore.HoldGlyphPacing = true;
        }

        private void finishFirstPresentation(bool timedOut)
        {
            if (timedOut && glyphPresentationHolds > 0)
                Logger.Log($"Showing {GetType().Name} with {glyphPresentationHolds} sprite texts still waiting for glyphs.", LoggingTarget.Performance);

            IsAwaitingFirstPresentation = false;

            if (!notedAwaiting)
                return;

            notedAwaiting = false;

            if (Interlocked.Decrement(ref awaitingFirstPresentationCount) == 0)
                FontStore.HoldGlyphPacing = false;
        }

        protected override void Dispose(bool isDisposing)
        {
            finishFirstPresentation(false);
            base.Dispose(isDisposing);
        }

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
