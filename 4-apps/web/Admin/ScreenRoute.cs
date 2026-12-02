using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using OsNet.Devices;

namespace Admin;

/// <summary>
/// <c>GET /screen</c> (GPU-Device-Plan.md R0): what the display shows, as a PNG, from the host's
/// <see cref="IScreenCapture"/>, which reads the memory scanned out. <c>?scale=N</c> scales it down by N.
/// </summary>
/// <remarks>
/// The frame is copied into a buffer rented from the shared pool (14 MiB at 2560×1440, kept by the pool between
/// requests), then encoded outside any lock of the host's. Each capture is logged, so the machine's own screen shows
/// that it was read.
/// </remarks>
internal static class ScreenRoute
{
    public const int MaxScale = 8;

    /// <summary>A capture and its PNG; <see cref="Png"/> is null when nothing was captured, and <see cref="Result"/> says why.</summary>
    public sealed record Shot(ScreenCaptureResult Result, byte[] Png, int Width, int Height, double ReadMilliseconds, double EncodeMilliseconds);

    public static void Map(WebApplication app, IScreenCapture capture) => app.MapGet("/screen", context => Get(context, capture));

    /// <summary>Captures the screen into a rented buffer, sized by asking first, and encodes it.</summary>
    public static Shot Take(IScreenCapture capture, int scale)
    {
        uint[] pixels = [];
        try
        {
            long started = Stopwatch.GetTimestamp();
            ScreenCaptureResult result = capture.Capture(pixels);
            for (int attempt = 0; result.Status == ScreenCaptureStatus.BufferTooSmall && attempt < 3; attempt++)
            {
                Return(pixels);
                pixels = ArrayPool<uint>.Shared.Rent(result.Width * result.Height);
                started = Stopwatch.GetTimestamp();
                result = capture.Capture(pixels);
            }
            double read = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (result.Status != ScreenCaptureStatus.Captured)
                return new Shot(result, null, 0, 0, read, 0);
            (int width, int height) = PngEncoder.ScaledSize(result.Width, result.Height, scale);
            if (width == 0 || height == 0)
                return new Shot(result with { Status = ScreenCaptureStatus.Unreadable, Source = $"{result.Width}x{result.Height} scaled down {scale} times is empty" },
                    null, 0, 0, read, 0);
            started = Stopwatch.GetTimestamp();
            var png = new MemoryStream();
            PngEncoder.Write(png, pixels, result.Width, result.Height, scale);
            return new Shot(result, png.ToArray(), width, height, read, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            Return(pixels);
        }

        static void Return(uint[] pixels)
        {
            if (pixels.Length != 0)
                ArrayPool<uint>.Shared.Return(pixels);
        }
    }

    /// <summary><c>?scale=N</c>: 1 when absent; null, or why the value is not a scale.</summary>
    public static string Scale(string text, out int scale)
    {
        scale = 1;
        return string.IsNullOrEmpty(text) || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out scale) && scale is >= 1 and <= MaxScale
            ? null : $"scale={text}: a whole number from 1 to {MaxScale}";
    }

    private static async Task Get(HttpContext context, IScreenCapture capture)
    {
        if (Scale(context.Request.Query["scale"], out int scale) is { } error)
        {
            await Text(context, StatusCodes.Status400BadRequest, error);
            return;
        }
        if (capture == null)
        {
            await Text(context, StatusCodes.Status404NotFound, "this host offers no screen capture");
            return;
        }
        Shot shot = Take(capture, scale);
        ScreenCaptureResult result = shot.Result;
        if (shot.Png == null)
        {
            await Text(context, result.Status == ScreenCaptureStatus.NoScreen ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict,
                $"{result.Status}: {result.Source}");
            return;
        }
        string scaled = scale == 1 ? "" : $", scaled down {scale} times to {shot.Width}x{shot.Height}";
        Console.WriteLine($"admin: screen: {result.Width}x{result.Height}, {result.Source}{scaled}: read in {shot.ReadMilliseconds:F1} ms, " +
            $"a PNG of {shot.Png.Length / 1024} KiB in {shot.EncodeMilliseconds:F1} ms");
        context.Response.ContentType = "image/png";
        context.Response.ContentLength = shot.Png.Length;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Screen"] = $"{result.Width}x{result.Height}, {result.Source}{scaled}";
        context.Response.Headers["Server-Timing"] = string.Create(CultureInfo.InvariantCulture,
            $"read;dur={shot.ReadMilliseconds:F1}, encode;dur={shot.EncodeMilliseconds:F1}");
        await context.Response.Body.WriteAsync(shot.Png, context.RequestAborted);
    }

    private static Task Text(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsync(message + "\n");
    }
}
