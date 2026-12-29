using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UVLivePainter.Core;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace UVLivePainter;

internal enum PaintTool
{
    Brush,
    Eraser,
    Fill,
    Eyedropper,
}

/// <summary>
/// UVLivePainter main window.
/// 操作割り当て (ペイントと競合しない割り当て):
/// - 左ドラッグ: ペイント (ツールに応じてブラシ/消しゴム、クリックで塗りつぶし/スポイト)
/// - Alt+左クリック: スポイト / Alt+左ドラッグ: 回転
/// - 右ドラッグ: 回転 / 中ドラッグ・Shift+右ドラッグ: パン / ホイール: ズーム
/// - Ctrl+ホイール: ブラシサイズ
/// </summary>
public sealed partial class MainWindow : Window
{
    internal PaintModel Model { get; private set; } = SampleMesh.Cube();
    internal TextureBitmap Texture { get; private set; } =
        new(1024, 1024, Rgba.White);
    internal PaintTool Tool { get; private set; } = PaintTool.Brush;
    internal Rgba PaintColor { get; private set; } = new(230, 60, 60, 255);
    internal float BrushSizePx { get; private set; } = 48;
    internal float BrushOpacity { get; private set; } = 1f;
    internal float BrushHardness { get; private set; } = 0.7f;

    internal BrushSettings CurrentBrush => new(
        PaintColor, BrushSizePx, BrushOpacity, BrushHardness,
        Erase: Tool == PaintTool.Eraser);

    private ModelPicker _picker = null!;
    private readonly OrbitCamera _camera = new();
    private readonly ViewportRenderer _renderer = new();
    private ViewportRenderer.Surface? _surface;
    private readonly TextureHistory _history = new();
    private UvWindow? _uvWindow;
    private string? _texturePath;
    private bool _textureUnsaved;
    private bool _wireframe;
    private bool _lighting = true;
    private Color _background = Color.FromArgb(255, 43, 43, 43);
    private bool _closeConfirmed;

    // Events for the UV window (real-time sync both ways).
    internal event Action<RectInt>? TexturePainted;
    internal event Action? TextureReplaced;
    internal event Action? ModelReplaced;
    internal event Action? BrushSettingsChanged;

    private Grid _root = null!;
    private SwapChainPanel _viewportPanel = null!;
    private TextBlock _statusText = null!;
    private TextBlock _modelInfoText = null!;
    private InfoBar _infoBar = null!;
    private Border _colorSwatch = null!;
    private TextBox _hexBox = null!;
    private Slider _sizeSlider = null!;
    private TextBlock _sizeValue = null!;
    private Slider _opacitySlider = null!;
    private TextBlock _opacityValue = null!;
    private Slider _hardnessSlider = null!;
    private TextBlock _hardnessValue = null!;
    private ComboBox _textureSizeBox = null!;
    private readonly Dictionary<PaintTool, ToggleButton> _toolButtons = new();
    private ToggleButton? _wireframeButton;
    private ToggleMenuFlyoutItem? _wireframeMenuItem;
    private ToggleMenuFlyoutItem? _lightingMenuItem;
    private ToggleMenuFlyoutItem? _uvWindowMenuItem;
    private MenuFlyoutItem? _undoMenuItem;
    private MenuFlyoutItem? _redoMenuItem;
    private bool _syncingUi;

    private nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);
    internal XamlRoot? RootXamlRoot => _root?.XamlRoot;

    public MainWindow()
    {
        StartupLog.Write("MainWindow ctor start");
        Title = "UVLivePainter";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption =
            Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
        AppWindow.Resize(new SizeInt32(1440, 900));
        AppWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) =>
        {
            _uvWindow?.Close();
            _surface?.Dispose();
            _renderer.Dispose();
        };

        _picker = new ModelPicker(Model);
        _camera.Frame(Model);
        // Starter texture: white with a light UV grid so the mapping is
        // visible before the first stroke.
        DrawStarterGrid(Texture);

        BuildLayout();
        StartupLog.Write("Layout built");
        _renderer.Initialize();
        _renderer.SetModel(Model);
        RefreshAll();
        DispatcherQueue.TryEnqueue(() =>
        {
            RenderViewport();
            _root.Focus(FocusState.Programmatic);
            StartupLog.Write("First render queued");
        });
    }

    private static void DrawStarterGrid(TextureBitmap texture)
    {
        var grid = new Rgba(200, 200, 200, 255);
        var step = texture.Width / 8;
        for (var i = 0; i <= 8; i++)
        {
            var p = Math.Min(texture.Width - 1, i * step);
            for (var y = 0; y < texture.Height; y++)
            {
                var index = (y * texture.Width + p) * 4;
                texture.Pixels[index] = grid.B;
                texture.Pixels[index + 1] = grid.G;
                texture.Pixels[index + 2] = grid.R;
                texture.Pixels[index + 3] = 255;
            }
            for (var x = 0; x < texture.Width; x++)
            {
                var index = (p * texture.Width + x) * 4;
                texture.Pixels[index] = grid.B;
                texture.Pixels[index + 1] = grid.G;
                texture.Pixels[index + 2] = grid.R;
                texture.Pixels[index + 3] = 255;
            }
        }
        texture.MarkAllDirty();
    }

    // ---------- theming ----------

    private readonly List<Action<bool>> _themedActions = new();

    private void Themed(Action<bool> apply)
    {
        _themedActions.Add(apply);
        apply(_root?.ActualTheme == ElementTheme.Dark);
    }

    private void ApplyTheme()
    {
        var isDark = _root.ActualTheme == ElementTheme.Dark;
        foreach (var apply in _themedActions) apply(isDark);
    }

    private static TextBlock SectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
    };

    // ---------- layout ----------

    private void BuildLayout()
    {
        _root = new Grid
        {
            RequestedTheme = ElementTheme.Default,
            IsTabStop = true,
            AllowDrop = true,
        };
        _root.ActualThemeChanged += (_, _) => ApplyTheme();
        _root.KeyDown += OnKeyDown;
        _root.DragOver += OnDragOver;
        _root.Drop += OnDrop;
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition
            { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(288) });

        var titleBar = BuildTitleBar();
        Grid.SetRow(titleBar, 0);
        Grid.SetColumnSpan(titleBar, 3);
        _root.Children.Add(titleBar);
        SetTitleBar(titleBar);

        var toolbar = BuildToolbar();
        Grid.SetRow(toolbar, 1);
        Grid.SetColumn(toolbar, 0);
        _root.Children.Add(toolbar);

        var viewportHost = BuildViewportHost();
        Grid.SetRow(viewportHost, 1);
        Grid.SetColumn(viewportHost, 1);
        _root.Children.Add(viewportHost);

        var sidePanel = BuildSidePanel();
        Grid.SetRow(sidePanel, 1);
        Grid.SetColumn(sidePanel, 2);
        _root.Children.Add(sidePanel);

        _statusText = new TextBlock
        {
            FontSize = 12,
            FontFamily = FluentTheme.NumericFont,
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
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
        Grid.SetColumnSpan(statusBar, 3);
        _root.Children.Add(statusBar);

        Content = _root;
    }

    private Grid BuildTitleBar()
    {
        var bar = new Grid
        {
            Height = 48,
            Padding = new Thickness(12, 0, 0, 0),
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new FontIcon
        {
            Glyph = "\uE790", // palette-ish
            FontSize = 18,
            Foreground = FluentTheme.Accent,
        });
        content.Children.Add(new TextBlock
        {
            Text = "UVLivePainter",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3),
            FontSize = 11,
            FontFamily = FluentTheme.NumericFont,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.65,
        });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(content, 0);
        bar.Children.Add(content);

        var menuBar = BuildMenuBar();
        menuBar.VerticalAlignment = VerticalAlignment.Center;
        menuBar.Margin = new Thickness(16, 0, 0, 0);
        Grid.SetColumn(menuBar, 1);
        bar.Children.Add(menuBar);
        return bar;
    }

    private MenuBar BuildMenuBar()
    {
        var menuBar = new MenuBar();

        var file = new MenuBarItem { Title = "ファイル" };
        file.Items.Add(MenuItem("FBXを開く...    Ctrl+O", () => _ = OpenFbxAsync()));
        file.Items.Add(MenuItem("テクスチャ画像を開く...", () => _ = OpenTextureAsync()));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(MenuItem("新規テクスチャ...", () => _ = NewTextureAsync(null)));
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(MenuItem("テクスチャを保存    Ctrl+S", () => _ = SaveTextureAsync(false)));
        file.Items.Add(MenuItem("テクスチャに名前を付けて保存...    Ctrl+Shift+S",
            () => _ = SaveTextureAsync(true)));
        file.Items.Add(new MenuFlyoutSeparator());
        var sample = new MenuFlyoutSubItem { Text = "サンプルモデル" };
        sample.Items.Add(MenuItem("キューブ", () => LoadModel(SampleMesh.Cube())));
        sample.Items.Add(MenuItem("スフィア", () => LoadModel(SampleMesh.Sphere())));
        file.Items.Add(sample);
        file.Items.Add(new MenuFlyoutSeparator());
        file.Items.Add(MenuItem("終了", Close));
        menuBar.Items.Add(file);

        var edit = new MenuBarItem { Title = "編集" };
        _undoMenuItem = MenuItem("元に戻す    Ctrl+Z", Undo);
        _redoMenuItem = MenuItem("やり直す    Ctrl+Y", Redo);
        edit.Items.Add(_undoMenuItem);
        edit.Items.Add(_redoMenuItem);
        edit.Items.Add(new MenuFlyoutSeparator());
        edit.Items.Add(MenuItem("全体を塗りつぶす", FillAll));
        edit.Items.Add(MenuItem("全体をクリア（透明）", ClearAll));
        menuBar.Items.Add(edit);

        var view = new MenuBarItem { Title = "表示" };
        _uvWindowMenuItem = new ToggleMenuFlyoutItem { Text = "UVウィンドウ    Ctrl+U" };
        _uvWindowMenuItem.Click += (_, _) => ToggleUvWindow();
        view.Items.Add(_uvWindowMenuItem);
        _wireframeMenuItem = new ToggleMenuFlyoutItem { Text = "ワイヤーフレーム    W" };
        _wireframeMenuItem.Click += (_, _) => SetWireframe(_wireframeMenuItem.IsChecked);
        view.Items.Add(_wireframeMenuItem);
        _lightingMenuItem = new ToggleMenuFlyoutItem
        {
            Text = "ライティング",
            IsChecked = true,
        };
        _lightingMenuItem.Click += (_, _) =>
        {
            _lighting = _lightingMenuItem.IsChecked;
            RenderViewport();
        };
        view.Items.Add(_lightingMenuItem);
        view.Items.Add(new MenuFlyoutSeparator());
        view.Items.Add(MenuItem("全体を表示    F", FrameModel));
        menuBar.Items.Add(view);

        var help = new MenuBarItem { Title = "ヘルプ" };
        help.Items.Add(MenuItem("操作説明", () => _ = ShowHelpAsync()));
        menuBar.Items.Add(help);

        return menuBar;
    }

    private static MenuFlyoutItem MenuItem(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    private Border BuildToolbar()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4,
            Padding = new Thickness(6, 8, 6, 8),
        };
        var tools = new (PaintTool Tool, string Glyph, string Tip)[]
        {
            (PaintTool.Brush, "\uE790", "ブラシ (B)"),
            (PaintTool.Eraser, "\uE75C", "消しゴム (E) — 透明化します"),
            (PaintTool.Fill, "\uE771", "塗りつぶし (G) — クリックしたUVアイランド"),
            (PaintTool.Eyedropper, "\uEF3C", "スポイト (I / Alt+クリック)"),
        };
        foreach (var (tool, glyph, tip) in tools)
        {
            var button = new ToggleButton
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 18 },
                Width = 42,
                Height = 42,
                Padding = new Thickness(0),
            };
            ToolTipService.SetToolTip(button, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
            var captured = tool;
            button.Click += (_, _) => SetTool(captured);
            _toolButtons[tool] = button;
            panel.Children.Add(button);
        }
        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(4, 6, 4, 6),
        }.Also(b => Themed(dark => b.Background = FluentTheme.CardStroke(dark))));

        var uvButton = new Button
        {
            Content = new FontIcon { Glyph = "\uE8A7", FontSize = 18 },
            Width = 42,
            Height = 42,
            Padding = new Thickness(0),
        };
        ToolTipService.SetToolTip(uvButton, "UVウィンドウを開く/閉じる (Ctrl+U)");
        uvButton.Click += (_, _) => ToggleUvWindow();
        panel.Children.Add(uvButton);

        _wireframeButton = new ToggleButton
        {
            Content = new FontIcon { Glyph = "\uE809", FontSize = 18 },
            Width = 42,
            Height = 42,
            Padding = new Thickness(0),
        };
        ToolTipService.SetToolTip(_wireframeButton, "ワイヤーフレーム (W)");
        _wireframeButton.Click += (_, _) =>
            SetWireframe(_wireframeButton.IsChecked == true);
        panel.Children.Add(_wireframeButton);

        var border = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = panel,
        };
        Themed(dark =>
        {
            border.Background = FluentTheme.PanelBackground(dark);
            border.BorderBrush = FluentTheme.CardStroke(dark);
        });
        return border;
    }

    private Grid BuildViewportHost()
    {
        var host = new Grid();
        _viewportPanel = new SwapChainPanel();
        _viewportPanel.SizeChanged += (_, _) => RenderViewport();
        _viewportPanel.PointerPressed += OnViewportPointerPressed;
        _viewportPanel.PointerMoved += OnViewportPointerMoved;
        _viewportPanel.PointerReleased += OnViewportPointerReleased;
        _viewportPanel.PointerExited += OnViewportPointerExited;
        _viewportPanel.PointerWheelChanged += OnViewportPointerWheel;
        host.Children.Add(_viewportPanel);

        _infoBar = new InfoBar
        {
            IsOpen = false,
            Severity = InfoBarSeverity.Warning,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12),
        };
        host.Children.Add(_infoBar);
        return host;
    }

    private Border BuildSidePanel()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 14,
            Padding = new Thickness(14),
        };

        // --- color ---
        panel.Children.Add(SectionHeader("色"));
        var colorRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        _colorSwatch = new Border
        {
            Width = 52,
            Height = 36,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
        };
        Themed(dark => _colorSwatch.BorderBrush = FluentTheme.CardStroke(dark));
        _colorSwatch.PointerPressed += (_, _) => ShowColorPicker(_colorSwatch);
        ToolTipService.SetToolTip(_colorSwatch, "クリックでカラーピッカー");
        colorRow.Children.Add(_colorSwatch);
        _hexBox = new TextBox
        {
            Width = 110,
            PlaceholderText = "#RRGGBB",
            VerticalAlignment = VerticalAlignment.Center,
        };
        _hexBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            if (TryParseHex(_hexBox.Text, out var color)) SetPaintColor(color);
            e.Handled = true;
        };
        _hexBox.LostFocus += (_, _) =>
        {
            if (TryParseHex(_hexBox.Text, out var color)) SetPaintColor(color);
            else UpdateColorUi();
        };
        colorRow.Children.Add(_hexBox);
        panel.Children.Add(colorRow);
        panel.Children.Add(BuildPalette());

        // --- brush ---
        panel.Children.Add(SectionHeader("ブラシ"));
        (_sizeSlider, _sizeValue) = AddSlider(panel, "サイズ (px)  [ ]",
            1, 512, BrushSizePx, v =>
            {
                BrushSizePx = (float)v;
                _sizeValue.Text = $"{BrushSizePx:0}";
                BrushSettingsChanged?.Invoke();
                RenderViewport();
            });
        (_opacitySlider, _opacityValue) = AddSlider(panel, "不透明度",
            1, 100, BrushOpacity * 100, v =>
            {
                BrushOpacity = (float)(v / 100);
                _opacityValue.Text = $"{v:0}%";
                BrushSettingsChanged?.Invoke();
            });
        (_hardnessSlider, _hardnessValue) = AddSlider(panel, "硬さ",
            0, 100, BrushHardness * 100, v =>
            {
                BrushHardness = (float)(v / 100);
                _hardnessValue.Text = $"{v:0}%";
                BrushSettingsChanged?.Invoke();
            });

        // --- texture ---
        panel.Children.Add(SectionHeader("テクスチャ"));
        var sizeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        _textureSizeBox = new ComboBox { Width = 120 };
        foreach (var size in new[] { 512, 1024, 2048, 4096 })
            _textureSizeBox.Items.Add($"{size} × {size}");
        _textureSizeBox.SelectedIndex = 1;
        sizeRow.Children.Add(_textureSizeBox);
        var newTextureButton = new Button { Content = "新規作成..." };
        newTextureButton.Click += (_, _) =>
            _ = NewTextureAsync(SelectedTextureSize());
        sizeRow.Children.Add(newTextureButton);
        panel.Children.Add(sizeRow);
        var textureButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        var openTextureButton = new Button { Content = "画像を開く" };
        openTextureButton.Click += (_, _) => _ = OpenTextureAsync();
        textureButtons.Children.Add(openTextureButton);
        var saveTextureButton = new Button { Content = "PNG保存" };
        saveTextureButton.Click += (_, _) => _ = SaveTextureAsync(false);
        textureButtons.Children.Add(saveTextureButton);
        panel.Children.Add(textureButtons);

        // --- view ---
        panel.Children.Add(SectionHeader("表示"));
        var backgroundRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        backgroundRow.Children.Add(new TextBlock
        {
            Text = "背景:",
            VerticalAlignment = VerticalAlignment.Center,
        });
        foreach (var (label, color) in new[]
                 {
                     ("濃灰", Color.FromArgb(255, 43, 43, 43)),
                     ("灰", Color.FromArgb(255, 110, 110, 110)),
                     ("白", Colors.White),
                     ("黒", Colors.Black),
                     ("青灰", Color.FromArgb(255, 52, 64, 84)),
                 })
        {
            var swatch = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(color),
            };
            ToolTipService.SetToolTip(swatch, $"背景色: {label}");
            var captured = color;
            swatch.Click += (_, _) =>
            {
                _background = captured;
                RenderViewport();
            };
            backgroundRow.Children.Add(swatch);
        }
        panel.Children.Add(backgroundRow);
        var uvButton = new Button { Content = "UVウィンドウを開く (Ctrl+U)" };
        uvButton.Click += (_, _) => ToggleUvWindow();
        panel.Children.Add(uvButton);

        // --- model info ---
        panel.Children.Add(SectionHeader("モデル"));
        _modelInfoText = new TextBlock
        {
            FontSize = 12,
            FontFamily = FluentTheme.NumericFont,
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(_modelInfoText);
        var openFbxButton = new Button { Content = "FBXを開く... (Ctrl+O)" };
        openFbxButton.Click += (_, _) => _ = OpenFbxAsync();
        panel.Children.Add(openFbxButton);

        var scroll = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var border = new Border
        {
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = scroll,
        };
        Themed(dark =>
        {
            border.Background = FluentTheme.PanelBackground(dark);
            border.BorderBrush = FluentTheme.CardStroke(dark);
        });
        return border;
    }

    private (Slider, TextBlock) AddSlider(StackPanel panel, string label,
        double min, double max, double value, Action<double> onChanged)
    {
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labelText = new TextBlock { Text = label, FontSize = 12 };
        Grid.SetColumn(labelText, 0);
        header.Children.Add(labelText);
        var valueText = new TextBlock
        {
            FontSize = 12,
            FontFamily = FluentTheme.NumericFont,
        };
        Grid.SetColumn(valueText, 1);
        header.Children.Add(valueText);
        panel.Children.Add(header);

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = value,
            StepFrequency = 1,
        };
        slider.ValueChanged += (_, e) =>
        {
            if (!_syncingUi) onChanged(e.NewValue);
        };
        panel.Children.Add(slider);
        return (slider, valueText);
    }

    private Grid BuildPalette()
    {
        var colors = new[]
        {
            "#000000", "#404040", "#808080", "#C0C0C0", "#FFFFFF", "#7F3F00",
            "#FF0000", "#FF7F00", "#FFD800", "#7FFF00", "#00C853", "#00BFA5",
            "#00B0FF", "#304FFE", "#7C4DFF", "#D500F9", "#FF4081", "#FF8A80",
            "#FFD180", "#FFFF8D", "#CCFF90", "#A7FFEB", "#82B1FF", "#EA80FC",
        };
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        for (var i = 0; i < 6; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 4; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < colors.Length; i++)
        {
            TryParseHex(colors[i], out var color);
            var button = new Button
            {
                Height = 24,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(color),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            ToolTipService.SetToolTip(button, colors[i]);
            var captured = color;
            button.Click += (_, _) => SetPaintColor(captured);
            Grid.SetColumn(button, i % 6);
            Grid.SetRow(button, i / 6);
            grid.Children.Add(button);
        }
        return grid;
    }

    // ---------- shared state setters (menu/toolbar/shortcut sync) ----------

    internal void SetTool(PaintTool tool)
    {
        Tool = tool;
        foreach (var (key, button) in _toolButtons)
            button.IsChecked = key == tool;
        UpdateStatus();
    }

    internal void SetPaintColor(Color color)
    {
        PaintColor = new Rgba(color.R, color.G, color.B, color.A);
        UpdateColorUi();
    }

    internal void SetPaintColor(Rgba color)
    {
        PaintColor = color;
        UpdateColorUi();
    }

    private void UpdateColorUi()
    {
        _colorSwatch.Background = new SolidColorBrush(Color.FromArgb(
            PaintColor.A, PaintColor.R, PaintColor.G, PaintColor.B));
        _hexBox.Text = $"#{PaintColor.R:X2}{PaintColor.G:X2}{PaintColor.B:X2}";
    }

    private void ShowColorPicker(FrameworkElement anchor)
    {
        var picker = new ColorPicker
        {
            Color = Color.FromArgb(PaintColor.A, PaintColor.R, PaintColor.G, PaintColor.B),
            ColorSpectrumShape = ColorSpectrumShape.Ring,
            IsAlphaEnabled = true,
            IsHexInputVisible = true,
        };
        picker.ColorChanged += (_, e) => SetPaintColor(e.NewColor);
        new Flyout { Content = picker }.ShowAt(anchor);
    }

    internal void SetBrushSize(float sizePx)
    {
        BrushSizePx = Math.Clamp(sizePx, 1, 512);
        _syncingUi = true;
        _sizeSlider.Value = BrushSizePx;
        _syncingUi = false;
        _sizeValue.Text = $"{BrushSizePx:0}";
        BrushSettingsChanged?.Invoke();
        RenderViewport();
    }

    private void SetWireframe(bool enabled)
    {
        _wireframe = enabled;
        if (_wireframeButton != null) _wireframeButton.IsChecked = enabled;
        if (_wireframeMenuItem != null) _wireframeMenuItem.IsChecked = enabled;
        RenderViewport();
    }

    private int SelectedTextureSize() =>
        new[] { 512, 1024, 2048, 4096 }[Math.Max(0, _textureSizeBox.SelectedIndex)];

    private void RefreshAll()
    {
        SetTool(Tool);
        UpdateColorUi();
        _sizeValue.Text = $"{BrushSizePx:0}";
        _opacityValue.Text = $"{BrushOpacity * 100:0}%";
        _hardnessValue.Text = $"{BrushHardness * 100:0}%";
        UpdateModelInfo();
        UpdateStatus();
        UpdateUndoMenu();
    }

    private void UpdateModelInfo()
    {
        var meshLines = string.Join("\n", Model.Meshes.Select(m =>
            $"・{m.Name}: {m.TriangleCount:N0} tris{(m.HasUv ? "" : " (UVなし)")}"));
        _modelInfoText.Text =
            $"{Model.Name}\nメッシュ {Model.Meshes.Count} / " +
            $"頂点 {Model.ControlPointCount:N0} / 三角形 {Model.TriangleCount:N0}\n" +
            meshLines;
    }

    private string? _hoverUvText;

    private void UpdateStatus(string? message = null)
    {
        var toolName = Tool switch
        {
            PaintTool.Brush => "ブラシ",
            PaintTool.Eraser => "消しゴム",
            PaintTool.Fill => "塗りつぶし",
            _ => "スポイト",
        };
        _statusText.Text =
            $"{Model.Name} | メッシュ {Model.Meshes.Count} | " +
            $"三角形 {Model.TriangleCount:N0} | " +
            $"テクスチャ {Texture.Width}×{Texture.Height}" +
            (_textureUnsaved ? " *" : "") +
            $" | {toolName} {BrushSizePx:0}px" +
            (_hoverUvText != null ? $" | UV {_hoverUvText}" : "") +
            $" | {_renderer.DeviceInfo}" +
            (message != null ? $" | {message}" : "");
        Title = $"UVLivePainter - {Model.Name}{(_textureUnsaved ? " *" : "")}";
    }

    private void UpdateUndoMenu()
    {
        if (_undoMenuItem != null) _undoMenuItem.IsEnabled = _history.CanUndo;
        if (_redoMenuItem != null) _redoMenuItem.IsEnabled = _history.CanRedo;
    }

    private void ShowWarning(string title, string message)
    {
        _infoBar.Title = title;
        _infoBar.Message = message;
        _infoBar.Severity = InfoBarSeverity.Warning;
        _infoBar.IsOpen = true;
    }

    internal static bool TryParseHex(string text, out Color color)
    {
        color = Colors.Black;
        var hex = text.Trim().TrimStart('#');
        if (hex.Length != 6 || !uint.TryParse(hex,
                System.Globalization.NumberStyles.HexNumber, null, out var value))
            return false;
        color = Color.FromArgb(255, (byte)(value >> 16),
            (byte)(value >> 8), (byte)value);
        return true;
    }

    private async void OnAppWindowClosing(
        Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || !_textureUnsaved) return;
        args.Cancel = true;
        if (await ConfirmAsync("未保存のテクスチャ",
                "テクスチャの変更が保存されていません。終了しますか？"))
        {
            _closeConfirmed = true;
            Close();
        }
    }
}

internal static class UiExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
