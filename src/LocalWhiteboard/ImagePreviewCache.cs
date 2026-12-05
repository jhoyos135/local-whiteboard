using System.Windows.Media.Imaging;

namespace LocalWhiteboard;

// Access is confined to the editor's dispatcher. Decoders supply frozen bitmaps from background tasks.
internal sealed class ImagePreviewCache
{
    private const long InactiveByteLimit = 96L * 1024 * 1024;
    private Dictionary<string, BitmapSource> active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<Entry>> inactive = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> recency = new();
    private long inactiveBytes;

    public BitmapSource this[string hash]
    {
        set => active[hash] = value;
    }

    public BitmapSource? GetValueOrDefault(string hash) => active.GetValueOrDefault(hash);
    public bool ContainsKey(string hash) => active.ContainsKey(hash);

    public void Activate(IEnumerable<string> hashes)
    {
        var next = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        foreach (var hash in hashes)
        {
            if (active.Remove(hash, out var visible))
            {
                next[hash] = visible;
            }
            else if (RemoveInactive(hash) is { } cached)
            {
                next[hash] = cached.Bitmap;
            }
        }

        foreach (var (hash, bitmap) in active)
            Stash(hash, bitmap);
        active = next;
    }

    public void Clear()
    {
        active.Clear();
        inactive.Clear();
        recency.Clear();
        inactiveBytes = 0;
    }

    private void Stash(string hash, BitmapSource bitmap)
    {
        var bytesPerPixel = Math.Max(4, (bitmap.Format.BitsPerPixel + 7) / 8);
        var byteCount = (long)bitmap.PixelWidth * bitmap.PixelHeight * bytesPerPixel;
        if (byteCount > InactiveByteLimit)
            return;

        _ = RemoveInactive(hash);
        while (inactiveBytes + byteCount > InactiveByteLimit && recency.First is { } leastRecent)
            _ = RemoveInactive(leastRecent.Value.Hash);

        inactive[hash] = recency.AddLast(new Entry(hash, bitmap, byteCount));
        inactiveBytes += byteCount;
    }

    private Entry? RemoveInactive(string hash)
    {
        if (!inactive.Remove(hash, out var node))
            return null;

        recency.Remove(node);
        inactiveBytes -= node.Value.Bytes;
        return node.Value;
    }

    private sealed record Entry(string Hash, BitmapSource Bitmap, long Bytes);
}
