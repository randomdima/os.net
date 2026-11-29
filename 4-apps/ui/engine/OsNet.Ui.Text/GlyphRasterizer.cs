using System;
using System.Collections.Generic;

namespace OsNet.Ui.Text
{
    /// <summary>A glyph's coverage mask: one byte per pixel, rows top to bottom; placed <see cref="Left"/> px right and <see cref="Top"/> px up from the pen.</summary>
    public sealed class GlyphMask(int left, int top, int width, int height, byte[] coverage)
    {
        public int Left { get; } = left;
        public int Top { get; } = top;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public byte[] Coverage { get; } = coverage;
    }

    /// <summary>
    /// Rasterises glyph outlines into grayscale coverage masks (UI-Engine-Plan.md §4.6): exact area coverage under the
    /// non-zero rule, unhinted, as FreeType's smooth rasteriser makes them (the masks Chromium's text uses with hinting
    /// off): FreeType's fixed-point scaling and curve subdivision, then each line's signed area and cover accumulated per
    /// pixel and summed along rows, the method of font-rs (MIT; a reference).
    /// </summary>
    /// <remarks>Reuses its buffers between glyphs; one instance per thread.</remarks>
    public sealed class GlyphRasterizer
    {
        private readonly List<OutlineStep> _steps = new List<OutlineStep>();
        private float[] _accumulation = new float[256];
        private int _width, _height;
        private float _offsetX, _offsetY;

        /// <summary>The mask of <paramref name="glyph"/> at <paramref name="pixelsPerEm"/>, its pen at a whole-pixel origin plus <paramref name="subpixelX"/>; null for an empty glyph.</summary>
        public GlyphMask Rasterize(Font font, int glyph, float pixelsPerEm, float subpixelX = 0)
        {
            _steps.Clear();
            font.Outline(glyph, _steps);
            if (_steps.Count == 0)
                return null;
            // Points in pixels as FreeType scales them, whose mask boxes must agree to the pixel: a 16.16 scale (FT_DivFix), and
            // coordinates in 26.6 fixed point rounded half away from zero (FT_MulFix).
            double scale = Math.Round(pixelsPerEm * 64 * 65536.0 / font.UnitsPerEm, MidpointRounding.AwayFromZero);
            for (int i = 0; i < _steps.Count; i++)
            {
                OutlineStep step = _steps[i];
                _steps[i] = step with { X = Snap(step.X, scale), Y = Snap(step.Y, scale), ControlX = Snap(step.ControlX, scale), ControlY = Snap(step.ControlY, scale) };
            }
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (OutlineStep step in _steps)
            {
                if (step.Kind == OutlineStepKind.Close)
                    continue;
                Extend(step.X, step.Y);
                if (step.Kind == OutlineStepKind.Quadratic)
                    Extend(step.ControlX, step.ControlY);
            }
            void Extend(float x, float y)
            {
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
            // The mask box: the control box in pixels, snapped outwards to whole pixels (FreeType's cbox placement).
            int left = (int)MathF.Floor(minX + subpixelX), right = (int)MathF.Ceiling(maxX + subpixelX);
            int bottom = (int)MathF.Floor(minY), top = (int)MathF.Ceiling(maxY);
            _width = right - left;
            _height = top - bottom;
            if (_width <= 0 || _height <= 0)
                return null;
            int cells = _width * _height + 1;
            if (_accumulation.Length < cells)
                _accumulation = new float[Math.Max(cells, _accumulation.Length * 2)];
            Array.Clear(_accumulation, 0, cells);
            // Pixel space, y down from the mask's top.
            _offsetX = subpixelX - left;
            _offsetY = top;

            float startX = 0, startY = 0, x0 = 0, y0 = 0;
            foreach (OutlineStep step in _steps)
            {
                float x = step.X + _offsetX, y = _offsetY - step.Y;
                switch (step.Kind)
                {
                    case OutlineStepKind.Move:
                        (startX, startY, x0, y0) = (x, y, x, y);
                        break;
                    case OutlineStepKind.Line:
                        Line(x0, y0, x, y);
                        (x0, y0) = (x, y);
                        break;
                    case OutlineStepKind.Quadratic:
                        Quadratic(x0, y0, step.ControlX + _offsetX, _offsetY - step.ControlY, x, y);
                        (x0, y0) = (x, y);
                        break;
                    case OutlineStepKind.Close:
                        if (x0 != startX || y0 != startY)
                            Line(x0, y0, startX, startY);
                        (x0, y0) = (startX, startY);
                        break;
                }
            }

            var coverage = new byte[_width * _height];
            float sum = 0;
            for (int i = 0; i < coverage.Length; i++)
            {
                sum += _accumulation[i];
                coverage[i] = (byte)MathF.Round(Math.Min(Math.Abs(sum), 1) * 255);
            }
            return new GlyphMask(left, top, _width, _height, coverage);
        }

        private static float Snap(float fontUnits, double scale) => (float)(Math.Round(fontUnits * scale / 65536, MidpointRounding.AwayFromZero) / 64);

        private void Quadratic(float x0, float y0, float cx, float cy, float x1, float y1)
        {
            // FreeType's subdivision (ftgrays.c, gray_render_conic), so curves flatten into the same lines as the masks Chromium
            // shows: halve until the control point's deviation, divided by four per halving, is within a quarter pixel.
            float deviation = Math.Max(Math.Abs(x0 + x1 - 2 * cx), Math.Abs(y0 + y1 - 2 * cy));
            int segments = 1;
            while (deviation > 0.25f)
            {
                deviation /= 4;
                segments *= 2;
            }
            float px = x0, py = y0;
            for (int i = 1; i <= segments; i++)
            {
                float t = (float)i / segments, u = 1 - t;
                float x = u * u * x0 + 2 * u * t * cx + t * t * x1, y = u * u * y0 + 2 * u * t * cy + t * t * y1;
                Line(px, py, x, y);
                (px, py) = (x, y);
            }
        }

        /// <summary>Accumulates a line's signed area and cover into the cells it crosses, row by row (font-rs's line routine).</summary>
        private void Line(float x0, float y0, float x1, float y1)
        {
            if (y0 == y1)
                return;
            float direction = 1;
            if (y0 > y1)
            {
                direction = -1;
                (x0, y0, x1, y1) = (x1, y1, x0, y0);
            }
            float slope = (x1 - x0) / (y1 - y0);
            float y0Clamped = Math.Max(y0, 0);
            float x = x0 + (y0Clamped - y0) * slope;
            int rowStart = (int)y0Clamped, rowEnd = Math.Min(_height, (int)MathF.Ceiling(y1));
            for (int row = rowStart; row < rowEnd; row++)
            {
                int line = row * _width;
                float dy = Math.Min(row + 1, y1) - Math.Max(row, y0);
                float xNext = x + slope * dy;
                float d = dy * direction;
                (float xa, float xb) = x < xNext ? (x, xNext) : (xNext, x);
                float xaFloor = MathF.Floor(xa);
                int xaInt = (int)xaFloor;
                float xbCeil = MathF.Ceiling(xb);
                int xbInt = (int)xbCeil;
                if (xbInt <= xaInt + 1)
                {
                    float middle = 0.5f * (xa + xb) - xaFloor;
                    Add(line + xaInt, d - d * middle);
                    Add(line + xaInt + 1, d * middle);
                }
                else
                {
                    float s = 1 / (xb - xa);
                    float x0f = xa - xaFloor;
                    float a0 = 0.5f * s * (1 - x0f) * (1 - x0f);
                    float x1f = xb - xbCeil + 1;
                    float am = 0.5f * s * x1f * x1f;
                    Add(line + xaInt, d * a0);
                    if (xbInt == xaInt + 2)
                        Add(line + xaInt + 1, d * (1 - a0 - am));
                    else
                    {
                        float a1 = s * (1.5f - x0f);
                        Add(line + xaInt + 1, d * (a1 - a0));
                        for (int xi = xaInt + 2; xi < xbInt - 1; xi++)
                            Add(line + xi, d * s);
                        float a2 = a1 + (xbInt - xaInt - 3) * s;
                        Add(line + xbInt - 1, d * (1 - a2 - am));
                    }
                    Add(line + xbInt, d * am);
                }
                x = xNext;
            }
        }

        private void Add(int index, float value)
        {
            if ((uint)index < (uint)(_width * _height + 1))
                _accumulation[index] += value;
        }
    }
}
