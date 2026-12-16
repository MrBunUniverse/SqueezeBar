using System.Diagnostics;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SqueezeBar.Core;
using Windows.System;
using Windows.UI;

namespace SqueezeBar;

enum SettingsCategory { General, Appearance, System }

/// <summary>
/// Settings tab matching the macOS v1.2.6 layout with three sub-tabs:
/// General (Saving, Add files, Sound), Appearance (Accent color, Interface size, Transparency, Blur),
/// and System (Updates, Launch at login, Report a Bug, Reset statistics).
/// </summary>
static class SettingsView
{
    static SettingsCategory _selected = SettingsCategory.General;
    static Button? _checkNowBtn;
    static TextBlock? _checkNowLabel;
    static TextBlock? _updateStatusLabel;

    public static void Build(StackPanel panel, AppState state, MainWindow window)
    {
        panel.Children.Clear();
        _checkNowBtn = null;
        _checkNowLabel = null;
        _updateStatusLabel = null;
        var body = new StackPanel { Spacing = 12 };

        void PopulateBody()
        {
            body.Children.Clear();
            _checkNowBtn = null;
            _checkNowLabel = null;
            _updateStatusLabel = null;
            switch (_selected)
            {
                case SettingsCategory.General:
                    BuildGeneral(body, state, window, PopulateBody);
                    break;
                case SettingsCategory.Appearance:
                    BuildAppearance(body, state, window, PopulateBody);
                    break;
                case SettingsCategory.System:
                    BuildSystem(body, state, window, PopulateBody);
                    break;
            }
        }

        panel.Children.Add(CategoryBar(PopulateBody));
        panel.Children.Add(body);
        PopulateBody();
    }

    /// <summary>Updates ONLY the System -> Updates button & status text in place without rebuilding the Settings panel.</summary>
    public static void RefreshUpdateUi(AppState state)
    {
        if (_checkNowBtn is null || _checkNowLabel is null || _updateStatusLabel is null) return;
        var updates = state.Updates;
        _checkNowBtn.IsEnabled = !updates.Checking;
        _checkNowLabel.Text = updates.Checking ? "Checking…" : "Check Now";
        _updateStatusLabel.Text = updates.Checking
            ? "Checking for updates…"
            : updates.Feedback ?? "Check GitHub Releases for a newer Windows build";
    }

    // MARK: - Persistent Sub-Tab Bar (glides cleanly via Translation without rebuilding!)

    static Border CategoryBar(Action onSelect)
    {
        bool animated = Ui.AnimationsEnabled;
        var container = new Grid();
        var glider = new Border
        {
            CornerRadius = new CornerRadius(13),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(41, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Visibility = animated ? Visibility.Visible : Visibility.Collapsed,
        };
        ElementCompositionPreview.SetIsTranslationEnabled(glider, true);

        var grid = new Grid { ColumnSpacing = 2 };
        var buttons = new List<(SettingsCategory Cat, Button Btn, TextBlock Text)>();
        bool hasGlided = false;
        double prevWidth = 0;

        void UpdateVisuals(bool animateGlider)
        {
            Button? target = null;
            foreach (var (cat, btn, txt) in buttons)
            {
                bool selected = _selected == cat;
                txt.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
                btn.Background = new SolidColorBrush(!animated && selected ? Color.FromArgb(41, 255, 255, 255) : Colors.Transparent);
                btn.BorderBrush = new SolidColorBrush(!animated && selected ? Color.FromArgb(56, 255, 255, 255) : Colors.Transparent);
                btn.Foreground = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(165, 255, 255, 255));
                if (selected) target = btn;
            }
            if (animated && target is not null)
                Ui.GlideTo(glider, target, container, ref hasGlided, ref prevWidth, animateGlider);
        }

        SettingsCategory[] tabs = [SettingsCategory.General, SettingsCategory.Appearance, SettingsCategory.System];
        for (int i = 0; i < tabs.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var cat = tabs[i];
            var txt = new TextBlock { Text = cat.ToString(), FontSize = 11.5 };
            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["Plain"],
                Content = txt,
                MinHeight = 26,
                CornerRadius = new CornerRadius(13),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(btn, $"{cat} settings");
            Ui.AttachBounce(btn, hover: 1.025f, press: 0.94f);
            btn.Click += (_, _) =>
            {
                if (_selected == cat) return;
                _selected = cat;
                UpdateVisuals(animateGlider: true);
                onSelect();
            };
            Grid.SetColumn(btn, i);
            grid.Children.Add(btn);
            buttons.Add((cat, btn, txt));
        }

        container.Children.Add(glider);
        container.Children.Add(grid);
        container.Loaded += (_, _) => UpdateVisuals(animateGlider: false);
        container.SizeChanged += (_, _) => UpdateVisuals(animateGlider: false);
        UpdateVisuals(animateGlider: false);

        return new Border
        {
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.FromArgb(Ui.ScaleAlpha(66), 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = container,
        };
    }

    // MARK: - General Sub-Tab

    static void BuildGeneral(StackPanel panel, AppState state, MainWindow window, Action rebuild)
    {
        var config = state.Config;
        var prefs = state.Prefs;

        // Saving
        string saveSummary = !string.IsNullOrEmpty(config.CustomOutputFolder)
            ? "Custom directory"
            : config.ExportToSubfolder ? "Automatic subfolder" : "Next to original";

        var saving = new List<UIElement>
        {
            Row("Save to", FolderChooser(config.CustomOutputFolder, "Next to original", window,
                path => { state.Update(c => c with { CustomOutputFolder = path }); rebuild(); })),
            Row("File suffix", TextField(config.Suffix, "_min", v => state.Update(c => c with { Suffix = v }, debounced: true), width: 96)),
            Row("Subfolder", Toggle(config.ExportToSubfolder, v => { state.Update(c => c with { ExportToSubfolder = v }); rebuild(); })),
        };
        if (config.ExportToSubfolder)
            saving.Add(Indented(Row("Subfolder name", TextField(config.SubfolderName, "Squeezed", v => state.Update(c => c with { SubfolderName = v }, debounced: true), width: 118))));
        saving.Add(Row("Remove metadata", Toggle(config.StripMetadata, v => state.Update(c => c with { StripMetadata = v })),
            "Applies to images. Location data is always removed."));
        panel.Children.Add(Section("\uE8B7", "Saving", saveSummary, saving));

        // Add files
        var addFiles = new List<UIElement>
        {
            Row("Explorer right-click action", Toggle(ExplorerMenu.IsEnabled, ExplorerMenu.Set),
                "Adds \"Squeeze with SqueezeBar\" for files and folders (under \"Show more options\" on Windows 11)"),
            Row("Watch folder", Toggle(prefs.WatchFolderEnabled, v =>
            {
                state.UpdatePrefs(p => p with { WatchFolderEnabled = v });
                window.RestartWatchFolder();
                rebuild();
            }), "Compresses new files added to this folder"),
        };
        if (prefs.WatchFolderEnabled)
            addFiles.Add(Indented(Row("Folder to watch", FolderChooser(prefs.WatchFolder, "No folder selected", window, path =>
            {
                state.UpdatePrefs(p => p with { WatchFolder = path });
                window.RestartWatchFolder();
                rebuild();
            }))));
        panel.Children.Add(Section("\uE896", "Add files", null, addFiles));

        // Sound
        var soundSummary = Ui.Text(prefs.SoundEnabled ? prefs.SoundTheme : "Off", 10.5, secondary: true);
        var soundRows = new List<UIElement>
        {
            Row("Completion sound", Toggle(prefs.SoundEnabled, v => { state.UpdatePrefs(p => p with { SoundEnabled = v }); rebuild(); })),
        };
        if (prefs.SoundEnabled)
        {
            var picker = new ComboBox
            {
                ItemsSource = Sounds.Themes.Select(t => t.Name).ToList(),
                SelectedItem = Sounds.Themes.Any(t => t.Name == prefs.SoundTheme) ? prefs.SoundTheme : Sounds.Themes[0].Name,
                FontSize = 11.5,
                MinWidth = 110,
            };
            AutomationProperties.SetName(picker, "Sound tone");
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is string theme && theme != state.Prefs.SoundTheme)
                {
                    state.UpdatePrefs(p => p with { SoundTheme = theme });
                    soundSummary.Text = theme;
                    Sounds.Play(theme);
                }
            };
            var play = Ui.IconButton("\uE768", "Preview sound");
            play.Click += (_, _) => Sounds.Play(state.Prefs.SoundTheme);
            soundRows.Add(Indented(Row("Tone", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { picker, play } })));
        }
        panel.Children.Add(SectionWithSummaryNode("\uE767", "Sound", soundSummary, soundRows));
    }

    // MARK: - Appearance Sub-Tab

    static void BuildAppearance(StackPanel panel, AppState state, MainWindow window, Action rebuild)
    {
        var prefs = state.Prefs;

        // Transparency slider + Reset
        var transLabel = Ui.Text($"{prefs.AppTransparency * 100:0}%", 10.5, semibold: true);
        transLabel.Foreground = Ui.AccentBrush;
        transLabel.Width = 34;
        transLabel.TextAlignment = TextAlignment.Right;
        var transSlider = new Slider
        {
            Minimum = 0, Maximum = 100, StepFrequency = 1, Value = prefs.AppTransparency * 100,
            Width = 148, Foreground = Ui.AccentBrush, IsThumbToolTipEnabled = false,
        };
        AutomationProperties.SetName(transSlider, "App transparency");

        // Blur slider
        var blurLabel = Ui.Text($"{prefs.AppGlassFrost * 100:0}%", 10.5, semibold: true);
        blurLabel.Foreground = Ui.AccentBrush;
        blurLabel.Width = 34;
        blurLabel.TextAlignment = TextAlignment.Right;
        var blurSlider = new Slider
        {
            Minimum = 0, Maximum = 100, StepFrequency = 1, Value = prefs.AppGlassFrost * 100,
            Width = 148, Foreground = Ui.AccentBrush, IsThumbToolTipEnabled = false,
        };
        AutomationProperties.SetName(blurSlider, "Window blur");

        bool resettingGlass = false;
        transSlider.ValueChanged += (_, e) =>
        {
            double v = e.NewValue / 100.0;
            transLabel.Text = $"{e.NewValue:0}%";
            if (resettingGlass) return;
            state.UpdatePrefs(p => p with { AppTransparency = v }, debounced: true);
            window.ApplyBackdrop();
        };
        blurSlider.ValueChanged += (_, e) =>
        {
            double v = e.NewValue / 100.0;
            blurLabel.Text = $"{e.NewValue:0}%";
            if (resettingGlass) return;
            state.UpdatePrefs(p => p with { AppGlassFrost = v }, debounced: true);
            window.ApplyBackdrop();
        };

        var resetGlass = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = Ui.Text("Reset", 10.5, secondary: true),
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(6),
        };
        resetGlass.Click += (_, _) =>
        {
            resettingGlass = true;
            try
            {
                transSlider.Value = 0;
                blurSlider.Value = 12;
            }
            finally { resettingGlass = false; }
            state.UpdatePrefs(p => p with { AppTransparency = 0.0, AppGlassFrost = 0.12 });
            window.ApplyBackdrop();
        };

        var transControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { transSlider, transLabel, resetGlass } };
        var blurControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { blurSlider, blurLabel } };

        var rows = new List<UIElement>
        {
            Stacked("Accent color", null, AccentPicker(state, window, rebuild)),
            Stacked("Interface size", null, new Ui.PillBar<UiScale>(
                [(UiScale.Small, "Small (85%)"), (UiScale.Medium, "Medium (100%)"), (UiScale.Large, "Large (118%)")],
                v => state.Prefs.Scale == v,
                v => { state.UpdatePrefs(p => p with { Scale = v }); window.ApplyAppearance(rebuild: true); }).View),
            Row("Transparency", transControls),
            Row("Blur", blurControls),
        };

        panel.Children.Add(Section("\uE790", "Appearance", "Scale, glass, accent color", rows));

        // Experimental: Performance Mode (On by default = static zero-animation UI; Off = button bounce & pill grow/shrink animations)
        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 1, 5, 1),
            Background = new SolidColorBrush(Color.FromArgb(38, Ui.Accent.R, Ui.Accent.G, Ui.Accent.B)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "EXPERIMENTAL", FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Ui.AccentBrush },
        };
        var perfTitle = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { Ui.Text("Performance mode", 11.5, semibold: true), badge },
        };
        var perfDetail = Ui.Text(prefs.PerformanceMode
            ? "On — static UI with zero animations. Turn off to enable button bounce and pill grow/shrink animations."
            : "Off — button bounce and animated pill grow/shrink transitions are active.", 10.5, secondary: true);
        perfDetail.TextWrapping = TextWrapping.Wrap;

        var perfToggle = Toggle(prefs.PerformanceMode, v =>
        {
            state.UpdatePrefs(p => p with { PerformanceMode = v });
            window.ApplyAppearance(rebuild: true);
        });
        var perfRow = new Grid { MinHeight = 46, ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6) };
        perfRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        perfRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        perfRow.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { perfTitle, perfDetail } });
        Grid.SetColumn(perfToggle, 1);
        perfRow.Children.Add(perfToggle);

        panel.Children.Add(Section("\uE945", "Experimental", prefs.PerformanceMode ? "No animations" : "Animations on", [perfRow]));
    }

    // MARK: - System Sub-Tab

    static void BuildSystem(StackPanel panel, AppState state, MainWindow window, Action rebuild)
    {
        var prefs = state.Prefs;
        var updates = state.Updates;

        // Updates card
        var checkText = Ui.Text(updates.Checking ? "Checking…" : "Check Now", 10.5, semibold: true);
        checkText.Foreground = Ui.AccentBrush;
        var checkBtn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = checkText,
            IsEnabled = !updates.Checking,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(38, Ui.Accent.R, Ui.Accent.G, Ui.Accent.B)),
        };
        Ui.AttachBounce(checkBtn);
        checkBtn.Click += async (_, _) =>
        {
            try { await state.CheckForUpdatesAsync(manual: true); }
            catch { }
        };

        string statusLine = updates.Checking
            ? "Checking for updates…"
            : updates.Feedback ?? "Check GitHub Releases for a newer Windows build";
        var statusNote = Ui.Text(statusLine, 10.5, secondary: true);
        statusNote.TextWrapping = TextWrapping.Wrap;

        _checkNowBtn = checkBtn;
        _checkNowLabel = checkText;
        _updateStatusLabel = statusNote;

        var versionRow = new Grid { MinHeight = 40, ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6) };
        versionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        versionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        versionRow.Children.Add(new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text($"SqueezeBar v{AppState.AppVersion}", 11.5, semibold: true), statusNote } });
        checkBtn.VerticalAlignment = VerticalAlignment.Center;
        checkBtn.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(checkBtn, 1);
        versionRow.Children.Add(checkBtn);

        panel.Children.Add(Section("\uE895", "Updates", null,
        [
            Row("Check for updates automatically", Toggle(prefs.AutomaticUpdateChecks, v =>
            {
                state.UpdatePrefs(p => p with { AutomaticUpdateChecks = v });
                if (v) _ = state.CheckForUpdatesAsync(manual: false);
            }), "Checks GitHub for new versions. Your files are never uploaded."),
            versionRow,
        ]));

        // System card
        var bugBtn = ClickableRow("Report a Bug", "\uE8A7", () =>
        {
            try { Process.Start(new ProcessStartInfo(UpdateChecker.BugReportUrl(AppState.AppVersion)) { UseShellExecute = true }); }
            catch { }
        });

        var resetText = Ui.Text("Reset statistics…", 11.5, semibold: false);
        resetText.Foreground = new SolidColorBrush(Color.FromArgb(220, 242, 71, 71));
        var resetBtn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = resetText,
            IsEnabled = prefs.TotalBytesSaved > 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0, 8, 8, 8),
        };
        var confirmFlyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
        var confirmBtn = new Button
        {
            Content = "Reset stats",
            FontSize = 11.5,
            Background = new SolidColorBrush(Color.FromArgb(220, 220, 53, 53)),
            Foreground = new SolidColorBrush(Colors.White),
        };
        confirmBtn.Click += (_, _) =>
        {
            confirmFlyout.Hide();
            state.UpdatePrefs(p => p with { TotalBytesSaved = 0 });
            window.RefreshHistory();
            rebuild();
        };
        confirmFlyout.Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Text("Reset all compression stats?", 12, semibold: true),
                Ui.Text($"Currently saved {Ui.Bytes(prefs.TotalBytesSaved)} across sessions.", 11, secondary: true),
                confirmBtn,
            },
        };
        resetBtn.Flyout = confirmFlyout;

        var resetRow = new Grid { MinHeight = 40 };
        resetRow.Children.Add(resetBtn);
        var savedNote = Ui.Text($"Saved {Ui.Bytes(prefs.TotalBytesSaved)} so far", 10.5, secondary: true);
        savedNote.HorizontalAlignment = HorizontalAlignment.Right;
        resetRow.Children.Add(savedNote);

        panel.Children.Add(Section("\uE713", "System", null,
        [
            Row("Launch at login", Toggle(StartupEntry.IsEnabled, StartupEntry.Set), "Starts quietly in the tray when you sign in"),
            bugBtn,
            resetRow,
        ]));
    }

    // MARK: - Building blocks

    static StackPanel Section(string icon, string title, string? summary, IReadOnlyList<UIElement> rows) =>
        SectionWithSummaryNode(icon, title, summary is not null ? Ui.Text(summary, 10.5, secondary: true) : null, rows);

    static StackPanel SectionWithSummaryNode(string icon, string title, TextBlock? summaryNote, IReadOnlyList<UIElement> rows)
    {
        var body = new StackPanel();
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0) body.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)) });
            body.Children.Add(rows[i]);
        }
        var card = Ui.Card(body);
        card.Padding = new Thickness(12, 2, 12, 2);

        var heading = new Grid { Margin = new Thickness(4, 0, 4, 0) };
        heading.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { Ui.Icon(icon, 11, Ui.Secondary), Ui.Text(title, 11, semibold: true, secondary: true) },
        });
        if (summaryNote is not null)
        {
            summaryNote.HorizontalAlignment = HorizontalAlignment.Right;
            heading.Children.Add(summaryNote);
        }
        return new StackPanel { Spacing = 6, Children = { heading, card } };
    }

    static Grid Row(string label, FrameworkElement control, string? detail = null)
    {
        var row = new Grid { MinHeight = 40, ColumnSpacing = 12, Padding = new Thickness(0, detail is null ? 2 : 6, 0, detail is null ? 2 : 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text(label, 11.5, semibold: true) } };
        if (detail is not null)
        {
            var note = Ui.Text(detail, 10.5, secondary: true);
            note.TextWrapping = TextWrapping.Wrap;
            labels.Children.Add(note);
        }
        row.Children.Add(labels);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Right;
        if (control is not Panel) AutomationProperties.SetName(control, label);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }

    static Button ClickableRow(string title, string trailingGlyph, Action onClick)
    {
        var grid = new Grid { MinHeight = 38 };
        grid.Children.Add(Ui.Text(title, 11.5, semibold: false));
        var icon = Ui.Icon(trailingGlyph, 10.5, Ui.Secondary);
        icon.HorizontalAlignment = HorizontalAlignment.Right;
        grid.Children.Add(icon);

        var btn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    static Border Indented(UIElement child) => new() { Child = child, Padding = new Thickness(10, 0, 0, 0) };

    static StackPanel Stacked(string title, FrameworkElement? trailing, FrameworkElement content)
    {
        var header = new Grid();
        header.Children.Add(Ui.Text(title, 11.5, semibold: true));
        if (trailing is not null) { trailing.HorizontalAlignment = HorizontalAlignment.Right; header.Children.Add(trailing); }
        return new StackPanel { Spacing = 8, Padding = new Thickness(0, 10, 0, 10), Children = { header, content } };
    }

    static ToggleSwitch Toggle(bool value, Action<bool> set) => Ui.Toggle(value, set);

    static TextBox TextField(string value, string placeholder, Action<string> set, double width = 120)
    {
        var box = new TextBox { Text = value, PlaceholderText = placeholder, Width = width, FontSize = 11.5 };
        box.TextChanged += (_, _) => set(box.Text);
        return box;
    }

    static StackPanel FolderChooser(string? current, string emptyLabel, MainWindow window, Action<string?> set)
    {
        bool chosen = !string.IsNullOrEmpty(current);
        var label = Ui.Text(chosen ? System.IO.Path.GetFileName(current!.TrimEnd('\\')) is { Length: > 0 } name ? name : current! : emptyLabel, 10.5, secondary: true);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.MaxWidth = 140;
        if (chosen) ToolTipService.SetToolTip(label, current);
        var choose = new Button { Content = chosen ? "Change…" : "Choose…", FontSize = 11, Padding = new Thickness(8, 3, 8, 3) };
        AutomationProperties.SetName(choose, "Choose folder");
        choose.Click += async (_, _) =>
        {
            try { if (await window.PickFolderAsync() is string path) set(path); }
            catch (Exception ex) { window.RecordUiFailure("Folder picker", ex.Message); }
        };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { label, choose } };
        if (chosen)
        {
            var clear = Ui.IconButton("\uE711", "Clear");
            clear.Click += (_, _) => set(null);
            controls.Children.Add(clear);
        }
        return controls;
    }

    static StackPanel AccentPicker(AppState state, MainWindow window, Action rebuild)
    {
        var prefs = state.Prefs;
        var container = new StackPanel { Spacing = 8 };

        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };

        // Custom color swatch button first (like macOS)
        bool customSelected = prefs.Accent == "Custom";
        var customBtn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"], Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(2), BorderBrush = new SolidColorBrush(customSelected ? Colors.White : Colors.Transparent),
            Content = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(9),
                Background = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1),
                    GradientStops =
                    {
                        new GradientStop { Color = Color.FromArgb(255, 255, 45, 85), Offset = 0.0 },
                        new GradientStop { Color = Color.FromArgb(255, 255, 204, 0), Offset = 0.35 },
                        new GradientStop { Color = Color.FromArgb(255, 48, 209, 88), Offset = 0.65 },
                        new GradientStop { Color = Color.FromArgb(255, 88, 86, 214), Offset = 1.0 },
                    },
                },
                Child = new Ellipse { Width = 8, Height = 8, Fill = Ui.AccentBrush },
            },
        };
        AutomationProperties.SetName(customBtn, "Custom accent color");
        ToolTipService.SetToolTip(customBtn, "Custom color");
        customBtn.Click += (_, _) =>
        {
            state.UpdatePrefs(p => p with { Accent = "Custom" });
            window.ApplyAppearance(rebuild: true);
        };
        swatches.Children.Add(customBtn);

        foreach (var (name, color) in Ui.AccentPresets)
        {
            bool selected = prefs.Accent == name;
            var swatch = new Button
            {
                Style = (Style)Application.Current.Resources["Plain"], Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
                BorderThickness = new Thickness(2), BorderBrush = new SolidColorBrush(selected ? Colors.White : Colors.Transparent),
                Content = new Ellipse { Width = 18, Height = 18, Fill = new SolidColorBrush(color) },
            };
            AutomationProperties.SetName(swatch, $"{name} accent");
            ToolTipService.SetToolTip(swatch, name);
            swatch.Click += (_, _) => { state.UpdatePrefs(p => p with { Accent = name }); window.ApplyAppearance(rebuild: true); };
            swatches.Children.Add(swatch);
        }
        container.Children.Add(swatches);

        if (customSelected)
        {
            var customRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            customRow.Children.Add(Ui.Text("HEX", 10.5, semibold: true, secondary: true));

            var hex = new TextBox { Text = prefs.CustomAccentHex, PlaceholderText = "1A80FF", Width = 82, FontSize = 11.5, MaxLength = 7 };
            AutomationProperties.SetName(hex, "Custom accent HEX code");
            hex.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter || !Ui.TryParseHex(hex.Text, out Color _)) return;
                state.UpdatePrefs(p => p with { Accent = "Custom", CustomAccentHex = hex.Text.Trim().TrimStart('#').ToUpperInvariant() });
                window.ApplyAppearance(rebuild: true);
            };
            customRow.Children.Add(hex);

            // Native WinUI ColorPicker flyout button
            var pickerBtn = new Button
            {
                Style = (Style)Application.Current.Resources["Plain"],
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 5,
                    Children =
                    {
                        new Border { Width = 18, Height = 14, CornerRadius = new CornerRadius(3), Background = Ui.AccentBrush },
                        Ui.Icon("\uE790", 11, Ui.Secondary),
                    },
                },
            };
            var picker = new ColorPicker
            {
                Color = Ui.Accent,
                IsAlphaEnabled = false,
                IsColorSpectrumVisible = true,
                IsHexInputVisible = true,
            };
            var applyPicker = new Button { Content = "Apply", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
            var pickerFlyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Bottom,
                Content = new StackPanel { Children = { picker, applyPicker } },
            };
            applyPicker.Click += (_, _) =>
            {
                var c = picker.Color;
                string code = $"{c.R:X2}{c.G:X2}{c.B:X2}";
                pickerFlyout.Hide();
                state.UpdatePrefs(p => p with { Accent = "Custom", CustomAccentHex = code });
                window.ApplyAppearance(rebuild: true);
            };
            pickerBtn.Flyout = pickerFlyout;
            ToolTipService.SetToolTip(pickerBtn, "Open color wheel");
            customRow.Children.Add(pickerBtn);

            // Quick popular HEX swatches
            var quick = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(6, 0, 0, 0) };
            foreach (var quickHex in new[] { "FF2D55", "5856D6", "00C7BE", "30D158", "FF9500" })
            {
                if (!Ui.TryParseHex(quickHex, out var qColor)) continue;
                var dot = new Button
                {
                    Style = (Style)Application.Current.Resources["Plain"],
                    Width = 18, Height = 18, CornerRadius = new CornerRadius(9),
                    Content = new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(qColor) },
                };
                ToolTipService.SetToolTip(dot, $"#{quickHex}");
                dot.Click += (_, _) =>
                {
                    state.UpdatePrefs(p => p with { Accent = "Custom", CustomAccentHex = quickHex });
                    window.ApplyAppearance(rebuild: true);
                };
                quick.Children.Add(dot);
            }
            customRow.Children.Add(quick);
            container.Children.Add(customRow);
        }

        return container;
    }
}
