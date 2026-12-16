using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SqueezeBar.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace SqueezeBar;

/// <summary>
/// Before / After Comparison Inspector window matching macOS BeforeAfterInspectorView:
/// - Unified dark-acrylic titlebar (zero white strip).
/// - Images & PDF: Split Slider (50% magnetic snap) & Side-by-Side modes, synchronized 1x-5x zoom & pan,
///   non-upscaling 2400px long-edge decode cap, cached PDF documents across page turns.
/// - Video: Dual synchronized MediaPlayers (Original muted, Squeezed audio) with proper detach & disposal.
/// - Audio: Instant A/B switcher (Original vs Squeezed) with synced playback, working scrubber & +/-15s skip.
/// </summary>
sealed class InspectorWindow : Window
{
    enum ViewMode { Split, SideBySide }

    static readonly Color Green = Color.FromArgb(255, 82, 209, 107);
    static readonly Color Yellow = Color.FromArgb(255, 250, 199, 31);

    readonly CompressionResult _result;
    readonly GlassBackdrop _glass = new();
    readonly CancellationTokenSource _closeCts = new();
    bool _closed;

    ViewMode _mode;
    double _splitRatio = 0.5;
    double _zoom = 1.0;
    double _panX, _panY;
    bool _panning, _draggingSplit;
    Point _panStart;
    double _panOriginX, _panOriginY;

    // Cached PDF docs & pagination
    PdfDocument? _origPdfDoc;
    PdfDocument? _compPdfDoc;
    IRandomAccessStream? _origPdfStream;
    IRandomAccessStream? _compPdfStream;
    uint _pdfPage;
    uint _pdfPageCount;
    int _pdfPageRequestId;
    TextBlock? _pdfPageLabel;

    // Visual containers
    readonly Grid _root = new() { Background = new SolidColorBrush(Color.FromArgb(20, 0, 0, 0)) };
    readonly Grid _stage = new() { Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)) };
    readonly Border _transportHost = new() { Visibility = Visibility.Collapsed };
    Ui.PillBar<ViewMode>? _modeBar;
    Ui.PillBar<bool>? _audioSourceBar;
    TextBlock? _zoomLabel;

    // Image / PDF visual elements
    BitmapImage? _origBitmap;
    BitmapImage? _compBitmap;
    Grid? _splitContainer;
    Border? _origClipHost;
    RectangleGeometry? _splitClipGeometry;
    Border? _dividerVisual;
    readonly List<CompositeTransform> _zoomTransforms = [];

    // Video & Audio engines (explicitly detached before mode switches & dispose)
    MediaPlayer? _origPlayer;
    MediaPlayer? _compPlayer;
    MediaSource? _origSource;
    MediaSource? _compSource;
    MediaPlayerElement? _origMediaElem;
    MediaPlayerElement? _compMediaElem;
    DispatcherTimer? _mediaTimer;
    bool _isPlaying;
    bool _isLooping = true;
    bool _isMuted;
    bool _audioListeningCompressed = true;
    bool _syncingScrubber;
    Slider? _scrubber;
    TextBlock? _timeLabel;
    FontIcon? _playGlyph;
    TextBlock? _audioStageTitle;

    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public InspectorWindow(CompressionResult result)
    {
        _result = result;
        _mode = result.MediaType == MediaType.Video ? ViewMode.SideBySide : ViewMode.Split;

        Title = $"Compare — {result.FileName}";
        SystemBackdrop = _glass;
        var prefs = AppState.Shared.Prefs;
        _glass.Configure(Math.Min(prefs.AppTransparency, 0.35), prefs.AppGlassFrost);
        ExtendsContentIntoTitleBar = true;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));

        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = true;
        presenter.IsMaximizable = true;
        presenter.IsMinimizable = true;
        AppWindow.SetPresenter(presenter);

        var tb = AppWindow.TitleBar;
        tb.ExtendsContentIntoTitleBar = true;
        tb.PreferredHeightOption = TitleBarHeightOption.Tall;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = Color.FromArgb(220, 255, 255, 255);
        tb.ButtonInactiveForegroundColor = Color.FromArgb(130, 255, 255, 255);
        tb.ButtonHoverForegroundColor = Colors.White;
        tb.ButtonHoverBackgroundColor = Color.FromArgb(28, 255, 255, 255);
        tb.ButtonPressedForegroundColor = Colors.White;
        tb.ButtonPressedBackgroundColor = Color.FromArgb(46, 255, 255, 255);

        AppWindow.Resize(new SizeInt32(940, 660));

        BuildShell();
        Content = _root;
        Closed += (_, _) => OnWindowClosed();

        // PreviewKeyDown intercepts Tab & Space before WinUI button/focus navigation swallows them.
        _root.PreviewKeyDown += OnPreviewKeyDown;
        _ = LoadMediaAsync();
    }

    void OnWindowClosed()
    {
        _closed = true;
        try { _closeCts.Cancel(); } catch { }
        _closeCts.Dispose();
        CleanupMedia();
        _origPdfDoc = _compPdfDoc = null;
        _origPdfStream?.Dispose();
        _compPdfStream?.Dispose();
        _origPdfStream = _compPdfStream = null;
        _origBitmap = _compBitmap = null;
        _stage.Children.Clear();
        SystemBackdrop = null;
    }

    // MARK: - Shell Layout

    void BuildShell()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Stage
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Transport bar
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Bottom bar

        var header = BuildHeaderBar();
        _root.Children.Add(header);

        var topDiv = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)) };
        Grid.SetRow(topDiv, 1);
        _root.Children.Add(topDiv);

        Grid.SetRow(_stage, 2);
        _root.Children.Add(_stage);

        Grid.SetRow(_transportHost, 3);
        _root.Children.Add(_transportHost);

        var botDiv = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)) };
        Grid.SetRow(botDiv, 4);
        _root.Children.Add(botDiv);

        var bottom = BuildBottomBar();
        Grid.SetRow(bottom, 5);
        _root.Children.Add(bottom);
    }

    FrameworkElement BuildHeaderBar()
    {
        var fileTitle = Ui.Text(_result.FileName, 13, semibold: true);
        fileTitle.TextTrimming = TextTrimming.CharacterEllipsis;

        bool smaller = _result.CompressedSize < _result.OriginalSize;
        var tone = smaller ? Green : Yellow;

        var origSize = Ui.Text(Ui.Bytes(_result.OriginalSize), 11, secondary: true);
        origSize.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
        var compSize = Ui.Text(Ui.Bytes(_result.CompressedSize), 11, semibold: true);
        var savedText = Ui.Text(smaller ? $"Saved {_result.PercentSaved:0}%" : "No gain", 10, semibold: true);
        savedText.Foreground = new SolidColorBrush(tone);
        var savedPill = new Border
        {
            Child = savedText,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Background = new SolidColorBrush(Color.FromArgb(34, tone.R, tone.G, tone.B)),
        };

        var metaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { origSize, Ui.Text("→", 11, secondary: true), compSize, savedPill },
        };

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { fileTitle, metaRow } };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };

        if (_result.MediaType == MediaType.Audio)
        {
            _audioSourceBar = new Ui.PillBar<bool>(
                [(false, "Original (Before)"), (true, "Squeezed (After)")],
                v => _audioListeningCompressed == v,
                SetAudioSource);
            _audioSourceBar.View.Width = 240;
            right.Children.Add(_audioSourceBar.View);
        }
        else
        {
            _modeBar = new Ui.PillBar<ViewMode>(
                [(ViewMode.Split, "Split Slider"), (ViewMode.SideBySide, "Side by Side")],
                v => _mode == v,
                m => { _mode = m; RebuildVisualStage(); });
            _modeBar.View.Width = 210;
            right.Children.Add(_modeBar.View);

            if (_result.MediaType is MediaType.Image or MediaType.Pdf)
            {
                var zoomOut = Ui.IconButton("\uE738", "Zoom out");
                zoomOut.Click += (_, _) => SetZoom(_zoom - 0.5);
                _zoomLabel = Ui.Text("100%", 11, semibold: true);
                _zoomLabel.Width = 42;
                _zoomLabel.TextAlignment = TextAlignment.Center;
                var zoomIn = Ui.IconButton("\uE710", "Zoom in");
                zoomIn.Click += (_, _) => SetZoom(_zoom + 0.5);
                var reset = new Button
                {
                    Style = (Style)Application.Current.Resources["Plain"],
                    Content = Ui.Text("Reset", 11, secondary: true),
                    Padding = new Thickness(7, 3, 7, 3),
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                };
                reset.Click += (_, _) => ResetView();
                Ui.AttachBounce(reset);

                right.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
                    Children = { zoomOut, _zoomLabel, zoomIn, reset },
                });
            }
        }

        // Left side doubles as the custom dark titlebar drag strip; right padding clears the native Min/Max/Close buttons.
        var dragRegion = new Grid { Background = new SolidColorBrush(Colors.Transparent), Children = { left } };
        SetTitleBar(dragRegion);

        var grid = new Grid { Padding = new Thickness(16, 10, 152, 10), ColumnSpacing = 12, MinHeight = 52 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(dragRegion);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    FrameworkElement BuildBottomBar()
    {
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };

        if (!string.IsNullOrEmpty(_result.OriginalDimensions) || !string.IsNullOrEmpty(_result.OutputDimensions))
        {
            string dimText = !string.IsNullOrEmpty(_result.OriginalDimensions) && !string.IsNullOrEmpty(_result.OutputDimensions)
                ? $"{_result.OriginalDimensions}  →  {_result.OutputDimensions}"
                : _result.OutputDimensions ?? _result.OriginalDimensions!;
            left.Children.Add(Ui.Text(dimText, 11, secondary: true));
        }
        else
        {
            left.Children.Add(Ui.Text(_result.MediaType == MediaType.Audio
                ? "Space: Play/Pause · Tab: Switch A/B · ←/→: Seek ±5s"
                : _result.MediaType == MediaType.Video
                    ? "Space: Play/Pause · Tab: Switch view · ←/→: Seek ±5s"
                    : "Scroll to zoom · Drag to pan · Drag center handle to compare · Tab: Switch view", 10.5, secondary: true));
        }

        if (_result.MediaType == MediaType.Pdf)
        {
            var prev = Ui.IconButton("\uE76B", "Previous page");
            prev.Click += (_, _) => _ = ChangePdfPageAsync(-1);
            _pdfPageLabel = Ui.Text("", 11, secondary: true);
            var next = Ui.IconButton("\uE76C", "Next page");
            next.Click += (_, _) => _ = ChangePdfPageAsync(1);
            left.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(10, 0, 0, 0), Children = { prev, _pdfPageLabel, next } });
        }

        var revealBtn = MakeActionPill("\uE8DA", "Show in Explorer", () =>
        {
            try
            {
                if (File.Exists(_result.OutputPath))
                    Process.Start(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{_result.OutputPath}\"");
            }
            catch { }
        });
        var copyBtn = MakeActionPill("\uE8C8", "Copy File", async () =>
        {
            try
            {
                if (!File.Exists(_result.OutputPath)) return;
                var file = await StorageFile.GetFileFromPathAsync(_result.OutputPath);
                var pkg = new DataPackage();
                pkg.SetStorageItems([file]);
                Clipboard.SetContent(pkg);
                Clipboard.Flush();
            }
            catch { }
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { revealBtn, copyBtn } };

        var grid = new Grid { Padding = new Thickness(16, 10, 16, 10), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        return grid;
    }

    static Button MakeActionPill(string glyph, string label, Action onClick)
    {
        var btn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Ui.Icon(glyph, 11), Ui.Text(label, 11, semibold: true) } },
        };
        btn.Click += (_, _) => onClick();
        return Ui.AttachBounce(btn);
    }

    // MARK: - Media Loading

    async Task LoadMediaAsync()
    {
        try
        {
            ShowLoading();
            var ct = _closeCts.Token;
            var (origExists, compExists) = await Task.Run(() => (File.Exists(_result.OriginalPath), File.Exists(_result.OutputPath)), ct);
            if (_closed) return;
            if (!origExists || !compExists)
            {
                ShowMissingFile(!origExists, !compExists);
                return;
            }

            switch (_result.MediaType)
            {
                case MediaType.Image:
                    _origBitmap = await LoadBitmapAsync(_result.OriginalPath, 2400, ct);
                    _compBitmap = await LoadBitmapAsync(_result.OutputPath, 2400, ct);
                    if (!_closed) RebuildVisualStage();
                    break;

                case MediaType.Pdf:
                    await LoadPdfDocumentsAsync(ct);
                    if (!_closed) await LoadPdfPageAsync(0);
                    break;

                case MediaType.Video:
                    await SetupSyncedPlayersAsync(isAudioOnly: false, ct);
                    if (!_closed) RebuildVisualStage();
                    break;

                case MediaType.Audio:
                    await SetupSyncedPlayersAsync(isAudioOnly: true, ct);
                    if (!_closed) BuildAudioStage();
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) ShowErrorState("Couldn't open preview", ex.Message);
        }
    }

    void ShowLoading()
    {
        _stage.Children.Clear();
        _stage.Children.Add(new StackPanel
        {
            Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { new ProgressRing { IsActive = true, Width = 32, Height = 32 }, Ui.Text("Loading comparison…", 12, secondary: true) },
        });
    }

    void ShowMissingFile(bool origMissing, bool outMissing)
    {
        string headline = origMissing && outMissing
            ? "Both files were moved or deleted."
            : origMissing ? "The original file was moved or deleted." : "The compressed file was moved or deleted.";
        ShowErrorState(headline, "Nothing to compare. Compress the file again to inspect it.");
    }

    void ShowErrorState(string headline, string detail)
    {
        _stage.Children.Clear();
        var note = Ui.Text(detail, 11, secondary: true);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextAlignment = TextAlignment.Center;
        _stage.Children.Add(new StackPanel
        {
            Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(24),
            Children = { Ui.Icon("\uE8B7", 32, Ui.Secondary), Ui.Text(headline, 13.5, semibold: true), note },
        });
    }

    /// <summary>Loads an image capped at 2400px on the long edge WITHOUT upscaling small or portrait images.</summary>
    static async Task<BitmapImage?> LoadBitmapAsync(string path, int maxLongEdge, CancellationToken ct)
    {
        try
        {
            var (natW, natH) = await Task.Run(async () =>
            {
                using var fs = File.OpenRead(path).AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(fs).AsTask(ct);
                return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
            }, ct);
            ct.ThrowIfCancellationRequested();

            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct);
            using var stream = await file.OpenReadAsync().AsTask(ct);
            var bmp = new BitmapImage();
            if (Math.Max(natW, natH) > maxLongEdge)
            {
                if (natW >= natH) bmp.DecodePixelWidth = maxLongEdge;
                else bmp.DecodePixelHeight = maxLongEdge;
            }
            await bmp.SetSourceAsync(stream).AsTask(ct);
            return bmp;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    async Task LoadPdfDocumentsAsync(CancellationToken ct)
    {
        _origPdfStream = File.OpenRead(_result.OriginalPath).AsRandomAccessStream();
        _compPdfStream = File.OpenRead(_result.OutputPath).AsRandomAccessStream();
        _origPdfDoc = await PdfDocument.LoadFromStreamAsync(_origPdfStream).AsTask(ct);
        _compPdfDoc = await PdfDocument.LoadFromStreamAsync(_compPdfStream).AsTask(ct);
        _pdfPageCount = Math.Min(_origPdfDoc.PageCount, _compPdfDoc.PageCount);
    }

    async Task LoadPdfPageAsync(uint pageIndex)
    {
        if (_origPdfDoc is null || _compPdfDoc is null || _pdfPageCount == 0) return;
        int requestId = Interlocked.Increment(ref _pdfPageRequestId);
        _pdfPage = Math.Min(pageIndex, _pdfPageCount - 1);
        if (_pdfPageLabel is not null) _pdfPageLabel.Text = $"Page {_pdfPage + 1} / {_pdfPageCount}";

        try
        {
            var origBmp = await RenderPdfPageAsync(_origPdfDoc, _pdfPage, _closeCts.Token);
            var compBmp = await RenderPdfPageAsync(_compPdfDoc, _pdfPage, _closeCts.Token);
            if (_closed || requestId != _pdfPageRequestId) return;
            _origBitmap = origBmp;
            _compBitmap = compBmp;
            RebuildVisualStage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed && requestId == _pdfPageRequestId)
                ShowErrorState("Couldn't render PDF page", ex.Message);
        }
    }

    async Task ChangePdfPageAsync(int delta)
    {
        if (_pdfPageCount <= 1) return;
        int target = Math.Clamp((int)_pdfPage + delta, 0, (int)_pdfPageCount - 1);
        if ((uint)target == _pdfPage) return;
        await LoadPdfPageAsync((uint)target);
    }

    static async Task<BitmapImage?> RenderPdfPageAsync(PdfDocument doc, uint index, CancellationToken ct)
    {
        using var page = doc.GetPage(index);
        using var ms = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(ms, new PdfPageRenderOptions { DestinationWidth = 1600 }).AsTask(ct);
        ms.Seek(0);
        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(ms).AsTask(ct);
        return bmp;
    }

    // MARK: - Image / PDF / Video Visual Stage (Split Slider & Side by Side)

    void DetachVideoElements()
    {
        _origMediaElem?.SetMediaPlayer(null);
        _compMediaElem?.SetMediaPlayer(null);
        _origMediaElem = null;
        _compMediaElem = null;
    }

    void RebuildVisualStage()
    {
        DetachVideoElements();
        _stage.Children.Clear();
        _zoomTransforms.Clear();
        _splitContainer = null;
        _origClipHost = null;
        _splitClipGeometry = null;
        _dividerVisual = null;

        if (_result.MediaType == MediaType.Video)
        {
            BuildVideoStage();
            return;
        }

        if (_mode == ViewMode.SideBySide)
        {
            var grid = new Grid { ColumnSpacing = 2 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition());

            var leftPane = CreateZoomableImagePane(_origBitmap, "Original");
            var rightPane = CreateZoomableImagePane(_compBitmap, "Squeezed");
            grid.Children.Add(leftPane);
            Grid.SetColumn(rightPane, 1);
            grid.Children.Add(rightPane);

            var centerLine = new Rectangle
            {
                Width = 1, Fill = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
                HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false,
            };
            Grid.SetColumnSpan(centerLine, 2);
            grid.Children.Add(centerLine);

            _stage.Children.Add(grid);
        }
        else
        {
            var container = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
            _splitContainer = container;

            var compView = CreateZoomableImage(_compBitmap);
            container.Children.Add(compView);

            var origView = CreateZoomableImage(_origBitmap);
            _splitClipGeometry = new RectangleGeometry();
            var origHost = new Border { Child = origView, IsHitTestVisible = false, Clip = _splitClipGeometry };
            _origClipHost = origHost;
            container.Children.Add(origHost);

            container.Children.Add(CornerBadge("Original", HorizontalAlignment.Left));
            container.Children.Add(CornerBadge("Squeezed", HorizontalAlignment.Right));

            var dividerHost = CreateSplitDivider();
            _dividerVisual = dividerHost;
            container.Children.Add(dividerHost);

            AttachZoomPanHandlers(container);
            container.SizeChanged += (_, _) => UpdateSplitClip();
            container.Loaded += (_, _) => UpdateSplitClip();

            _stage.Children.Add(container);
        }

        ApplyZoomPan();
    }

    Border CreateSplitDivider()
    {
        var line = new Rectangle
        {
            Width = 2, Fill = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false,
        };
        var handle = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(16),
            Background = Ui.AccentBrush,
            BorderBrush = new SolidColorBrush(Colors.White),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = Ui.Icon("\uE76F", 12, Ui.OnAccent),
        };
        var dividerHost = new Border
        {
            Child = new Grid { Width = 36, Background = new SolidColorBrush(Colors.Transparent), Children = { line, handle } },
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        dividerHost.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(dividerHost).Properties.IsLeftButtonPressed) return;
            _draggingSplit = dividerHost.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        dividerHost.PointerMoved += (_, e) =>
        {
            if (!_draggingSplit || _splitContainer is null || _splitContainer.ActualWidth <= 0) return;
            var pos = e.GetCurrentPoint(_splitContainer).Position;
            double ratio = Math.Clamp(pos.X / _splitContainer.ActualWidth, 0.02, 0.98);
            if (Math.Abs(ratio - 0.5) < 0.035) ratio = 0.5;
            _splitRatio = ratio;
            UpdateSplitClip();
            e.Handled = true;
        };
        dividerHost.PointerReleased += (_, e) => { _draggingSplit = false; dividerHost.ReleasePointerCapture(e.Pointer); e.Handled = true; };
        dividerHost.PointerCaptureLost += (_, _) => _draggingSplit = false;
        dividerHost.DoubleTapped += (_, e) => { _splitRatio = 0.5; UpdateSplitClip(); e.Handled = true; };
        return dividerHost;
    }

    Border CreateZoomableImagePane(BitmapImage? bmp, string label)
    {
        var grid = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        grid.Children.Add(CreateZoomableImage(bmp));
        grid.Children.Add(CornerBadge(label, HorizontalAlignment.Left));
        AttachZoomPanHandlers(grid);
        var clip = new RectangleGeometry();
        var border = new Border { Child = grid, Clip = clip };
        border.SizeChanged += (_, _) => clip.Rect = new Rect(0, 0, border.ActualWidth, border.ActualHeight);
        return border;
    }

    Image CreateZoomableImage(BitmapImage? bmp)
    {
        var transform = new CompositeTransform();
        _zoomTransforms.Add(transform);
        return new Image
        {
            Source = bmp,
            Stretch = Stretch.Uniform,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = transform,
            IsHitTestVisible = false,
        };
    }

    void AttachZoomPanHandlers(UIElement target)
    {
        target.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(target).Properties.MouseWheelDelta;
            SetZoom(_zoom + (delta > 0 ? 0.25 : -0.25));
            e.Handled = true;
        };
        target.DoubleTapped += (_, _) =>
        {
            if (_zoom > 1.05) ResetView();
            else SetZoom(2.5);
        };
        target.PointerPressed += (_, e) =>
        {
            if (_draggingSplit || _zoom <= 1.01 || !e.GetCurrentPoint(target).Properties.IsLeftButtonPressed) return;
            _panStart = e.GetCurrentPoint(target).Position;
            _panOriginX = _panX;
            _panOriginY = _panY;
            _panning = target.CapturePointer(e.Pointer);
        };
        target.PointerMoved += (_, e) =>
        {
            if (!_panning) return;
            var cur = e.GetCurrentPoint(target).Position;
            _panX = _panOriginX + (cur.X - _panStart.X);
            _panY = _panOriginY + (cur.Y - _panStart.Y);
            ApplyZoomPan();
        };
        target.PointerReleased += (_, e) => { _panning = false; target.ReleasePointerCapture(e.Pointer); };
        target.PointerCaptureLost += (_, _) => _panning = false;
    }

    void SetZoom(double next)
    {
        _zoom = Math.Clamp(next, 1.0, 5.0);
        if (_zoom <= 1.01) { _panX = 0; _panY = 0; }
        if (_zoomLabel is not null) _zoomLabel.Text = $"{_zoom * 100:0}%";
        ApplyZoomPan();
    }

    void ResetView()
    {
        _zoom = 1.0;
        _panX = _panY = 0;
        _splitRatio = 0.5;
        if (_zoomLabel is not null) _zoomLabel.Text = "100%";
        ApplyZoomPan();
        UpdateSplitClip();
    }

    void ApplyZoomPan()
    {
        foreach (var t in _zoomTransforms)
        {
            t.ScaleX = _zoom;
            t.ScaleY = _zoom;
            t.TranslateX = _panX;
            t.TranslateY = _panY;
        }
    }

    void UpdateSplitClip()
    {
        if (_splitContainer is null || _splitClipGeometry is null || _dividerVisual is null) return;
        double w = _splitContainer.ActualWidth;
        double h = _splitContainer.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double splitX = w * _splitRatio;
        _splitClipGeometry.Rect = new Rect(0, 0, splitX, h);
        _dividerVisual.Margin = new Thickness(splitX - 18, 0, 0, 0);
    }

    static Border CornerBadge(string text, HorizontalAlignment align) => new()
    {
        HorizontalAlignment = align,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(12),
        Padding = new Thickness(9, 3.5, 9, 3.5),
        CornerRadius = new CornerRadius(10),
        Background = new SolidColorBrush(Color.FromArgb(180, 18, 18, 22)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        IsHitTestVisible = false,
        Child = Ui.Text(text, 10.5, semibold: true),
    };

    // MARK: - Synchronized Video & Audio Players

    async Task SetupSyncedPlayersAsync(bool isAudioOnly, CancellationToken ct)
    {
        CleanupMedia();
        var origFile = await StorageFile.GetFileFromPathAsync(_result.OriginalPath).AsTask(ct);
        var compFile = await StorageFile.GetFileFromPathAsync(_result.OutputPath).AsTask(ct);
        ct.ThrowIfCancellationRequested();

        _origSource = MediaSource.CreateFromStorageFile(origFile);
        _compSource = MediaSource.CreateFromStorageFile(compFile);
        _origPlayer = new MediaPlayer { Source = _origSource, IsLoopingEnabled = _isLooping };
        _compPlayer = new MediaPlayer { Source = _compSource, IsLoopingEnabled = _isLooping };
        _compPlayer.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLooping)
            {
                _isPlaying = false;
                if (_playGlyph is not null) _playGlyph.Glyph = "\uE768";
            }
        });

        if (isAudioOnly)
        {
            SetAudioSource(true);
        }
        else
        {
            _origPlayer.IsMuted = true;
            _compPlayer.IsMuted = _isMuted;
        }

        BuildTransportBar(isAudioOnly);

        _mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _mediaTimer.Tick += (_, _) => SyncMediaTick();
        _mediaTimer.Start();
    }

    void BuildVideoStage()
    {
        _origMediaElem = new MediaPlayerElement { Stretch = Stretch.Uniform, AreTransportControlsEnabled = false };
        _compMediaElem = new MediaPlayerElement { Stretch = Stretch.Uniform, AreTransportControlsEnabled = false };
        _origMediaElem.SetMediaPlayer(_origPlayer);
        _compMediaElem.SetMediaPlayer(_compPlayer);

        if (_mode == ViewMode.SideBySide)
        {
            var grid = new Grid { ColumnSpacing = 2 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition());

            var left = new Grid { Children = { _origMediaElem, CornerBadge("Original", HorizontalAlignment.Left) } };
            var right = new Grid { Children = { _compMediaElem, CornerBadge("Squeezed", HorizontalAlignment.Left) } };
            grid.Children.Add(left);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
            _stage.Children.Add(grid);
        }
        else
        {
            var container = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
            _splitContainer = container;
            container.Children.Add(_compMediaElem);

            _splitClipGeometry = new RectangleGeometry();
            var origHost = new Border { Child = _origMediaElem, IsHitTestVisible = false, Clip = _splitClipGeometry };
            _origClipHost = origHost;
            container.Children.Add(origHost);

            container.Children.Add(CornerBadge("Original", HorizontalAlignment.Left));
            container.Children.Add(CornerBadge("Squeezed", HorizontalAlignment.Right));

            var dividerHost = CreateSplitDivider();
            _dividerVisual = dividerHost;
            container.Children.Add(dividerHost);

            container.SizeChanged += (_, _) => UpdateSplitClip();
            container.Loaded += (_, _) => UpdateSplitClip();
            _stage.Children.Add(container);
        }
    }

    void BuildAudioStage()
    {
        _stage.Children.Clear();
        var orb = new Border
        {
            Width = 104, Height = 104, CornerRadius = new CornerRadius(52),
            Background = new SolidColorBrush(Color.FromArgb(38, Ui.Accent.R, Ui.Accent.G, Ui.Accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, Ui.Accent.R, Ui.Accent.G, Ui.Accent.B)),
            BorderThickness = new Thickness(2),
            Child = Ui.Icon("\uE8D6", 38, Ui.AccentBrush),
        };
        _audioStageTitle = Ui.Text("Listening to Squeezed (After)", 15, semibold: true);
        _audioStageTitle.HorizontalAlignment = HorizontalAlignment.Center;
        var hint = Ui.Text("Switch Original / Squeezed above (or press Tab) for instant A/B comparison", 11, secondary: true);
        hint.HorizontalAlignment = HorizontalAlignment.Center;

        _stage.Children.Add(new StackPanel
        {
            Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { orb, _audioStageTitle, hint },
        });
    }

    void SetAudioSource(bool compressed)
    {
        _audioListeningCompressed = compressed;
        if (_origPlayer is not null && _compPlayer is not null)
        {
            _origPlayer.IsMuted = _isMuted || compressed;
            _compPlayer.IsMuted = _isMuted || !compressed;
        }
        if (_audioStageTitle is not null)
            _audioStageTitle.Text = compressed ? "Listening to Squeezed (After)" : "Listening to Original (Before)";
    }

    void BuildTransportBar(bool isAudio)
    {
        _playGlyph = Ui.Icon("\uE768", 13);
        var playBtn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            Background = Ui.AccentBrush, Foreground = Ui.OnAccent,
            Content = _playGlyph,
        };
        _playGlyph.Foreground = Ui.OnAccent;
        playBtn.Click += (_, _) => TogglePlayPause();
        Ui.AttachBounce(playBtn);

        _scrubber = new Slider { Minimum = 0, Maximum = 100, Value = 0, Foreground = Ui.AccentBrush, IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        // Seek whenever the user moves the slider (mouse, touch, or keyboard), skipping programmatic timer ticks via _syncingScrubber.
        _scrubber.ValueChanged += (_, e) =>
        {
            if (_syncingScrubber) return;
            SeekTo(e.NewValue);
        };

        _timeLabel = Ui.Text("0:00 / 0:00", 11, secondary: true);
        _timeLabel.Width = 86;
        _timeLabel.TextAlignment = TextAlignment.Right;

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (isAudio)
        {
            var back15 = Ui.IconButton("\uED3C", "Back 15s");
            back15.Click += (_, _) => SeekRelative(-15);
            var fwd15 = Ui.IconButton("\uED3D", "Forward 15s");
            fwd15.Click += (_, _) => SeekRelative(15);
            controls.Children.Add(back15);
            controls.Children.Add(playBtn);
            controls.Children.Add(fwd15);
        }
        else
        {
            controls.Children.Add(playBtn);
        }

        var loopBtn = Ui.IconButton("\uE8EE", "Loop playback");
        ((FontIcon)loopBtn.Content).Foreground = Ui.AccentBrush;
        loopBtn.Click += (_, _) =>
        {
            _isLooping = !_isLooping;
            if (_origPlayer is not null) _origPlayer.IsLoopingEnabled = _isLooping;
            if (_compPlayer is not null) _compPlayer.IsLoopingEnabled = _isLooping;
            ((FontIcon)loopBtn.Content).Foreground = _isLooping ? Ui.AccentBrush : Ui.Secondary;
        };

        var muteBtn = Ui.IconButton("\uE767", "Mute");
        muteBtn.Click += (_, _) =>
        {
            _isMuted = !_isMuted;
            ((FontIcon)muteBtn.Content).Glyph = _isMuted ? "\uE74F" : "\uE767";
            if (_result.MediaType == MediaType.Audio) SetAudioSource(_audioListeningCompressed);
            else if (_compPlayer is not null) _compPlayer.IsMuted = _isMuted;
        };

        var vol = new Slider { Minimum = 0, Maximum = 100, Value = 100, Width = 72, Foreground = Ui.AccentBrush, IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        vol.ValueChanged += (_, e) =>
        {
            double v = e.NewValue / 100.0;
            if (_origPlayer is not null) _origPlayer.Volume = v;
            if (_compPlayer is not null) _compPlayer.Volume = v;
        };

        var bar = new Grid { Padding = new Thickness(16, 8, 16, 8), ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(controls);
        Grid.SetColumn(_scrubber, 1); bar.Children.Add(_scrubber);
        Grid.SetColumn(_timeLabel, 2); bar.Children.Add(_timeLabel);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { loopBtn, muteBtn, vol } };
        Grid.SetColumn(right, 3); bar.Children.Add(right);

        _transportHost.Child = bar;
        _transportHost.Visibility = Visibility.Visible;
    }

    void TogglePlayPause()
    {
        if (_origPlayer is null || _compPlayer is null) return;
        _isPlaying = !_isPlaying;
        if (_isPlaying)
        {
            _origPlayer.PlaybackSession.Position = _compPlayer.PlaybackSession.Position;
            _origPlayer.Play();
            _compPlayer.Play();
        }
        else
        {
            _origPlayer.Pause();
            _compPlayer.Pause();
        }
        if (_playGlyph is not null) _playGlyph.Glyph = _isPlaying ? "\uE769" : "\uE768";
    }

    void SeekTo(double seconds)
    {
        if (_origPlayer is null || _compPlayer is null) return;
        var pos = TimeSpan.FromSeconds(Math.Max(0, seconds));
        _origPlayer.PlaybackSession.Position = pos;
        _compPlayer.PlaybackSession.Position = pos;
    }

    void SeekRelative(double deltaSeconds)
    {
        if (_compPlayer is null) return;
        double cur = _compPlayer.PlaybackSession.Position.TotalSeconds;
        double dur = _compPlayer.PlaybackSession.NaturalDuration.TotalSeconds;
        SeekTo(Math.Clamp(cur + deltaSeconds, 0, Math.Max(dur, 0)));
    }

    void SyncMediaTick()
    {
        if (_compPlayer is null || _origPlayer is null || _scrubber is null || _timeLabel is null) return;
        var dur = _compPlayer.PlaybackSession.NaturalDuration;
        var pos = _compPlayer.PlaybackSession.Position;
        if (dur.TotalSeconds > 0)
        {
            _syncingScrubber = true;
            try
            {
                _scrubber.Maximum = dur.TotalSeconds;
                _scrubber.Value = Math.Min(pos.TotalSeconds, dur.TotalSeconds);
            }
            finally { _syncingScrubber = false; }

            _timeLabel.Text = $"{FormatTime(pos)} / {FormatTime(dur)}";
            if (_isPlaying && Math.Abs((_origPlayer.PlaybackSession.Position - pos).TotalMilliseconds) > 120)
                _origPlayer.PlaybackSession.Position = pos;
        }
    }

    static string FormatTime(TimeSpan ts) => $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";

    void CleanupMedia()
    {
        _mediaTimer?.Stop();
        _mediaTimer = null;
        DetachVideoElements();

        if (_origPlayer is not null) { _origPlayer.Pause(); _origPlayer.Source = null; _origPlayer.Dispose(); _origPlayer = null; }
        if (_compPlayer is not null) { _compPlayer.Pause(); _compPlayer.Source = null; _compPlayer.Dispose(); _compPlayer = null; }
        _origSource?.Dispose();
        _compSource?.Dispose();
        _origSource = _compSource = null;
    }

    // MARK: - Keyboard Shortcuts (PreviewKeyDown intercepts Tab & Space cleanly)

    void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                Close();
                e.Handled = true;
                break;
            case VirtualKey.Space when _result.MediaType is MediaType.Video or MediaType.Audio:
                TogglePlayPause();
                e.Handled = true;
                break;
            case VirtualKey.Tab:
                if (_result.MediaType == MediaType.Audio)
                {
                    SetAudioSource(!_audioListeningCompressed);
                    _audioSourceBar?.Select(v => v == _audioListeningCompressed, animate: true);
                }
                else
                {
                    _mode = _mode == ViewMode.Split ? ViewMode.SideBySide : ViewMode.Split;
                    _modeBar?.Select(v => v == _mode, animate: true);
                    RebuildVisualStage();
                }
                e.Handled = true;
                break;
            case VirtualKey.C:
                ResetView();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                if (_result.MediaType is MediaType.Video or MediaType.Audio) SeekRelative(-5);
                else { _splitRatio = Math.Clamp(_splitRatio - 0.05, 0.02, 0.98); UpdateSplitClip(); }
                e.Handled = true;
                break;
            case VirtualKey.Right:
                if (_result.MediaType is MediaType.Video or MediaType.Audio) SeekRelative(5);
                else { _splitRatio = Math.Clamp(_splitRatio + 0.05, 0.02, 0.98); UpdateSplitClip(); }
                e.Handled = true;
                break;
        }
    }
}
