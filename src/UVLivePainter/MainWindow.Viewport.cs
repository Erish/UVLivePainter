using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using UVLivePainter.Core;
using Windows.Foundation;
using Windows.System;

namespace UVLivePainter;

public sealed partial class MainWindow
{
    // ---------- rendering ----------

    private RayHit? _hoverHit;

    internal void RenderViewport()
    {
        if (_viewportPanel == null) return;
        var width = _viewportPanel.ActualWidth;
        var height = _viewportPanel.ActualHeight;
        if (width < 16 || height < 16) return;
        if (!_renderer.IsAvailable && !_renderer.Initialize())
        {
            UpdateStatus();
            return;
        }
        var scale = _viewportPanel.XamlRoot?.RasterizationScale ?? 1.0;
        _surface ??= new ViewportRenderer.Surface(_renderer, _viewportPanel);
        if (!_surface.EnsureSize(
                (int)Math.Round(width * scale), (int)Math.Round(height * scale)))
        {
            UpdateStatus($"描画に失敗しました: {_renderer.InitializationError}");
            return;
        }
        _renderer.UploadTexture(Texture);
        var lightDirection = Vector3.Normalize(
            -_camera.Forward + _camera.Up * 0.6f + _camera.Right * 0.3f);
        _surface.Draw(
            _camera.ViewProjection(width, height),
            lightDirection, _lighting, _wireframe,
            new Vector4(_background.R / 255f, _background.G / 255f,
                _background.B / 255f, 1f),
            BuildBrushRing());
    }

    /// <summary>Brush cursor ring lying on the surface at the hover hit,
    /// sized by the brush's world-space radius there.</summary>
    private List<ViewportRenderer.Vertex>? BuildBrushRing()
    {
        if (_hoverHit is not { } hit || Tool is PaintTool.Fill or PaintTool.Eyedropper)
            return null;
        var radius = _picker.BrushWorldRadius(hit, BrushSizePx, Texture.Width);
        var normal = hit.Normal;
        var tangent = Vector3.Normalize(Vector3.Cross(normal,
            MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        var bitangent = Vector3.Cross(normal, tangent);
        var center = hit.Point + normal * radius * 0.02f;
        var color = Tool == PaintTool.Eraser
            ? new Vector4(1f, 0.4f, 0.4f, 0.95f)
            : new Vector4(1f, 0.56f, 0.16f, 0.95f);
        var vertices = new List<ViewportRenderer.Vertex>();
        const int segments = 48;
        for (var i = 0; i < segments; i++)
        {
            foreach (var step in new[] { i, i + 1 })
            {
                var angle = step / (float)segments * MathF.Tau;
                var point = center +
                    (tangent * MathF.Cos(angle) + bitangent * MathF.Sin(angle)) * radius;
                vertices.Add(new ViewportRenderer.Vertex(
                    point, normal, Vector2.Zero, color));
            }
        }
        // Center cross.
        foreach (var dir in new[] { tangent, bitangent })
        {
            vertices.Add(new ViewportRenderer.Vertex(
                center - dir * radius * 0.15f, normal, Vector2.Zero, color));
            vertices.Add(new ViewportRenderer.Vertex(
                center + dir * radius * 0.15f, normal, Vector2.Zero, color));
        }
        return vertices;
    }

    internal void FrameModel()
    {
        _camera.Frame(Model);
        RenderViewport();
    }

    // ---------- painting operations (shared with the UV window) ----------

    private bool _strokeActive;

    internal void BeginPaintStroke()
    {
        if (_strokeActive) return;
        _strokeActive = true;
        _history.BeginStroke(Texture);
        Texture.BeginStroke();
    }

    internal void EndPaintStroke()
    {
        if (!_strokeActive) return;
        _strokeActive = false;
        Texture.EndStroke();
        _history.EndStroke();
        _textureUnsaved = true;
        UpdateUndoMenu();
        UpdateStatus();
    }

    /// <summary>Paints one step of a stroke at a UV position.
    /// Captures undo tiles first, then notifies the UV window with the
    /// dirty rectangle before the GPU upload consumes it.</summary>
    internal void PaintAtUv(Vector2? previousUv, Vector2 uv)
    {
        var brush = CurrentBrush;
        var to = Texture.UvToPixel(TextureBitmap.WrapUv(uv));
        var from = previousUv is { } prev
            ? Texture.UvToPixel(TextureBitmap.WrapUv(prev)) : to;
        var radius = brush.RadiusPx + 2;
        var capture = new RectInt(
            (int)(Math.Min(from.X, to.X) - radius),
            (int)(Math.Min(from.Y, to.Y) - radius),
            (int)(Math.Abs(to.X - from.X) + radius * 2),
            (int)(Math.Abs(to.Y - from.Y) + radius * 2));
        // A seam jump stamps only the endpoint; capture just that area.
        if (Vector2.Distance(from, to) > Math.Max(Texture.Width, Texture.Height) * 0.25f)
            capture = new RectInt((int)(to.X - radius), (int)(to.Y - radius),
                (int)(radius * 2), (int)(radius * 2));
        _history.Capture(capture);
        Texture.StampUv(previousUv, uv, brush);
        NotifyPainted();
    }

    /// <summary>Fills the UV island of the given triangle.</summary>
    internal void FillIsland(int meshIndex, int triangleIndex)
    {
        if (!Model.Meshes[meshIndex].HasUv)
        {
            ShowWarning("UVがありません",
                $"メッシュ「{Model.Meshes[meshIndex].Name}」にはUVがないため塗れません。");
            return;
        }
        BeginPaintStroke();
        _history.CaptureAll();
        var island = UvIslands.IslandOf(Model, meshIndex, triangleIndex);
        Texture.FillUvTriangles(island, PaintColor, BrushOpacity);
        NotifyPainted();
        EndPaintStroke();
    }

    /// <summary>Fill from a UV point (UV window): finds the triangle
    /// under the point and fills its island.</summary>
    internal void FillAtUv(Vector2 uv)
    {
        for (var m = 0; m < Model.Meshes.Count; m++)
        {
            var mesh = Model.Meshes[m];
            if (!mesh.HasUv) continue;
            for (var t = 0; t < mesh.TriangleCount; t++)
            {
                if (PointInTriangle(uv, mesh.Uvs[t * 3], mesh.Uvs[t * 3 + 1],
                        mesh.Uvs[t * 3 + 2]))
                {
                    FillIsland(m, t);
                    return;
                }
            }
        }
        UpdateStatus("UVアイランドの外です");
    }

    private static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        static float Edge(Vector2 u, Vector2 v, Vector2 point) =>
            (point.X - u.X) * (v.Y - u.Y) - (point.Y - u.Y) * (v.X - u.X);
        var d1 = Edge(a, b, p);
        var d2 = Edge(b, c, p);
        var d3 = Edge(c, a, p);
        var hasNegative = d1 < 0 || d2 < 0 || d3 < 0;
        var hasPositive = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNegative && hasPositive);
    }

    internal void PickColorAtUv(Vector2 uv)
    {
        var color = Texture.SampleUv(uv);
        SetPaintColor(color);
        UpdateStatus($"スポイト: #{color.R:X2}{color.G:X2}{color.B:X2} (A={color.A})");
    }

    internal void FillAll()
    {
        BeginPaintStroke();
        _history.CaptureAll();
        if (BrushOpacity >= 0.999f && PaintColor.A == 255)
        {
            Texture.FillAll(PaintColor);
        }
        else
        {
            // Translucent fill: blend over the whole texture.
            var brush = new BrushSettings(PaintColor,
                Math.Max(Texture.Width, Texture.Height) * 2f,
                BrushOpacity, 1f, false);
            Texture.Stamp(Texture.Width / 2f, Texture.Height / 2f, brush);
        }
        NotifyPainted();
        EndPaintStroke();
    }

    internal void ClearAll()
    {
        BeginPaintStroke();
        _history.CaptureAll();
        Texture.FillAll(Rgba.Transparent);
        NotifyPainted();
        EndPaintStroke();
    }

    internal void Undo()
    {
        if (_history.Undo(Texture))
        {
            _textureUnsaved = true;
            NotifyPainted();
            UpdateUndoMenu();
            UpdateStatus();
        }
    }

    internal void Redo()
    {
        if (_history.Redo(Texture))
        {
            _textureUnsaved = true;
            NotifyPainted();
            UpdateUndoMenu();
            UpdateStatus();
        }
    }

    /// <summary>UV window first (needs the dirty rect), then the GPU
    /// upload inside RenderViewport consumes it.</summary>
    private void NotifyPainted()
    {
        var dirty = Texture.DirtyRect;
        if (!dirty.IsEmpty) TexturePainted?.Invoke(dirty);
        RenderViewport();
    }

    internal void NotifyTextureReplaced()
    {
        TextureReplaced?.Invoke();
        RenderViewport();
        UpdateStatus();
    }

    // ---------- viewport pointer input ----------

    private enum DragMode { None, Paint, Orbit, Pan }

    private DragMode _dragMode = DragMode.None;
    private Point _lastPoint;
    private Vector2? _lastPaintUv;
    private bool _altClickPending;

    private RayHit? PickAt(Point point)
    {
        var width = _viewportPanel.ActualWidth;
        var height = _viewportPanel.ActualHeight;
        if (width < 1 || height < 1) return null;
        var (origin, direction) = _camera.ScreenRay(point.X, point.Y, width, height);
        return _picker.Pick(origin, direction);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnViewportPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _root.Focus(FocusState.Programmatic);
        var point = e.GetCurrentPoint(_viewportPanel);
        _lastPoint = point.Position;
        var properties = point.Properties;
        var alt = IsKeyDown(VirtualKey.Menu);
        var shift = IsKeyDown(VirtualKey.Shift);

        if (properties.IsMiddleButtonPressed ||
            (properties.IsRightButtonPressed && shift))
        {
            _dragMode = DragMode.Pan;
        }
        else if (properties.IsRightButtonPressed)
        {
            _dragMode = DragMode.Orbit;
        }
        else if (properties.IsLeftButtonPressed && alt)
        {
            // Alt+click = eyedropper, Alt+drag = orbit (decided on move).
            _dragMode = DragMode.Orbit;
            _altClickPending = true;
        }
        else if (properties.IsLeftButtonPressed)
        {
            var hit = PickAt(point.Position);
            if (hit is { } h)
            {
                if (!Model.Meshes[h.MeshIndex].HasUv)
                {
                    ShowWarning("UVがありません",
                        $"メッシュ「{Model.Meshes[h.MeshIndex].Name}」にはUVがないためペイントできません。");
                    return;
                }
                switch (Tool)
                {
                    case PaintTool.Eyedropper:
                        PickColorAtUv(h.Uv);
                        return;
                    case PaintTool.Fill:
                        FillIsland(h.MeshIndex, h.TriangleIndex);
                        return;
                    default:
                        _dragMode = DragMode.Paint;
                        _lastPaintUv = null;
                        BeginPaintStroke();
                        PaintAtUv(null, h.Uv);
                        _lastPaintUv = h.Uv;
                        break;
                }
            }
        }
        if (_dragMode != DragMode.None)
        {
            _viewportPanel.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnViewportPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_viewportPanel);
        var position = point.Position;
        var dx = position.X - _lastPoint.X;
        var dy = position.Y - _lastPoint.Y;

        switch (_dragMode)
        {
            case DragMode.Orbit:
                if (Math.Abs(dx) + Math.Abs(dy) > 0) _altClickPending = false;
                _camera.Orbit(dx, dy);
                _lastPoint = position;
                UpdateHover(position);
                RenderViewport();
                break;
            case DragMode.Pan:
                _camera.Pan(dx, dy, _viewportPanel.ActualHeight);
                _lastPoint = position;
                RenderViewport();
                break;
            case DragMode.Paint:
            {
                var hit = PickAt(position);
                if (hit is { } h && Model.Meshes[h.MeshIndex].HasUv)
                {
                    PaintAtUv(_lastPaintUv, h.Uv);
                    _lastPaintUv = h.Uv;
                    _hoverHit = h;
                }
                else
                {
                    _lastPaintUv = null; // re-enter without a smear line
                }
                _lastPoint = position;
                break;
            }
            default:
                UpdateHover(position);
                break;
        }
    }

    private void UpdateHover(Point position)
    {
        var hit = PickAt(position);
        var changed = (hit == null) != (_hoverHit == null) ||
                      (hit != null && _hoverHit != null &&
                       Vector2.Distance(hit.Value.Uv, _hoverHit.Value.Uv) > 0.0001f);
        _hoverHit = hit;
        _hoverUvText = hit is { } h
            ? $"({TextureBitmap.WrapUv(h.Uv).X:0.000}, {TextureBitmap.WrapUv(h.Uv).Y:0.000})"
            : null;
        if (changed)
        {
            UpdateStatus();
            RenderViewport();
        }
    }

    private void OnViewportPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_viewportPanel);
        if (_altClickPending && _dragMode == DragMode.Orbit)
        {
            var hit = PickAt(point.Position);
            if (hit is { } h) PickColorAtUv(h.Uv);
        }
        _altClickPending = false;
        if (_dragMode == DragMode.Paint) EndPaintStroke();
        _dragMode = DragMode.None;
        _lastPaintUv = null;
        _viewportPanel.ReleasePointerCapture(e.Pointer);
    }

    private void OnViewportPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == DragMode.None)
        {
            _hoverHit = null;
            _hoverUvText = null;
            UpdateStatus();
            RenderViewport();
        }
    }

    private void OnViewportPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_viewportPanel);
        var delta = point.Properties.MouseWheelDelta;
        if (IsKeyDown(VirtualKey.Control))
        {
            SetBrushSize(BrushSizePx * (delta > 0 ? 1.15f : 1 / 1.15f));
        }
        else
        {
            _camera.Zoom(delta);
            UpdateHover(point.Position);
            RenderViewport();
        }
        e.Handled = true;
    }
}
