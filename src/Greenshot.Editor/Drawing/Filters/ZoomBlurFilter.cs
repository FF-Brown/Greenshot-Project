/*
 * Greenshot - a free and open source screenshot tool
 * Copyright (C) 2007-2026 Thomas Braun, Jens Klingen, Robin Krom
 * 
 * For more information see: https://getgreenshot.org/
 * The Greenshot project is hosted on GitHub https://github.com/greenshot/greenshot
 * 
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 * 
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 * 
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dapplo.Windows.Common.Extensions;
using Dapplo.Windows.Common.Structs;
using Greenshot.Base.Core;
using Greenshot.Base.Interfaces.Drawing;
using Greenshot.Editor.Drawing.Fields;
using Greenshot.ImageSharpDrawing;
using SixLabors.ImageSharp.PixelFormats;

namespace Greenshot.Editor.Drawing.Filters
{
    /// <summary>
    /// Zoom blur around the ellipses of the elements: the ellipse stays sharp, outside it the pixels are smeared toward the middle of the nearest
    /// ellipse, the further from its edge the longer. The blur radius is the length of the streaks in percent of the distance to the edge.
    /// </summary>
    [Serializable]
    public class ZoomBlurFilter : AbstractFilter
    {
        private const int MaxSamples = 48;

        public ZoomBlurFilter(DrawableContainer parent) : base(parent)
        {
            AddField(GetType(), FieldType.BLUR_RADIUS, 15);
        }

        internal float Strength => Math.Min(Math.Max(GetFieldValueAsInt(FieldType.BLUR_RADIUS), 0), 100) / 100f;

        // A streak is at most the strength x the distance to the middle, which is at most the diagonal of the image
        protected override int ClipMargin
        {
            get
            {
                var image = parent?.Parent?.Image;
                if (image == null)
                {
                    return 0;
                }
                return (int)Math.Ceiling(Strength * Math.Sqrt((double)image.Width * image.Width + (double)image.Height * image.Height));
            }
        }

        public override void Apply(Graphics graphics, Bitmap applyBitmap, IEnumerable<NativeRect> rects, RenderMode renderMode)
        {
            if (graphics == null || applyBitmap == null || rects == null)
            {
                return;
            }

            var focuses = rects.Select(rect => rect.Normalize()).Where(rect => rect.Width > 0 && rect.Height > 0).ToList();
            float strength = Strength;
            var imageBounds = new NativeRect(0, 0, applyBitmap.Width, applyBitmap.Height);
            NativeRect target = Rectangle.Ceiling(graphics.ClipBounds);
            target = target.Intersect(imageBounds);
            if (focuses.Count == 0 || strength <= 0 || target.Width <= 0 || target.Height <= 0)
            {
                return;
            }

            var source = target.Inflate(ClipMargin, ClipMargin).Intersect(imageBounds);
            bool premultiplied = applyBitmap.PixelFormat == PixelFormat.Format32bppPArgb;
            var sourcePixels = new Bgra32[source.Width * source.Height];
            BitmapPixels.ProcessPixelRows<Bgra32>(applyBitmap, source, pixels =>
            {
                for (int y = 0; y < pixels.Height; y++)
                {
                    pixels.GetRowSpan(y).CopyTo(sourcePixels.AsSpan(y * source.Width, source.Width));
                }
            }, ImageLockMode.ReadOnly);

            var result = ZoomBlur(sourcePixels, source, target, focuses, strength, premultiplied);

            using var blurred = new Bitmap(target.Width, target.Height, premultiplied ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppArgb);
            BitmapPixels.ProcessPixelRows<Bgra32>(blurred, pixels =>
            {
                for (int y = 0; y < pixels.Height; y++)
                {
                    result.AsSpan(y * target.Width, target.Width).CopyTo(pixels.GetRowSpan(y));
                }
            }, ImageLockMode.WriteOnly);

            var state = graphics.Save();
            try
            {
                // Replaces the pixels, blending a transparent pixel over itself would make it more opaque
                graphics.CompositingMode = CompositingMode.SourceCopy;
                // Mirrored at the edges: when the editor zooms, GDI+ would mix the border pixels with transparency
                using var attributes = new ImageAttributes();
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(blurred, target, 0, 0, target.Width, target.Height, GraphicsUnit.Pixel, attributes);
            }
            finally
            {
                graphics.Restore(state);
            }
        }

        /// <summary>
        /// The zoom blur of the target area
        /// </summary>
        /// <param name="sourcePixels">The pixels of the source area, row by row</param>
        /// <param name="source">The area which is read, it contains the target</param>
        /// <param name="target">The area which is blurred</param>
        /// <param name="focuses">The bounds of the ellipses which stay sharp</param>
        /// <param name="strength">The length of the streaks, as part of the distance to the edge of the ellipse (0-1)</param>
        /// <param name="premultiplied">True when the pixels are premultiplied with their alpha</param>
        /// <returns>The pixels of the target area, row by row</returns>
        internal static Bgra32[] ZoomBlur(Bgra32[] sourcePixels, NativeRect source, NativeRect target, IReadOnlyList<NativeRect> focuses, float strength,
            bool premultiplied)
        {
            var streaks = new Streaks(focuses, strength);
            var result = new Bgra32[target.Width * target.Height];
            Parallel.For(0, target.Height, row =>
            {
                int y = target.Y + row;
                float pointY = y + 0.5f;
                for (int column = 0; column < target.Width; column++)
                {
                    int x = target.X + column;
                    float pointX = x + 0.5f;
                    int samples = streaks.Of(pointX, pointY, out float streakX, out float streakY);
                    if (samples < 2)
                    {
                        result[row * target.Width + column] = sourcePixels[(y - source.Y) * source.Width + x - source.X];
                        continue;
                    }

                    long sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                    for (int sample = 0; sample < samples; sample++)
                    {
                        float part = sample / (float)(samples - 1);
                        int sampleX = Clamp((int)(pointX + streakX * part), source.Left, source.Right - 1);
                        int sampleY = Clamp((int)(pointY + streakY * part), source.Top, source.Bottom - 1);
                        var pixel = sourcePixels[(sampleY - source.Y) * source.Width + sampleX - source.X];
                        // Weighted by alpha, so the color of transparent pixels doesn't show
                        int weight = premultiplied ? 1 : pixel.A;
                        sumR += pixel.R * weight;
                        sumG += pixel.G * weight;
                        sumB += pixel.B * weight;
                        sumA += pixel.A;
                    }

                    long divisor = premultiplied ? samples : sumA;
                    result[row * target.Width + column] = divisor == 0
                        ? default
                        : new Bgra32(Average(sumR, divisor), Average(sumG, divisor), Average(sumB, divisor), Average(sumA, samples));
                }
            });
            return result;
        }

        /// <summary>
        /// The zoom blur of float pixels with straight alpha, e.g. of an HDR image (see ElementImageFilters)
        /// </summary>
        /// <param name="source">The pixels of the image</param>
        /// <param name="result">Gets the blurred pixels, the size of the source</param>
        /// <param name="focuses">The bounds of the ellipses which stay sharp</param>
        /// <param name="strength">The length of the streaks, as part of the distance to the edge of the ellipse (0-1)</param>
        internal static void ZoomBlur(SixLabors.ImageSharp.Image<RgbaVector> source, SixLabors.ImageSharp.Image<RgbaVector> result,
            IReadOnlyList<NativeRect> focuses, float strength)
        {
            var streaks = new Streaks(focuses, strength);
            int width = source.Width;
            int height = source.Height;
            Parallel.For(0, height, y =>
            {
                var resultRow = FloatPixels.Vectors(result, y);
                float pointY = y + 0.5f;
                for (int x = 0; x < width; x++)
                {
                    float pointX = x + 0.5f;
                    int samples = streaks.Of(pointX, pointY, out float streakX, out float streakY);
                    if (samples < 2)
                    {
                        resultRow[x] = FloatPixels.Vectors(source, y)[x];
                        continue;
                    }

                    var sum = Vector3.Zero;
                    float sumA = 0;
                    for (int sample = 0; sample < samples; sample++)
                    {
                        float part = sample / (float)(samples - 1);
                        int sampleX = Clamp((int)(pointX + streakX * part), 0, width - 1);
                        int sampleY = Clamp((int)(pointY + streakY * part), 0, height - 1);
                        var pixel = FloatPixels.Vectors(source, sampleY)[sampleX];
                        sum += new Vector3(pixel.X, pixel.Y, pixel.Z) * pixel.W;
                        sumA += pixel.W;
                    }
                    resultRow[x] = sumA > 0 ? new Vector4(sum / sumA, sumA / samples) : Vector4.Zero;
                }
            });
        }

        /// <summary>
        /// The streak of a point: toward the middle of the nearest ellipse, none inside it
        /// </summary>
        private sealed class Streaks
        {
            private readonly float[] _centerX;
            private readonly float[] _centerY;
            private readonly float[] _inverseRadiusX;
            private readonly float[] _inverseRadiusY;
            private readonly float _strength;

            public Streaks(IReadOnlyList<NativeRect> focuses, float strength)
            {
                int count = focuses.Count;
                _centerX = new float[count];
                _centerY = new float[count];
                _inverseRadiusX = new float[count];
                _inverseRadiusY = new float[count];
                for (int i = 0; i < count; i++)
                {
                    var focus = focuses[i];
                    _centerX[i] = focus.X + focus.Width / 2f;
                    _centerY[i] = focus.Y + focus.Height / 2f;
                    _inverseRadiusX[i] = 2f / focus.Width;
                    _inverseRadiusY[i] = 2f / focus.Height;
                }
                _strength = strength;
            }

            /// <returns>The number of samples along the streak, below 2 the pixel stays as it is</returns>
            public int Of(float pointX, float pointY, out float streakX, out float streakY)
            {
                // The distance is 1 on the edge of an ellipse
                float nearest = float.MaxValue;
                float middleX = 0, middleY = 0;
                for (int i = 0; i < _centerX.Length; i++)
                {
                    float dx = (pointX - _centerX[i]) * _inverseRadiusX[i];
                    float dy = (pointY - _centerY[i]) * _inverseRadiusY[i];
                    float distance = dx * dx + dy * dy;
                    if (distance < nearest)
                    {
                        nearest = distance;
                        middleX = _centerX[i];
                        middleY = _centerY[i];
                    }
                }

                // 0 on the edge, so there is no hard border
                float reach = nearest <= 1 ? 0 : _strength * (1 - 1 / (float)Math.Sqrt(nearest));
                streakX = (middleX - pointX) * reach;
                streakY = (middleY - pointY) * reach;
                return Math.Min(MaxSamples, (int)Math.Sqrt(streakX * streakX + streakY * streakY) + 1);
            }
        }

        private static int Clamp(int value, int minimum, int maximum) => value < minimum ? minimum : value > maximum ? maximum : value;

        private static byte Average(long sum, long count) => (byte)((sum + count / 2) / count);
    }
}
