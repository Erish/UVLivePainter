using System.Numerics;

namespace UVLivePainter.Core;

/// <summary>Brush parameters. Size is the diameter in texture pixels.</summary>
public readonly record struct BrushSettings(
    Rgba Color, float SizePx, float Opacity, float Hardness, bool Erase)
{
    public float RadiusPx => Math.Max(0.5f, SizePx * 0.5f);
}

/// <summary>
/// The painted texture: straight-alpha BGRA, rows top-down
/// (row 0 = top of the image = v=1). All painting goes through here so
/// the 3D viewport and the UV window share one source of truth.
/// Tracks a dirty rectangle for partial GPU / bitmap uploads.
/// </summary>
public sealed class TextureBitmap
{
    public int Width { get; }
    public int Height { get; }
    /// <summary>BGRA bytes, Width*Height*4, row 0 at the top.</summary>
    public byte[] Pixels { get; }

    private RectInt _dirty;
    public RectInt DirtyRect => _dirty;
    public bool IsDirty => !_dirty.IsEmpty;
    public void ClearDirty() => _dirty = new RectInt(0, 0, 0, 0);
    public void MarkAllDirty() => _dirty = new RectInt(0, 0, Width, Height);
    public void UnionDirty(RectInt rect) =>
        _dirty = _dirty.Union(rect.Clamp(Width, Height));

    // Per-stroke coverage mask (128px tiles of max applied alpha) so a
    // soft brush at 50% opacity stays 50% within one stroke instead of
    // building up where stamps overlap.
    private const int MaskTile = 128;
    private Dictionary<(int, int), float[]>? _strokeMask;

    public TextureBitmap(int width, int height, Rgba fill)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Pixels = new byte[Width * Height * 4];
        FillAll(fill);
    }

    public TextureBitmap(int width, int height, byte[] bgra)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        if (bgra.Length != Width * Height * 4)
            throw new ArgumentException("ピクセル数がサイズと一致しません。", nameof(bgra));
        Pixels = bgra;
        MarkAllDirty();
    }

    // ---------- UV <-> pixel mapping ----------
    // FBX UV: (0,0) bottom-left, (1,1) top-right of the image.
    // Pixel space: x right, y down from the top row. Hence the V flip.

    public Vector2 UvToPixel(Vector2 uv) => new(
        uv.X * Width - 0.5f,
        (1f - uv.Y) * Height - 0.5f);

    public Vector2 PixelToUv(float px, float py) => new(
        (px + 0.5f) / Width,
        1f - (py + 0.5f) / Height);

    /// <summary>Wraps UVs into 0..1 (tiling textures paint wrapped).</summary>
    public static Vector2 WrapUv(Vector2 uv) => new(
        uv.X - MathF.Floor(uv.X),
        uv.Y - MathF.Floor(uv.Y));

    public Rgba GetPixel(int x, int y)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        var i = (y * Width + x) * 4;
        return new Rgba(Pixels[i + 2], Pixels[i + 1], Pixels[i], Pixels[i + 3]);
    }

    public Rgba SampleUv(Vector2 uv)
    {
        var p = UvToPixel(WrapUv(uv));
        return GetPixel((int)MathF.Round(p.X), (int)MathF.Round(p.Y));
    }

    // ---------- whole-texture operations ----------

    public void FillAll(Rgba color)
    {
        for (var i = 0; i < Pixels.Length; i += 4)
        {
            Pixels[i] = color.B;
            Pixels[i + 1] = color.G;
            Pixels[i + 2] = color.R;
            Pixels[i + 3] = color.A;
        }
        MarkAllDirty();
    }

    /// <summary>Resamples (nearest) into a new size, e.g. after the user
    /// changes the texture size and chooses to keep the painting.</summary>
    public TextureBitmap Resized(int width, int height)
    {
        var result = new TextureBitmap(width, height, Rgba.Transparent);
        for (var y = 0; y < height; y++)
        {
            var sy = Math.Min(Height - 1, y * Height / height);
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Min(Width - 1, x * Width / width);
                var si = (sy * Width + sx) * 4;
                var di = (y * width + x) * 4;
                Array.Copy(Pixels, si, result.Pixels, di, 4);
            }
        }
        result.MarkAllDirty();
        return result;
    }

    // ---------- stroke mask ----------

    public void BeginStroke() => _strokeMask = new Dictionary<(int, int), float[]>();
    public void EndStroke() => _strokeMask = null;

    private float MaskGet(int x, int y)
    {
        if (_strokeMask == null) return 0f;
        var key = (x / MaskTile, y / MaskTile);
        return _strokeMask.TryGetValue(key, out var tile)
            ? tile[(y % MaskTile) * MaskTile + x % MaskTile]
            : 0f;
    }

    private void MaskSet(int x, int y, float value)
    {
        if (_strokeMask == null) return;
        var key = (x / MaskTile, y / MaskTile);
        if (!_strokeMask.TryGetValue(key, out var tile))
            _strokeMask[key] = tile = new float[MaskTile * MaskTile];
        tile[(y % MaskTile) * MaskTile + x % MaskTile] = value;
    }

    // ---------- brush ----------

    /// <summary>Alpha profile: full inside the hardness core, smooth
    /// falloff to zero at the rim. t = distance / radius (0..1).</summary>
    public static float BrushAlpha(float t, float hardness)
    {
        if (t >= 1f) return 0f;
        var core = Math.Clamp(hardness, 0f, 0.99f);
        if (t <= core) return 1f;
        var s = (t - core) / (1f - core);
        return 1f - s * s * (3f - 2f * s); // smoothstep falloff
    }

    /// <summary>Stamps the brush once at a pixel-space center.
    /// Returns the affected rectangle (already unioned into DirtyRect).</summary>
    public RectInt Stamp(float centerX, float centerY, BrushSettings brush)
    {
        var radius = brush.RadiusPx;
        var rect = new RectInt(
            (int)MathF.Floor(centerX - radius), (int)MathF.Floor(centerY - radius),
            (int)MathF.Ceiling(radius * 2) + 1, (int)MathF.Ceiling(radius * 2) + 1)
            .Clamp(Width, Height);
        if (rect.IsEmpty) return rect;

        var opacity = Math.Clamp(brush.Opacity, 0f, 1f);
        for (var y = rect.Y; y < rect.Bottom; y++)
        for (var x = rect.X; x < rect.Right; x++)
        {
            var dx = x - centerX;
            var dy = y - centerY;
            var t = MathF.Sqrt(dx * dx + dy * dy) / radius;
            var target = BrushAlpha(t, brush.Hardness) * opacity;
            if (target <= 0f) continue;

            // Convert "desired total coverage this stroke" into the
            // incremental alpha that reaches it (same color all stroke).
            var applied = MaskGet(x, y);
            if (target <= applied) continue;
            var alpha = _strokeMask == null
                ? target
                : (target - applied) / Math.Max(0.0001f, 1f - applied);
            MaskSet(x, y, target);
            BlendPixel(x, y, brush.Color, alpha, brush.Erase);
        }
        _dirty = _dirty.Union(rect);
        return rect;
    }

    /// <summary>Stamps along a pixel-space segment so fast drags do not
    /// leave gaps. Spacing is a quarter of the brush radius.</summary>
    public RectInt StampSegment(Vector2 from, Vector2 to, BrushSettings brush)
    {
        var distance = Vector2.Distance(from, to);
        var spacing = Math.Max(1f, brush.RadiusPx * 0.25f);
        var steps = Math.Max(1, (int)MathF.Ceiling(distance / spacing));
        var union = new RectInt(0, 0, 0, 0);
        for (var i = 0; i <= steps; i++)
        {
            var p = Vector2.Lerp(from, to, i / (float)steps);
            union = union.Union(Stamp(p.X, p.Y, brush));
        }
        return union;
    }

    /// <summary>Paints at a UV position (wrapped), interpolating from the
    /// previous UV of the stroke. A jump larger than a quarter texture
    /// (crossing a UV seam) stamps only the endpoint.</summary>
    public RectInt StampUv(Vector2? previousUv, Vector2 uv, BrushSettings brush)
    {
        var to = UvToPixel(WrapUv(uv));
        if (previousUv is not { } prev) return Stamp(to.X, to.Y, brush);
        var from = UvToPixel(WrapUv(prev));
        if (Vector2.Distance(from, to) > Math.Max(Width, Height) * 0.25f)
            return Stamp(to.X, to.Y, brush);
        return StampSegment(from, to, brush);
    }

    private void BlendPixel(int x, int y, Rgba color, float alpha, bool erase)
    {
        var i = (y * Width + x) * 4;
        if (erase)
        {
            // Destination-out: reduce alpha, keep RGB until fully clear.
            var a = Pixels[i + 3] / 255f * (1f - alpha);
            Pixels[i + 3] = (byte)Math.Round(a * 255f);
            if (Pixels[i + 3] == 0)
                Pixels[i] = Pixels[i + 1] = Pixels[i + 2] = 0;
            return;
        }
        var sa = alpha * (color.A / 255f);
        var da = Pixels[i + 3] / 255f;
        var outA = sa + da * (1f - sa);
        if (outA <= 0.0001f)
        {
            Pixels[i] = Pixels[i + 1] = Pixels[i + 2] = Pixels[i + 3] = 0;
            return;
        }
        Pixels[i] = BlendChannel(color.B, Pixels[i], sa, da, outA);
        Pixels[i + 1] = BlendChannel(color.G, Pixels[i + 1], sa, da, outA);
        Pixels[i + 2] = BlendChannel(color.R, Pixels[i + 2], sa, da, outA);
        Pixels[i + 3] = (byte)Math.Round(outA * 255f);
    }

    private static byte BlendChannel(byte src, byte dst, float sa, float da, float outA) =>
        (byte)Math.Clamp(Math.Round((src * sa + dst * da * (1f - sa)) / outA), 0, 255);

    // ---------- UV-region fill ----------

    /// <summary>Fills the UV triangles (island) with a color, respecting
    /// opacity. A 1px dilation pass hides seams at island borders.</summary>
    public RectInt FillUvTriangles(IReadOnlyList<(Vector2 A, Vector2 B, Vector2 C)> triangles,
        Rgba color, float opacity)
    {
        var alpha = Math.Clamp(opacity, 0f, 1f) * (color.A / 255f);
        var union = new RectInt(0, 0, 0, 0);
        var covered = new HashSet<(int, int)>();
        foreach (var (a, b, c) in triangles)
        {
            var pa = UvToPixel(a);
            var pb = UvToPixel(b);
            var pc = UvToPixel(c);
            var rect = new RectInt(
                (int)MathF.Floor(Math.Min(pa.X, Math.Min(pb.X, pc.X))),
                (int)MathF.Floor(Math.Min(pa.Y, Math.Min(pb.Y, pc.Y))),
                0, 0);
            rect = new RectInt(rect.X, rect.Y,
                (int)MathF.Ceiling(Math.Max(pa.X, Math.Max(pb.X, pc.X))) - rect.X + 1,
                (int)MathF.Ceiling(Math.Max(pa.Y, Math.Max(pb.Y, pc.Y))) - rect.Y + 1)
                .Clamp(Width, Height);
            var area = Edge(pa, pb, pc);
            if (MathF.Abs(area) < 0.0001f) continue;
            for (var y = rect.Y; y < rect.Bottom; y++)
            for (var x = rect.X; x < rect.Right; x++)
            {
                var p = new Vector2(x, y);
                var w0 = Edge(pb, pc, p) / area;
                var w1 = Edge(pc, pa, p) / area;
                var w2 = Edge(pa, pb, p) / area;
                if (w0 < -0.001f || w1 < -0.001f || w2 < -0.001f) continue;
                if (covered.Add((x, y)))
                {
                    BlendPixel(x, y, color, alpha, erase: false);
                    union = union.Union(new RectInt(x, y, 1, 1));
                }
            }
        }
        // Dilate by one pixel so bilinear filtering does not pull the
        // background color in at island edges.
        foreach (var (x, y) in covered.ToArray())
        foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            var nx = x + dx;
            var ny = y + dy;
            if (nx < 0 || ny < 0 || nx >= Width || ny >= Height) continue;
            if (!covered.Add((nx, ny))) continue;
            BlendPixel(nx, ny, color, alpha, erase: false);
            union = union.Union(new RectInt(nx, ny, 1, 1));
        }
        _dirty = _dirty.Union(union);
        return union;
    }

    private static float Edge(Vector2 a, Vector2 b, Vector2 p) =>
        (p.X - a.X) * (b.Y - a.Y) - (p.Y - a.Y) * (b.X - a.X);

    // ---------- display helpers ----------

    /// <summary>Composites the texture over a checkerboard into a BGRA
    /// buffer (for the UV window), optionally downscaled by an integer
    /// factor with nearest sampling. Returns (pixels, width, height).</summary>
    public (byte[] Pixels, int Width, int Height) CompositeCheckerboard(
        int maxSize = 2048, int checkerPx = 16)
    {
        var factor = 1;
        while (Math.Max(Width, Height) / (factor + 1) >= 1 &&
               Math.Max(Width, Height) / factor > maxSize)
            factor++;
        var w = Math.Max(1, Width / factor);
        var h = Math.Max(1, Height / factor);
        var result = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var si = ((y * factor) * Width + x * factor) * 4;
            var di = (y * w + x) * 4;
            var a = Pixels[si + 3] / 255f;
            var checker = ((x * factor / checkerPx) + (y * factor / checkerPx)) % 2 == 0
                ? (byte)204 : (byte)128;
            for (var c = 0; c < 3; c++)
                result[di + c] = (byte)Math.Round(Pixels[si + c] * a + checker * (1f - a));
            result[di + 3] = 255;
        }
        return (result, w, h);
    }
}
