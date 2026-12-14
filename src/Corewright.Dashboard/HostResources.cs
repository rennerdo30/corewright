using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Corewright.Core;
using static Corewright.Dashboard.Win32;

namespace Corewright.Dashboard;

/// <summary>
/// Serves https://corewright.host/icon, /describe and /describe-batch entirely off the UI thread.
/// Icons and descriptions are cached in memory and persisted across dashboard sessions (keyed by
/// file last-write time and length) so reopening the window never re-scans exe headers on disk.
/// </summary>
internal sealed unsafe class HostResources : IDisposable
{
    private const uint CacheMagic = 0x43574831; // "CWH1"
    private const int MaxCacheEntries = 512;
    private const string Cors = "Access-Control-Allow-Origin: *\r\nCache-Control: max-age=86400\r\n";

    private sealed class CacheEntry
    {
        public long WriteTicks;
        public long Length;
        public string? Description;
        public byte[]? IconPng;
    }

    public readonly record struct CompletedWork(nint Args, nint Deferral, int Status, string Reason, string Headers, byte[]? Body);

    private readonly string _cachePath = Path.Combine(AppPaths.UserDataDirectory, "host-cache-v1.bin");
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly BlockingCollection<(string Path, nint Args, nint Deferral)> _iconQueue = new(256);
    private readonly ConcurrentQueue<CompletedWork> _completed = new();
    private readonly nint _hwnd;
    private readonly uint _doneMsg;
    private Thread? _iconThread;
    private int _dirty;
    private volatile bool _disposed;

    public HostResources(nint hwnd, uint doneMsg)
    {
        _hwnd = hwnd;
        _doneMsg = doneMsg;
    }

    public void LoadDiskCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            using var fs = new FileStream(_cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.UTF8);
            if (fs.Length < 8 || br.ReadUInt32() != CacheMagic) return;
            int rawCount = br.ReadInt32();
            if (rawCount < 0) return;
            int count = Math.Min(rawCount, MaxCacheEntries);
            for (int i = 0; i < count; i++)
            {
                string path = br.ReadString();
                long ticks = br.ReadInt64();
                long len = br.ReadInt64();
                bool hasDesc = br.ReadBoolean();
                string? desc = hasDesc ? br.ReadString() : null;
                int pngLen = br.ReadInt32();
                if (pngLen < -1 || pngLen > 262_144 || pngLen > fs.Length - fs.Position) return;
                byte[]? png = null;
                if (pngLen >= 0)
                {
                    png = br.ReadBytes(pngLen);
                    if (png.Length != pngLen) return;
                }
                _cache.TryAdd(path, new CacheEntry { WriteTicks = ticks, Length = len, Description = desc, IconPng = png });
            }
        }
        catch { }
    }

    public void SaveDiskCache()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            string tmp = _cachePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(CacheMagic);
                int count = Math.Min(_cache.Count, MaxCacheEntries);
                bw.Write(count);
                int written = 0;
                foreach (var (path, e) in _cache)
                {
                    if (written++ >= count) break;
                    string? desc = Volatile.Read(ref e.Description);
                    byte[]? png = Volatile.Read(ref e.IconPng);
                    bw.Write(path);
                    bw.Write(e.WriteTicks);
                    bw.Write(e.Length);
                    bw.Write(desc is not null);
                    if (desc is not null) bw.Write(desc);
                    if (png is not null) { bw.Write(png.Length); bw.Write(png); }
                    else bw.Write(-1);
                }
            }
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch { }
    }

    /// <summary>Fast lookup for prefetching top-N process descriptions on a background thread.</summary>
    public Dictionary<string, string> DescribeManyBackground(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrEmpty(raw) || result.ContainsKey(raw) || !raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            result[raw] = GetOrReadDescription(raw);
        }
        return result;
    }

    /// <summary>Called on UI thread from WebResourceRequested. Cache hits answer instantly; misses defer to background.</summary>
    public void HandleRequest(nint env, nint args, string uriText)
    {
        if (_disposed)
        {
            SendImmediate(env, args, 503, "Closing", Cors, null);
            return;
        }
        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
        {
            SendImmediate(env, args, 404, "Not Found", Cors, null);
            return;
        }

        if (uri.AbsolutePath == "/describe-batch")
        {
            var paths = ParseQueryValues(uri.Query, "p");
            if (paths.Count == 0)
            {
                SendImmediate(env, args, 200, "OK", Cors + "Content-Type: application/json", "{}"u8.ToArray());
                return;
            }
            // Fast path: snapshot cached descriptions in one pass (avoids TOCTOU re-reads).
            var cachedDict = new Dictionary<string, string>(paths.Count, StringComparer.OrdinalIgnoreCase);
            bool allCached = true;
            foreach (var p in paths)
            {
                if (!_cache.TryGetValue(p, out var e) || Volatile.Read(ref e.Description) is not { } d) { allCached = false; break; }
                cachedDict[p] = d;
            }
            if (allCached)
            {
                SendImmediate(env, args, 200, "OK", Cors + "Content-Type: application/json",
                    JsonSerializer.SerializeToUtf8Bytes(cachedDict, DashboardJson.Default.DictionaryStringString));
                return;
            }
            if (WebView2Native.ResArgs_GetDeferral(args, out nint def) != WebView2Native.S_OK)
            {
                SendImmediate(env, args, 500, "Error", Cors, null);
                return;
            }
            WebView2Native.AddRef(args);
            _ = Task.Run(() =>
            {
                var dict = DescribeManyBackground(paths);
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(dict, DashboardJson.Default.DictionaryStringString);
                CompleteAsync(new(args, def, 200, "OK", Cors + "Content-Type: application/json", body));
            });
            return;
        }

        string? path = ParseQueryValue(uri.Query, "path");
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            SendImmediate(env, args, 404, "Not Found", Cors, null);
            return;
        }

        if (uri.AbsolutePath == "/icon")
        {
            if (_cache.TryGetValue(path, out var cached) && Volatile.Read(ref cached.IconPng) is { } cachedPng)
            {
                if (cachedPng.Length == 0) SendImmediate(env, args, 404, "Not Found", Cors, null);
                else SendImmediate(env, args, 200, "OK", Cors + "Content-Type: image/png", cachedPng);
                return;
            }
            if (WebView2Native.ResArgs_GetDeferral(args, out nint def) != WebView2Native.S_OK)
            {
                SendImmediate(env, args, 404, "Not Found", Cors, null);
                return;
            }
            WebView2Native.AddRef(args);
            EnsureIconThread();
            bool added = false;
            try { added = !_disposed && _iconQueue.TryAdd((path, args, def)); }
            catch (InvalidOperationException) { added = false; }
            if (!added)
            {
                SendImmediate(env, args, 404, "Not Found", Cors, null);
                WebView2Native.Deferral_Complete(def);
                WebView2Native.Release(def);
                WebView2Native.Release(args);
            }
            return;
        }

        if (uri.AbsolutePath == "/describe")
        {
            if (_cache.TryGetValue(path, out var cached) && Volatile.Read(ref cached.Description) is { } cachedDesc)
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(new DescribeResponse(cachedDesc), DashboardJson.Default.DescribeResponse);
                SendImmediate(env, args, 200, "OK", Cors + "Content-Type: application/json", body);
                return;
            }
            if (WebView2Native.ResArgs_GetDeferral(args, out nint def) != WebView2Native.S_OK)
            {
                SendImmediate(env, args, 404, "Not Found", Cors, null);
                return;
            }
            WebView2Native.AddRef(args);
            _ = Task.Run(() =>
            {
                string desc = GetOrReadDescription(path);
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(new DescribeResponse(desc), DashboardJson.Default.DescribeResponse);
                CompleteAsync(new(args, def, 200, "OK", Cors + "Content-Type: application/json", body));
            });
            return;
        }

        SendImmediate(env, args, 404, "Not Found", Cors, null);
    }

    /// <summary>Drained on the UI thread when WM_HOST_RESOURCE_DONE arrives.</summary>
    public void DrainCompleted(nint env)
    {
        while (_completed.TryDequeue(out var w))
        {
            try
            {
                if (env != 0) SendImmediate(env, w.Args, w.Status, w.Reason, w.Headers, w.Body);
                WebView2Native.Deferral_Complete(w.Deferral);
            }
            finally
            {
                WebView2Native.Release(w.Deferral);
                WebView2Native.Release(w.Args);
            }
        }
    }

    private void CompleteAsync(CompletedWork work)
    {
        // Never Release UI-thread STA COM pointers off-thread; during teardown the process exits cleanly.
        if (_disposed) return;
        _completed.Enqueue(work);
        PostMessageW(_hwnd, _doneMsg, 0, 0);
    }

    private static void SendImmediate(nint env, nint args, int status, string reason, string headers, byte[]? body)
    {
        nint stream = 0;
        if (body is { Length: > 0 })
        {
            fixed (byte* p = body)
                stream = SHCreateMemStream(p, (uint)body.Length);
        }
        try
        {
            if (WebView2Native.Env_CreateWebResourceResponse(env, stream, status, reason, headers, out nint resp) == WebView2Native.S_OK && resp != 0)
            {
                WebView2Native.ResArgs_PutResponse(args, resp);
                WebView2Native.Release(resp);
            }
        }
        finally
        {
            if (stream != 0) WebView2Native.Release(stream);
        }
    }

    private void EnsureIconThread()
    {
        if (_iconThread is not null) return;
        _iconThread = new Thread(IconWorker) { IsBackground = true, Name = "Corewright icons" };
        _iconThread.SetApartmentState(ApartmentState.STA);
        _iconThread.Start();
    }

    private void IconWorker()
    {
        try
        {
            foreach (var (path, args, def) in _iconQueue.GetConsumingEnumerable())
            {
                // Never Release UI-thread STA COM pointers from the icon thread on shutdown.
                if (_disposed) return;
                byte[]? png = GetOrExtractIcon(path);
                if (png is { Length: > 0 })
                    CompleteAsync(new(args, def, 200, "OK", Cors + "Content-Type: image/png", png));
                else
                    CompleteAsync(new(args, def, 404, "Not Found", Cors, null));
            }
        }
        catch (OperationCanceledException) { }
    }

    private CacheEntry? ValidateEntry(string path, out long ticks, out long len)
    {
        ticks = 0; len = 0;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            long t = fi.LastWriteTimeUtc.Ticks;
            long l = fi.Length;
            ticks = t; len = l;
            var entry = _cache.GetOrAdd(path, static (_, state) => new CacheEntry { WriteTicks = state.t, Length = state.l }, (t, l));
            if (entry.WriteTicks == t && entry.Length == l) return entry;
            var fresh = new CacheEntry { WriteTicks = t, Length = l };
            return _cache.TryUpdate(path, fresh, entry) ? fresh : _cache.GetOrAdd(path, fresh);
        }
        catch { return null; }
    }

    private string GetOrReadDescription(string path)
    {
        var entry = ValidateEntry(path, out _, out _);
        if (entry is null) return "";
        if (Volatile.Read(ref entry.Description) is { } cached) return cached;
        string text = "";
        try { text = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; }
        catch { }
        Volatile.Write(ref entry.Description, text);
        Volatile.Write(ref _dirty, 1);
        return text;
    }

    private byte[]? GetOrExtractIcon(string path)
    {
        var entry = ValidateEntry(path, out _, out _);
        if (entry is null) return null;
        if (Volatile.Read(ref entry.IconPng) is { } cached) return cached.Length == 0 ? null : cached;
        byte[]? png = ExtractIconPng(path);
        Volatile.Write(ref entry.IconPng, png ?? []);
        Volatile.Write(ref _dirty, 1);
        return png;
    }

    // ---- NativeAOT HICON -> 32bpp RGBA -> PNG encoder (zero GDI+) ------------------------------

    private static byte[]? ExtractIconPng(string path)
    {
        nint large = 0, small = 0;
        try
        {
            if (ExtractIconExW(path, 0, ref large, ref small, 1) == 0 || (large == 0 && small == 0))
            {
                if (large != 0) DestroyIcon(large);
                if (small != 0) DestroyIcon(small);
                small = 0;
                large = ShellIcon(path, 0) is var shell and not 0 ? shell : ShellIcon(path, SHGFI_USEFILEATTRIBUTES);
                if (large == 0) return null;
            }
            return EncodeIconToPng(large != 0 ? large : small);
        }
        catch { return null; }
        finally
        {
            if (large != 0) DestroyIcon(large);
            if (small != 0) DestroyIcon(small);
        }
    }

    private static nint ShellIcon(string path, uint extraFlags)
    {
        var info = default(SHFILEINFOW);
        uint attrs = (extraFlags & SHGFI_USEFILEATTRIBUTES) != 0 ? FILE_ATTRIBUTE_NORMAL : 0;
        return SHGetFileInfoW(path, attrs, ref info, (uint)sizeof(SHFILEINFOW), SHGFI_ICON | SHGFI_LARGEICON | extraFlags) != 0 ? info.hIcon : 0;
    }

    private static byte[]? EncodeIconToPng(nint hIcon)
    {
        if (!GetIconInfo(hIcon, out var ii)) return null;
        try
        {
            nint hdc = GetDC(0);
            try
            {
                int w, h;
                byte[] bgra;
                if (ii.hbmColor != 0)
                {
                    BITMAP bm;
                    if (GetObjectW(ii.hbmColor, sizeof(BITMAP), &bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0 || bm.bmWidth > 256 || bm.bmHeight > 256)
                        return null;
                    w = bm.bmWidth;
                    h = bm.bmHeight;
                    bgra = new byte[w * h * 4];
                    var bmi = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = w,
                        biHeight = -h, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB,
                    };
                    fixed (byte* p = bgra)
                        if (GetDIBits(hdc, ii.hbmColor, 0, (uint)h, p, &bmi, DIB_RGB_COLORS) == 0) return null;

                    bool hasAlpha = false;
                    for (int i = 3; i < bgra.Length; i += 4)
                        if (bgra[i] != 0) { hasAlpha = true; break; }

                    if (!hasAlpha)
                    {
                        if (ii.hbmMask != 0)
                        {
                            byte[] mask = new byte[w * h * 4];
                            fixed (byte* pm = mask)
                                if (GetDIBits(hdc, ii.hbmMask, 0, (uint)h, pm, &bmi, DIB_RGB_COLORS) != 0)
                                {
                                    for (int i = 0; i < bgra.Length; i += 4)
                                        bgra[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
                                }
                                else
                                {
                                    for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
                                }
                        }
                        else
                        {
                            for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
                        }
                    }
                }
                else if (ii.hbmMask != 0)
                {
                    BITMAP bm;
                    if (GetObjectW(ii.hbmMask, sizeof(BITMAP), &bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight < 2 || bm.bmWidth > 256 || bm.bmHeight > 512) return null;
                    w = bm.bmWidth;
                    h = bm.bmHeight / 2;
                    byte[] full = new byte[w * h * 2 * 4];
                    var bmi = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = w,
                        biHeight = -(h * 2),
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB,
                    };
                    fixed (byte* pf = full)
                        if (GetDIBits(hdc, ii.hbmMask, 0, (uint)(h * 2), pf, &bmi, DIB_RGB_COLORS) == 0) return null;
                    bgra = new byte[w * h * 4];
                    int half = w * h * 4;
                    for (int i = 0; i < half; i += 4)
                    {
                        byte andVal = full[i];
                        byte xorVal = full[half + i];
                        bgra[i] = bgra[i + 1] = bgra[i + 2] = xorVal;
                        bgra[i + 3] = andVal == 0 ? (byte)255 : (byte)0;
                    }
                }
                else return null;

                return WritePngRgba(w, h, bgra);
            }
            finally { ReleaseDC(0, hdc); }
        }
        finally
        {
            if (ii.hbmColor != 0) DeleteObject(ii.hbmColor);
            if (ii.hbmMask != 0) DeleteObject(ii.hbmMask);
        }
    }

    private static readonly uint[] CrcTable = BuildCrcTable();
    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    private static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (byte x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static byte[] WritePngRgba(int w, int h, byte[] bgra)
    {
        int stride = w * 4;
        byte[] raw = new byte[(stride + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int dst = y * (stride + 1);
            int src = y * stride;
            raw[dst++] = 0; // filter: None
            for (int x = 0; x < w; x++)
            {
                raw[dst++] = bgra[src + 2]; // R
                raw[dst++] = bgra[src + 1]; // G
                raw[dst++] = bgra[src + 0]; // B
                raw[dst++] = bgra[src + 3]; // A
                src += 4;
            }
        }

        byte[] idat;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            idat = zms.ToArray();
        }

        using var ms = new MemoryStream(64 + idat.Length);
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], h);
        ihdr[8] = 8; // 8-bit
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR"u8, ihdr);
        WriteChunk(ms, "IDAT"u8, idat);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(MemoryStream ms, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(u32, data.Length);
        ms.Write(u32);
        ms.Write(type);
        ms.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(u32, Crc32(type, data));
        ms.Write(u32);
    }

    // ---- Query parsing without System.Web ------------------------------------------------------

    private static string? ParseQueryValue(string query, string key)
    {
        if (query.Length <= 1) return null;
        foreach (var part in query.AsSpan(1).Split('&'))
        {
            var seg = query.AsSpan(1)[part];
            int eq = seg.IndexOf('=');
            if (eq <= 0) continue;
            if (seg[..eq].Equals(key.AsSpan(), StringComparison.Ordinal))
            {
                try { return Uri.UnescapeDataString(seg[(eq + 1)..].ToString().Replace('+', ' ')); }
                catch (UriFormatException) { return null; }
            }
        }
        return null;
    }

    private static List<string> ParseQueryValues(string query, string key)
    {
        var list = new List<string>();
        if (query.Length <= 1) return list;
        foreach (var part in query.AsSpan(1).Split('&'))
        {
            var seg = query.AsSpan(1)[part];
            int eq = seg.IndexOf('=');
            if (eq <= 0) continue;
            if (seg[..eq].Equals(key.AsSpan(), StringComparison.Ordinal))
            {
                try { list.Add(Uri.UnescapeDataString(seg[(eq + 1)..].ToString().Replace('+', ' '))); }
                catch (UriFormatException) { }
            }
        }
        return list;
    }

    public void Dispose()
    {
        _disposed = true;
        _iconQueue.CompleteAdding();
        SaveDiskCache();
    }
}
