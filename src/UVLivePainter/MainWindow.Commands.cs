using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UVLivePainter.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace UVLivePainter;

public sealed partial class MainWindow
{
    // ---------- model / texture replacement ----------

    internal void LoadModel(PaintModel model)
    {
        Model = model;
        _picker = new ModelPicker(model);
        _hoverHit = null;
        _camera.Frame(model);
        if (_renderer.IsAvailable) _renderer.SetModel(model);
        if (model.Warnings.Count > 0)
            ShowWarning("読み込み時の警告", string.Join("\n", model.Warnings));
        else
            _infoBar.IsOpen = false;
        UpdateModelInfo();
        ModelReplaced?.Invoke();
        RenderViewport();
        UpdateStatus();
    }

    private void ReplaceTexture(TextureBitmap texture, string? path)
    {
        Texture = texture;
        _texturePath = path;
        _history.Clear();
        _textureUnsaved = false;
        var sizeIndex = Array.IndexOf(new[] { 512, 1024, 2048, 4096 }, texture.Width);
        if (sizeIndex >= 0 && texture.Width == texture.Height)
            _textureSizeBox.SelectedIndex = sizeIndex;
        UpdateUndoMenu();
        NotifyTextureReplaced();
    }

    // ---------- file commands ----------

    private async Task OpenFbxAsync()
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        picker.FileTypeFilter.Add(".fbx");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        await LoadFbxFileAsync(file);
    }

    private async Task LoadFbxFileAsync(StorageFile file)
    {
        try
        {
            var bytes = await FileIO.ReadBufferAsync(file);
            var data = new byte[bytes.Length];
            using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(bytes))
                reader.ReadBytes(data);
            var model = Fbx.Load(data, Path.GetFileNameWithoutExtension(file.Name));
            if (model.Meshes.Count == 0)
            {
                ShowWarning("FBXを読み込めませんでした",
                    string.Join("\n", model.Warnings.DefaultIfEmpty("メッシュがありません。")));
                return;
            }
            LoadModel(model);
            UpdateStatus($"FBX読み込み: {file.Name}");
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("LoadFbx", ex);
            ShowWarning("FBXを読み込めませんでした", ex.Message);
        }
    }

    private async Task OpenTextureAsync()
    {
        if (_textureUnsaved && !await ConfirmAsync("未保存のテクスチャ",
                "現在のテクスチャの変更が保存されていません。別の画像を開きますか？"))
            return;
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp" })
            picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        await LoadTextureFileAsync(file);
    }

    private async Task LoadTextureFileAsync(StorageFile file)
    {
        try
        {
            var texture = await ImageFileIo.OpenTextureAsync(file);
            ReplaceTexture(texture, file.Path);
            UpdateStatus($"テクスチャ読み込み: {file.Name} ({texture.Width}×{texture.Height})");
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("LoadTexture", ex);
            ShowWarning("テクスチャを読み込めませんでした", ex.Message);
        }
    }

    private async Task SaveTextureAsync(bool saveAs)
    {
        try
        {
            if (!saveAs && _texturePath != null &&
                _texturePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                await File.WriteAllBytesAsync(_texturePath, PngCodec.Encode(Texture));
                _textureUnsaved = false;
                UpdateStatus($"保存しました: {_texturePath}");
                return;
            }
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = $"{Model.Name}_texture",
            };
            picker.FileTypeChoices.Add("PNG画像", new List<string> { ".png" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            await ImageFileIo.SavePngAsync(Texture, file);
            _texturePath = file.Path;
            _textureUnsaved = false;
            UpdateStatus($"保存しました: {file.Name}");
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("SaveTexture", ex);
            ShowWarning("保存に失敗しました", ex.Message);
        }
    }

    private async Task NewTextureAsync(int? preselectedSize)
    {
        var sizeBox = new ComboBox { Header = "サイズ" };
        foreach (var option in new[] { 512, 1024, 2048, 4096 })
            sizeBox.Items.Add($"{option} × {option}");
        var sizes = new[] { 512, 1024, 2048, 4096 };
        sizeBox.SelectedIndex = preselectedSize is { } s
            ? Math.Max(0, Array.IndexOf(sizes, s))
            : Math.Max(0, _textureSizeBox.SelectedIndex);

        var fillOptions = new RadioButtons { Header = "初期状態" };
        fillOptions.Items.Add("白で塗りつぶす");
        fillOptions.Items.Add("透明（チェッカーボード表示）");
        fillOptions.Items.Add("現在の絵をリサイズして保持");
        fillOptions.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(sizeBox);
        panel.Children.Add(fillOptions);
        if (_textureUnsaved)
            panel.Children.Add(new TextBlock
            {
                Text = "※ 現在のテクスチャには未保存の変更があります。",
                TextWrapping = TextWrapping.Wrap,
            });

        var dialog = new ContentDialog
        {
            Title = "新規テクスチャ",
            Content = panel,
            PrimaryButtonText = "作成",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootXamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var size = sizes[Math.Max(0, sizeBox.SelectedIndex)];
        var texture = fillOptions.SelectedIndex switch
        {
            1 => new TextureBitmap(size, size, Rgba.Transparent),
            2 => Texture.Resized(size, size),
            _ => new TextureBitmap(size, size, Rgba.White),
        };
        ReplaceTexture(texture, null);
        _textureUnsaved = fillOptions.SelectedIndex == 2;
        UpdateStatus($"新規テクスチャ {size}×{size}");
    }

    // ---------- UV window ----------

    internal void ToggleUvWindow()
    {
        if (_uvWindow != null)
        {
            _uvWindow.Close(); // Closed handler clears the reference
            return;
        }
        _uvWindow = new UvWindow(this);
        _uvWindow.Closed += (_, _) =>
        {
            _uvWindow = null;
            if (_uvWindowMenuItem != null) _uvWindowMenuItem.IsChecked = false;
        };
        if (_uvWindowMenuItem != null) _uvWindowMenuItem.IsChecked = true;
        _uvWindow.Activate();
        StartupLog.Write("UV window opened");
    }

    // ---------- drag & drop ----------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "FBXモデル / テクスチャ画像を開く";
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items.OfType<StorageFile>())
            {
                var extension = Path.GetExtension(item.Name).ToLowerInvariant();
                if (extension == ".fbx")
                    await LoadFbxFileAsync(item);
                else if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp")
                    await LoadTextureFileAsync(item);
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ---------- dialogs ----------

    internal async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "はい",
            CloseButtonText = "いいえ",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootXamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowHelpAsync()
    {
        const string help = """
            【ペイント】
            左ドラッグ: ブラシ / 消しゴムで描画
            左クリック: 塗りつぶし（クリックしたUVアイランド）/ スポイト
            Alt+左クリック: スポイト

            【カメラ】
            右ドラッグ / Alt+左ドラッグ: 回転
            中ドラッグ / Shift+右ドラッグ: パン
            ホイール: ズーム / Ctrl+ホイール: ブラシサイズ
            F: 全体を表示

            【ショートカット】
            B ブラシ / E 消しゴム / G 塗りつぶし / I スポイト
            [ ] ブラシサイズ / W ワイヤーフレーム
            Ctrl+O FBXを開く / Ctrl+S テクスチャ保存 / Ctrl+U UVウィンドウ
            Ctrl+Z 元に戻す / Ctrl+Y やり直す

            【UVウィンドウ】
            左ドラッグ: ペイント（3Dとリアルタイム同期）
            右ドラッグ / 中ドラッグ: パン / ホイール: ズーム

            消しゴムは透明化します（透明部はチェッカーボード表示）。
            FBX / テクスチャ画像はウィンドウへドラッグ&ドロップでも開けます。
            """;
        var dialog = new ContentDialog
        {
            Title = "操作説明",
            Content = new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "閉じる",
            XamlRoot = RootXamlRoot,
        };
        await dialog.ShowAsync();
    }

    // ---------- keyboard ----------

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsTextInputFocused()) return;
        var ctrl = IsKeyDown(VirtualKey.Control);
        var shift = IsKeyDown(VirtualKey.Shift);
        if (HandleShortcut(e.Key, ctrl, shift)) e.Handled = true;
    }

    private bool IsTextInputFocused()
    {
        if (_root.XamlRoot == null) return false;
        var focused = FocusManager.GetFocusedElement(_root.XamlRoot)
            as DependencyObject;
        while (focused != null)
        {
            if (focused is TextBox or NumberBox or ColorPicker or ComboBox)
                return true;
            focused = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    /// <summary>Shared with the UV window. Returns true when handled.</summary>
    internal bool HandleShortcut(VirtualKey key, bool ctrl, bool shift)
    {
        if (ctrl)
        {
            switch (key)
            {
                case VirtualKey.Z: if (shift) Redo(); else Undo(); return true;
                case VirtualKey.Y: Redo(); return true;
                case VirtualKey.O: _ = OpenFbxAsync(); return true;
                case VirtualKey.S: _ = SaveTextureAsync(shift); return true;
                case VirtualKey.U: ToggleUvWindow(); return true;
                default: return false;
            }
        }
        switch (key)
        {
            case VirtualKey.B: SetTool(PaintTool.Brush); return true;
            case VirtualKey.E: SetTool(PaintTool.Eraser); return true;
            case VirtualKey.G: SetTool(PaintTool.Fill); return true;
            case VirtualKey.I: SetTool(PaintTool.Eyedropper); return true;
            case VirtualKey.W: SetWireframe(!_wireframe); return true;
            case VirtualKey.F: FrameModel(); return true;
            case (VirtualKey)219: // [
                SetBrushSize(BrushSizePx / 1.25f);
                return true;
            case (VirtualKey)221: // ]
                SetBrushSize(BrushSizePx * 1.25f);
                return true;
            default: return false;
        }
    }
}
