using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Admin;

/// <summary>
/// Files to and from the machine (Remote-Diagnostics-Plan.md A3): <c>PUT /files/PATH</c> writes the request's body to
/// <c>/PATH</c>, which must be under <see cref="WritableRoot"/>; <c>GET</c> reads any file back; <c>DELETE</c> removes one
/// under <see cref="WritableRoot"/>.
/// </summary>
/// <remarks>
/// A write streams into <c>PATH.part</c>, hashing as it goes, and renames it over <c>PATH</c> only once the body has
/// all arrived: an upload cut short leaves the old file in place. The answer names the bytes and the SHA-256 written, for
/// the client to compare with its own, and how much of its time went to the file system (<c>writeMilliseconds</c>) rather
/// than to waiting for the body.
/// </remarks>
internal static class FileRoutes
{
    /// <summary>The writable file system: the virtio disk in QEMU, the RAM disk on the device.</summary>
    public const string WritableRoot = "/disk";

    private const string PartialSuffix = ".part";

    /// <summary>What a write takes from the body at a time: large writes, since FAT pays per call.</summary>
    private const int ChunkBytes = 256 * 1024;

    public static void Map(WebApplication app)
    {
        app.MapPut("/files/{**path}", Put);
        app.MapGet("/files/{**path}", Get);
        app.MapDelete("/files/{**path}", Delete);
    }

    /// <summary>The machine's path for a route's <paramref name="routePath"/>, or null and why it is not one.</summary>
    /// <param name="writable">Whether the path must lie under <see cref="WritableRoot"/>.</param>
    public static string GuestPath(string routePath, bool writable, out string error)
    {
        string[] segments = (routePath ?? "").Split('/');
        if (segments.Length == 0 || segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Any(c => c == '\\' || char.IsControl(c))))
        {
            error = $"/{routePath}: not a path (no empty, \".\" or \"..\" parts)";
            return null;
        }
        string path = "/" + string.Join('/', segments);
        if (writable && (segments.Length < 2 || "/" + segments[0] != WritableRoot))
        {
            error = $"{path}: only files under {WritableRoot}/ are written";
            return null;
        }
        error = null;
        return path;
    }

    private static async Task Put(HttpContext context)
    {
        if (await TargetAsync(context, writable: true) is not { } path)
            return;
        if (Directory.Exists(path))
        {
            await Answer(context, StatusCodes.Status409Conflict, $"{path}: a directory");
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = null;            // Kestrel's 30 MB: an image is larger
        string partial = path + PartialSuffix;
        var clock = Stopwatch.StartNew();
        var writing = new Stopwatch();
        long bytes = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            writing.Start();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
            {
                writing.Stop();
                int read;
                while ((read = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, context.RequestAborted)) > 0)
                {
                    sha256.AppendData(buffer, 0, read);
                    writing.Start();
                    await file.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                    writing.Stop();
                    bytes += read;
                }
                writing.Start();
            }
            File.Move(partial, path, overwrite: true);
            writing.Stop();
            string hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
            long milliseconds = clock.ElapsedMilliseconds, writeMilliseconds = writing.ElapsedMilliseconds;
            Console.WriteLine($"admin: wrote {path}: {bytes} bytes in {milliseconds} ms, {writeMilliseconds} ms of it on {WritableRoot}");
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new { path, bytes, sha256 = hash, milliseconds, writeMilliseconds }) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            TryDelete(partial);
            if (!context.RequestAborted.IsCancellationRequested)
                await Answer(context, StatusCodes.Status500InternalServerError, $"{path}: {e.Message} after {bytes} bytes");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task Get(HttpContext context)
    {
        if (await TargetAsync(context, writable: false) is not { } path)
            return;
        FileStream file;
        try
        {
            file = File.OpenRead(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            await Answer(context, StatusCodes.Status404NotFound, $"{path}: no such file");
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Answer(context, StatusCodes.Status403Forbidden, $"{path}: {e.Message}");
            return;
        }
        await using (file)
        {
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = file.Length;
            await file.CopyToAsync(context.Response.Body, ChunkBytes, context.RequestAborted);
        }
    }

    private static async Task Delete(HttpContext context)
    {
        if (await TargetAsync(context, writable: true) is not { } path)
            return;
        if (!File.Exists(path))
        {
            await Answer(context, StatusCodes.Status404NotFound, $"{path}: no such file");
            return;
        }
        try
        {
            File.Delete(path);
            await Answer(context, StatusCodes.Status200OK, $"{path}: deleted");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Answer(context, StatusCodes.Status500InternalServerError, $"{path}: {e.Message}");
        }
    }

    /// <summary>The request's path on the machine; null once a 400 or 403 has answered.</summary>
    private static async Task<string> TargetAsync(HttpContext context, bool writable)
    {
        string routePath = context.Request.RouteValues["path"] as string;
        string path = GuestPath(routePath, writable, out string error);
        if (path == null)
        {
            bool outside = writable && GuestPath(routePath, writable: false, out _) != null;
            await Answer(context, outside ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest, error);
        }
        return path;
    }

    private static Task Answer(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(message + "\n");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
