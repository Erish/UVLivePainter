using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using UVLivePainter.Core;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace UVLivePainter;

/// <summary>
/// Separate UV window: texture image (over checkerboard) with UV
/// wireframe overlay, updated in real time from 3D painting, and
/// paintable directly (bidirectional sync through MainWindow).
/// Closing this window never exits the app; Ctrl+U / the toolbar
/// button reopens it.
/// 操作: 左ドラッグ=ペイント, 右/中ドラッグ=パン, ホイール=ズーム.
/// </summary>
internal sealed class UvWindow : Window
{
    private readonly MainWindow _main;
    private Grid _root = null!;
    private Border _host = null!;
    private Image _textureImage = null!;
    private Image _wireImage = null!;
    private Canvas _cursorCanvas = null!;
    private Ellipse _brushCursor = null!;
    private TextBlock _statusText = null!;
    private ToggleButton _wireToggle = null!;

    private WriteableBitmap? _textureBitmap;
    private WriteableBitmap? _wireBitmap;
    private byte[] _displayPixels = Array.Empty<byte>();
    private int _displayWidth;
    private int _displayHeight;

    private double _scale = 1;
    private double _offsetX;
    private double _offsetY;
    private bool _fitted;
    private bool _showWireframe = true;

    private enum DragMode { None, Paint, Pan }
    private DragMode _dragMode = DragMode.None;
    private Point _lastPoint;
    private Vector2? _lastPaintUv;

    private readonly List<Action<bool>> _themedActions = new();

    public UvWindow(MainWindow main)
    {
        _main = main;
        Title = "UV - UVLivePainter";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new SizeInt32(760, 820));

        BuildLayout();
        RebuildDisplayBitmaps();
        UpdateStatus();

        _main.TexturePainted += OnTexturePainted;
        _main.TextureReplaced += OnTextureReplaced;
        _main.ModelReplaced += OnModelReplaced;
        _main.BrushSettingsChanged += UpdateBrushCursorSize;
        Closed += (_, _) =>
        {
            _main.TexturePainted -= OnTexturePainted;
            _main.TextureReplaced -= OnTextureReplaced;
            _main.ModelReplaced -= OnModelReplaced;
            _main.BrushSettingsChanged -= UpdateBrushCursorSize;
        };
        DispatcherQueue.TryEnqueue(() =>
        {
            FitToWindow();
            _root.Focus(FocusState.Programmatic);
        });
    }

    private void Themed(Action<bool> apply)
    {
        _themedActions.Add(apply);
        apply(_root?.ActualTheme == ElementTheme.Dark);
    }

    private void BuildLayout()
    {
        _root = new Grid
        {
            RequestedTheme = ElementTheme.Default,
            IsTabStop = true,
        };
        _root.ActualThemeChanged += (_, _) =>
        {
            var isDark = _root.ActualTheme == ElementTheme.Dark;
            foreach (var apply in _themedActions) apply(isDark);
        };
        _root.KeyDown += OnKeyDown;
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition
            { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Padding = new Thickness(10, 6, 10, 6),
        };
        _wireToggle = new ToggleButton
        {
            Content = "UVワイヤーフレーム",
            IsChecked = true,
        };
        _wireToggle.Click += (_, _) =>
        {
            _showWireframe = _wireToggle.IsChecked == true;
            _wireImage.Visibility = _showWireframe
                ? Visibility.Visible : Visibility.Collapsed;
        };
        toolbar.Children.Add(_wireToggle);
        var fitButton = new Button { Content = "全体表示" };
        fitButton.Click += (_, _) => FitToWindow();
        toolbar.Children.Add(fitButton);
        var zoomIn = new Button { Content = "＋" };
        zoomIn.Click += (_, _) => ZoomAtCenter(1.25);
        toolbar.Children.Add(zoomIn);
        var zoomOut = new Button { Content = "－" };
        zoomOut.Click += (_, _) => ZoomAtCenter(1 / 1.25);
        toolbar.Children.Add(zoomOut);
        var toolbarBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbar,
        };
        Themed(dark =>
        {
            toolbarBorder.Background = FluentTheme.PanelBackground(dark);
            toolbarBorder.BorderBrush = FluentTheme.CardStroke(dark);
        });
        Grid.SetRow(toolbarBorder, 0);
        _root.Children.Add(toolbarBorder);

        _host = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
        };
        var layers = new Grid();
        _textureImage = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _wireImage = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        layers.Children.Add(_textureImage);
        layers.Children.Add(_wireImage);
        _cursorCanvas = new Canvas { IsHitTestVisible = false };
        _brushCursor = new Ellipse
        {
            Stroke = FluentTheme.Accent,
            StrokeThickness = 1.5,
            Visibility = Visibility.Collapsed,
        };
        _cursorCanvas.Children.Add(_brushCursor);
        layers.Children.Add(_cursorCanvas);
        _host.Child = layers;
        _host.PointerPressed += OnPointerPressed;
        _host.PointerMoved += OnPointerMoved;
        _host.PointerReleased += OnPointerReleased;
        _host.PointerExited += OnPointerExited;
        _host.PointerWheelChanged += OnPointerWheel;
        _host.SizeChanged += (_, _) =>
        {
            if (!_fitted) FitToWindow();
        };
        Grid.SetRow(_host, 1);
        _root.Children.Add(_host);

        _statusText = new TextBlock
        {
            FontSize = 12,
            FontFamily = FluentTheme.NumericFont,
            Padding = new Thickness(10, 4, 10, 4),
        };
        var statusBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _statusText,
        };
        Themed(dark =>
        {
            statusBar.Background = FluentTheme.PanelBackground(dark);
            statusBar.BorderBrush = FluentTheme.CardStroke(dark);
        });
        Grid.SetRow(statusBar, 2);
        _root.Children.Add(statusBar);

        Content = _root;
    }

    // ---------- display bitmaps ----------

    private void RebuildDisplayBitmaps()
    {
        var texture = _main.Texture;
        var factor = 1;
        while (Math.Max(texture.Width, texture.Height) / factor > 2048)
            factor++;
        _displayWidth = Math.Max(1, texture.Width / factor);
        _displayHeight = Math.Max(1, texture.Height / factor);
        _displayPixels = new byte[_displayWidth * _displayHeight * 4];
        CompositeRegion(new RectInt(0, 0, texture.Width, texture.Height));

        _textureBitmap = new WriteableBitmap(_displayWidth, _displayHeight);
        _textureImage.Source = _textureBitmap;
        _textureImage.Width = _displayWidth;
        _textureImage.Height = _displayHeight;
        FlushTextureBitmap(new RectInt(0, 0, _displayWidth, _displayHeight));

        RebuildWireframe();
        ApplyTransform();
    }

    /// <summary>Composites texture over checkerboard for the display
    /// pixels covered by a texture-space dirty rectangle.</summary>
    private void CompositeRegion(RectInt textureRect)
    {
        var texture = _main.Texture;
        var scaleX = (double)_displayWidth / texture.Width;
        var scaleY = (double)_displayHeight / texture.Height;
        var x0 = Math.Clamp((int)(textureRect.X * scaleX) - 1, 0, _displayWidth);
        var y0 = Math.Clamp((int)(textureRect.Y * scaleY) - 1, 0, _displayHeight);
        var x1 = Math.Clamp((int)Math.Ceiling(textureRect.Right * scaleX) + 1,
            0, _displayWidth);
        var y1 = Math.Clamp((int)Math.Ceiling(textureRect.Bottom * scaleY) + 1,
            0, _displayHeight);
        const int checkerPx = 16;
        for (var y = y0; y < y1; y++)
        {
            var ty = Math.Min(texture.Height - 1, (int)(y / scaleY));
            for (var x = x0; x < x1; x++)
            {
                var tx = Math.Min(texture.Width - 1, (int)(x / scaleX));
                var si = (ty * texture.Width + tx) * 4;
                var di = (y * _displayWidth + x) * 4;
                var a = texture.Pixels[si + 3] / 255f;
                var checker = ((tx / checkerPx) + (ty / checkerPx)) % 2 == 0
                    ? (byte)204 : (byte)128;
                for (var c = 0; c < 3; c++)
                    _displayPixels[di + c] =
                        (byte)Math.Round(texture.Pixels[si + c] * a + checker * (1f - a));
                _displayPixels[di + 3] = 255;
            }
        }
    }

    private void FlushTextureBitmap(RectInt displayRect)
    {
        if (_textureBitmap == null) return;
        displayRect = displayRect.Clamp(_displayWidth, _displayHeight);
        if (displayRect.IsEmpty) return;
        using var stream = _textureBitmap.PixelBuffer.AsStream();
        for (var y = displayRect.Y; y < displayRect.Bottom; y++)
        {
            stream.Seek((y * _displayWidth + displayRect.X) * 4, SeekOrigin.Begin);
            stream.Write(_displayPixels,
                (y * _displayWidth + displayRect.X) * 4, displayRect.Width * 4);
        }
        _textureBitmap.Invalidate();
    }

    private void RebuildWireframe()
    {
        var pixels = new byte[_displayWidth * _displayHeight * 4];
        var segments = 0;
        foreach (var (a, b, c) in UvIslands.AllTriangles(_main.Model))
        {
            DrawLine(pixels, a, b);
            DrawLine(pixels, b, c);
            DrawLine(pixels, c, a);
            if (++segments > 300_000) break;
        }
        _wireBitmap = new WriteableBitmap(_displayWidth, _displayHeight);
        using (var stream = _wireBitmap.PixelBuffer.AsStream())
            stream.Write(pixels, 0, pixels.Length);
        _wireBitmap.Invalidate();
        _wireImage.Source = _wireBitmap;
        _wireImage.Width = _displayWidth;
        _wireImage.Height = _displayHeight;
        _wireImage.Visibility = _showWireframe
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawLine(byte[] pixels, Vector2 uvA, Vector2 uvB)
    {
        // UV (v-up) to display pixels (y-down): the V flip again.
        var x0 = (int)Math.Round(uvA.X * (_displayWidth - 1));
        var y0 = (int)Math.Round((1f - uvA.Y) * (_displayHeight - 1));
        var x1 = (int)Math.Round(uvB.X * (_displayWidth - 1));
        var y1 = (int)Math.Round((1f - uvB.Y) * (_displayHeight - 1));
        var dx = Math.Abs(x1 - x0);
        var dy = -Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var error = dx + dy;
        while (true)
        {
            if (x0 >= 0 && x0 < _displayWidth && y0 >= 0 && y0 < _displayHeight)
            {
                var i = (y0 * _displayWidth + x0) * 4;
                pixels[i] = 40;      // B
                pixels[i + 1] = 140; // G
                pixels[i + 2] = 240; // R (orange)
                pixels[i + 3] = 190; // A
            }
            if (x0 == x1 && y0 == y1) break;
            var e2 = 2 * error;
            if (e2 >= dy) { error += dy; x0 += sx; }
            if (e2 <= dx) { error += dx; y0 += sy; }
        }
    }

    // ---------- sync events ----------

    private void OnTexturePainted(RectInt dirty)
    {
        CompositeRegion(dirty);
        var scaleX = (double)_displayWidth / _main.Texture.Width;
        var scaleY = (double)_displayHeight / _main.Texture.Height;
        FlushTextureBitmap(new RectInt(
            (int)(dirty.X * scaleX) - 1, (int)(dirty.Y * scaleY) - 1,
            (int)(dirty.Width * scaleX) + 3, (int)(dirty.Height * scaleY) + 3));
    }

    private void OnTextureReplaced()
    {
        RebuildDisplayBitmaps();
        _fitted = false;
        FitToWindow();
        UpdateStatus();
    }

    private void OnModelReplaced()
    {
        RebuildWireframe();
        ApplyTransform();
        UpdateStatus();
    }

    // ---------- transform ----------

    private void ApplyTransform()
    {
        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform
        {
            ScaleX = _scale,
            ScaleY = _scale,
        });
        transform.Children.Add(new TranslateTransform
        {
            X = _offsetX,
            Y = _offsetY,
        });
        _textureImage.RenderTransform = transform;
        _wireImage.RenderTransform = transform;
        UpdateStatus();
    }

    private void FitToWindow()
    {
        var width = _host.ActualWidth;
        var height = _host.ActualHeight;
        if (width < 16 || height < 16 || _displayWidth == 0) return;
        _scale = Math.Min(width / _displayWidth, height / _displayHeight) * 0.96;
        _offsetX = (width - _displayWidth * _scale) / 2;
        _offsetY = (height - _displayHeight * _scale) / 2;
        _fitted = true;
        ApplyTransform();
    }

    private void ZoomAt(Point anchor, double factor)
    {
        var newScale = Math.Clamp(_scale * factor, 0.02, 64);
        var ratio = newScale / _scale;
        _offsetX = anchor.X - (anchor.X - _offsetX) * ratio;
        _offsetY = anchor.Y - (anchor.Y - _offsetY) * ratio;
        _scale = newScale;
        ApplyTransform();
    }

    private void ZoomAtCenter(double factor) =>
        ZoomAt(new Point(_host.ActualWidth / 2, _host.ActualHeight / 2), factor);

    /// <summary>Host point to UV (null when outside the texture).</summary>
    private Vector2? PointToUv(Point point)
    {
        var x = (point.X - _offsetX) / _scale;
        var y = (point.Y - _offsetY) / _scale;
        if (x < 0 || y < 0 || x > _displayWidth || y > _displayHeight)
            return null;
        return new Vector2(
            (float)(x / _displayWidth),
            1f - (float)(y / _displayHeight));
    }

    private void UpdateStatus(Vector2? uv = null)
    {
        if (_statusText == null) return;
        _statusText.Text =
            $"{_main.Model.Name} | テクスチャ {_main.Texture.Width}×{_main.Texture.Height} | " +
            $"ズーム {_scale * _displayWidth / Math.Max(1, _main.Texture.Width) * 100:0}%" +
            (uv is { } p ? $" | UV ({p.X:0.000}, {p.Y:0.000})" : "");
    }

    // ---------- pointer ----------

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _root.Focus(FocusState.Programmatic);
        var point = e.GetCurrentPoint(_host);
        _lastPoint = point.Position;
        if (point.Properties.IsRightButtonPressed ||
            point.Properties.IsMiddleButtonPressed)
        {
            _dragMode = DragMode.Pan;
        }
        else if (point.Properties.IsLeftButtonPressed)
        {
            var uv = PointToUv(point.Position);
            if (uv is not { } p) return;
            switch (_main.Tool)
            {
                case PaintTool.Eyedropper:
                    _main.PickColorAtUv(p);
                    return;
                case PaintTool.Fill:
                    _main.FillAtUv(p);
                    return;
                default:
                    _dragMode = DragMode.Paint;
                    _lastPaintUv = null;
                    _main.BeginPaintStroke();
                    _main.PaintAtUv(null, p);
                    _lastPaintUv = p;
                    break;
            }
        }
        if (_dragMode != DragMode.None)
        {
            _host.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_host);
        var position = point.Position;
        var uv = PointToUv(position);
        UpdateBrushCursor(position, uv != null);
        UpdateStatus(uv);
        switch (_dragMode)
        {
            case DragMode.Pan:
                _offsetX += position.X - _lastPoint.X;
                _offsetY += position.Y - _lastPoint.Y;
                ApplyTransform();
                break;
            case DragMode.Paint:
                if (uv is { } p)
                {
                    _main.PaintAtUv(_lastPaintUv, p);
                    _lastPaintUv = p;
                }
                else
                {
                    _lastPaintUv = null;
                }
                break;
        }
        _lastPoint = position;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == DragMode.Paint) _main.EndPaintStroke();
        _dragMode = DragMode.None;
        _lastPaintUv = null;
        _host.ReleasePointerCapture(e.Pointer);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _brushCursor.Visibility = Visibility.Collapsed;
        UpdateStatus();
    }

    private void OnPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_host);
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl)
        {
            _main.SetBrushSize(_main.BrushSizePx *
                (point.Properties.MouseWheelDelta > 0 ? 1.15f : 1 / 1.15f));
        }
        else
        {
            ZoomAt(point.Position,
                point.Properties.MouseWheelDelta > 0 ? 1.15 : 1 / 1.15);
        }
        e.Handled = true;
    }

    private Point _cursorPosition;
    private bool _cursorVisible;

    private void UpdateBrushCursor(Point position, bool inside)
    {
        _cursorPosition = position;
        _cursorVisible = inside &&
            _main.Tool is PaintTool.Brush or PaintTool.Eraser;
        UpdateBrushCursorSize();
    }

    private void UpdateBrushCursorSize()
    {
        if (_brushCursor == null) return;
        var diameter = _main.BrushSizePx * _scale *
                       _displayWidth / Math.Max(1, _main.Texture.Width);
        _brushCursor.Width = diameter;
        _brushCursor.Height = diameter;
        Canvas.SetLeft(_brushCursor, _cursorPosition.X - diameter / 2);
        Canvas.SetTop(_brushCursor, _cursorPosition.Y - diameter / 2);
        _brushCursor.Visibility = _cursorVisible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (_main.HandleShortcut(e.Key, ctrl, shift)) e.Handled = true;
    }
}
