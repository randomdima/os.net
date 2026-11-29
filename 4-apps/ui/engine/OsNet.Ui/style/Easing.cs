using System;
using OsNet.Ui.Css;

namespace OsNet.Ui.Animation
{
    /// <summary>Timing functions (CSS Easing 1): the keywords, cubic-bezier() and steps(), from input progress to output progress.</summary>
    internal static class Easing
    {
        public static float Apply(CssValue timing, float t, bool beforeFlag = false)
        {
            if (timing.Kind == CssValueKind.Timing && timing.Data is TimingFunction f)
                return f.Steps ? Steps(t, f.Count, f.Position, beforeFlag) : Bezier(t, f.X1, f.Y1, f.X2, f.Y2);
            return timing.Keyword switch
            {
                CssKeywords.Linear => t,
                CssKeywords.EaseIn => Bezier(t, 0.42f, 0, 1, 1),
                CssKeywords.EaseOut => Bezier(t, 0, 0, 0.58f, 1),
                CssKeywords.EaseInOut => Bezier(t, 0.42f, 0, 0.58f, 1),
                CssKeywords.StepStart => Steps(t, 1, CssKeywords.Start, beforeFlag),
                CssKeywords.StepEnd => Steps(t, 1, CssKeywords.End, beforeFlag),
                _ => Bezier(t, 0.25f, 0.1f, 0.25f, 1),          // ease
            };
        }

        /// <summary>steps(n, position) (CSS Easing 1 §3.3.1), without the before flag's special case at t = 0.</summary>
        private static float Steps(float t, int count, int position, bool beforeFlag)
        {
            int jumps = position switch
            {
                CssKeywords.JumpNone => count - 1,
                CssKeywords.JumpBoth => count + 1,
                _ => count,
            };
            int step = (int)MathF.Floor(t * count);
            if (position is CssKeywords.JumpStart or CssKeywords.Start or CssKeywords.JumpBoth)
                step++;
            if (beforeFlag && t * count == MathF.Floor(t * count))
                step--;
            if (t >= 0 && step < 0)
                step = 0;
            if (t <= 1 && step > jumps)
                step = jumps;
            return jumps > 0 ? (float)step / jumps : t;
        }

        /// <summary>A cubic Bézier from (0, 0) to (1, 1) through (x1, y1) and (x2, y2): y at the x that is <paramref name="t"/>, by Newton then bisection.</summary>
        private static float Bezier(float t, float x1, float y1, float x2, float y2)
        {
            if (t <= 0)
                return x1 > 0 ? y1 / x1 * t : 0;
            if (t >= 1)
                return x2 < 1 ? 1 + (y2 - 1) / (x2 - 1) * (t - 1) : 1;
            float u = t;
            for (int i = 0; i < 8; i++)
            {
                float x = Curve(u, x1, x2) - t, slope = Slope(u, x1, x2);
                if (MathF.Abs(x) < 1e-6f)
                    return Curve(u, y1, y2);
                if (MathF.Abs(slope) < 1e-6f)
                    break;
                u -= x / slope;
            }
            float low = 0, high = 1;
            u = t;
            for (int i = 0; i < 32 && high - low > 1e-6f; i++)
            {
                if (Curve(u, x1, x2) < t)
                    low = u;
                else
                    high = u;
                u = (low + high) / 2;
            }
            return Curve(u, y1, y2);

            static float Curve(float u, float p1, float p2) => ((1 - 3 * p2 + 3 * p1) * u + (3 * p2 - 6 * p1)) * u * u + 3 * p1 * u;
            static float Slope(float u, float p1, float p2) => 3 * (1 - 3 * p2 + 3 * p1) * u * u + 2 * (3 * p2 - 6 * p1) * u + 3 * p1;
        }
    }
}
