// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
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

        private static readonly Lock first_presentation_lock = new Lock();
        private static int awaitingFirstPresentationCount;

        private int glyphPresentationHolds;
        private int glyphPresentationFrames;
        private bool notedAwaiting;
        private bool awaitingFirstPresentation = true;

        /// <summary>
        /// The first draw waits until sprite text queued for this screen has glyphs resident on the GPU.
        /// </summary>
        internal bool IsAwaitingFirstPresentation => Volatile.Read(ref awaitingFirstPresentation);

        internal static bool AnyAwaitingFirstPresentation => Volatile.Read(ref awaitingFirstPresentationCount) > 0;

        internal override bool SkipDraw => IsAwaitingFirstPresentation;

        internal override bool UpdateSubTreeWhenNotPresent => IsAwaitingFirstPresentation;

        internal void RetainGlyphPresentation() => Interlocked.Increment(ref glyphPresentationHolds);

        internal void ReleaseGlyphPresentation()
        {
            int holds;

            do
            {
                holds = Volatile.Read(ref glyphPresentationHolds);

                if (holds <= 0)
                    return;
            } while (Interlocked.CompareExchange(ref glyphPresentationHolds, holds - 1, holds) != holds);
        }

        public override bool UpdateSubTree()
        {
            if (IsAwaitingFirstPresentation && LoadState >= LoadState.Ready)
                noteAwaiting();

            bool updated = base.UpdateSubTree();

            if (!IsAwaitingFirstPresentation || LoadState < LoadState.Ready)
                return updated;

            int pendingGlyphPresentationHolds = Volatile.Read(ref glyphPresentationHolds);

            if (pendingGlyphPresentationHolds == 0)
                finishFirstPresentation();
            else if (++glyphPresentationFrames >= glyph_presentation_frame_limit)
            {
                Logger.Log($"Showing {GetType().Name} with {pendingGlyphPresentationHolds} sprite texts still waiting for glyphs.", LoggingTarget.Performance);
                finishFirstPresentation();
            }

            return updated;
        }

        private void noteAwaiting()
        {
            lock (first_presentation_lock)
            {
                if (notedAwaiting || !awaitingFirstPresentation)
                    return;

                notedAwaiting = true;

                if (Interlocked.Increment(ref awaitingFirstPresentationCount) == 1)
                    FontStore.HoldGlyphPacing = true;
            }
        }

        private void finishFirstPresentation()
        {
            lock (first_presentation_lock)
            {
                Volatile.Write(ref awaitingFirstPresentation, false);

                if (!notedAwaiting)
                    return;

                notedAwaiting = false;

                if (Interlocked.Decrement(ref awaitingFirstPresentationCount) == 0)
                    FontStore.HoldGlyphPacing = false;
            }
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
