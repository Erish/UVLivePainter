namespace UVLivePainter.Core;

/// <summary>
/// Stroke-level undo/redo for the texture, tile based (128px tiles,
/// copy-on-first-touch within a stroke) so a 4096px texture does not
/// cost a 64MB snapshot per stroke.
/// Usage: BeginStroke(); before modifying a rect call Capture(rect);
/// EndStroke(). Undo/Redo swap tile contents with the bitmap.
/// </summary>
public sealed class TextureHistory
{
    private const int Tile = 128;
    private readonly int _capacity;
    private readonly List<Dictionary<(int, int), byte[]>> _undo = new();
    private readonly List<Dictionary<(int, int), byte[]>> _redo = new();
    private Dictionary<(int, int), byte[]>? _current;
    private TextureBitmap? _bitmap;

    public TextureHistory(int capacity = 50) => _capacity = Math.Max(1, capacity);

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _current = null;
    }

    public void BeginStroke(TextureBitmap bitmap)
    {
        _bitmap = bitmap;
        _current = new Dictionary<(int, int), byte[]>();
    }

    /// <summary>Snapshots the tiles under <paramref name="rect"/> the
    /// first time each tile is touched in this stroke. Call before
    /// modifying the bitmap.</summary>
    public void Capture(RectInt rect)
    {
        if (_current == null || _bitmap == null || rect.IsEmpty) return;
        rect = rect.Clamp(_bitmap.Width, _bitmap.Height);
        for (var ty = rect.Y / Tile; ty <= (rect.Bottom - 1) / Tile; ty++)
        for (var tx = rect.X / Tile; tx <= (rect.Right - 1) / Tile; tx++)
        {
            if (_current.ContainsKey((tx, ty))) continue;
            _current[(tx, ty)] = ReadTile(_bitmap, tx, ty);
        }
    }

    public void CaptureAll() =>
        Capture(new RectInt(0, 0, _bitmap?.Width ?? 0, _bitmap?.Height ?? 0));

    public void EndStroke()
    {
        if (_current == null) return;
        if (_current.Count > 0)
        {
            _undo.Add(_current);
            while (_undo.Count > _capacity) _undo.RemoveAt(0);
            _redo.Clear();
        }
        _current = null;
    }

    public bool Undo(TextureBitmap bitmap) => Swap(bitmap, _undo, _redo);
    public bool Redo(TextureBitmap bitmap) => Swap(bitmap, _redo, _undo);

    private bool Swap(TextureBitmap bitmap,
        List<Dictionary<(int, int), byte[]>> from,
        List<Dictionary<(int, int), byte[]>> to)
    {
        if (from.Count == 0) return false;
        var entry = from[^1];
        from.RemoveAt(from.Count - 1);
        var inverse = new Dictionary<(int, int), byte[]>();
        var dirty = new RectInt(0, 0, 0, 0);
        foreach (var ((tx, ty), tile) in entry)
        {
            inverse[(tx, ty)] = ReadTile(bitmap, tx, ty);
            WriteTile(bitmap, tx, ty, tile);
            dirty = dirty.Union(new RectInt(tx * Tile, ty * Tile, Tile, Tile)
                .Clamp(bitmap.Width, bitmap.Height));
        }
        to.Add(inverse);
        bitmap.MarkDirtyRect(dirty);
        return true;
    }

    private static byte[] ReadTile(TextureBitmap bitmap, int tx, int ty)
    {
        var tile = new byte[Tile * Tile * 4];
        for (var y = 0; y < Tile; y++)
        {
            var sy = ty * Tile + y;
            if (sy >= bitmap.Height) break;
            var copyWidth = Math.Min(Tile, bitmap.Width - tx * Tile);
            if (copyWidth <= 0) break;
            Array.Copy(bitmap.Pixels, (sy * bitmap.Width + tx * Tile) * 4,
                tile, y * Tile * 4, copyWidth * 4);
        }
        return tile;
    }

    private static void WriteTile(TextureBitmap bitmap, int tx, int ty, byte[] tile)
    {
        for (var y = 0; y < Tile; y++)
        {
            var dy = ty * Tile + y;
            if (dy >= bitmap.Height) break;
            var copyWidth = Math.Min(Tile, bitmap.Width - tx * Tile);
            if (copyWidth <= 0) break;
            Array.Copy(tile, y * Tile * 4,
                bitmap.Pixels, (dy * bitmap.Width + tx * Tile) * 4, copyWidth * 4);
        }
    }
}

public static partial class TextureBitmapHistoryExtensions
{
    /// <summary>Unions a rectangle into the bitmap's dirty region
    /// (used by undo/redo tile swaps).</summary>
    public static void MarkDirtyRect(this TextureBitmap bitmap, RectInt rect) =>
        bitmap.UnionDirty(rect);
}
