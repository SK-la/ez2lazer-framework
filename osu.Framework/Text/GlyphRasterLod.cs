// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Utils;

namespace osu.Framework.Text
{
    internal static class GlyphRasterLod
    {
        internal const float MAX_LOD_SCALE = 4f;
        internal const float MIN_LOD_SCALE = 1f;
        internal const float SCALE_CHANGE_EPSILON = 0.0025f;
        internal const int STABLE_FRAMES_REQUIRED = 8;
        internal const float MAX_RASTER_RESOLUTION = 400f;

        private static readonly float[] buckets = { 1f, 1.5f, 2f, 3f, 4f };

        internal static float QuantizeUp(float screenScale)
        {
            if (!float.IsFinite(screenScale) || screenScale <= 1.08f)
                return MIN_LOD_SCALE;

            float clamped = Math.Clamp(screenScale, MIN_LOD_SCALE, MAX_LOD_SCALE);

            foreach (float bucket in buckets)
            {
                if (clamped <= bucket + 0.0001f)
                    return bucket;
            }

            return MAX_LOD_SCALE;
        }

        internal static float PreviousBucket(float lodScale)
        {
            float previous = MIN_LOD_SCALE;

            foreach (float bucket in buckets)
            {
                if (bucket >= lodScale - 0.0001f)
                    return previous;

                previous = bucket;
            }

            return previous;
        }

        internal static int GetRasterResolution(float baseResolution, float lodScale)
        {
            float resolution = Math.Max(1f, baseResolution) * Math.Max(MIN_LOD_SCALE, lodScale);
            resolution = Math.Min(resolution, MAX_RASTER_RESOLUTION);
            return Math.Max(1, (int)MathF.Round(resolution));
        }

        internal static bool IsBaseLod(float lodScale) => lodScale <= MIN_LOD_SCALE + 0.0001f;

        internal struct Tracker
        {
            public float CommittedScale;
            public float LastObservedScale;
            public int StableFrames;
            public int CommitCount;
            public bool Initialised;

            public bool Update(float screenScale)
            {
                if (!Initialised)
                {
                    CommittedScale = MIN_LOD_SCALE;
                    LastObservedScale = screenScale;
                    Initialised = true;
                    StableFrames = 0;
                    return false;
                }

                bool moving = Math.Abs(screenScale - LastObservedScale) > SCALE_CHANGE_EPSILON;
                LastObservedScale = screenScale;

                if (moving)
                {
                    StableFrames = 0;
                    return false;
                }

                if (StableFrames < STABLE_FRAMES_REQUIRED)
                    StableFrames++;

                if (StableFrames < STABLE_FRAMES_REQUIRED)
                    return false;

                float target = QuantizeUp(screenScale);

                if (target < CommittedScale && screenScale > PreviousBucket(CommittedScale) + 0.08f)
                    target = CommittedScale;

                if (Precision.AlmostEquals(target, CommittedScale))
                    return false;

                CommittedScale = target;
                CommitCount++;
                return true;
            }
        }
    }
}
