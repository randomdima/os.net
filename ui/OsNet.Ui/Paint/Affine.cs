using System;
using OsNet.Ui.Css;

namespace OsNet.Ui.Paint
{
    /// <summary>
    /// A 2D affine transform in CSS's matrix(a, b, c, d, e, f) form: (x, y) goes to (a·x + c·y + e, b·x + d·y + f), in pixels
    /// (Interaction-Plan.md §4.8).
    /// </summary>
    public readonly record struct Affine(float A, float B, float C, float D, float E, float F)
    {
        public static readonly Affine Identity = new Affine(1, 0, 0, 1, 0, 0);

        public bool IsIdentity => this == Identity;

        public static Affine Translation(float x, float y) => new Affine(1, 0, 0, 1, x, y);

        public static Affine Scaling(float x, float y) => new Affine(x, 0, 0, y, 0, 0);

        public static Affine Rotation(float degrees)
        {
            float radians = degrees * MathF.PI / 180, cos = MathF.Cos(radians), sin = MathF.Sin(radians);
            return new Affine(cos, sin, -sin, cos, 0, 0);
        }

        /// <summary>This transform after <paramref name="inner"/>: <paramref name="inner"/> applies first.</summary>
        public Affine Then(Affine inner) => new Affine(
            A * inner.A + C * inner.B, B * inner.A + D * inner.B,
            A * inner.C + C * inner.D, B * inner.C + D * inner.D,
            A * inner.E + C * inner.F + E, B * inner.E + D * inner.F + F);

        public (float X, float Y) Apply(float x, float y) => (A * x + C * y + E, B * x + D * y + F);

        /// <summary>The inverse; the identity for a transform that flattens everything (no inverse).</summary>
        public Affine Inverse()
        {
            float determinant = A * D - B * C;
            if (MathF.Abs(determinant) < 1e-12f)
                return Identity;
            float a = D / determinant, b = -B / determinant, c = -C / determinant, d = A / determinant;
            return new Affine(a, b, c, d, -(a * E + c * F), -(b * E + d * F));
        }

        /// <summary>
        /// An element's transform (CSS Transforms 1 §6): its functions left to right, about its origin, for a border box at
        /// (<paramref name="x"/>, <paramref name="y"/>) sized <paramref name="width"/> × <paramref name="height"/> pixels.
        /// </summary>
        public static Affine Of(TransformList transform, CssValue[] origin, float x, float y, float width, float height)
        {
            float ox = x + Resolve(origin[0], width), oy = y + Resolve(origin[1], height);
            Affine result = Translation(ox, oy);
            foreach (TransformFunction function in transform.Functions)
                result = result.Then(Function(function, width, height));
            return result.Then(Translation(-ox, -oy));
        }

        private static Affine Function(TransformFunction function, float width, float height)
        {
            CssValue[] a = function.Arguments;
            return function.Kind switch
            {
                TransformKind.Translate => Translation(Resolve(a[0], width), a.Length > 1 ? Resolve(a[1], height) : 0),
                TransformKind.TranslateX => Translation(Resolve(a[0], width), 0),
                TransformKind.TranslateY => Translation(0, Resolve(a[0], height)),
                TransformKind.Scale => Scaling(a[0].Number, a.Length > 1 ? a[1].Number : a[0].Number),
                TransformKind.ScaleX => Scaling(a[0].Number, 1),
                TransformKind.ScaleY => Scaling(1, a[0].Number),
                TransformKind.Rotate => Rotation(a[0].Number),
                _ => new Affine(a[0].Number, a[1].Number, a[2].Number, a[3].Number, a[4].Number, a[5].Number),
            };
        }

        /// <summary>A length in px, or a percentage of <paramref name="basis"/>.</summary>
        private static float Resolve(CssValue value, float basis) => value.Kind == CssValueKind.Percentage ? basis * value.Number / 100 : value.Number;
    }
}
