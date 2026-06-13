using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using Spotlight.App.Abstractions;
using Spotlight.Core.Models;

namespace Spotlight.App.Converters;

/// <summary>
/// Lazily resolves an <see cref="AppEntry"/> to a <see cref="BitmapImage"/> via
/// <see cref="IIconExtractor"/>. Used as the source for the per-row icon
/// <c>Image</c>. Because x:Bind cannot await, this exposes a fire-and-forget
/// <see cref="GetIconAsync"/> that the row template calls; until it resolves the
/// row shows a fallback glyph (handled in XAML by binding visibility).
/// </summary>
public static class IconLoader
{
    private static IIconExtractor? _extractor;
    private static Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;

    private const int IconSizePx = 40;

    /// <summary>Wire the extractor + UI dispatcher once at startup (from the composition root).</summary>
    public static void Initialize(IIconExtractor extractor, Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        _extractor = extractor;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// Resolve the icon for <paramref name="app"/> and decode it into a
    /// <see cref="BitmapImage"/>. Returns null when no icon could be extracted
    /// (caller falls back to a glyph). Never throws.
    /// </summary>
    public static async Task<BitmapImage?> GetIconAsync(AppEntry app)
    {
        var extractor = _extractor;
        if (extractor is null)
        {
            return null;
        }

        try
        {
            byte[]? bytes = await extractor.GetIconAsync(app, IconSizePx).ConfigureAwait(true);
            if (bytes is null || bytes.Length == 0)
            {
                return null;
            }

            var bitmap = new BitmapImage();
            using var stream = new InMemoryRandomAccessStreamSource(bytes);
            await bitmap.SetSourceAsync(stream.Stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Small helper that copies a byte[] into an in-memory WinRT stream suitable
    /// for <see cref="BitmapImage.SetSourceAsync"/>.
    /// </summary>
    private sealed class InMemoryRandomAccessStreamSource : IDisposable
    {
        public Windows.Storage.Streams.InMemoryRandomAccessStream Stream { get; }

        public InMemoryRandomAccessStreamSource(byte[] bytes)
        {
            Stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using var writer = new Windows.Storage.Streams.DataWriter(Stream.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            writer.DetachStream();
            Stream.Seek(0);
        }

        public void Dispose() => Stream.Dispose();
    }
}

/// <summary>True -> Visible, false -> Collapsed. Inverse via parameter "invert".</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        if (parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
