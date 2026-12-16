using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using SqueezeBar.Core;
using SqueezeBar.Media;
using Windows.System;
using Windows.UI;

namespace SqueezeBar;

enum FormatCategory { Images, Video, Audio, Pdf }

/// <summary>
/// Matches the macOS v1.2.6 Activity layout: a persistent 4-segment media category capsule bar
/// (Images / Video / Audio / PDF) with smooth Translation gliding (when Performance Mode is off),
/// toggling a collapsible settings deck with a persistent Saved Profiles bar at the top.
/// </summary>
sealed class FormatDeck
{
    readonly Grid _categoryContainer;
    readonly Border _categoryGlider;
    readonly Grid _categoryBar;
    readonly Border _drawer;
    readonly AppState _state;

    FormatCategory _active = FormatCategory.Images;
    bool _expanded = true;
    bool _creatingProfile;
    bool _renamingProfile;
    string _profileNameDraft = "";
    bool _hasCategoryGlided;
    double _prevCategoryWidth;
    bool _lastProfileDirty;

    readonly List<(FormatCategory Category, Button Button, TextBlock Label, FontIcon Chevron)> _categoryItems = [];
    Border? _profileHeaderHost;
    Border? _categoryContentHost;

    CompressionConfiguration Config => _state.Config;

    public FormatDeck(Grid categoryContainer, Border categoryGlider, Grid categoryBar, Border drawer, AppState state)
    {
        (_categoryContainer, _categoryGlider, _categoryBar, _drawer, _state) = (categoryContainer, categoryGlider, categoryBar, drawer, state);
        ElementCompositionPreview.SetIsTranslationEnabled(_categoryGlider, true);
        BuildCategoryButtonsOnce();
        _categoryContainer.SizeChanged += (_, _) => SyncCategoryGlider(animate: false);
        _categoryContainer.Loaded += (_, _) => SyncCategoryGlider(animate: false);
    }

    static (string Icon, string Title) Info(FormatCategory category) => category switch
    {
        FormatCategory.Images => ("\uEB9F", "Images"),
        FormatCategory.Video => ("\uE714", "Video"),
        FormatCategory.Audio => ("\uE8D6", "Audio"),
        _ => ("\uE8A5", "PDF"),
    };

    public void Refresh()
    {
        UpdateCategoryVisuals(animateGlider: false);
        BuildDrawerFull();
    }

    void Set(Func<CompressionConfiguration, CompressionConfiguration> change, bool debounced = false)
    {
        _state.Update(change, debounced);
        if (_state.HasUnsavedProfileChanges != _lastProfileDirty) RefreshProfileHeader();
    }

    void RefreshProfileHeader()
    {
        _lastProfileDirty = _state.HasUnsavedProfileChanges;
        if (_profileHeaderHost is not null) _profileHeaderHost.Child = BuildProfileHeaderAndEditor();
    }

    // MARK: - Persistent 4-Segment Media Category Bar (never rebuilt on click!)

    void BuildCategoryButtonsOnce()
    {
        _categoryBar.Children.Clear();
        _categoryItems.Clear();
        FormatCategory[] categories = [FormatCategory.Images, FormatCategory.Video, FormatCategory.Audio, FormatCategory.Pdf];

        for (int i = 0; i < categories.Length; i++)
        {
            var category = categories[i];
            var (_, title) = Info(category);

            var label = new TextBlock
            {
                Text = title,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var chevron = Ui.Icon("\uE70E", 7.5);
            chevron.Opacity = 0.75;
            chevron.VerticalAlignment = VerticalAlignment.Center;

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { label, chevron },
            };

            var button = new Button
            {
                Style = (Style)Application.Current.Resources["Plain"],
                Content = content,
                MinHeight = 26,
                CornerRadius = new CornerRadius(13),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(button, $"{title} settings");
            Ui.AttachBounce(button, hover: 1.025f, press: 0.94f);

            button.Click += (_, _) =>
            {
                bool switched = _active != category;
                if (!switched) _expanded = !_expanded;
                else { _active = category; _expanded = true; }
                UpdateCategoryVisuals(animateGlider: switched);
                if (!_expanded || _categoryContentHost is null) BuildDrawerFull();
                else _categoryContentHost.Child = BuildCategoryControls();
            };

            Grid.SetColumn(button, i);
            _categoryBar.Children.Add(button);
            _categoryItems.Add((category, button, label, chevron));
        }
    }

    void UpdateCategoryVisuals(bool animateGlider)
    {
        bool animated = Ui.AnimationsEnabled;
        foreach (var (category, button, label, chevron) in _categoryItems)
        {
            bool selected = _active == category;
            var (_, title) = Info(category);

            label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
            chevron.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            chevron.Glyph = _expanded ? "\uE70E" : "\uE70D";

            button.Background = new SolidColorBrush(!animated && selected ? Color.FromArgb(41, 255, 255, 255) : Colors.Transparent);
            button.BorderBrush = new SolidColorBrush(!animated && selected ? Color.FromArgb(56, 255, 255, 255) : Colors.Transparent);
            button.Foreground = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(165, 255, 255, 255));
            ToolTipService.SetToolTip(button, selected ? (_expanded ? $"Collapse {title} settings" : $"Expand {title} settings") : $"Show {title} settings");
        }

        if (animated)
        {
            _categoryGlider.Visibility = Visibility.Visible;
            SyncCategoryGlider(animate: animateGlider);
        }
        else
        {
            _categoryGlider.Visibility = Visibility.Collapsed;
            _hasCategoryGlided = false;
        }
    }

    void SyncCategoryGlider(bool animate)
    {
        if (!Ui.AnimationsEnabled) return;
        int idx = (int)_active;
        if (idx < 0 || idx >= _categoryItems.Count) return;
        Ui.GlideTo(_categoryGlider, _categoryItems[idx].Button, _categoryContainer, ref _hasCategoryGlided, ref _prevCategoryWidth, animate);
    }

    // MARK: - Drawer

    void BuildDrawerFull()
    {
        if (!_expanded)
        {
            _drawer.Visibility = Visibility.Collapsed;
            _drawer.Child = null;
            _profileHeaderHost = null;
            _categoryContentHost = null;
            return;
        }

        _profileHeaderHost = new Border { Child = BuildProfileHeaderAndEditor() };
        var profileChips = BuildProfileChipsBar();
        var profileSection = new StackPanel { Spacing = 7, Children = { _profileHeaderHost, profileChips } };

        _categoryContentHost = new Border { Child = BuildCategoryControls() };

        var body = new StackPanel
        {
            Children =
            {
                profileSection,
                new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8), Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)) },
                _categoryContentHost,
            },
        };

        _drawer.Child = body;
        _drawer.Visibility = Visibility.Visible;
    }

    UIElement BuildCategoryControls()
    {
        var sections = new List<UIElement>();

        switch (_active)
        {
            case FormatCategory.Images:
                sections.Add(SliderSection("\uEB9F", "Image Quality", Config.ImageQuality, 0.30, null,
                    v => Set(c => c with { ImageQuality = v }, debounced: true)));
                sections.Add(SliderSection("\uE740", "Resolution Scale", Config.ImageResolutionScale, 0.25, ScalePresets,
                    v => Set(c => c with { ImageResolutionScale = v }, debounced: true), scale: true));
                var formats = new List<(ImageFormatPolicy, string)>
                {
                    (ImageFormatPolicy.PreserveOriginal, "Orig"),
                    (ImageFormatPolicy.JpegStandard, "JPEG"),
                    (ImageFormatPolicy.PngLossless, "PNG"),
                };
                if (Compressors.CanEncodeImage("webp")) formats.Add((ImageFormatPolicy.WebpModern, "WebP"));
                if (Compressors.CanEncodeImage("avif")) formats.Add((ImageFormatPolicy.AvifModern, "AVIF"));
                if (Compressors.CanEncodeImage("heic")) formats.Insert(1, (ImageFormatPolicy.HeicModern, "HEIC"));
                var formatSelected = formats.Select(f => ImageFormatName(f.Item1)).ToList();
                sections.Add(PillSection("\uE8AB", "Format Target", ImageFormatName(Config.ImageFormatPolicy), formats,
                    v => Config.ImageFormatPolicy == v, v => Set(c => c with { ImageFormatPolicy = v }),
                    expandSelected: true, selectedLabels: formatSelected));
                break;

            case FormatCategory.Video:
                sections.Add(SliderSection("\uE714", "Video Bitrate", Config.VideoQuality, 0.30, null,
                    v => Set(c => c with { VideoQuality = v }, debounced: true), videoBitrateLabel: true));
                sections.Add(SliderSection("\uE740", "Resolution Scale", Config.VideoResolutionScale, 0.25, ScalePresets,
                    v => Set(c => c with { VideoResolutionScale = v }, debounced: true), scale: true));
                (VideoFramerateOption, string)[] fpsOptions =
                [
                    (VideoFramerateOption.Original, "Orig"), (VideoFramerateOption.Fps60, "60"), (VideoFramerateOption.Fps50, "50"),
                    (VideoFramerateOption.Fps30, "30"), (VideoFramerateOption.Fps25, "25"), (VideoFramerateOption.Fps24, "24"),
                    (VideoFramerateOption.Fps15, "15"), (VideoFramerateOption.Fps12, "12"),
                ];
                var fpsSelected = fpsOptions.Select(f => f.Item1 == VideoFramerateOption.Original ? "Original" : $"{(int)f.Item1} FPS").ToList();
                sections.Add(PillSection("\uEC4A", "Framerate (FPS)", null, fpsOptions,
                    v => Config.VideoFramerate == v, v => Set(c => c with { VideoFramerate = v }),
                    expandSelected: true, selectedLabels: fpsSelected));

                // Keep GIF Framerate inside the visual tree and toggle its Visibility in place so Video Codec pill bar never snaps!
                var gifSection = new StackPanel
                {
                    Visibility = Config.VideoCodec == VideoCodecPreference.Gif ? Visibility.Visible : Visibility.Collapsed,
                    Children =
                    {
                        new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8), Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)) },
                        PillSection("\uE8AB", "GIF Framerate", "Long edge capped at 640 px",
                            [(GifFramerateOption.Full, "Full FPS"), (GifFramerateOption.Smooth24, "24 FPS"), (GifFramerateOption.Half15, "15 FPS"), (GifFramerateOption.Compact10, "10 FPS")],
                            v => Config.GifFramerate == v, v => Set(c => c with { GifFramerate = v })),
                    },
                };

                var codecs = new List<(VideoCodecPreference, string)> { (VideoCodecPreference.Hevc, "HEVC"), (VideoCodecPreference.H264, "H.264") };
                if (Ffmpeg.IsAvailable) codecs.Add((VideoCodecPreference.Gif, "GIF"));
                var codecSelected = codecs.Select(c => c.Item1 switch { VideoCodecPreference.H264 => "H.264 / AVC", VideoCodecPreference.Gif => "Animated GIF", _ => "HEVC / H.265" }).ToList();
                var codecBlock = new StackPanel
                {
                    Children =
                    {
                        PillSection("\uE8AB", "Format / Codec", null, codecs,
                            v => Config.VideoCodec == v, v =>
                            {
                                Set(c => c with { VideoCodec = v });
                                gifSection.Visibility = v == VideoCodecPreference.Gif ? Visibility.Visible : Visibility.Collapsed;
                            },
                            expandSelected: true, selectedLabels: codecSelected),
                        gifSection,
                    },
                };
                sections.Add(codecBlock);

                sections.Add(ToggleRow("Mute / Remove Audio Track", "Drops the sound for a smaller file", Config.VideoRemoveAudio,
                    v => Set(c => c with { VideoRemoveAudio = v })));
                break;

            case FormatCategory.Audio:
                var bitrates = Enum.GetValues<AudioBitratePreference>().Select(b => (b, $"{(int)b / 1000}")).ToList();
                var bitrateSelected = bitrates.Select(b => $"{(int)b.b / 1000} kbps").ToList();
                sections.Add(PillSection("\uE8D6", "Audio Bitrate", $"{(int)Config.AudioBitrate / 1000} kbps", bitrates,
                    v => Config.AudioBitrate == v, v => Set(c => c with { AudioBitrate = v }),
                    expandSelected: true, selectedLabels: bitrateSelected));
                break;

            case FormatCategory.Pdf:
                (PdfDpiOption, string)[] dpis = [(PdfDpiOption.Dpi72, "72"), (PdfDpiOption.Dpi150, "150"), (PdfDpiOption.Dpi200, "200"), (PdfDpiOption.Dpi300, "300")];
                string[] dpiSelected = ["72 Compact", "150 Screen", "200 Standard", "300 Print"];
                sections.Add(PillSection("\uE8A5", "Resolution", $"{(int)Config.PdfDpi} DPI", dpis,
                    v => Config.PdfDpi == v, v => Set(c => c with { PdfDpi = v }),
                    expandSelected: true, selectedLabels: dpiSelected, summaryFormatter: v => $"{(int)v} DPI"));
                sections.Add(SliderSection("\uEB9F", "Image Quality", Config.PdfImageQuality, 0.30, null,
                    v => Set(c => c with { PdfImageQuality = v }, debounced: true)));
                sections.Add(ToggleRow("Convert to Grayscale (B&W)", "Converts scans & images to monochrome for extra reduction", Config.PdfGrayscale,
                    v => Set(c => c with { PdfGrayscale = v })));
                sections.Add(ToggleRow("Strip Document Metadata", "Removes author and title properties when rewriting", Config.PdfStripMetadata,
                    v => Set(c => c with { PdfStripMetadata = v })));
                break;
        }

        var body = new StackPanel();
        for (int i = 0; i < sections.Count; i++)
        {
            if (i > 0)
                body.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8), Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)) });
            body.Children.Add(sections[i]);
        }
        return body;
    }

    // MARK: - Persistent Saved Profiles Bar (glides smoothly without rebuilding on selection!)

    ScrollViewer BuildProfileChipsBar()
    {
        var bar = new Ui.PillBar<Guid>(
            _state.Profiles.Select(p => (p.Id, p.Name)).ToList(),
            id => _state.ActiveProfile?.Id == id,
            id =>
            {
                _creatingProfile = _renamingProfile = false;
                _state.SelectProfile(id);
                RefreshProfileHeader();
                if (_categoryContentHost is not null) _categoryContentHost.Child = BuildCategoryControls();
            },
            horizontalAutoWidth: true);

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = bar.View,
        };
    }

    UIElement BuildProfileHeaderAndEditor()
    {
        var active = _state.ActiveProfile;
        var activeName = active?.Name ?? "Profile";
        bool dirty = _state.HasUnsavedProfileChanges;

        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Ui.Icon("\uE9E9", 10.5));
        left.Children.Add(Ui.Text("Profile", 11, semibold: true));
        if (dirty) left.Children.Add(Ui.Text("Edited", 10, secondary: true));
        header.Children.Add(left);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (dirty)
        {
            var saveText = Ui.Text("Save", 10, semibold: true);
            saveText.Foreground = Ui.AccentBrush;
            var saveBtn = new Button
            {
                Style = (Style)Application.Current.Resources["Plain"],
                Content = saveText,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Background = new SolidColorBrush(Color.FromArgb(40, Ui.Accent.R, Ui.Accent.G, Ui.Accent.B)),
            };
            AutomationProperties.SetName(saveBtn, $"Save current settings to {activeName}");
            ToolTipService.SetToolTip(saveBtn, $"Save current settings to \"{activeName}\"");
            saveBtn.Click += (_, _) => { _state.UpdateActiveProfile(); RefreshProfileHeader(); };
            Ui.AttachBounce(saveBtn);
            actions.Children.Add(saveBtn);
        }

        var addBtn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
            Content = Ui.Icon("\uE710", 9.5, Ui.Secondary),
        };
        AutomationProperties.SetName(addBtn, "New profile");
        ToolTipService.SetToolTip(addBtn, "Save current settings as a new profile");
        addBtn.Click += (_, _) =>
        {
            _profileNameDraft = "";
            _renamingProfile = false;
            _creatingProfile = !_creatingProfile;
            RefreshProfileHeader();
        };
        Ui.AttachBounce(addBtn, hover: 1.06f, press: 0.90f);
        actions.Children.Add(addBtn);

        var menuBtn = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
            Content = Ui.Icon("\uE712", 10.5, Ui.Secondary),
        };
        AutomationProperties.SetName(menuBtn, "Manage profiles");
        ToolTipService.SetToolTip(menuBtn, "Manage profiles");
        Ui.AttachBounce(menuBtn, hover: 1.06f, press: 0.90f);

        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        if (dirty && active is not null)
        {
            var updateItem = new MenuFlyoutItem { Text = $"Update \"{activeName}\"" };
            updateItem.Click += (_, _) => { _state.UpdateActiveProfile(); RefreshProfileHeader(); };
            flyout.Items.Add(updateItem);
        }
        var newItem = new MenuFlyoutItem { Text = "New Profile from Current…" };
        newItem.Click += (_, _) => { _profileNameDraft = ""; _renamingProfile = false; _creatingProfile = true; RefreshProfileHeader(); };
        flyout.Items.Add(newItem);
        if (active is not null)
        {
            var renameItem = new MenuFlyoutItem { Text = $"Rename \"{active.Name}\"…" };
            renameItem.Click += (_, _) => { _profileNameDraft = active.Name; _creatingProfile = false; _renamingProfile = true; RefreshProfileHeader(); };
            flyout.Items.Add(renameItem);
            if (_state.Profiles.Count > 1)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                var deleteItem = new MenuFlyoutItem { Text = $"Delete \"{active.Name}\"" };
                deleteItem.Click += (_, _) => { _state.DeleteProfile(active.Id); BuildDrawerFull(); };
                flyout.Items.Add(deleteItem);
            }
        }
        menuBtn.Flyout = flyout;
        actions.Children.Add(menuBtn);

        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);

        var panel = new StackPanel { Spacing = 7, Children = { header } };
        if (_creatingProfile || _renamingProfile) panel.Children.Add(BuildProfileEditorBar());
        return panel;
    }

    UIElement BuildProfileEditorBar()
    {
        var box = new TextBox
        {
            Text = _profileNameDraft,
            PlaceholderText = _renamingProfile ? "Rename profile" : "New profile name",
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        box.TextChanged += (_, _) => _profileNameDraft = box.Text;

        void Commit()
        {
            if (_renamingProfile && _state.ActiveProfile is { } active)
                _state.RenameProfile(active.Id, _profileNameDraft);
            else
                _state.SaveNewProfile(_profileNameDraft);
            _creatingProfile = _renamingProfile = false;
            _profileNameDraft = "";
            BuildDrawerFull();
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { e.Handled = true; Commit(); }
            else if (e.Key == VirtualKey.Escape) { e.Handled = true; _creatingProfile = _renamingProfile = false; RefreshProfileHeader(); }
        };

        var saveText = Ui.Text(_renamingProfile ? "Rename" : "Save", 11, semibold: true);
        saveText.Foreground = Ui.OnAccent;
        var save = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = saveText,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            Background = Ui.AccentBrush,
        };
        save.Click += (_, _) => Commit();
        Ui.AttachBounce(save);

        var cancel = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Content = Ui.Text("Cancel", 11, secondary: true),
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(8),
        };
        cancel.Click += (_, _) => { _creatingProfile = _renamingProfile = false; RefreshProfileHeader(); };

        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(box);
        Grid.SetColumn(save, 1); row.Children.Add(save);
        Grid.SetColumn(cancel, 2); row.Children.Add(cancel);

        return new Border
        {
            Child = row,
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(Ui.ScaleAlpha(64), 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(1),
        };
    }

    // MARK: - Controls

    static readonly (double, string)[] ScalePresets = [(0.25, "25%"), (0.50, "50%"), (0.75, "75%"), (1.0, "Original")];

    static string ImageFormatName(ImageFormatPolicy policy) => policy switch
    {
        ImageFormatPolicy.HeicModern => "HEIC",
        ImageFormatPolicy.PngLossless => "PNG",
        ImageFormatPolicy.JpegStandard => "JPEG",
        ImageFormatPolicy.WebpModern => "WebP",
        ImageFormatPolicy.AvifModern => "AVIF",
        _ => "Original",
    };

    static Grid SectionHeader(string icon, string title, TextBlock? value)
    {
        var header = new Grid();
        header.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { Ui.Icon(icon, 10.5), Ui.Text(title, 11, semibold: true) } });
        if (value is not null) { value.HorizontalAlignment = HorizontalAlignment.Right; header.Children.Add(value); }
        return header;
    }

    static UIElement SliderSection(string icon, string title, double current, double minimum, (double, string)[]? presets, Action<double> set, bool scale = false, bool videoBitrateLabel = false)
    {
        string Label(double v) =>
            videoBitrateLabel ? $"{v * 90:0}% of source"
            : scale && v >= 0.99 ? "Original (100%)"
            : scale ? $"{v * 100:0}% Scale"
            : $"{v * 100:0}%";
        static bool Near(double a, double b) => Math.Abs(a - b) < 0.01;

        var value = Ui.Text(Label(current), 10.5, semibold: true);
        value.Foreground = Ui.AccentBrush;
        var slider = new Slider { Minimum = minimum * 100, Maximum = 100, StepFrequency = 5, Value = current * 100, Foreground = Ui.AccentBrush, IsThumbToolTipEnabled = false };
        AutomationProperties.SetName(slider, title);

        Ui.PillBar<double>? pills = presets is not null
            ? new Ui.PillBar<double>(presets, v => Near(v, slider.Value / 100), v => slider.Value = v * 100)
            : null;

        slider.ValueChanged += (_, e) =>
        {
            double v = e.NewValue / 100;
            value.Text = Label(v);
            pills?.Select(p => Near(p, v), animate: true);
            set(v);
        };

        var panel = new StackPanel { Spacing = 6, Children = { SectionHeader(icon, title, value), slider } };
        if (pills is not null) panel.Children.Add(pills.View);
        return panel;
    }

    static StackPanel PillSection<T>(
        string icon,
        string title,
        string? summary,
        IReadOnlyList<(T, string)> options,
        Func<T, bool> isSelected,
        Action<T> onPick,
        bool expandSelected = false,
        IReadOnlyList<string?>? selectedLabels = null,
        Func<T, string>? summaryFormatter = null)
    {
        TextBlock? value = null;
        if (summary is not null) { value = Ui.Text(summary, 10.5, semibold: true); value.Foreground = Ui.AccentBrush; }
        var bar = new Ui.PillBar<T>(options, isSelected, v =>
        {
            onPick(v);
            if (value is not null)
            {
                if (summaryFormatter is not null) value.Text = summaryFormatter(v);
                else if (selectedLabels is not null)
                {
                    for (int i = 0; i < options.Count; i++)
                    {
                        if (EqualityComparer<T>.Default.Equals(options[i].Item1, v))
                        {
                            value.Text = selectedLabels[i] ?? options[i].Item2;
                            break;
                        }
                    }
                }
            }
        }, expandSelected: expandSelected, selectedLabels: selectedLabels);

        return new StackPanel
        {
            Spacing = 7,
            Children = { SectionHeader(icon, title, value), bar.View },
        };
    }

    static Grid ToggleRow(string title, string subtitle, bool value, Action<bool> set)
    {
        var toggle = Ui.Toggle(value, set, title);
        var detail = Ui.Text(subtitle, 10.5, secondary: true);
        detail.TextWrapping = TextWrapping.Wrap;
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text(title, 11.5, semibold: true), detail } });
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        return row;
    }
}
