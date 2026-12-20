using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using AsyncStatus = Windows.Foundation.AsyncStatus;
using WindowsBuffer = Windows.Storage.Streams.Buffer;

internal static class TrayMenuText
{
    private const int MaxWidth = 480;
    private const int MaxHeight = 600;
    private const int RecognitionTimeoutMs = 650;

    // The caller supplies only the verified menu's client area. Returned coordinates are bitmap-relative.
    internal static bool TryFindExit(Bitmap menu, out Rectangle exit)
    {
        exit = Rectangle.Empty;
        if (menu == null || menu.Width < 32 || menu.Height < 20 ||
            menu.Width > MaxWidth || menu.Height > MaxHeight) return false;

        try
        {
            var engine = OcrEngine.TryCreateFromLanguage(new Language("zh-CN"));
            if (engine == null) return false;

            // Agreement at two sizes reduces the chance of treating a partial label as an exit item.
            var elapsed = Stopwatch.StartNew();
            var first = ReadExit(engine, menu, 2, elapsed);
            if (first == null) return false;
            var second = ReadExit(engine, menu, 3, elapsed);
            if (second == null) return false;

            Rectangle commonBounds = Rectangle.Intersect(first.Value, second.Value);
            if (commonBounds.Width < 8 || commonBounds.Height < 6) return false;
            if (HasTrailingInk(menu, Rectangle.Union(first.Value, second.Value))) return false;
            exit = commonBounds;
            return true;
        }
        catch (COMException) { }
        catch (AggregateException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (InvalidCastException) { }
        catch (PlatformNotSupportedException) { }
        catch (UnauthorizedAccessException) { }
        exit = Rectangle.Empty;
        return false;
    }

    private static Rectangle? ReadExit(OcrEngine engine, Bitmap menu, int scale, Stopwatch elapsed)
    {
        if (elapsed.ElapsedMilliseconds >= RecognitionTimeoutMs) return null;
        using (var magnified = Magnify(menu, scale))
        using (var input = SoftwareBitmap.CreateCopyFromBuffer(ReadPixels(magnified),
            BitmapPixelFormat.Bgra8, magnified.Width, magnified.Height, BitmapAlphaMode.Ignore))
        {
            var recognition = engine.RecognizeAsync(input);
            while (recognition.Status == AsyncStatus.Started && elapsed.ElapsedMilliseconds < RecognitionTimeoutMs)
                Thread.Sleep(12);
            if (recognition.Status == AsyncStatus.Started) recognition.Cancel();
            if (recognition.Status != AsyncStatus.Completed) return null;

            Rectangle? match = null;
            foreach (OcrLine line in recognition.GetResults().Lines)
            {
                if (JoinWords(line) != "退出微信") continue;
                Rectangle bounds = LineBounds(line, scale);
                if (bounds.IsEmpty || !new Rectangle(Point.Empty, menu.Size).Contains(bounds) || match != null)
                    return null;
                match = bounds;
            }
            return match;
        }
    }

    private static Bitmap Magnify(Bitmap source, int scale)
    {
        var result = new Bitmap(source.Width * scale, source.Height * scale, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(result))
        {
            graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, new Rectangle(Point.Empty, result.Size));
        }
        return result;
    }

    private static WindowsBuffer ReadPixels(Bitmap source)
    {
        int rowBytes = source.Width * 4;
        var length = (uint)(rowBytes * source.Height);
        var buffer = new WindowsBuffer(length);
        buffer.Length = length;
        IntPtr destination;
        Marshal.ThrowExceptionForHR(((IBufferByteAccess)(object)buffer).GetBuffer(out destination));
        var data = source.LockBits(new Rectangle(Point.Empty, source.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new byte[rowBytes];
            for (int row = 0; row < source.Height; row++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, 0, rowBytes);
                Marshal.Copy(pixels, 0, IntPtr.Add(destination, row * rowBytes), rowBytes);
            }
        }
        finally
        {
            source.UnlockBits(data);
        }
        return buffer;
    }

    [ComImport, Guid("905A0FEF-BC53-11DF-8C49-001E4FC686DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBufferByteAccess
    {
        [PreserveSig] int GetBuffer(out IntPtr buffer);
    }

    private static string JoinWords(OcrLine line)
    {
        var text = new StringBuilder();
        foreach (OcrWord word in line.Words)
            foreach (char character in word.Text)
                if (!char.IsWhiteSpace(character)) text.Append(character);
        return text.ToString();
    }

    private static Rectangle LineBounds(OcrLine line, int scale)
    {
        Rectangle bounds = Rectangle.Empty;
        foreach (OcrWord word in line.Words)
        {
            var box = word.BoundingRect;
            Rectangle area = Rectangle.FromLTRB((int)Math.Floor(box.X / scale), (int)Math.Floor(box.Y / scale),
                (int)Math.Ceiling((box.X + box.Width) / scale), (int)Math.Ceiling((box.Y + box.Height) / scale));
            bounds = bounds.IsEmpty ? area : Rectangle.Union(bounds, area);
        }
        return bounds;
    }

    private static bool HasTrailingInk(Bitmap menu, Rectangle label)
    {
        int firstColumn = label.Right + 3;
        int referenceColumn = menu.Width - 9;
        if (firstColumn >= referenceColumn) return true;

        int top = label.Top + 1;
        int bottom = label.Bottom - 1;
        var background = new Color[bottom - top];
        for (int y = top; y < bottom; y++) background[y - top] = menu.GetPixel(referenceColumn, y);

        // A longer item can otherwise be mistaken for the exact exit command.
        int nearbyInk = 0;
        int lastColumn = Math.Min(referenceColumn - 1, label.Right + label.Height * 3);
        for (int x = firstColumn; x <= lastColumn; x++)
        {
            for (int y = top; y < bottom; y++)
            {
                Color pixel = menu.GetPixel(x, y);
                Color adjacent = background[y - top];
                int difference = Math.Abs(pixel.R - adjacent.R) + Math.Abs(pixel.G - adjacent.G) +
                    Math.Abs(pixel.B - adjacent.B);
                if (difference > 120 && ++nearbyInk >= 6) return true;
            }
        }
        return false;
    }

}
