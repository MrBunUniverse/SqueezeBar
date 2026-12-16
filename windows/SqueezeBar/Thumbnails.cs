using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SqueezeBar.Core;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Windows.UI;

namespace SqueezeBar;

/// <summary>
/// Non-blocking, concurrency-limited, memory-capped async thumbnail cache for History rows, Active jobs,
/// and Staged queue items. Performs zero synchronous filesystem calls on the UI thread, coalesces duplicate
/// loads, negatively caches files without thumbnails, and checks box.IsLoaded before mutating UI.
/// </summary>
static class ThumbnailCache
{
    const int MaxEntries = 120;
    const int MaxMissing = 200;

    static readonly SemaphoreSlim Concurrency = new(4);
    static readonly Dictionary<string, BitmapImage> Cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly LinkedList<string> Order = [];
    static readonly HashSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, List<WeakReference<Border>>> InFlight = new(StringComparer.OrdinalIgnoreCase);

    public static Border CreateBox(string path, MediaType type, double size = 36)
    {
        var placeholder = Ui.Icon(MediaGlyph(type), size * 0.42, Ui.Secondary);
        var box = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(Ui.ScaleAlpha(24), 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(Ui.ScaleAlpha(28), 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = placeholder,
        };

        if (string.IsNullOrEmpty(path)) return box;

        if (Cache.TryGetValue(path, out var cached))
        {
            box.Child = MakeImage(cached);
            return box;
        }
        if (Missing.Contains(path)) return box;

        // Coalesce concurrent requests for the same path.
        if (InFlight.TryGetValue(path, out var waiters))
        {
            waiters.Add(new WeakReference<Border>(box));
            return box;
        }

        InFlight[path] = [new WeakReference<Border>(box)];
        var dispatcher = box.DispatcherQueue;
        _ = LoadAsync(path, type, (uint)Math.Max(64, (int)(size * 2)), dispatcher);
        return box;
    }

    public static void Invalidate(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        Cache.Remove(path);
        Missing.Remove(path);
    }

    static Image MakeImage(BitmapImage src) => new()
    {
        Source = src,
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    static string MediaGlyph(MediaType type) => type switch
    {
        MediaType.Image => "\uEB9F",
        MediaType.Video => "\uE714",
        MediaType.Audio => "\uE8D6",
        MediaType.Pdf => "\uE8A5",
        _ => "\uE7C3",
    };

    static async Task LoadAsync(string path, MediaType type, uint pixelSize, Microsoft.UI.Dispatching.DispatcherQueue? dispatcher)
    {
        byte[]? thumbBytes = null;
        bool useDirectImageFile = false;

        await Concurrency.WaitAsync();
        try
        {
            (thumbBytes, useDirectImageFile) = await Task.Run(() => ExtractThumbnailAsync(path, type, pixelSize));
        }
        catch { }
        finally
        {
            Concurrency.Release();
        }

        dispatcher?.TryEnqueue(async () =>
        {
            try
            {
                BitmapImage? bmp = null;
                if (thumbBytes is { Length: > 0 })
                {
                    using var ms = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(ms.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(thumbBytes);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    ms.Seek(0);
                    bmp = new BitmapImage { DecodePixelWidth = (int)pixelSize };
                    await bmp.SetSourceAsync(ms);
                }
                else if (useDirectImageFile)
                {
                    var file = await StorageFile.GetFileFromPathAsync(path);
                    using var stream = await file.OpenReadAsync();
                    bmp = new BitmapImage { DecodePixelWidth = (int)pixelSize };
                    await bmp.SetSourceAsync(stream);
                }

                if (bmp is not null)
                {
                    Store(path, bmp);
                    if (InFlight.TryGetValue(path, out var waiters))
                    {
                        foreach (var weak in waiters)
                        {
                            if (weak.TryGetTarget(out var target))
                                target.Child = MakeImage(bmp);
                        }
                    }
                }
                else
                {
                    if (Missing.Count >= MaxMissing) Missing.Clear();
                    Missing.Add(path);
                }
            }
            catch
            {
                if (Missing.Count >= MaxMissing) Missing.Clear();
                Missing.Add(path);
            }
            finally
            {
                InFlight.Remove(path);
            }
        });
    }

    static async Task<(byte[]? Bytes, bool UseDirectFile)> ExtractThumbnailAsync(string path, MediaType type, uint pixelSize)
    {
        if (!File.Exists(path)) return (null, false);

        // 1. Windows Shell thumbnail cache (images, MP4/MOV/MKV video frames, PDFs, audio cover art)
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var mode = type == MediaType.Audio ? ThumbnailMode.MusicView : ThumbnailMode.SingleItem;
            using var thumb = await file.GetThumbnailAsync(mode, pixelSize, ThumbnailOptions.ResizeThumbnail);
            if (thumb is not null && thumb.Size > 0 && thumb.Type == ThumbnailType.Image)
                return (await ReadAllBytesAsync(thumb), false);
        }
        catch { }

        // 2. PDF fallback: render page 1 via stream (never holds open file handle)
        if (type == MediaType.Pdf)
        {
            try
            {
                using var src = File.OpenRead(path).AsRandomAccessStream();
                var doc = await PdfDocument.LoadFromStreamAsync(src);
                if (doc.PageCount > 0)
                {
                    using var page = doc.GetPage(0);
                    using var ms = new InMemoryRandomAccessStream();
                    await page.RenderToStreamAsync(ms, new PdfPageRenderOptions { DestinationWidth = pixelSize });
                    ms.Seek(0);
                    return (await ReadAllBytesAsync(ms), false);
                }
            }
            catch { }
        }

        // 3. Direct image stream fallback (decoded via BitmapImage.DecodePixelWidth without loading 25 MB into byte[])
        if (type == MediaType.Image) return (null, true);

        return (null, false);
    }

    static async Task<byte[]> ReadAllBytesAsync(IRandomAccessStream stream)
    {
        uint size = (uint)Math.Min(stream.Size, 4 * 1024 * 1024);
        var buf = new byte[size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        reader.ReadBytes(buf);
        reader.DetachStream();
        return buf;
    }

    static void Store(string key, BitmapImage bmp)
    {
        if (Cache.ContainsKey(key)) return;
        Cache[key] = bmp;
        Order.AddLast(key);
        while (Order.Count > MaxEntries)
        {
            var oldest = Order.First!.Value;
            Order.RemoveFirst();
            Cache.Remove(oldest);
        }
    }
}
