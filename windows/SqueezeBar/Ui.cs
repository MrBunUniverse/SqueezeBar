using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace SqueezeBar;

/// <summary>
/// Small builders and unified Composition spring animations (disabled when Performance Mode is ON).
/// Note: WinUI Composition SpringVector3Animation.Period is the oscillation period (default 50ms),
/// NOT total duration. Keeping Period in 35-65ms gives crisp ~180-240ms macOS-like springs.
/// Gliders always animate "Translation" (never "Offset") so XAML layout passes never fight them.
/// </summary>
static class Ui
{
    public static readonly (string Name, Color Color)[] AccentPresets =
    [
        ("Blue", Color.FromArgb(255, 26, 128, 255)), ("Purple", Color.FromArgb(255, 166, 82, 224)), ("Pink", Color.FromArgb(255, 250, 82, 148)),
        ("Red", Color.FromArgb(255, 242, 71, 71)), ("Orange", Color.FromArgb(255, 250, 140, 46)), ("Yellow", Color.FromArgb(255, 250, 199, 31)),
        ("Green", Color.FromArgb(255, 82, 209, 107)), ("Graphite", Color.FromArgb(255, 148, 153, 163)),
    ];

    // Unified spring timings across the entire app
    static readonly TimeSpan PressPeriod = TimeSpan.FromMilliseconds(35);
    static readonly TimeSpan BouncePeriod = TimeSpan.FromMilliseconds(55);
    static readonly TimeSpan GlidePeriod = TimeSpan.FromMilliseconds(60);
    static readonly TimeSpan BreathPeriod = TimeSpan.FromMilliseconds(56);

    static readonly ConditionalWeakTable<FrameworkElement, object> BounceAttached = new();

    public static Color Accent { get; private set; } = AccentPresets[0].Color;
    public static bool AnimationsEnabled { get; private set; }
    public static double SurfaceFactor { get; private set; } = 1.0;

    static SolidColorBrush? _cachedAccentBrush;
    static SolidColorBrush? _cachedOnAccentBrush;

    /// <summary>Text on top of the accent: dark on light accents such as yellow.</summary>
    public static Brush OnAccent => _cachedOnAccentBrush ??= new SolidColorBrush(
        (Accent.R * 299 + Accent.G * 587 + Accent.B * 114) / 1000 > 170 ? Color.FromArgb(255, 20, 20, 22) : Colors.White);

    public static bool TryParseHex(string hex, out Color color)
    {
        hex = hex.Trim().TrimStart('#');
        color = default;
        if (hex.Length != 6 || !int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int rgb)) return false;
        color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    public static void SetAccent(AppPreferences prefs)
    {
        var preset = Array.Find(AccentPresets, a => a.Name == prefs.Accent);
        var nextAccent = prefs.Accent == "Custom" && TryParseHex(prefs.CustomAccentHex, out var custom) ? custom
            : preset.Name is null ? AccentPresets[0].Color : preset.Color;
        if (nextAccent != Accent || _cachedAccentBrush is null)
        {
            Accent = nextAccent;
            _cachedAccentBrush = new SolidColorBrush(Accent);
            _cachedOnAccentBrush = new SolidColorBrush(
                (Accent.R * 299 + Accent.G * 587 + Accent.B * 114) / 1000 > 170 ? Color.FromArgb(255, 20, 20, 22) : Colors.White);
        }
        AnimationsEnabled = !prefs.PerformanceMode;
        SurfaceFactor = 1.0 - Math.Clamp(prefs.AppTransparency, 0.0, 1.0) * 0.62;
    }

    public static byte ScaleAlpha(byte baseAlpha) => (byte)Math.Clamp((int)Math.Round(baseAlpha * SurfaceFactor), 2, 255);

    public static Brush Secondary => (Brush)Application.Current.Resources["Secondary"];
    public static Brush AccentBrush => _cachedAccentBrush ??= new SolidColorBrush(Accent);
    static Style Plain => (Style)Application.Current.Resources["Plain"];

    public static FontIcon Icon(string glyph, double size, Brush? brush = null)
    {
        var icon = new FontIcon { FontFamily = (FontFamily)Application.Current.Resources["Icons"], Glyph = glyph, FontSize = size };
        if (brush is not null) icon.Foreground = brush;
        return icon;
    }

    /// <summary>Unified Composition spring scale (resets immediately to 1.0 in Performance Mode).</summary>
    public static void SpringScale(FrameworkElement element, float scaleX, float scaleY, TimeSpan? period = null, float damping = 0.64f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (!AnimationsEnabled)
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        double w = element.ActualWidth, h = element.ActualHeight;
        if (w <= 0 || h <= 0) return;
        visual.CenterPoint = new Vector3((float)(w / 2), (float)(h / 2), 0);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = new Vector3(scaleX, scaleY, 1f);
        spring.DampingRatio = damping;
        spring.Period = period ?? BouncePeriod;
        visual.StartAnimation("Scale", spring);
    }

    /// <summary>Slides a glider Border cleanly via Translation + elastic grow/shrink breath without fighting XAML layout.</summary>
    public static void GlideTo(Border glider, FrameworkElement target, FrameworkElement container, ref bool hasGlided, ref double prevWidth, bool animate)
    {
        if (!AnimationsEnabled) return;
        if (target.ActualWidth <= 0 || target.ActualHeight <= 0 || container.ActualWidth <= 0) return;

        ElementCompositionPreview.SetIsTranslationEnabled(glider, true);
        var pt = target.TransformToVisual(container).TransformPoint(new Windows.Foundation.Point(0, 0));
        double targetW = target.ActualWidth;
        double targetH = target.ActualHeight;
        var visual = ElementCompositionPreview.GetElementVisual(glider);
        var compositor = visual.Compositor;

        glider.Width = targetW;
        glider.Height = targetH;
        visual.CenterPoint = new Vector3((float)(targetW / 2), (float)(targetH / 2), 0);

        if (!animate || !hasGlided)
        {
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Properties.InsertVector3("Translation", new Vector3((float)pt.X, (float)pt.Y, 0));
            visual.Scale = Vector3.One;
            hasGlided = true;
            prevWidth = targetW;
            return;
        }

        // Smooth Translation spring
        var move = compositor.CreateSpringVector3Animation();
        move.FinalValue = new Vector3((float)pt.X, (float)pt.Y, 0);
        move.DampingRatio = 0.74f;
        move.Period = GlidePeriod;
        visual.StartAnimation("Translation", move);

        // Smooth pill grow/shrink width ratio + subtle vertical breath
        float startScaleX = prevWidth > 1 ? Math.Clamp((float)(prevWidth / targetW), 0.52f, 1.65f) : 1.0f;
        if (Math.Abs(startScaleX - 1f) < 0.04f) startScaleX = 1.06f;
        visual.Scale = new Vector3(startScaleX, 0.88f, 1f);

        var scale = compositor.CreateSpringVector3Animation();
        scale.FinalValue = Vector3.One;
        scale.DampingRatio = 0.64f;
        scale.Period = BreathPeriod;
        visual.StartAnimation("Scale", scale);

        prevWidth = targetW;
    }

    /// <summary>Attaches uniform tactile hover lift + press squish + spring bounce (idempotent; inactive in Performance Mode).</summary>
    public static T AttachBounce<T>(T element, float hover = 1.03f, float press = 0.94f) where T : FrameworkElement
    {
        if (BounceAttached.TryGetValue(element, out _)) return element;
        BounceAttached.Add(element, new object());

        bool pointerOver = false;
        element.PointerEntered += (_, _) =>
        {
            pointerOver = true;
            if (!AnimationsEnabled) return;
            SpringScale(element, hover, hover, BouncePeriod, 0.68f);
        };
        element.PointerExited += (_, _) =>
        {
            pointerOver = false;
            SpringScale(element, 1f, 1f, BouncePeriod, 0.64f);
        };
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            if (!AnimationsEnabled) return;
            SpringScale(element, press, press, PressPeriod, 0.85f);
        }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            if (!AnimationsEnabled) return;
            float target = pointerOver ? hover : 1f;
            SpringScale(element, target, target, BouncePeriod, 0.56f);
        }), handledEventsToo: true);
        element.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            pointerOver = false;
            if (!AnimationsEnabled) return;
            SpringScale(element, 1f, 1f, BouncePeriod, 0.68f);
        }), handledEventsToo: true);
        return element;
    }

    /// <summary>
    /// A row of capsule choices with one selected.
    /// In Performance Mode (default): flat instant static pills.
    /// When Performance Mode is OFF: selected pill grows wider (when <paramref name="expandSelected"/> is set),
    /// bounces uniformly on hover/press, and a unified Composition spring glider slides via Translation.
    /// </summary>
    public sealed class PillBar<T>
    {
        readonly List<(T Value, Button Button, TextBlock Text, string Label, string? SelectedLabel, ColumnDefinition Col)> _pills = [];
        readonly Grid _grid = new() { ColumnSpacing = 4 };
        readonly Border _glider;
        readonly bool _expandSelected;
        int _selectedIndex = -1;
        bool _hasGlided;
        double _prevGliderWidth;

        public Grid View { get; } = new();

        public PillBar(
            IReadOnlyList<(T Value, string Label)> options,
            Func<T, bool> isSelected,
            Action<T> onPick,
            bool expandSelected = false,
            IReadOnlyList<string?>? selectedLabels = null,
            bool horizontalAutoWidth = false)
        {
            _expandSelected = expandSelected;
            _glider = new Border
            {
                CornerRadius = new CornerRadius(13),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Background = new SolidColorBrush(Accent),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Visibility = Visibility.Collapsed,
            };
            ElementCompositionPreview.SetIsTranslationEnabled(_glider, true);

            View.Children.Add(_glider);
            View.Children.Add(_grid);

            for (int i = 0; i < options.Count; i++)
            {
                var (value, label) = options[i];
                string? selLabel = selectedLabels is not null && i < selectedLabels.Count ? selectedLabels[i] : null;
                var col = new ColumnDefinition
                {
                    Width = horizontalAutoWidth ? GridLength.Auto : new GridLength(label.Length + 4, GridUnitType.Star),
                };
                _grid.ColumnDefinitions.Add(col);

                var text = new TextBlock { Text = label, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                var button = new Button
                {
                    Style = Plain, Content = text, MinHeight = 26, CornerRadius = new CornerRadius(13),
                    Padding = new Thickness(horizontalAutoWidth ? 10 : 5, 0, horizontalAutoWidth ? 10 : 5, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(1),
                };
                AutomationProperties.SetName(button, selLabel ?? label);
                AttachBounce(button, hover: 1.025f, press: 0.94f);

                int idx = i;
                button.Click += (_, _) =>
                {
                    onPick(value);
                    Select(isSelected, animate: true);
                };
                Grid.SetColumn(button, idx);
                _grid.Children.Add(button);
                _pills.Add((value, button, text, label, selLabel, col));
            }

            View.SizeChanged += (_, _) => SyncGlider(animate: false);
            View.Loaded += (_, _) => SyncGlider(animate: false);
            Select(isSelected, animate: false);
        }

        public void Select(Func<T, bool> isSelected, bool animate = false)
        {
            bool animated = AnimationsEnabled;
            int nextIndex = -1;
            for (int i = 0; i < _pills.Count; i++)
            {
                if (isSelected(_pills[i].Value)) { nextIndex = i; break; }
            }

            for (int i = 0; i < _pills.Count; i++)
            {
                var (_, button, text, label, selLabel, col) = _pills[i];
                bool selected = i == nextIndex;

                if (_expandSelected)
                {
                    text.Text = selected && selLabel is not null ? selLabel : label;
                    col.Width = new GridLength(selected ? 1.85 : 1.0, GridUnitType.Star);
                }

                if (animated && nextIndex >= 0)
                {
                    button.Background = new SolidColorBrush(selected ? Colors.Transparent : Color.FromArgb(ScaleAlpha(15), 255, 255, 255));
                    button.BorderBrush = new SolidColorBrush(selected ? Colors.Transparent : Color.FromArgb(ScaleAlpha(18), 255, 255, 255));
                }
                else
                {
                    button.Background = new SolidColorBrush(selected ? Accent : Color.FromArgb(ScaleAlpha(15), 255, 255, 255));
                    button.BorderBrush = new SolidColorBrush(selected ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(ScaleAlpha(18), 255, 255, 255));
                }

                button.Foreground = selected ? OnAccent : Secondary;
                button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
            }

            bool moved = _selectedIndex != nextIndex;
            _selectedIndex = nextIndex;
            if (animated && nextIndex >= 0)
            {
                _glider.Visibility = Visibility.Visible;
                _glider.Background = new SolidColorBrush(Accent);
                if (!moved && _hasGlided) return; // keep any in-flight glide alive (e.g. when a Slider.ValueChanged already triggered Select)
                if (animate && moved && _expandSelected)
                {
                    _grid.UpdateLayout();
                    SyncGlider(animate: true);
                }
                else
                {
                    SyncGlider(animate: animate && moved);
                }
            }
            else
            {
                _glider.Visibility = Visibility.Collapsed;
                _hasGlided = false;
            }
        }

        void SyncGlider(bool animate)
        {
            if (!AnimationsEnabled || _selectedIndex < 0 || _selectedIndex >= _pills.Count) return;
            GlideTo(_glider, _pills[_selectedIndex].Button, View, ref _hasGlided, ref _prevGliderWidth, animate);
        }
    }

    public static TextBlock Text(string text, double size, bool semibold = false, bool secondary = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        if (semibold) block.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (secondary) block.Foreground = Secondary;
        return block;
    }

    public static Border Card(UIElement child) => new()
    {
        Child = child,
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(12, 10, 12, 10),
        Background = new SolidColorBrush(Color.FromArgb(ScaleAlpha(14), 255, 255, 255)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(ScaleAlpha(20), 255, 255, 255)),
        BorderThickness = new Thickness(1),
    };

    public static Button IconButton(string glyph, string label)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["Plain"],
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { FontFamily = (FontFamily)Application.Current.Resources["Icons"], Glyph = glyph, FontSize = 10, Foreground = Secondary },
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return AttachBounce(button, hover: 1.06f, press: 0.90f);
    }

    /// <summary>Switch whose "on" colour follows the app accent instead of the Windows system accent.</summary>
    public static ToggleSwitch Toggle(bool value, Action<bool> set, string? name = null)
    {
        var toggle = new ToggleSwitch { IsOn = value, OnContent = null, OffContent = null, MinWidth = 0, Margin = new Thickness(0, 0, -8, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var key in new[] { "ToggleSwitchFillOn", "ToggleSwitchFillOnPointerOver", "ToggleSwitchFillOnPressed", "ToggleSwitchStrokeOn", "ToggleSwitchStrokeOnPointerOver", "ToggleSwitchStrokeOnPressed" })
            toggle.Resources[key] = AccentBrush;
        foreach (var key in new[] { "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed" })
            toggle.Resources[key] = OnAccent;
        if (name is not null) AutomationProperties.SetName(toggle, name);
        toggle.Toggled += (_, _) => set(toggle.IsOn);
        return toggle;
    }

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0} KB",
        _ => $"{bytes} bytes",
    };
}
