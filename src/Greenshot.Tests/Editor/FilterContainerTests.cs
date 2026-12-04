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

using System.Drawing;
using Dapplo.Windows.Common.Extensions;
using Dapplo.Windows.Common.Structs;
using System.IO;
using System.Linq;
using Greenshot.Editor.Drawing;
using Greenshot.Editor.Drawing.Fields;
using Greenshot.Editor.Drawing.Filters;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using static Greenshot.Editor.Drawing.FilterContainer;

namespace Greenshot.Tests.Editor
{
    /// <summary>
    /// Loading a .greenshot file must keep the settings of the filters, not take the last used ones
    /// </summary>
    public class FilterContainerTests
    {
        public FilterContainerTests()
        {
            TestEnvironment.EnsureInitialized();
        }

        private static T SaveAndLoad<T>(Surface surface) where T : DrawableContainer
        {
            using var stream = new MemoryStream();
            surface.SaveElementsToStream(stream);
            stream.Position = 0;
            using var loadedSurface = new Surface(new Bitmap(100, 100));
            loadedSurface.LoadElementsFromStream(stream);
            return Assert.Single(loadedSurface.Elements.OfType<T>());
        }

        [Fact]
        public void Obfuscate_KeepsTheBlurRadiusOnLoad()
        {
            using var surface = new Surface(new Bitmap(100, 100));
            DrawableContainer obfuscate = new ObfuscateContainer(surface);
            obfuscate.SetFieldValue(FieldType.PREPARED_FILTER_OBFUSCATE, PreparedFilter.BLUR);
            obfuscate.SetFieldValue(FieldType.BLUR_RADIUS, 12);
            surface.AddElement(obfuscate, false, false);

            DrawableContainer loaded = SaveAndLoad<ObfuscateContainer>(surface);

            Assert.Equal(12, loaded.GetField(FieldType.BLUR_RADIUS).Value);
            Assert.Single(loaded.Filters);
        }

        [Fact]
        public void Highlight_KeepsTheColorOnLoad()
        {
            using var surface = new Surface(new Bitmap(100, 100));
            DrawableContainer highlight = new HighlightContainer(surface);
            highlight.SetFieldValue(FieldType.PREPARED_FILTER_HIGHLIGHT, PreparedFilter.TEXT_HIGHTLIGHT);
            highlight.SetFieldValue(FieldType.FILL_COLOR, Color.Red);
            surface.AddElement(highlight, false, false);

            DrawableContainer loaded = SaveAndLoad<HighlightContainer>(surface);

            Assert.Equal(Color.Red.ToArgb(), ((Color)loaded.GetField(FieldType.FILL_COLOR).Value).ToArgb());
            Assert.Single(loaded.Filters);
        }

        [Fact]
        public void Obfuscate_LoadedContainer_StillChangesItsFilter()
        {
            using var surface = new Surface(new Bitmap(100, 100));
            DrawableContainer obfuscate = new ObfuscateContainer(surface);
            obfuscate.SetFieldValue(FieldType.PREPARED_FILTER_OBFUSCATE, PreparedFilter.BLUR);
            surface.AddElement(obfuscate, false, false);
            DrawableContainer loaded = SaveAndLoad<ObfuscateContainer>(surface);

            loaded.SetFieldValue(FieldType.PREPARED_FILTER_OBFUSCATE, PreparedFilter.PIXELIZE);

            Assert.True(loaded.HasField(FieldType.PIXEL_SIZE));
            Assert.False(loaded.HasField(FieldType.BLUR_RADIUS));
        }

        [Fact]
        public void Highlight_ZoomBlur_KeepsItsFilterOnLoad()
        {
            using var surface = new Surface(new Bitmap(100, 100));
            DrawableContainer highlight = new HighlightContainer(surface) { Left = 20, Top = 20, Width = 40, Height = 30 };
            highlight.SetFieldValue(FieldType.PREPARED_FILTER_HIGHLIGHT, PreparedFilter.ZOOM_BLUR);
            highlight.SetFieldValue(FieldType.BLUR_RADIUS, 40);
            surface.AddElement(highlight, false, false);

            DrawableContainer loaded = SaveAndLoad<HighlightContainer>(surface);

            Assert.Equal(40, loaded.GetField(FieldType.BLUR_RADIUS).Value);
            var filter = Assert.IsType<ZoomBlurFilter>(Assert.Single(loaded.Filters));
            Assert.True(filter.Invert);
        }

        [Fact]
        public void ZoomBlur_KeepsTheEllipseSharp_AndSmearsOutsideTowardItsMiddle()
        {
            // Vertical stripes of 1 pixel: a streak along a row mixes them, one along a column doesn't
            var area = new NativeRect(0, 0, 100, 100);
            var pixels = new Bgra32[100 * 100];
            for (int y = 0; y < 100; y++)
            {
                for (int x = 0; x < 100; x++)
                {
                    pixels[y * 100 + x] = x % 2 == 0 ? new Bgra32(0, 0, 0, 255) : new Bgra32(255, 255, 255, 255);
                }
            }
            var focus = new NativeRect(40, 40, 20, 20);

            var result = ZoomBlurFilter.ZoomBlur(pixels, area, area, new[] { focus }, 0.5f, false);

            Assert.Equal(pixels[50 * 100 + 50], result[50 * 100 + 50]);
            Assert.Equal(pixels[50 * 100 + 45], result[50 * 100 + 45]);
            Assert.InRange(result[50 * 100 + 95].R, (byte)64, (byte)192);
            Assert.Equal(pixels[95 * 100 + 50], result[95 * 100 + 50]);
        }

        [Fact]
        public void FilterReadArea_RepaintsTheWholeFilterAndWhatItReadsAround()
        {
            using var surface = new Surface(new Bitmap(400, 300));
            var obfuscate = new ObfuscateContainer(surface) { Left = 100, Top = 100, Width = 50, Height = 20 };
            obfuscate.SetFieldValue(FieldType.PREPARED_FILTER_OBFUSCATE, PreparedFilter.BLUR);
            obfuscate.SetFieldValue(FieldType.BLUR_RADIUS, 5);
            surface.AddElement(obfuscate, false, false);
            var image = new NativeRect(0, 0, 400, 300);

            // An arrow moved over a part of it: the whole blur and the 2 x 5 pixels it reads around it are repainted
            var clip = new NativeRect(110, 105, 5, 5);
            Assert.Equal(obfuscate.DrawingBounds.Inflate(10, 10).Union(clip).Intersect(image), surface.Elements.FilterReadArea(clip, image));

            // Away from filters only the clip rectangle
            var elsewhere = new NativeRect(300, 250, 10, 10);
            Assert.Equal(elsewhere, surface.Elements.FilterReadArea(elsewhere, image));
        }
    }
}
