using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqueezeBar.Core;

/// <summary>Parsed dotted release version (handles optional leading 'v') with value equality.</summary>
public readonly struct ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    readonly int[] _parts;

    ReleaseVersion(int[] parts) => _parts = parts;

    public static ReleaseVersion? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var dash = s.IndexOfAny(['-', '+']);
        if (dash >= 0) s = s[..dash];
        var split = s.Split('.');
        if (split.Length == 0) return null;
        var parts = new int[split.Length];
        for (int i = 0; i < split.Length; i++)
        {
            if (!int.TryParse(split[i], NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return null;
            parts[i] = n;
        }
        return new ReleaseVersion(parts);
    }

    public int CompareTo(ReleaseVersion other)
    {
        var a = _parts ?? [];
        var b = other._parts ?? [];
        int len = Math.Max(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            int va = i < a.Length ? a[i] : 0;
            int vb = i < b.Length ? b[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    public bool Equals(ReleaseVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);
    public override int GetHashCode()
    {
        var h = new HashCode();
        var a = _parts ?? [];
        int lastNonZero = a.Length - 1;
        while (lastNonZero > 0 && a[lastNonZero] == 0) lastNonZero--;
        for (int i = 0; i <= lastNonZero; i++) h.Add(a[i]);
        return h.ToHashCode();
    }

    public static bool operator ==(ReleaseVersion a, ReleaseVersion b) => a.Equals(b);
    public static bool operator !=(ReleaseVersion a, ReleaseVersion b) => !a.Equals(b);
    public static bool operator >(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) < 0;
    public static bool operator >=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) >= 0;
    public static bool operator <=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) <= 0;
}

public sealed record GitHubReleaseAsset(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl);

public sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string TagName,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("assets")] List<GitHubReleaseAsset>? Assets)
{
    public Uri? TrustedUrl => UpdateChecker.ValidateReleaseUrl(HtmlUrl);
    public string CleanVersion => TagName.Trim().TrimStart('v', 'V');
}

/// <summary>Thread-safe, opt-in GitHub release checker (off by default, 24h auto-check throttle, strict URL validation).</summary>
public sealed class UpdateChecker
{
    const string RepoPath = "/MrBunUniverse/SqueezeBar/releases/";
    static readonly Uri ReleasesEndpoint = new("https://api.github.com/repos/MrBunUniverse/SqueezeBar/releases?per_page=10");
    static readonly HttpClient Client = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SqueezeBar-Windows");
        return c;
    }

    readonly object _gate = new();
    bool _checking;
    bool _manualRequested;
    string? _feedback;
    GitHubRelease? _bannerRelease;
    string? _dismissedTag;
    Task? _inFlight;

    public bool Checking { get { lock (_gate) return _checking; } }
    public string? Feedback { get { lock (_gate) return _feedback; } }
    public GitHubRelease? BannerRelease { get { lock (_gate) return _bannerRelease; } }

    public event Action? Changed;

    public void SetDismissedTag(string? tag)
    {
        lock (_gate) _dismissedTag = string.IsNullOrWhiteSpace(tag) ? null : tag;
    }

    public static Uri? ValidateReleaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return null;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return null;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return null;

        if (uri.AbsolutePath.StartsWith(RepoPath + "tag/", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            return segments.Length == 5 ? uri : null; // MrBunUniverse / SqueezeBar / releases / tag / <tag>
        }
        if (uri.AbsolutePath.StartsWith(RepoPath + "download/", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            return segments.Length == 6 ? uri : null; // MrBunUniverse / SqueezeBar / releases / download / <tag> / <asset>
        }
        return null;
    }

    public static bool HasWindowsAsset(GitHubRelease release, string arch = "x64")
    {
        if (release.Assets is null || release.Assets.Count == 0) return false;
        string wantedArch = arch.ToLowerInvariant();
        return release.Assets.Any(a =>
        {
            if (string.IsNullOrWhiteSpace(a.Name)) return false;
            var lower = a.Name.ToLowerInvariant();
            if (!lower.EndsWith(".zip", StringComparison.Ordinal) || !lower.Contains("windows", StringComparison.Ordinal))
                return false;
            if (lower.Contains("symbols", StringComparison.Ordinal) || lower.Contains("pdb", StringComparison.Ordinal))
                return false;
            if (wantedArch == "x64")
                return lower.Contains("x64", StringComparison.Ordinal) || lower.Contains("amd64", StringComparison.Ordinal);
            return lower.Contains(wantedArch, StringComparison.Ordinal);
        });
    }

    public static GitHubRelease? PickLatestWindowsRelease(IEnumerable<GitHubRelease>? releases, string currentVersion, string arch = "x64")
    {
        if (releases is null) return null;
        var current = ReleaseVersion.Parse(currentVersion);
        if (current is null) return null;

        GitHubRelease? best = null;
        ReleaseVersion bestVer = current.Value;

        foreach (var r in releases)
        {
            if (r is null || r.Draft || r.Prerelease || r.TrustedUrl is null) continue;
            if (!HasWindowsAsset(r, arch)) continue;
            var v = ReleaseVersion.Parse(r.TagName);
            if (v is not null && v.Value > bestVer)
            {
                bestVer = v.Value;
                best = r;
            }
        }
        return best;
    }

    public static string BugReportUrl(string appVersion)
    {
        var title = Uri.EscapeDataString($"[Windows v{appVersion}] ");
        var body = Uri.EscapeDataString(
            $"**App version:** SqueezeBar v{appVersion} (Windows)\n" +
            $"**OS:** {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})\n\n" +
            "**What happened:**\n\n**Steps to reproduce:**\n1. \n");
        return $"https://github.com/MrBunUniverse/SqueezeBar/issues/new?title={title}&body={body}";
    }

    public string? Dismiss()
    {
        string? tag;
        lock (_gate)
        {
            tag = _bannerRelease?.TagName;
            if (tag is not null) _dismissedTag = tag;
            _bannerRelease = null;
        }
        Changed?.Invoke();
        return tag;
    }

    public Task CheckAsync(
        string currentVersion,
        bool manual,
        DateTimeOffset? lastChecked,
        Action<DateTimeOffset> recordChecked,
        string? arch = null,
        CancellationToken cancel = default)
    {
        Task? existing;
        lock (_gate)
        {
            if (_checking)
            {
                // If user clicks "Check Now" while an automatic check is running, upgrade it to manual so feedback always appears.
                if (manual)
                {
                    _manualRequested = true;
                    _feedback = "Checking for updates…";
                }
                existing = _inFlight;
            }
            else
            {
                if (!manual && lastChecked is DateTimeOffset prev && DateTimeOffset.UtcNow - prev < TimeSpan.FromHours(24))
                    return Task.CompletedTask;

                _checking = true;
                _manualRequested = manual;
                if (manual) _feedback = "Checking for updates…";
                existing = _inFlight = RunCheckAsync(currentVersion, recordChecked, arch, cancel);
            }
        }

        if (manual) Changed?.Invoke();
        return existing ?? Task.CompletedTask;
    }

    async Task RunCheckAsync(string currentVersion, Action<DateTimeOffset> recordChecked, string? arch, CancellationToken cancel)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesEndpoint);
            req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var resp = await Client.SendAsync(req, cancel);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(cancel);
            var releases = JsonSerializer.Deserialize<List<GitHubRelease>>(json);
            recordChecked(DateTimeOffset.UtcNow);

            string targetArch = arch ?? (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");
            var newest = PickLatestWindowsRelease(releases, currentVersion, targetArch);

            lock (_gate)
            {
                bool isManual = _manualRequested;
                if (newest is not null)
                {
                    _feedback = $"Version {newest.CleanVersion} is available.";
                    if (isManual || !string.Equals(_dismissedTag, newest.TagName, StringComparison.OrdinalIgnoreCase))
                        _bannerRelease = newest;
                }
                else
                {
                    _bannerRelease = null;
                    if (isManual) _feedback = $"You're up to date (v{currentVersion}).";
                }
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            lock (_gate)
            {
                if (_manualRequested) _feedback = "Couldn't check for updates right now.";
            }
        }
        finally
        {
            lock (_gate)
            {
                _checking = false;
                _manualRequested = false;
                _inFlight = null;
            }
            Changed?.Invoke();
        }
    }
}
