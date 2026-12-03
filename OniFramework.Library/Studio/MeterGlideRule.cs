using System;

namespace OniFramework.Studio
{
    /// <summary>
    /// The pure rule behind a clone's fill-meter glide: when a new level snaps and when it eases over a fixed time.
    /// Kept free of game types so it compiles and is tested in a plain console project.
    /// </summary>
    public static class MeterGlideRule
    {
        /// <summary>Glide length in seconds.</summary>
        public const float Duration = 1.5f;

        /// <summary>Per-meter glide state: start level, target level, elapsed seconds, set and active flags.</summary>
        public struct State
        {
            public float From;
            public float Target;
            public float Elapsed;
            public bool HasBeenSet;
            public bool Active;
        }

        /// <summary>
        /// Sets a new target. The first set snaps; a change under one frame step (1/(frames-1)) snaps; otherwise a glide
        /// starts from the currently shown level. Returns true only when a glide starts.
        /// </summary>
        public static bool Set(ref State s, float target, int frames)
        {
            if (!s.HasBeenSet)
            {
                Snap(ref s, target);
                s.HasBeenSet = true;
                return false;
            }

            float shown = Shown(in s);
            if (Math.Abs(target - shown) < 1f / (frames - 1))
            {
                Snap(ref s, target);
                return false;
            }

            s.From = shown;
            s.Target = target;
            s.Elapsed = 0f;
            s.Active = true;
            return true;
        }

        /// <summary>Adds dt to the elapsed time and returns the eased level; exactly the target once the glide is over.</summary>
        public static float Advance(ref State s, float dt)
        {
            if (!s.Active) return s.Target;
            s.Elapsed += dt;
            if (s.Elapsed >= Duration)
            {
                s.Elapsed = Duration;
                s.From = s.Target;
                s.Active = false;
                return s.Target;
            }
            return Ease(s.From, s.Target, s.Elapsed);
        }

        /// <summary>The level currently shown, without advancing.</summary>
        public static float Shown(in State s)
        {
            if (!s.Active) return s.Target;
            return Ease(s.From, s.Target, s.Elapsed);
        }

        /// <summary>True when no glide is running.</summary>
        public static bool Done(in State s)
        {
            return !s.Active;
        }

        private static void Snap(ref State s, float target)
        {
            s.From = target;
            s.Target = target;
            s.Elapsed = Duration;
            s.Active = false;
        }

        private static float Ease(float from, float target, float elapsed)
        {
            float t = elapsed / Duration;
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            float k = t * t * (3f - 2f * t);
            return from + (target - from) * k;
        }
    }
}
