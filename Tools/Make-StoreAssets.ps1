# Draws every logo size the Store package needs from Assets\CrispHaze.png into Assets\Store.
# Run from the repository root with Windows PowerShell. Re-run after changing the source logo.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class StoreArt
{
    // Keeps only the dark, opaque pixels of the source (the mark itself) and trims to their bounds.
    public static Bitmap Mark(string path)
    {
        using (var source = new Bitmap(path))
        {
            var area = new Rectangle(0, 0, source.Width, source.Height);
            var data = source.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var pixels = new int[source.Width * source.Height];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            source.UnlockBits(data);

            int left = source.Width, top = source.Height, right = 0, bottom = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                uint p = unchecked((uint)pixels[i]);
                int a = (int)(p >> 24), light = (int)(((p >> 16 & 255) + (p >> 8 & 255) + (p & 255)) / 3);
                int alpha = a * Math.Max(0, Math.Min(255, (160 - light) * 3)) / 255;
                pixels[i] = alpha << 24 | 0x111111;
                if (alpha > 128)
                {
                    int x = i % source.Width, y = i / source.Width;
                    left = Math.Min(left, x); right = Math.Max(right, x);
                    top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                }
            }
            var mark = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            data = mark.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            mark.UnlockBits(data);
            var cropped = mark.Clone(Rectangle.FromLTRB(left, top, right + 1, bottom + 1), PixelFormat.Format32bppArgb);
            mark.Dispose();
            return cropped;
        }
    }

    // A white rounded plate with the mark on it: readable on light and dark taskbars alike.
    public static void Save(Bitmap mark, string path, int width, int height, double plateShare, bool fullBleed)
    {
        using (var image = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(image))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float side = (float)(Math.Min(width, height) * plateShare);
            float x = (width - side) / 2, y = (height - side) / 2;
            if (fullBleed) g.Clear(Color.White);
            else
            {
                float d = side * 0.44f;
                using (var plate = new GraphicsPath())
                {
                    plate.AddArc(x, y, d, d, 180, 90);
                    plate.AddArc(x + side - d, y, d, d, 270, 90);
                    plate.AddArc(x + side - d, y + side - d, d, d, 0, 90);
                    plate.AddArc(x, y + side - d, d, d, 90, 90);
                    plate.CloseFigure();
                    g.FillPath(Brushes.White, plate);
                }
            }
            float box = side * (fullBleed ? 0.62f : 0.76f);
            float scale = Math.Min(box / mark.Width, box / mark.Height);
            float w = mark.Width * scale, h = mark.Height * scale;
            using (var wrap = new ImageAttributes())
            {
                wrap.SetWrapMode(WrapMode.TileFlipXY);
                var target = new[] { new PointF((width - w) / 2, (height - h) / 2), new PointF((width + w) / 2, (height - h) / 2), new PointF((width - w) / 2, (height + h) / 2) };
                g.DrawImage(mark, target, new RectangleF(0, 0, mark.Width, mark.Height), GraphicsUnit.Pixel, wrap);
            }
            image.Save(path, ImageFormat.Png);
        }
    }
}
'@

$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'Assets\Store'
$null = New-Item -ItemType Directory -Force $out
$mark = [StoreArt]::Mark((Join-Path $root 'Assets\CrispHaze.png'))

foreach ($scale in 100, 125, 150, 200, 400) {
    $px = { param($n) [int][Math]::Round($n * $scale / 100.0, [MidpointRounding]::AwayFromZero) }
    [StoreArt]::Save($mark, "$out\Square44x44Logo.scale-$scale.png", (& $px 44), (& $px 44), 1.0, $false)
    [StoreArt]::Save($mark, "$out\StoreLogo.scale-$scale.png", (& $px 50), (& $px 50), 1.0, $false)
    [StoreArt]::Save($mark, "$out\SmallTile.scale-$scale.png", (& $px 71), (& $px 71), 1.0, $true)
    [StoreArt]::Save($mark, "$out\Square150x150Logo.scale-$scale.png", (& $px 150), (& $px 150), 1.0, $true)
    [StoreArt]::Save($mark, "$out\Wide310x150Logo.scale-$scale.png", (& $px 310), (& $px 150), 1.0, $true)
    [StoreArt]::Save($mark, "$out\LargeTile.scale-$scale.png", (& $px 310), (& $px 310), 1.0, $true)
    [StoreArt]::Save($mark, "$out\SplashScreen.scale-$scale.png", (& $px 620), (& $px 300), 0.55, $false)
}
foreach ($size in 16, 24, 32, 48, 256) {
    foreach ($form in '', '_altform-unplated', '_altform-lightunplated') {
        [StoreArt]::Save($mark, "$out\Square44x44Logo.targetsize-$size$form.png", $size, $size, 1.0, $false)
    }
}
$mark.Dispose()
"Wrote $((Get-ChildItem $out -Filter *.png).Count) images to $out"
