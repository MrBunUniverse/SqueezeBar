using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqueezeBar.Core;
using SqueezeBar.Media;

namespace SqueezeBar;

enum UiScale { Small, Medium, Large }

/// <summary>App behaviour and appearance (not compression settings). Saved as prefs.json.</summary>
sealed record AppPreferences
{
    public string Accent { get; init; } = "Blue";
    public string CustomAccentHex { get; init; } = "1A80FF";
    public UiScale Scale { get; init; } = UiScale.Medium;
    public double AppTransparency { get; init; } = 0.0;
    public double AppGlassFrost { get; init; } = 0.12;
    public bool PerformanceMode { get; init; } = true;
    public bool WatchFolderEnabled { get; init; }
    public string? WatchFolder { get; init; }
    public bool SoundEnabled { get; init; } = true;
    public string SoundTheme { get; init; } = "Crystal";
    public long TotalBytesSaved { get; init; }
    public Guid? ActiveProfileId { get; init; }
    public bool AutomaticUpdateChecks { get; init; }
    public DateTimeOffset? LastUpdateCheck { get; init; }
    public string? DismissedUpdateTag { get; init; }

    [JsonIgnore]
    public double ScaleFactor => Scale switch { UiScale.Small => 0.85, UiScale.Large => 1.18, _ => 1.0 };
}

/// <summary>Settings, profiles, history, failures and the engine. All disk saves are serialized & atomic.</summary>
sealed class AppState
{
    public const int HistoryLimit = 50;
    const int FailedLimit = 5;
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqueezeBar");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    // Must stay below Folder and Json: static fields initialise top to bottom, and the constructor reads both.
    public static AppState Shared { get; } = new();

    public static string AppVersion { get; } = ResolveVersion();

    public CompressionConfiguration Config { get; private set; }
    public AppPreferences Prefs { get; private set; }
    public List<CompressionProfile> Profiles { get; }
    public List<CompressionResult> History { get; }
    public List<FailedJob> FailedJobs { get; } = [];
    public MediaCompressionEngine Engine { get; } = new(Compressors.All);
    public UpdateChecker Updates { get; } = new();

    readonly object _saveLock = new();
    readonly object _ioLock = new();
    CancellationTokenSource? _configSaveCts;
    CancellationTokenSource? _prefsSaveCts;
    CancellationTokenSource? _historySaveCts;

    AppState()
    {
        var loadedConfig = Load<CompressionConfiguration>("settings.json");
        Config = (loadedConfig ?? new()) with { TargetSizeMode = TargetSizeMode.Off };
        Prefs = Load<AppPreferences>("prefs.json") ?? new();
        History = Load<List<CompressionResult>>("history.json") ?? [];

        var loadedProfiles = Load<List<CompressionProfile>>("profiles.json");
        Profiles = loadedProfiles is { Count: > 0 } ? loadedProfiles : CompressionProfile.DefaultProfiles();

        if (Prefs.ActiveProfileId is null || !Profiles.Any(p => p.Id == Prefs.ActiveProfileId))
        {
            var initial = Profiles[0];
            Prefs = Prefs with { ActiveProfileId = initial.Id };
            if (loadedConfig is null) Config = initial.ApplyTo(Config, Compressors.CanEncodeImage);
        }

        Updates.SetDismissedTag(Prefs.DismissedUpdateTag);

        Engine.CanEncodeImage = Compressors.CanEncodeImage;
        Engine.ProbeDimensions = Compressors.ProbeDimensionsAsync;
        if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var downloads) == 0)
            Engine.FallbackFolder = downloads;
    }

    static string ResolveVersion()
    {
        var raw = typeof(AppState).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(AppState).Assembly.GetName().Version?.ToString(3)
            ?? "1.2.6";
        int plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    public CompressionProfile? ActiveProfile =>
        Profiles.FirstOrDefault(p => p.Id == Prefs.ActiveProfileId) ?? Profiles.FirstOrDefault();

    public bool HasUnsavedProfileChanges => ActiveProfile is { } active && !active.Matches(Config);

    public void SelectProfile(Guid id)
    {
        var profile = Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) return;
        Config = profile.ApplyTo(Config, Compressors.CanEncodeImage);
        Prefs = Prefs with { ActiveProfileId = profile.Id };
        SaveAsync(ref _configSaveCts, "settings.json", () => Config, delayMs: 0);
        SaveAsync(ref _prefsSaveCts, "prefs.json", () => Prefs, delayMs: 0);
    }

    public void UpdateActiveProfile()
    {
        var active = ActiveProfile;
        if (active is null) return;
        int idx = Profiles.FindIndex(p => p.Id == active.Id);
        if (idx < 0) return;
        Profiles[idx] = CompressionProfile.FromConfiguration(active.Name, Config, active.Id);
        SaveProfilesBackground();
    }

    public CompressionProfile SaveNewProfile(string name)
    {
        var profile = CompressionProfile.FromConfiguration(name, Config);
        Profiles.Add(profile);
        Prefs = Prefs with { ActiveProfileId = profile.Id };
        SaveProfilesBackground();
        SaveAsync(ref _prefsSaveCts, "prefs.json", () => Prefs, delayMs: 0);
        return profile;
    }

    public void RenameProfile(Guid id, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return;
        int idx = Profiles.FindIndex(p => p.Id == id);
        if (idx < 0) return;
        Profiles[idx] = Profiles[idx] with { Name = newName.Trim() };
        SaveProfilesBackground();
    }

    public void DeleteProfile(Guid id)
    {
        if (Profiles.Count <= 1) return;
        int idx = Profiles.FindIndex(p => p.Id == id);
        if (idx < 0) return;
        Profiles.RemoveAt(idx);
        if (Prefs.ActiveProfileId == id)
        {
            var next = Profiles[0];
            Config = next.ApplyTo(Config, Compressors.CanEncodeImage);
            Prefs = Prefs with { ActiveProfileId = next.Id };
            SaveAsync(ref _configSaveCts, "settings.json", () => Config, delayMs: 0);
            SaveAsync(ref _prefsSaveCts, "prefs.json", () => Prefs, delayMs: 0);
        }
        SaveProfilesBackground();
    }

    public void Update(Func<CompressionConfiguration, CompressionConfiguration> change, bool debounced = false)
    {
        Config = change(Config);
        SaveAsync(ref _configSaveCts, "settings.json", () => Config, delayMs: debounced ? 250 : 0);
    }

    public void UpdatePrefs(Func<AppPreferences, AppPreferences> change, bool debounced = false)
    {
        Prefs = change(Prefs);
        SaveAsync(ref _prefsSaveCts, "prefs.json", () => Prefs, delayMs: debounced ? 250 : 0);
    }

    public void Flush()
    {
        lock (_saveLock)
        {
            CancelAndDispose(ref _configSaveCts);
            CancelAndDispose(ref _prefsSaveCts);
            CancelAndDispose(ref _historySaveCts);
        }
        SaveAtomic("settings.json", Config);
        SaveAtomic("prefs.json", Prefs);
        SaveAtomic("profiles.json", Profiles.ToList());
        SaveAtomic("history.json", History.ToList());
    }

    void SaveProfilesBackground()
    {
        var snapshot = Profiles.ToList();
        _ = Task.Run(() => SaveAtomic("profiles.json", snapshot));
    }

    void SaveAsync<T>(ref CancellationTokenSource? slot, string name, Func<T> snapshotGetter, int delayMs)
    {
        CancellationToken token;
        lock (_saveLock)
        {
            CancelAndDispose(ref slot);
            slot = new CancellationTokenSource();
            token = slot.Token;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs, token);
                if (!token.IsCancellationRequested) SaveAtomic(name, snapshotGetter());
            }
            catch (OperationCanceledException) { }
        });
    }

    static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
        cts = null;
    }

    public void AddResult(CompressionResult result)
    {
        // Debounce during large batches so 50 finished jobs don't execute 100 synchronous JSON writes on the UI thread.
        Prefs = Prefs with { TotalBytesSaved = Prefs.TotalBytesSaved + result.BytesSaved };
        History.Insert(0, result);
        if (History.Count > HistoryLimit) History.RemoveRange(HistoryLimit, History.Count - HistoryLimit);
        var historySnapshot = History.ToList();
        SaveAsync(ref _prefsSaveCts, "prefs.json", () => Prefs, delayMs: 500);
        SaveAsync(ref _historySaveCts, "history.json", () => historySnapshot, delayMs: 500);
    }

    public void RemoveResult(CompressionResult result)
    {
        History.Remove(result);
        var historySnapshot = History.ToList();
        SaveAsync(ref _historySaveCts, "history.json", () => historySnapshot, delayMs: 0);
    }

    public void ClearHistory()
    {
        History.Clear();
        SaveAsync(ref _historySaveCts, "history.json", () => new List<CompressionResult>(), delayMs: 0);
    }

    public void AddFailure(string fileName, string message)
    {
        FailedJobs.Insert(0, new FailedJob(Guid.NewGuid(), fileName, message, DateTimeOffset.UtcNow));
        if (FailedJobs.Count > FailedLimit) FailedJobs.RemoveRange(FailedLimit, FailedJobs.Count - FailedLimit);
    }

    public void DismissFailure(Guid id) => FailedJobs.RemoveAll(f => f.Id == id);
    public void ClearFailures() => FailedJobs.Clear();

    public void DismissUpdateBanner()
    {
        var tag = Updates.Dismiss();
        if (tag is not null) UpdatePrefs(p => p with { DismissedUpdateTag = tag });
    }

    public Task CheckForUpdatesAsync(bool manual) =>
        Updates.CheckAsync(AppVersion, manual, Prefs.LastUpdateCheck, ts => UpdatePrefs(p => p with { LastUpdateCheck = ts }));

    static T? Load<T>(string name) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(Folder, name)), Json); }
        catch { return null; }
    }

    void SaveAtomic<T>(string name, T value)
    {
        lock (_ioLock)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var dest = Path.Combine(Folder, name);
                var tmp = $"{dest}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
                File.Move(tmp, dest, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out string path);
}
