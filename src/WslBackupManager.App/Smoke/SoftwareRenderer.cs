using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gdi = System.Drawing;
using GdiDrawing2D = System.Drawing.Drawing2D;
using GdiImaging = System.Drawing.Imaging;

namespace WslBackupManager.App.Smoke;

/// <summary>
/// A rough stand-in for <see cref="RenderTargetBitmap"/> where WPF can't rasterize at all (a sandboxed or
/// session-less process gets fully transparent bitmaps, render tier 0). It walks the visual tree and paints each
/// visual's drawing (geometry, text as glyph outlines, images) with GDI+, honouring transforms, clips and opacity.
/// Gradients become their average colour and effects are skipped: good enough to review layout, not pixels.
/// </summary>
internal static class SoftwareRenderer
{
    private const double Tolerance = 0.15;

    /// <summary>True when every pixel is fully transparent, i.e. WPF rendered nothing.</summary>
    public static bool IsBlank(BitmapSource bitmap)
    {
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
                return false;
        }
        return true;
    }

    public static void SavePng(Visual root, int width, int height, Brush background, string path)
    {
        using var bitmap = new Gdi.Bitmap(width, height, GdiImaging.PixelFormat.Format32bppArgb);
        using (var graphics = Gdi.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = GdiDrawing2D.SmoothingMode.AntiAlias;
            graphics.InterpolationMode = GdiDrawing2D.InterpolationMode.HighQualityBicubic;
            using (var fill = ToGdiBrush(background, 1))
            {
                if (fill is not null)
                    graphics.FillRectangle(fill, 0, 0, width, height);
            }
            // The root's own offset and transform place it in the window; the snapshot is in its own coordinates.
            DrawContent(graphics, root, Matrix.Identity, 1);
            DrawChildren(graphics, root, Matrix.Identity, 1);
        }
        bitmap.Save(path, GdiImaging.ImageFormat.Png);
    }

    private static void DrawVisual(Gdi.Graphics graphics, Visual visual, Matrix parent, double opacity)
    {
        if (visual is UIElement { Visibility: not Visibility.Visible })
            return;
        opacity *= VisualTreeHelper.GetOpacity(visual);
        if (opacity <= 0.001)
            return;

        // Child coordinates → its own transform → its offset in the parent → the parent's transform.
        var matrix = VisualTreeHelper.GetTransform(visual)?.Value ?? Matrix.Identity;
        var offset = VisualTreeHelper.GetOffset(visual);
        matrix.Translate(offset.X, offset.Y);
        matrix.Append(parent);

        var state = graphics.Save();
        try
        {
            if (VisualTreeHelper.GetClip(visual) is { } clip)
            {
                using var clipPath = ToPath(clip, matrix);
                graphics.SetClip(clipPath, GdiDrawing2D.CombineMode.Intersect);
            }
            DrawContent(graphics, visual, matrix, opacity);
            DrawChildren(graphics, visual, matrix, opacity);
        }
        finally
        {
            graphics.Restore(state);
        }
    }

    private static void DrawContent(Gdi.Graphics graphics, Visual visual, Matrix matrix, double opacity)
    {
        if (VisualTreeHelper.GetDrawing(visual) is { } drawing)
            DrawDrawing(graphics, drawing, matrix, opacity);
    }

    private static void DrawChildren(Gdi.Graphics graphics, Visual visual, Matrix matrix, double opacity)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            if (VisualTreeHelper.GetChild(visual, i) is Visual child)
                DrawVisual(graphics, child, matrix, opacity);
        }
    }

    private static void DrawDrawing(Gdi.Graphics graphics, Drawing drawing, Matrix matrix, double opacity)
    {
        switch (drawing)
        {
            case DrawingGroup group:
            {
                var inner = group.Transform?.Value ?? Matrix.Identity;
                inner.Append(matrix);
                var groupOpacity = opacity * group.Opacity;
                if (groupOpacity <= 0.001)
                    return;
                var state = graphics.Save();
                try
                {
                    if (group.ClipGeometry is { } clip)
                    {
                        using var clipPath = ToPath(clip, inner);
                        graphics.SetClip(clipPath, GdiDrawing2D.CombineMode.Intersect);
                    }
                    foreach (var child in group.Children)
                        DrawDrawing(graphics, child, inner, groupOpacity);
                }
                finally
                {
                    graphics.Restore(state);
                }
                break;
            }
            case GeometryDrawing { Geometry: { } geometry } shape:
            {
                using var path = ToPath(geometry, matrix);
                using (var fill = ToGdiBrush(shape.Brush, opacity))
                {
                    if (fill is not null)
                        graphics.FillPath(fill, path);
                }
                if (shape.Pen is { Thickness: > 0 } pen && ToColor(pen.Brush, opacity) is { } stroke)
                {
                    var scale = Math.Sqrt(Math.Abs(matrix.Determinant));
                    using var gdiPen = new Gdi.Pen(stroke, (float)Math.Max(0.5, pen.Thickness * scale));
                    graphics.DrawPath(gdiPen, path);
                }
                break;
            }
            case GlyphRunDrawing { GlyphRun: { } run } text:
            {
                using var path = ToPath(run.BuildGeometry(), matrix);
                using var fill = ToGdiBrush(text.ForegroundBrush, opacity);
                if (fill is not null)
                    graphics.FillPath(fill, path);
                break;
            }
            case ImageDrawing { ImageSource: BitmapSource source } image:
                DrawImage(graphics, source, image.Rect, matrix, opacity);
                break;
        }
    }

    private static void DrawImage(Gdi.Graphics graphics, BitmapSource source, Rect rect, Matrix matrix, double opacity)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        using var bitmap = new Gdi.Bitmap(converted.PixelWidth, converted.PixelHeight, GdiImaging.PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Gdi.Rectangle(0, 0, bitmap.Width, bitmap.Height), GdiImaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        bitmap.UnlockBits(data);

        var topLeft = matrix.Transform(rect.TopLeft);
        var bottomRight = matrix.Transform(rect.BottomRight);
        var target = new Gdi.RectangleF((float)topLeft.X, (float)topLeft.Y, (float)(bottomRight.X - topLeft.X), (float)(bottomRight.Y - topLeft.Y));
        using var attributes = new GdiImaging.ImageAttributes();
        attributes.SetColorMatrix(new GdiImaging.ColorMatrix { Matrix33 = (float)opacity });
        graphics.DrawImage(bitmap, Gdi.Rectangle.Round(target), 0, 0, bitmap.Width, bitmap.Height, Gdi.GraphicsUnit.Pixel, attributes);
    }

    /// <summary>The geometry, transformed and flattened into polygons, as a GDI+ path.</summary>
    private static GdiDrawing2D.GraphicsPath ToPath(Geometry geometry, Matrix matrix)
    {
        var placed = new GeometryGroup { Transform = new MatrixTransform(matrix), FillRule = (geometry as GeometryGroup)?.FillRule ?? FillRule.Nonzero };
        placed.Children.Add(geometry);
        var flat = placed.GetFlattenedPathGeometry(Tolerance, ToleranceType.Absolute);
        var path = new GdiDrawing2D.GraphicsPath(flat.FillRule == FillRule.EvenOdd ? GdiDrawing2D.FillMode.Alternate : GdiDrawing2D.FillMode.Winding);
        foreach (var figure in flat.Figures)
        {
            var points = new List<Gdi.PointF> { ToPoint(figure.StartPoint) };
            foreach (var segment in figure.Segments)
            {
                switch (segment)
                {
                    case LineSegment line:
                        points.Add(ToPoint(line.Point));
                        break;
                    case PolyLineSegment poly:
                        points.AddRange(poly.Points.Select(ToPoint));
                        break;
                }
            }
            if (points.Count < 2)
                continue;
            path.StartFigure();
            path.AddLines([.. points]);
            if (figure.IsClosed || figure.IsFilled)
                path.CloseFigure();
        }
        return path;
    }

    private static Gdi.PointF ToPoint(Point point) => new((float)point.X, (float)point.Y);

    private static Gdi.Brush? ToGdiBrush(Brush? brush, double opacity) =>
        ToColor(brush, opacity) is { } color ? new Gdi.SolidBrush(color) : null;

    private static Gdi.Color? ToColor(Brush? brush, double opacity)
    {
        Color? color = brush switch
        {
            SolidColorBrush solid => solid.Color,
            GradientBrush { GradientStops.Count: > 0 } gradient => Average(gradient.GradientStops),
            _ => null,
        };
        if (color is not { } c)
            return null;
        var alpha = c.A * (brush?.Opacity ?? 1) * opacity;
        return alpha < 0.5 ? null : Gdi.Color.FromArgb((int)Math.Round(alpha), c.R, c.G, c.B);
    }

    private static Color Average(GradientStopCollection stops) => Color.FromArgb(
        (byte)stops.Average(s => s.Color.A), (byte)stops.Average(s => s.Color.R), (byte)stops.Average(s => s.Color.G), (byte)stops.Average(s => s.Color.B));
}
