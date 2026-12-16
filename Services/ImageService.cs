using Microsoft.EntityFrameworkCore;

using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>Outcome of an image operation. Never throws outward: failures come back as data.</summary>
public record ImageOperationResult(
    bool Ok, string Status, string? LocalPath, string? Error, int? ImageId, string? Note);

/// <summary>What the acceptance gate made of one downloaded payload: a complete image of a renderable
/// format, or the reason it must not be published.</summary>
public readonly record struct ImageProbe(bool Ok, int W, int H, string Format, string Reason);

/// <summary>Downloads the original news image to wwwroot/images (TASK.md section 4).
/// Never throws outward: all failures are returned as (null,0,0,status,error).
/// SSRF-guarded via SafeHttp, 5MB cap, image/* only, and a BOUNDED retry on the fetch itself
/// (<see cref="MaxFetchAttempts"/> attempts inside <see cref="FetchTotalSeconds"/>).
///
/// TASK.md section 11: a payload is only reported <c>ready</c> after it has been DECODED and
/// MEASURED. The previous shape of this method fetched the bytes, wrote them to disk, sniffed the
/// header for dimensions inside a try/catch that turned every failure into 0x0, and returned
/// <c>ready</c> either way. That is how a 1x1 tracking pixel, a 16x16 sprite, a half-downloaded
/// file and an HTML error page served as image/jpeg all became news images with unknown size.</summary>
public class ImageService
{
    private const long MaxBytes = 5_000_000;

    // --- acceptance gate (TASK.md section 11). Every number below is measured, not chosen to taste.
    //
    // BYTES. A 1x1 tracking pixel is 43 bytes as a GIF and 68 bytes as a PNG; a 32x32 sprite is
    // under 1 KB. The smallest of the 895 images this engine has actually stored measures 15 813
    // bytes, so an 8 000-byte floor sits ~50 % under the real minimum while clearing every stub by
    // two orders of magnitude.
    //
    // PIXELS. Measured on warthunder.com: og:image is 940x530, artwork 940x529, an in-article figure
    // 1500x500 and the full-size copy 2560x1440; the news index cards point at _thumbs/519x293/.
    // 519x293 is therefore the smallest picture the engine is ever asked to publish, and 300x180 is
    // the widest floor that still clears it. The sidebar posters on the same pages are 280x157 and
    // are correctly refused as decoration, as is every 1x1 / 16x16 / 120x120 graphic.
    public const long MinBytes = 8_000;
    public const int MinWidth = 300;
    public const int MinHeight = 180;

    /// <summary>Entropy-coded bytes a JPEG must carry between the start of its scan and the end of
    /// image. A header-only stub is a few hundred bytes; a real 940x530 frame is 85-160 KB.</summary>
    private const int MinJpegEntropyBytes = 1_000;

    // --- fetch retry (TASK.md sections 11/25).
    //
    // WHY: rows 612 and 613 of the live corpus both carry `ExtractionError = img: image fetch
    // timeout (15s)` on a CDN that re-downloads both files in well under a second. A single stalled
    // connection against a hard 15 s cancellation token, with NO retry, costs the item its picture
    // permanently — the URL is never fetched again, and nothing in the row says it was a transient
    // condition. That is a permanent loss of material over a condition that lasted 15 seconds.
    //
    // WHAT IS RETRIED: the HTTP GET only. A stall, a reset connection, a 5xx or a 429 is the
    // network not being momentarily well, and the next attempt usually is. What is NEVER retried is
    // anything about the ANSWER: a 404, a 403, a non-image Content-Type, an over-cap payload and
    // anything the acceptance gate refuses are properties of the resource, not of the moment, and
    // retrying them would only spend the item's whole image budget proving it again.
    //
    // THE BOUND is named and total, not per attempt: MaxFetchAttempts x FetchAttemptSeconds plus
    // the backoff has to stay under FetchTotalSeconds, or a hopeless host would hold the item
    // hostage for a minute. The attempt timeout is additionally clamped to whatever is left of the
    // total, so the wall-clock cost of an image is FetchTotalSeconds at worst — about what a single
    // 20 s stalled connection already cost this pipeline before.
    /// <summary>Per-attempt fetch timeout. Unchanged from the original single-shot value.</summary>
    public const int FetchAttemptSeconds = 15;
    /// <summary>Total attempts for one URL, first one included.</summary>
    public const int MaxFetchAttempts = 3;
    /// <summary>Wall-clock ceiling for one item's image, retries and backoff included.</summary>
    public const int FetchTotalSeconds = 50;
    /// <summary>Wait before attempt n+1. Indexed by the number of attempts already made, so the
    /// first retry is quick and later ones are not.</summary>
    private static readonly int[] FetchBackoffMs = [400, 1_500];

    private readonly IHttpClientFactory _http;
    private readonly IWebHostEnvironment _env;
    private readonly AppDbContext _db;
    private readonly ILogger<ImageService> _log;

    public ImageService(IHttpClientFactory http, IWebHostEnvironment env, AppDbContext db, ILogger<ImageService> log)
    {
        _http = http; _env = env; _db = db; _log = log;
    }

    /// <summary>Final manual step: choose which stored image row is the picture used for publication.
    /// The row itself is never modified or deleted — the choice is only a pointer on the item.</summary>
    public async Task<ImageOperationResult> SelectAsync(NewsItem item, int imageId, CancellationToken ct)
    {
        var img = await _db.Set<NewsImage>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == imageId && x.NewsItemId == item.Id, ct);
        if (img == null) return new(false, "error", null, "image not found for this news item", null, null);
        if (img.Status != "ready" || string.IsNullOrWhiteSpace(img.LocalPath))
            return new(false, "error", null, "image is not usable (status " + img.Status + ")", img.Id, null);
        item.SelectedImagePath = img.LocalPath;
        item.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return new(true, "ready", img.LocalPath, null, img.Id, $"selected image #{img.Id} ({img.Kind})");
    }

    public async Task<(string? LocalPath, int W, int H, string Status, string? Error)> EnsureLocalAsync(
        string imageUrl, int itemId, CancellationToken ct)
    {
        try
        {
            if (!SafeHttp.IsUrlAllowed(imageUrl, out var rs))
                return (null, 0, 0, "blocked", rs ?? "url not allowed");
            Uri u;
            try { u = new Uri(imageUrl.Trim()); }
            catch { return (null, 0, 0, "blocked", "invalid url"); }
            if (await SafeHttp.IsHostPrivateAsync(u.Host))
                return (null, 0, 0, "blocked", "private host");

            var client = _http.CreateClient("images");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[]? bytes = null;
            string reason;
            var attempts = 0;
            for (; ; )
            {
                attempts++;
                // Whatever is left of the TOTAL budget, and never more than one attempt's worth.
                var left = FetchTotalSeconds - sw.Elapsed.TotalSeconds;
                if (left <= 0.5)
                {
                    reason = $"image fetch gave up after {attempts - 1} attempt(s) in {sw.Elapsed.TotalSeconds:0.#}s " +
                             $"(total limit {FetchTotalSeconds}s)";
                    break;
                }
                var attemptSeconds = Math.Min(FetchAttemptSeconds, left);
                var got = await FetchOnceAsync(client, imageUrl, attemptSeconds, ct);
                if (got.Bytes is not null) { bytes = got.Bytes; reason = ""; break; }
                reason = got.Reason;
                if (!got.Retryable || attempts >= MaxFetchAttempts) break;
                var wait = FetchBackoffMs[Math.Min(attempts - 1, FetchBackoffMs.Length - 1)];
                _log.LogInformation("Image fetch attempt {N} failed for {Url} ({Reason}); retrying in {Wait}ms",
                    attempts, imageUrl, reason, wait);
                try { await Task.Delay(wait, ct); }
                catch (OperationCanceledException) { break; }
            }

            if (bytes is null)
            {
                // The reason is what the pipeline stores on the item, so it has to say whether the
                // item lost its picture to one unlucky request or to a host that would not serve it
                // at all — those are different problems and only one of them is worth retrying later.
                if (attempts > 1)
                    reason = $"{reason} after {attempts} attempt(s) in {sw.Elapsed.TotalSeconds:0.#}s";
                return (null, 0, 0, "error", TextUtil.Truncate(reason, 200));
            }

            // The file name is derived from (itemId, url), so a refused payload always maps onto the
            // same path a previous build may already have written. Naming it BEFORE the gate is what
            // lets a refusal take that file back off disk instead of leaving a stub beside the item.
            var dir = Path.Combine(_env.WebRootPath ?? "wwwroot", "images");
            var stem = $"news_{itemId}_{Sha12(imageUrl)}";

            if (bytes.Length < MinBytes)
                return Reject(dir, stem, $"too small to be a picture: {bytes.Length} bytes (minimum {MinBytes})");

            // Fails CLOSED. Anything that is not a structurally complete image of a renderable
            // format stops here and never reaches disk — an HTML error page served as image/jpeg, a
            // download cut off mid-scan, a header with no frame, a format the renderer would not
            // draw. The format is taken from the magic bytes, not from Content-Type: a server that
            // answers image/jpeg with PNG bytes used to store PNG bytes under a .jpg name.
            var probe = Probe(bytes);
            if (!probe.Ok)
                return Reject(dir, stem, probe.Reason);
            if (probe.W < MinWidth || probe.H < MinHeight)
                return Reject(dir, stem,
                    $"too small to publish: {probe.W}x{probe.H} (minimum {MinWidth}x{MinHeight})");

            Directory.CreateDirectory(dir);
            var name = stem + ExtensionFor(probe.Format);
            await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes, ct);
            return ($"/images/{name}", probe.W, probe.H, "ready", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller's own cancellation (shutdown, scheduler stop) is not an image failure.
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Image download failed {Url}", imageUrl);
            return (null, 0, 0, "error", TextUtil.Truncate(ex.Message, 200));
        }
    }

    /// <summary>One HTTP GET, with every verdict it can return classified as to whether trying again
    /// could change it. <see cref="FetchOutcome.Retryable"/> is reserved for conditions that belong to
    /// the moment rather than to the resource: a stalled or reset connection and the status codes
    /// that mean exactly that (408, 429, 5xx). Everything else is a property of the URL and is
    /// answered on the first attempt, so a 404 or a `text/html` body costs the item one round trip.</summary>
    private readonly record struct FetchResult(
        FetchOutcome Outcome, byte[]? Bytes, string Reason)
    {
        public bool Retryable => Outcome == FetchOutcome.Retryable;
    }

    private enum FetchOutcome { Got, Permanent, Retryable }

    private async Task<FetchResult> FetchOnceAsync(
        HttpClient client, string url, double attemptSeconds, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(attemptSeconds));
            var current = url;
            for (var hop = 0; hop <= 5; hop++)
            {
                if (!SafeHttp.IsUrlAllowed(current, out var urlReason))
                    return new(FetchOutcome.Permanent, null, $"redirect blocked: {urlReason}");
                if (!Uri.TryCreate(current, UriKind.Absolute, out var requestUri))
                    return new(FetchOutcome.Permanent, null, "redirect blocked: invalid url");
                if (await SafeHttp.IsHostPrivateAsync(requestUri.Host))
                    return new(FetchOutcome.Permanent, null, "redirect blocked: private host");

                using var resp = await client.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                var code = (int)resp.StatusCode;
                if (code is >= 300 and < 400)
                {
                    if (resp.Headers.Location is null)
                        return new(FetchOutcome.Permanent, null, $"HTTP {code} without Location");
                    if (hop == 5)
                        return new(FetchOutcome.Permanent, null, "too many image redirects");

                    var next = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(requestUri, resp.Headers.Location);
                    if (next.Scheme == Uri.UriSchemeHttp
                        && string.Equals(next.Host, requestUri.Host, StringComparison.OrdinalIgnoreCase))
                        next = new UriBuilder(next) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
                    current = next.ToString();
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    // 408 request timeout, 429 rate limited and every 5xx are the far end telling us it
                    // cannot serve right now. Any other status is the answer itself.
                    var again = code == 408 || code == 429 || code >= 500;
                    return new(again ? FetchOutcome.Retryable : FetchOutcome.Permanent, null, $"HTTP {code}");
                }
                var mt = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (!mt.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    return new(FetchOutcome.Permanent, null,
                        "not an image: " + (string.IsNullOrEmpty(mt) ? "unknown" : mt));
                if (resp.Content.Headers.ContentLength is > MaxBytes)
                    return new(FetchOutcome.Permanent, null, "image too large");

                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                var body = await SafeHttp.ReadLimitedAsync(stream, (int)MaxBytes, cts.Token);
                return body is null
                    ? new(FetchOutcome.Permanent, null, "image too large")
                    : new(FetchOutcome.Got, body, "");
            }
            return new(FetchOutcome.Permanent, null, "too many image redirects");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(FetchOutcome.Retryable, null,
                $"image fetch timeout ({attemptSeconds:0.#}s)");
        }
        catch (HttpRequestException ex)
        {
            // Connection reset, DNS blip, TLS handshake dropped mid-flight: the same request usually
            // works a moment later, which is the whole reason the retry exists.
            return new(FetchOutcome.Retryable, null, "image fetch failed: " + ex.Message);
        }
    }

    /// <summary>Refusal path. The ARTICLE is kept — the caller only records the reason on the item —
    /// but a stub must not survive. Because the name is a deterministic function of (itemId, url),
    /// the refused payload's own path is known here, so a copy written by an earlier build is taken
    /// off disk now instead of being served forever under a <c>ready</c> status.</summary>
    private (string? LocalPath, int W, int H, string Status, string? Error) Reject(
        string dir, string stem, string reason)
    {
        foreach (var ext in new[] { ".jpg", ".png", ".gif", ".webp" })
        {
            var p = Path.Combine(dir, stem + ext);
            try { if (File.Exists(p)) File.Delete(p); }
            catch (Exception ex) { _log.LogWarning(ex, "Refused image {Path} could not be removed", p); }
        }
        return (null, 0, 0, "error", reason);
    }

    private static string Sha12(string s) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(s)))[..12].ToLowerInvariant();

    private static string ExtensionFor(string format) => format switch
    {
        "png" => ".png",
        "gif" => ".gif",
        "webp" => ".webp",
        _ => ".jpg"
    };

    // ---------------------------------------------------------------------------
    // Structural image decode.
    //
    // What this is: the container is parsed to its frame header, the frame is checked for the data
    // that makes it a picture, and the file is checked for the marker that terminates it. For PNG
    // that includes verifying every chunk CRC, so a corrupted or spliced file cannot pass. For JPEG
    // it means the scan must be entered and must actually end.
    //
    // What this is NOT: a pixel-level raster decode. The library that does that
    // (System.Drawing.Common, already referenced by the project for the caption overlay) throws
    // PlatformNotSupportedException on first use anywhere but Windows, and the shipped runtime image
    // is mcr.microsoft.com/dotnet/aspnet:8.0 on Linux, so putting it on this path would refuse every
    // image inside the container. A platform-dependent verdict is worse than a portable one: the same
    // file would pass on a developer machine and fail in production.
    //
    // Never throws: every refusal is a reason string.
    // ---------------------------------------------------------------------------

    /// <summary>Decode one payload. Returns Ok=false with a human-readable reason for anything that
    /// is not a complete image of a renderable format.</summary>
    internal static ImageProbe Probe(byte[] b)
    {
        if (b.Length < 16)
            return Bad("not an image: the payload is shorter than any image header");
        if (Is(b, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return ProbePng(b);
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ProbeJpeg(b);
        if (Is(b, 0, (byte)'G', (byte)'I', (byte)'F', (byte)'8') && (b[4] is (byte)'7' or (byte)'9') && b[5] == (byte)'a')
            return ProbeGif(b);
        if (Is(b, 0, (byte)'R', (byte)'I', (byte)'F', (byte)'F') && Is(b, 8, (byte)'W', (byte)'E', (byte)'B', (byte)'P'))
            return ProbeWebP(b);
        if (b[0] == (byte)'<' || (b[0] == (byte)'B' && b[1] == (byte)'M'))
            return Bad("not an image: the payload is an HTML or bitmap document, not a picture");
        return Bad("not an image: unrecognised format (magic " + b[0].ToString("X2") + " " + b[1].ToString("X2") + ")");
    }

    private static ImageProbe ProbePng(byte[] b)
    {
        var i = 8;
        var (w, h) = (0, 0);
        var sawIdat = false;
        var sawIend = false;
        while (i + 8 <= b.Length)
        {
            var len = Be32(b, i);
            var type = Text(b, i + 4, 4);
            if (len < 0 || i + 12L + len > b.Length)
                return Bad("png is truncated: chunk " + type + " runs past the end of the file");
            if (Crc32(b, i + 4, 4 + len) != (uint)Be32(b, i + 8 + len))
                return Bad("png chunk " + type + " fails its CRC — the payload is corrupt");
            if (type == "IHDR")
            {
                if (len < 8) return Bad("png IHDR is too short to carry dimensions");
                w = Be32(b, i + 8); h = Be32(b, i + 12);
            }
            else if (type == "IDAT") sawIdat = true;
            else if (type == "IEND") { sawIend = true; break; }
            i += 12 + len;
        }
        if (!sawIend) return Bad("png has no IEND — the download stops inside the file");
        if (!sawIdat) return Bad("png carries no image data (IDAT)");
        return Sized(w, h, "png");
    }

    private static ImageProbe ProbeJpeg(byte[] b)
    {
        var i = 2;
        var (w, h) = (0, 0);
        var sawSof = false;
        var scanStart = -1;
        while (i < b.Length)
        {
            if (b[i] != 0xFF) return Bad("jpeg marker table is corrupt at byte " + i);
            while (i < b.Length && b[i] == 0xFF) i++;   // any number of FF fill bytes
            if (i >= b.Length) return Bad("jpeg is truncated inside a marker");
            var m = b[i++];
            if (m == 0x01 || (m >= 0xD0 && m <= 0xD7)) continue;   // standalone, no payload
            if (m == 0xD9) break;                                    // end of image before any scan
            if (i + 2 > b.Length) return Bad("jpeg is truncated in a segment header");
            var len = (b[i] << 8) | b[i + 1];
            if (len < 2 || i + len > b.Length)
                return Bad("jpeg segment FF" + m.ToString("X2") + " runs past the end of the file");
            if (IsSof(m))
            {
                if (len < 8) return Bad("jpeg frame header (SOF) is too short to carry dimensions");
                h = (b[i + 3] << 8) | b[i + 4];
                w = (b[i + 5] << 8) | b[i + 6];
                sawSof = true;
            }
            else if (m == 0xDA)
            {
                // Past this point the stream is Huffman-coded and must not be walked as segments.
                scanStart = i + len;
                break;
            }
            i += len;
        }
        if (!sawSof) return Bad("jpeg carries no frame header (SOF) — nothing would render");
        if (scanStart < 0) return Bad("jpeg has no scan (SOS) — the image data is missing");

        // Completeness is proven from the END OF THE ENTROPY SCAN, not from the last two bytes of the
        // file. The justification this leniency used to carry was WRONG, and is corrected here
        // rather than the behaviour changed. It claimed "15 of the 400 stored JPEGs carry a BigTIFF
        // trailer after EOI (the caption overlay composites into them)". Measured over every .jpg in
        // wwwroot\images on 2026-10-02: there are 812 of them, 779 begin FF D8 FF (real JPEG) and
        // ALL 779 end in FF D9 at EOF - not one carries a trailer after EOI. The remaining 33 begin
        // 89 50 4E 47 (PNG) and are PNG payloads saved under a .jpg name; the
        // 49 45 4E 44 AE 42 60 82 tail that reads like a trailer is the PNG IEND chunk plus its CRC,
        // and those files are routed to ProbePng by the magic-byte dispatch above, never here.
        // The lenient scan is therefore kept because it is harmless and MORE permissive than an
        // exact-EOF test - a file with trailing bytes after a complete entropy scan is still a
        // complete image - and not because any stored file proved it necessary.
        // A finished scan, on the other hand, has no false positive here — 0xFF inside entropy data is
        // always followed by 0x00 or a marker, so FF D9 cannot occur by accident.
        var eoi = -1;
        for (var k = b.Length - 2; k >= 0; k--)
            if (b[k] == 0xFF && b[k + 1] == 0xD9) { eoi = k; break; }
        if (eoi < scanStart)
            return Bad("jpeg has no end-of-image marker after its scan — the download is cut off");
        if (eoi - scanStart < MinJpegEntropyBytes)
            return Bad("jpeg carries no image data: only " + (eoi - scanStart) + " bytes after the scan header");
        return Sized(w, h, "jpeg");
    }

    private static ImageProbe ProbeGif(byte[] b)
    {
        if (b.Length < 13) return Bad("gif header is truncated");
        // A complete GIF ends with the ';' trailer; a header-only stub does not.
        if (b[^1] != 0x3B) return Bad("gif has no trailer — the download stops inside the file");
        return Sized(b[6] | (b[7] << 8), b[8] | (b[9] << 8), "gif");
    }

    private static ImageProbe ProbeWebP(byte[] b)
    {
        var riff = Le32(b, 4);
        if (riff < 12 || 8L + riff > b.Length)
            return Bad("webp RIFF size (" + riff + ") does not match the payload — the download is cut off");
        var tag = Text(b, 12, 4);
        if (tag == "VP8 ")
        {
            if (b.Length < 30 || !Is(b, 23, 0x9D, 0x01, 0x2A))
                return Bad("webp VP8 frame header is missing or truncated");
            return Sized(Le16(b, 26) & 0x3FFF, Le16(b, 28) & 0x3FFF, "webp");
        }
        if (tag == "VP8L")
        {
            if (b.Length < 25 || b[20] != 0x2F) return Bad("webp VP8L header is missing or truncated");
            var bits = Le32(b, 21);
            return Sized((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1, "webp");
        }
        if (tag == "VP8X")
        {
            if (b.Length < 30) return Bad("webp VP8X header is truncated");
            return Sized(Le24(b, 24) + 1, Le24(b, 27) + 1, "webp");
        }
        return Bad("webp holds an unsupported frame type '" + tag.Trim() + "'");
    }

    private static ImageProbe Sized(int w, int h, string format) =>
        w is > 0 and <= 20_000 && h is > 0 and <= 20_000
            ? new(true, w, h, format, $"{w}x{h} {format}")
            : Bad($"{format} reports impossible dimensions {w}x{h}");

    private static ImageProbe Bad(string reason) => new(false, 0, 0, "", reason);

    /// <summary>JPEG SOF0..SOF15, minus the three markers that share the range and are not frames
    /// (DHT, JPG, DAC).</summary>
    private static bool IsSof(byte m) => m is >= 0xC0 and <= 0xCF && m is not (0xC4 or 0xC8 or 0xCC);

    private static bool Is(byte[] b, int off, params byte[] want)
    {
        if (off + want.Length > b.Length) return false;
        for (var i = 0; i < want.Length; i++)
            if (b[off + i] != want[i]) return false;
        return true;
    }

    private static string Text(byte[] b, int off, int len) =>
        off + len <= b.Length ? System.Text.Encoding.ASCII.GetString(b, off, len) : "";

    private static int Be32(byte[] b, int off) =>
        (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];

    private static int Le32(byte[] b, int off) =>
        (b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));

    private static int Le16(byte[] b, int off) => b[off] | (b[off + 1] << 8);

    private static int Le24(byte[] b, int off) => b[off] | (b[off + 1] << 8) | (b[off + 2] << 16);

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    /// <summary>Standard CRC-32 (IEEE 802.3, reflected, poly 0xEDB88320) — the checksum PNG stores in
    /// every chunk. Verifying it is what makes a corrupt or spliced PNG detectable at all.</summary>
    private static uint Crc32(byte[] b, int off, int len)
    {
        var c = 0xFFFFFFFFu;
        for (var i = 0; i < len; i++) c = CrcTable[(c ^ b[off + i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
