// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.IO.Stores;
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

        // Long enough for the first filter to queue its titles, short enough that a settings scroll
        // is not still uploading without a budget.
        private const double first_presentation_settle_milliseconds = 100;

        private static int awaitingFirstPresentationCount;

        private int glyphPresentationHolds;
        private long awaitingSince;
        private bool notedAwaiting;

        /// <summary>
        /// The screen has not yet finished its short unpaced glyph burst.
        /// Text still draws as soon as its own glyphs are resident. This does not hide the screen.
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

            if (notedAwaiting && Stopwatch.GetElapsedTime(awaitingSince).TotalMilliseconds >= first_presentation_settle_milliseconds)
                finishFirstPresentation();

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

        private void finishFirstPresentation()
        {
            IsAwaitingFirstPresentation = false;

            if (!notedAwaiting)
                return;

            notedAwaiting = false;

            if (Interlocked.Decrement(ref awaitingFirstPresentationCount) == 0)
                FontStore.HoldGlyphPacing = false;
        }

        protected override void Dispose(bool isDisposing)
        {
            finishFirstPresentation();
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
