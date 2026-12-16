using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using SqueezeBar.Core;
using SqueezeBar.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI;

namespace SqueezeBar;

public sealed partial class MainWindow : Window
{
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
    [DllImport("user32")] static extern bool GetCursorPos(out CursorPoint point);

    bool _dragging;
    CursorPoint _dragCursor;
    PointInt32 _dragWindow;

    static Color Accent => Ui.Accent;
    static readonly Color Green = Color.FromArgb(255, 82, 209, 107);
    static readonly Color Red = Color.FromArgb(255, 242, 71, 71);

    readonly AppState _state = AppState.Shared;
    readonly Dictionary<Guid, JobRow> _jobs = [];
    readonly FormatDeck _deck;
    readonly QueueView _queue;
    readonly GlassBackdrop _glass = new();
    readonly FolderWatch _watch = new();

    bool _settingsOpen;
    bool _customPosition;
    bool _dropTargeted;
    bool _hasTabGlided;
    double _prevTabWidth;
    DateTime _hiddenAt;
    int _runningJobs;

    CancellationTokenSource? _hintCts;
    CancellationTokenSource? _statusBadgeCts;
    Storyboard _headerSweep = null!;
    bool _headerSweeping = true;
    Rectangle[] _headerBars = [];

    public IntPtr Handle { get; }

    sealed record JobRow(Border Card, ProgressBar Bar, TextBlock Status, Button Action, string FileName);

    public MainWindow()
    {
        InitializeComponent();
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Title = "SqueezeBar";
        FooterVersion.Text = $"SqueezeBar v{AppState.AppVersion}";
        SystemBackdrop = _glass;
        Ui.SetAccent(_state.Prefs);
        ExtendsContentIntoTitleBar = true;

        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(true, false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        // Closing (X or Alt+F4) hides to tray; Quit exits cleanly.
        AppWindow.Closing += (_, e) => { e.Cancel = true; HideFlyout(); };

        var engine = _state.Engine;
        engine.JobAdded += (id, path, type) => DispatcherQueue.TryEnqueue(() => AddJob(id, path, type));
        engine.JobProgress += (id, progress) => DispatcherQueue.TryEnqueue(() => UpdateJob(id, progress));
        engine.JobFinished += (id, result, error) => DispatcherQueue.TryEnqueue(() => FinishJob(id, result, error));

        _state.Updates.Changed += () => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshUpdateBanner();
            if (_settingsOpen) SettingsView.RefreshUpdateUi(_state);
        });

        TabBarContainer.SizeChanged += (_, _) => SyncTabGlider(animate: false);
        TabBarContainer.Loaded += (_, _) => SyncTabGlider(animate: false);
        ElementCompositionPreview.SetIsTranslationEnabled(TabGlider, true);

        _deck = new FormatDeck(CategoryBarContainer, CategoryGlider, CategoryBar, Drawer, _state);
        _queue = new QueueView(QueueHost, _state, this);
        SelectTab(settings: false, animate: false);
        ApplyAppearance(rebuild: true);
        RestartWatchFolder();

        _ = Task.Run(async () =>
        {
            await Compressors.ProbeAsync();
            DispatcherQueue.TryEnqueue(() => _deck.Refresh());
        });
        _ = Task.Run(CleanupOldClipboardTempFiles);

        if (_state.Prefs.AutomaticUpdateChecks)
            _ = _state.CheckForUpdatesAsync(manual: false);
    }

    // MARK: - Window, Instant Dragging & Close

    public void Toggle()
    {
        if (AppWindow.IsVisible || DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(250)) HideFlyout();
        else ShowFlyout();
    }

    public void ShowFlyout()
    {
        var (width, height) = PixelSize();
        if (!_customPosition)
        {
            var area = GetCursorPos(out var pt)
                ? DisplayArea.GetFromPoint(new PointInt32(pt.X, pt.Y), DisplayAreaFallback.Primary)
                : DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = area.WorkArea;
            int margin = (int)(12 * GetDpiForWindow(Handle) / 96.0);
            AppWindow.MoveAndResize(new RectInt32(work.X + work.Width - width - margin, work.Y + work.Height - height - margin, width, height));
        }
        else
        {
            // Keep restored custom position on-screen if monitors changed.
            var pos = AppWindow.Position;
            var work = DisplayArea.GetFromPoint(pos, DisplayAreaFallback.Nearest).WorkArea;
            int clampedX = Math.Clamp(pos.X, work.X, Math.Max(work.X, work.X + work.Width - width));
            int clampedY = Math.Clamp(pos.Y, work.Y, Math.Max(work.Y, work.Y + work.Height - height));
            AppWindow.MoveAndResize(new RectInt32(clampedX, clampedY, width, height));
        }
        AppWindow.Show();
        SetForegroundWindow(Handle);
        UpdateHeaderMark();

        // Re-check for updates on reopen (24h throttled, opt-in) so long-running tray sessions stay current.
        if (_state.Prefs.AutomaticUpdateChecks)
            _ = _state.CheckForUpdatesAsync(manual: false);
    }

    public void ResetWindowPosition()
    {
        _customPosition = false;
        ShowFlyout();
    }

    (int Width, int Height) PixelSize()
    {
        double scale = GetDpiForWindow(Handle) / 96.0 * _state.Prefs.ScaleFactor;
        return ((int)(490 * scale), (int)(660 * scale));
    }

    internal void ApplyBackdrop()
    {
        var prefs = _state.Prefs;
        Ui.SetAccent(prefs);
        _glass.Configure(prefs.AppTransparency, prefs.AppGlassFrost);

        // Smoothly sweep both the backdrop veil and internal glass surfaces so Transparency is immediately visible.
        double t = Math.Clamp(prefs.AppTransparency, 0.0, 1.0);
        BackdropVeil.Opacity = (1.0 - t) * 0.38;

        byte barBg = Ui.ScaleAlpha(66);
        byte drawerBg = Ui.ScaleAlpha(70);
        TabBarHost.Background = new SolidColorBrush(Color.FromArgb(barBg, 0, 0, 0));
        CategoryBarHost.Background = new SolidColorBrush(Color.FromArgb(barBg, 0, 0, 0));
        Drawer.Background = new SolidColorBrush(Color.FromArgb(drawerBg, 0, 0, 0));
        PaintDropCard(_dropTargeted);
    }

    internal void ApplyAppearance(bool rebuild)
    {
        Ui.SetAccent(_state.Prefs);
        ApplyBackdrop();
        if (!rebuild) return;

        RebuildHeaderMark();
        Ui.AttachBounce(CloseButton, hover: 1.08f, press: 0.88f);
        Ui.AttachBounce(ClipboardButton, hover: 1.04f, press: 0.93f);
        Ui.AttachBounce(ActivityTab, hover: 1.02f, press: 0.95f);
        Ui.AttachBounce(SettingsTab, hover: 1.02f, press: 0.95f);

        var (width, height) = PixelSize();
        if (_customPosition) AppWindow.Resize(new SizeInt32(width, height));
        else if (AppWindow.IsVisible) ShowFlyout();

        RefreshUpdateBanner();
        _deck.Refresh();
        _queue.Refresh();
        RefreshFailures();
        RefreshHistory();
        SelectTab(_settingsOpen, animate: false);
    }

    internal void RestartWatchFolder()
    {
        var prefs = _state.Prefs;
        if (prefs.WatchFolderEnabled && !string.IsNullOrEmpty(prefs.WatchFolder))
            _watch.Start(prefs.WatchFolder, () => MediaCompressionEngine.OutputSuffix(_state.Config.Suffix), path => Squeeze([path]));
        else _watch.Stop();
    }

    public void HandleArguments(string[] arguments) => DispatcherQueue.TryEnqueue(() =>
    {
        var files = arguments.Where(a => !a.StartsWith("--")).ToList();
        if (files.Count == 0 || !arguments.Contains("--background")) ShowFlyout();
        Open(files, queue: arguments.Contains("--queue"));
    });

    public void Open(IReadOnlyList<string> files, bool queue)
    {
        if (files.Count == 0) return;
        if (queue) _queue.Add(files);
        else Squeeze(files);
    }

    void OnCloseWindow(object sender, RoutedEventArgs e) => HideFlyout();

    void HideFlyout()
    {
        if (!AppWindow.IsVisible) return;
        _hiddenAt = DateTime.UtcNow;
        AppWindow.Hide();
        if (_headerSweeping) { _headerSweep?.Stop(); _headerSweeping = false; }
    }

    // Header is always draggable right after opening from the tray.
    void OnHeaderPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(Header).Properties.IsLeftButtonPressed) return;
        GetCursorPos(out _dragCursor);
        _dragWindow = AppWindow.Position;
        _dragging = Header.CapturePointer(e.Pointer);
    }

    void OnHeaderMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        if (!e.GetCurrentPoint(Header).Properties.IsLeftButtonPressed) { EndHeaderDrag(e); return; }
        GetCursorPos(out var now);
        int dx = now.X - _dragCursor.X;
        int dy = now.Y - _dragCursor.Y;
        if (!_customPosition && (Math.Abs(dx) > 6 || Math.Abs(dy) > 6)) _customPosition = true;
        AppWindow.Move(new PointInt32(_dragWindow.X + dx, _dragWindow.Y + dy));
    }

    void OnHeaderCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;
    void OnHeaderReleased(object sender, PointerRoutedEventArgs e) => EndHeaderDrag(e);

    void EndHeaderDrag(PointerRoutedEventArgs e)
    {
        _dragging = false;
        Header.ReleasePointerCapture(e.Pointer);
    }

    void OnQuit(object sender, RoutedEventArgs e) => QuitApp();

    public void QuitApp()
    {
        _state.Engine.CancelAll();
        _watch.Dispose();
        _state.Flush();
        Tray.Remove();
        Application.Current.Exit();
    }

    // MARK: - Update Banner

    void RefreshUpdateBanner()
    {
        var release = _state.Updates.BannerRelease;
        if (release is null)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            return;
        }
        UpdateBannerText.Text = $"Version {release.CleanVersion} is available";
        UpdateBanner.Background = new SolidColorBrush(Color.FromArgb(30, Accent.R, Accent.G, Accent.B));
        UpdateBanner.BorderBrush = new SolidColorBrush(Color.FromArgb(72, Accent.R, Accent.G, Accent.B));
        UpdateBanner.Visibility = Visibility.Visible;
    }

    void OnViewUpdate(object sender, RoutedEventArgs e)
    {
        if (_state.Updates.BannerRelease?.TrustedUrl is Uri url)
        {
            try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
            catch { }
        }
    }

    void OnDismissUpdate(object sender, RoutedEventArgs e) => _state.DismissUpdateBanner();

    // MARK: - Tabs

    void OnActivityTab(object sender, RoutedEventArgs e) => SelectTab(settings: false, animate: true);
    void OnSettingsTab(object sender, RoutedEventArgs e) => SelectTab(settings: true, animate: true);

    void SelectTab(bool settings, bool animate)
    {
        bool changed = _settingsOpen != settings;
        ActivityView.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroll.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        _settingsOpen = settings;
        if (settings) SettingsView.Build(SettingsPanel, _state, this);

        bool animated = Ui.AnimationsEnabled;
        Paint(ActivityTab, !settings, animated);
        Paint(SettingsTab, settings, animated);

        if (animated)
        {
            TabGlider.Visibility = Visibility.Visible;
            SyncTabGlider(animate: animate && changed);
        }
        else
        {
            TabGlider.Visibility = Visibility.Collapsed;
            _hasTabGlided = false;
        }

        static void Paint(Button tab, bool selected, bool animatedMode)
        {
            tab.Background = new SolidColorBrush(!animatedMode && selected ? Color.FromArgb(41, 255, 255, 255) : Colors.Transparent);
            tab.BorderBrush = new SolidColorBrush(!animatedMode && selected ? Color.FromArgb(56, 255, 255, 255) : Colors.Transparent);
            tab.Foreground = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(153, 255, 255, 255));
            tab.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
        }
    }

    void SyncTabGlider(bool animate)
    {
        if (!Ui.AnimationsEnabled) return;
        var btn = _settingsOpen ? SettingsTab : ActivityTab;
        Ui.GlideTo(TabGlider, btn, TabBarContainer, ref _hasTabGlided, ref _prevTabWidth, animate);
    }

    // MARK: - Inputs (drop, picker, clipboard files + screenshots, command line)

    public void Squeeze(IReadOnlyList<string> paths)
    {
        var config = _state.Config;
        _ = Task.Run(async () =>
        {
            if (MediaCompressionEngine.GatherMediaFiles(paths).Count == 0)
            {
                DispatcherQueue.TryEnqueue(() => Hint("No supported files found. Use images, video, audio or PDF."));
                return;
            }
            await _state.Engine.ProcessDroppedAsync(paths, config);
        });
    }

    async void Hint(string message)
    {
        _hintCts?.Cancel();
        _hintCts?.Dispose();
        var cts = _hintCts = new CancellationTokenSource();
        ZoneDetail.Text = message;
        try
        {
            await Task.Delay(4000, cts.Token);
            if (_hintCts == cts) ZoneDetail.Text = "Images, video, audio or PDF — or click to choose";
        }
        catch (TaskCanceledException) { }
        finally
        {
            if (_hintCts == cts) { _hintCts = null; cts.Dispose(); }
        }
    }

    async void OnChooseFiles(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickFilesAsync() is { Count: > 0 } files) Squeeze(files);
        }
        catch (Exception ex)
        {
            RecordUiFailure("File picker", ex.Message);
        }
    }

    internal async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Handle);
        try { return (await picker.PickMultipleFilesAsync()).Select(f => f.Path).ToList(); }
        finally { SetForegroundWindow(Handle); }
    }

    internal async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Handle);
        try { return (await picker.PickSingleFolderAsync())?.Path; }
        finally { SetForegroundWindow(Handle); }
    }

    void OnSqueezeClipboard(object sender, RoutedEventArgs e) => SqueezeClipboard();
    void OnPasteAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Content?.XamlRoot is not null && FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or NumberBox) return;
        e.Handled = true;
        SqueezeClipboard();
    }

    async void SqueezeClipboard()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.StorageItems))
            {
                var items = await content.GetStorageItemsAsync();
                Squeeze(items.Select(i => i.Path).ToList());
                return;
            }

            if (content.Contains(StandardDataFormats.Bitmap))
            {
                var bitmapRef = await content.GetBitmapAsync();
                var config = _state.Config;
                // Place screenshot source in %TEMP% (with a distinct prefix cleaned on next launch)
                // and save compressed copy to Downloads (unless CustomOutputFolder is set) so Compare works and outputs persist.
                var screenshotConfig = string.IsNullOrEmpty(config.CustomOutputFolder)
                    ? config with { CustomOutputFolder = _state.Engine.FallbackFolder }
                    : config;

                _ = Task.Run(async () =>
                {
                    string tempPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"squeezebar_clipsrc_{Guid.NewGuid():N}.png");
                    string? compressedOut = null;
                    void OnFinished(Guid id, CompressionResult? res, string? err)
                    {
                        if (res is not null && string.Equals(res.OriginalPath, tempPng, StringComparison.OrdinalIgnoreCase))
                            compressedOut = res.OutputPath;
                    }
                    _state.Engine.JobFinished += OnFinished;
                    try
                    {
                        using (IRandomAccessStream stream = await bitmapRef.OpenReadAsync())
                        {
                            var decoder = await BitmapDecoder.CreateAsync(stream);
                            var pixels = await decoder.GetPixelDataAsync(
                                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
                                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
                            using var fileStream = File.Create(tempPng);
                            using var outStream = fileStream.AsRandomAccessStream();
                            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
                            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                                decoder.OrientedPixelWidth, decoder.OrientedPixelHeight, decoder.DpiX, decoder.DpiY, pixels.DetachPixelData());
                            await encoder.FlushAsync();
                        }

                        await _state.Engine.ProcessDroppedAsync([tempPng], screenshotConfig);
                        if (compressedOut is not null && File.Exists(compressedOut))
                        {
                            var outPath = compressedOut;
                            DispatcherQueue.TryEnqueue(async () =>
                            {
                                bool copied = await CopyFileToClipboardAsync(outPath, includeBitmap: true);
                                Hint(copied ? "Compressed screenshot copied back to clipboard." : "Compressed screenshot saved.");
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        DispatcherQueue.TryEnqueue(() => RecordUiFailure("Clipboard screenshot", ex.Message));
                    }
                    finally
                    {
                        _state.Engine.JobFinished -= OnFinished;
                    }
                });
                return;
            }

            Hint("Clipboard has no files or image. Copy files or take a screenshot first.");
        }
        catch (Exception ex)
        {
            RecordUiFailure("Clipboard", ex.Message);
        }
    }

    static async Task<bool> CopyFileToClipboardAsync(string path, bool includeBitmap = false)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var pkg = new DataPackage();
            pkg.SetStorageItems([file]);
            if (includeBitmap) pkg.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            return true;
        }
        catch { return false; }
    }

    static void CleanupOldClipboardTempFiles()
    {
        try
        {
            var temp = System.IO.Path.GetTempPath();
            foreach (var file in Directory.EnumerateFiles(temp, "squeezebar_clipsrc_*.png"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Squeeze";
        SetDropTargeted(true);
    }

    void OnDragLeave(object sender, DragEventArgs e) => SetDropTargeted(false);

    async void OnDrop(object sender, DragEventArgs e)
    {
        SetDropTargeted(false);
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            Squeeze((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).ToList());
        }
        catch (Exception ex)
        {
            RecordUiFailure("Drop", ex.Message);
        }
    }

    internal void SetDropTargeted(bool targeted)
    {
        if (targeted == _dropTargeted) return;
        _dropTargeted = targeted;
        if (targeted) SelectTab(settings: false, animate: true);
        PaintDropCard(targeted);
        if (Ui.AnimationsEnabled) Ui.SpringScale(DropIconCircle, targeted ? 1.14f : 1f, targeted ? 1.14f : 1f);
    }

    void PaintDropCard(bool targeted)
    {
        ZoneTitle.Text = targeted ? "Release to Squeeze" : "Drop files to squeeze";
        ZoneOutline.StrokeDashArray = targeted ? null : [4, 4];
        ZoneOutline.StrokeThickness = targeted ? 1.5 : 1;
        ZoneOutline.Stroke = new SolidColorBrush(targeted ? Color.FromArgb(190, Accent.R, Accent.G, Accent.B) : Color.FromArgb(Ui.ScaleAlpha(38), 255, 255, 255));
        ZoneOutline.Fill = new SolidColorBrush(targeted ? Color.FromArgb(30, Accent.R, Accent.G, Accent.B) : Color.FromArgb(Ui.ScaleAlpha(12), 255, 255, 255));
        DropIconCircle.Background = new SolidColorBrush(Color.FromArgb(targeted ? (byte)72 : (byte)40, Accent.R, Accent.G, Accent.B));
        DropIconGlyph.Foreground = new SolidColorBrush(Accent);
        DropOverlayPill.BorderBrush = new SolidColorBrush(Accent);
        DropOverlayPill.Visibility = targeted ? Visibility.Visible : Visibility.Collapsed;
    }

    // MARK: - Jobs & Retained Failures

    internal void RecordUiFailure(string fileName, string message)
    {
        _state.AddFailure(fileName, message);
        RefreshFailures();
    }

    void AddJob(Guid id, string path, MediaType type)
    {
        var name = System.IO.Path.GetFileName(path);
        var thumb = ThumbnailCache.CreateBox(path, type, 34);
        var title = Ui.Text(name, 12, semibold: true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var status = Ui.Text("Queued", 10.5, secondary: true);
        var bar = new ProgressBar { Maximum = 1, Value = 0, Margin = new Thickness(0, 6, 0, 0), Foreground = new SolidColorBrush(Accent) };
        var action = Ui.IconButton("\uE711", "Cancel");
        action.Click += (_, _) => { if (_jobs.ContainsKey(id)) _state.Engine.Cancel(id); };

        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(title);
        Grid.SetColumn(status, 1); top.Children.Add(status);
        Grid.SetColumn(action, 2); top.Children.Add(action);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { top, bar } };
        var outer = new Grid { ColumnSpacing = 10 };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outer.Children.Add(thumb);
        Grid.SetColumn(right, 1); outer.Children.Add(right);

        var card = Ui.Card(outer);
        _jobs[id] = new JobRow(card, bar, status, action, name);
        JobsPanel.Children.Insert(0, card);
        _runningJobs++;
        RefreshStatus(completed: false);
    }

    void UpdateJob(Guid id, double progress)
    {
        if (!_jobs.TryGetValue(id, out var row)) return;
        row.Bar.Value = progress;
        row.Status.Text = $"{(int)(progress * 100)}%";
        UpdateHeaderMark();
    }

    void FinishJob(Guid id, CompressionResult? result, string? error)
    {
        if (!_jobs.Remove(id, out var row)) return;
        _runningJobs--;
        JobsPanel.Children.Remove(row.Card);

        if (result is not null)
        {
            _state.AddResult(result);
            PrependHistoryResult(result);
        }
        else if (error != MediaCompressionEngine.Cancelled)
        {
            _state.AddFailure(row.FileName, error ?? "Unknown error");
            RefreshFailures();
        }
        RefreshStatus(completed: _runningJobs == 0 && result is not null);
    }

    void RefreshFailures()
    {
        FailedPanel.Children.Clear();
        if (_state.FailedJobs.Count == 0)
        {
            FailedPanel.Visibility = Visibility.Collapsed;
            return;
        }
        FailedPanel.Visibility = Visibility.Visible;

        var header = new Grid();
        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { Ui.Icon("\uE7BA", 12, new SolidColorBrush(Red)), Ui.Text("Couldn't compress", 12.5, semibold: true) },
        };
        ((TextBlock)title.Children[1]).Foreground = new SolidColorBrush(Color.FromArgb(235, 242, 71, 71));
        var dismissAll = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = Ui.Text("Dismiss all", 10.5, secondary: true),
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(6, 2, 6, 2),
        };
        dismissAll.Click += (_, _) => { _state.ClearFailures(); RefreshFailures(); };
        header.Children.Add(title);
        header.Children.Add(dismissAll);
        FailedPanel.Children.Add(header);

        foreach (var failure in _state.FailedJobs)
        {
            var name = Ui.Text(failure.FileName, 12, semibold: true);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var msg = Ui.Text(failure.Message, 10.5, secondary: true);
            msg.TextWrapping = TextWrapping.Wrap;

            var dismiss = Ui.IconButton("\uE711", $"Dismiss error for {failure.FileName}");
            dismiss.Click += (_, _) => { _state.DismissFailure(failure.Id); RefreshFailures(); };

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new StackPanel { Spacing = 2, Children = { name, msg } });
            Grid.SetColumn(dismiss, 1);
            row.Children.Add(dismiss);

            FailedPanel.Children.Add(new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 8, 7),
                Background = new SolidColorBrush(Color.FromArgb(22, 242, 71, 71)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(56, 242, 71, 71)),
                BorderThickness = new Thickness(1),
            });
        }
    }

    async void RefreshStatus(bool completed)
    {
        JobsPanel.Visibility = JobsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool busy = _runningJobs > 0;
        StatusBadge.Visibility = busy || completed ? Visibility.Visible : Visibility.Collapsed;
        var tone = busy ? Accent : Green;
        StatusBadge.Background = new SolidColorBrush(Color.FromArgb(31, tone.R, tone.G, tone.B));
        StatusText.Foreground = StatusCheck.Foreground = new SolidColorBrush(tone);
        StatusText.Text = busy ? "Optimizing..." : "Complete";
        StatusRing.Visibility = CancelAllButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusCheck.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        UpdateHeaderMark();

        _statusBadgeCts?.Cancel();
        _statusBadgeCts?.Dispose();
        _statusBadgeCts = null;

        if (!completed) return;
        if (_state.Prefs.SoundEnabled) Sounds.Play(_state.Prefs.SoundTheme);
        var cts = _statusBadgeCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(3000, cts.Token);
            if (_statusBadgeCts == cts && _runningJobs == 0) StatusBadge.Visibility = Visibility.Collapsed;
        }
        catch (TaskCanceledException) { }
        finally
        {
            if (_statusBadgeCts == cts) { _statusBadgeCts = null; cts.Dispose(); }
        }
    }

    void UpdateHeaderMark()
    {
        bool idle = _jobs.Count == 0;
        bool shouldSweep = idle && Ui.AnimationsEnabled && AppWindow.IsVisible;
        if (shouldSweep != _headerSweeping)
        {
            _headerSweeping = shouldSweep;
            if (shouldSweep) _headerSweep?.Begin();
            else _headerSweep?.Stop();
        }
        if (idle)
        {
            if (!shouldSweep)
            {
                // Static crisp S mark in Performance Mode or while hidden
                for (int i = 0; i < _headerBars.Length; i++)
                {
                    _headerBars[i].Opacity = 0.85;
                    ((SolidColorBrush)_headerBars[i].Fill).Color = Mix(Colors.White, Accent, 0.35);
                }
            }
            return;
        }
        double p = Math.Clamp(_jobs.Values.Average(r => r.Bar.Value), 0.04, 1);
        for (int i = 0; i < _headerBars.Length; i++)
        {
            double level = Math.Clamp(p * _headerBars.Length - i, 0, 1);
            _headerBars[i].Opacity = 0.28 + 0.72 * level;
            ((SolidColorBrush)_headerBars[i].Fill).Color = Mix(Colors.White, Accent, level);
        }
    }

    void RebuildHeaderMark()
    {
        _headerSweep?.Stop();
        HeaderMarkCanvas.Children.Clear();
        (_headerBars, _headerSweep) = BuildMark(HeaderMarkCanvas, Accent, autoStart: false);
        _headerSweeping = false;
        UpdateHeaderMark();
    }

    static Color Mix(Color from, Color to, double t) => Color.FromArgb(255,
        (byte)(from.R + (to.R - from.R) * t), (byte)(from.G + (to.G - from.G) * t), (byte)(from.B + (to.B - from.B) * t));

    void OnCancelAll(object sender, RoutedEventArgs e) => _state.Engine.CancelAll();

    // MARK: - History (with Preview Thumbnails & Before/After Inspector)

    void OnClearHistory(object sender, RoutedEventArgs e)
    {
        _state.ClearHistory();
        RefreshHistory();
    }

    public void ClearHistoryFromTray() => DispatcherQueue.TryEnqueue(() =>
    {
        _state.ClearHistory();
        RefreshHistory();
    });

    void OpenInspector(CompressionResult result)
    {
        var inspector = new InspectorWindow(result);
        inspector.Activate();
    }

    void PrependHistoryResult(CompressionResult result)
    {
        ClearHistoryItem.IsEnabled = true;
        long saved = _state.Prefs.TotalBytesSaved;
        Subtitle.Text = saved > 0 ? $"Saved {Ui.Bytes(saved)} so far" : "Universal Media Optimizer";

        // Remove empty-state TextBlock if present
        if (HistoryPanel.Children.Count == 1 && HistoryPanel.Children[0] is TextBlock)
            HistoryPanel.Children.Clear();

        HistoryPanel.Children.Insert(0, BuildHistoryCard(result, assumeExists: true));
        while (HistoryPanel.Children.Count > AppState.HistoryLimit)
            HistoryPanel.Children.RemoveAt(HistoryPanel.Children.Count - 1);
    }

    internal void RefreshHistory()
    {
        HistoryPanel.Children.Clear();
        bool empty = _state.History.Count == 0;
        ClearHistoryItem.IsEnabled = !empty;
        long saved = _state.Prefs.TotalBytesSaved;
        Subtitle.Text = saved > 0 ? $"Saved {Ui.Bytes(saved)} so far" : "Universal Media Optimizer";

        if (empty)
        {
            var note = Ui.Text("Compressed files will appear here.", 11, secondary: true);
            note.HorizontalAlignment = HorizontalAlignment.Center;
            note.Margin = new Thickness(0, 8, 0, 4);
            HistoryPanel.Children.Add(note);
            return;
        }

        foreach (var result in _state.History)
            HistoryPanel.Children.Add(BuildHistoryCard(result, assumeExists: false));
    }

    Border BuildHistoryCard(CompressionResult result, bool assumeExists)
    {
        var thumbBox = ThumbnailCache.CreateBox(result.OutputPath, result.MediaType, 36);
        var thumbButton = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = thumbBox,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(thumbButton, "Compare before & after");
        thumbButton.Click += (_, _) => OpenInspector(result);
        Ui.AttachBounce(thumbButton, hover: 1.06f, press: 0.92f);

        var name = Ui.Text(System.IO.Path.GetFileName(result.OutputPath), 12, semibold: true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        string detailText = $"{Ui.Bytes(result.OriginalSize)} → {Ui.Bytes(result.CompressedSize)}";
        if (!string.IsNullOrEmpty(result.OutputDimensions)) detailText += $" · {result.OutputDimensions}";
        var sizes = Ui.Text(detailText, 10.5, secondary: true);
        sizes.TextTrimming = TextTrimming.CharacterEllipsis;
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name, sizes } };

        bool smaller = result.CompressedSize < result.OriginalSize;
        var tone = smaller ? Green : Color.FromArgb(255, 250, 199, 31);
        var percent = Ui.Text(smaller ? $"−{result.PercentSaved:0}%" : "No gain", 10.5, semibold: true);
        percent.Foreground = new SolidColorBrush(tone);
        var badge = new Border
        {
            Child = percent, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 7, 2), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(31, tone.R, tone.G, tone.B)),
        };

        var compare = Ui.IconButton("\uE737", "Compare before & after");
        compare.Click += (_, _) => OpenInspector(result);

        var copy = Ui.IconButton("\uE8C8", "Copy compressed file");
        copy.Click += async (_, _) =>
        {
            bool copied = await CopyFileToClipboardAsync(result.OutputPath);
            Hint(copied ? "Copied compressed file to clipboard." : "Could not copy file to clipboard.");
        };

        var reveal = Ui.IconButton("\uE8DA", "Show in folder");
        reveal.Click += (_, _) =>
        {
            try
            {
                Process.Start(
                    System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    $"/select,\"{result.OutputPath}\"");
            }
            catch (Exception ex) { RecordUiFailure("Explorer", ex.Message); }
        };

        var remove = Ui.IconButton("\uE711", "Remove from history");
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 5; i++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(thumbButton);
        Grid.SetColumn(labels, 1); row.Children.Add(labels);
        Grid.SetColumn(badge, 2); row.Children.Add(badge);
        Grid.SetColumn(compare, 3); row.Children.Add(compare);
        Grid.SetColumn(copy, 4); row.Children.Add(copy);
        Grid.SetColumn(reveal, 5); row.Children.Add(reveal);
        Grid.SetColumn(remove, 6); row.Children.Add(remove);

        var card = Ui.Card(row);
        card.Padding = new Thickness(10, 8, 8, 8);
        remove.Click += (_, _) =>
        {
            _state.RemoveResult(result);
            HistoryPanel.Children.Remove(card);
            if (_state.History.Count == 0) RefreshHistory();
        };

        if (!assumeExists)
        {
            // Check file existence off the UI thread so OneDrive/network/HDD paths never stall RefreshHistory.
            var outputPath = result.OutputPath;
            _ = Task.Run(() => File.Exists(outputPath)).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && !t.Result)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        card.Opacity = 0.5;
                        compare.IsEnabled = copy.IsEnabled = reveal.IsEnabled = false;
                    });
                }
            }, TaskScheduler.Default);
        }
        return card;
    }

    // MARK: - Animated Header S Mark

    static (Rectangle[] Bars, Storyboard Sweep) BuildMark(Canvas canvas, Color? lit = null, bool autoStart = true)
    {
        var rects = new Rectangle[5];
        (double X0, double X1, double Y)[] bars = [(290, 800, 170), (224, 484, 312), (224, 800, 454), (540, 800, 596), (224, 734, 738)];
        var sweep = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        for (int i = 0; i < bars.Length; i++)
        {
            var fill = new SolidColorBrush(Colors.White);
            var bar = new Rectangle
            {
                Width = bars[i].X1 - bars[i].X0, Height = 116, RadiusX = 58, RadiusY = 58,
                Fill = fill, Opacity = 0.20,
            };
            Canvas.SetLeft(bar, bars[i].X0 - 224);
            Canvas.SetTop(bar, bars[i].Y - 170);
            canvas.Children.Add(bar);
            rects[i] = bar;

            double peak = (i + 1) * 0.75, half = 0.975;
            var frames = new DoubleAnimationUsingKeyFrames();
            void Key(double seconds, double value) => frames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(Math.Max(0, seconds))), Value = value,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
            Key(peak - half, 0.20); Key(peak, 0.50); Key(peak + half, 0.20); Key(6.0, 0.20);
            Storyboard.SetTarget(frames, bar);
            Storyboard.SetTargetProperty(frames, "Opacity");
            sweep.Children.Add(frames);

            if (lit is Color glow)
            {
                var tint = new ColorAnimationUsingKeyFrames();
                void Tint(double seconds, Color value) => tint.KeyFrames.Add(new EasingColorKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(Math.Max(0, seconds))), Value = value,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                });
                Tint(peak - half, Colors.White); Tint(peak, glow); Tint(peak + half, Colors.White); Tint(6.0, Colors.White);
                Storyboard.SetTarget(tint, fill);
                Storyboard.SetTargetProperty(tint, "Color");
                sweep.Children.Add(tint);
            }
        }
        if (autoStart) sweep.Begin();
        return (rects, sweep);
    }
}
