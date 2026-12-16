using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SqueezeBar.Core;

namespace SqueezeBar.Media;

/// <summary>
/// The bundled ffmpeg.exe, used only when Windows' own codecs can't do the job (HEVC without the paid
/// extension, MKV/WebM, GIF, WebP, AVIF, low-bitrate AAC, metadata stripping). Never downloaded at runtime.
/// </summary>
public static partial class Ffmpeg
{
    const int MaxStderrTailChars = 65_536;

    public static string? ExePath { get; } = Find();
    public static bool IsAvailable => ExePath is not null;

    static string? Find()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        return File.Exists(beside) ? beside : null;
    }

    /// <summary>What FFmpeg reports about a file. Width and height are as displayed (rotation applied).</summary>
    public sealed record MediaInfo(double Duration, bool HasVideo, int Width, int Height, double Fps, double VideoBitrate, bool HasAudio);

    [GeneratedRegex(@"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)")] private static partial Regex DurationPattern();
    [GeneratedRegex(@"bitrate: (\d+) kb/s")] private static partial Regex TotalBitratePattern();
    [GeneratedRegex(@", (\d{2,5})x(\d{2,5})")] private static partial Regex SizePattern();
    [GeneratedRegex(@"([\d.]+) fps")] private static partial Regex FpsPattern();
    [GeneratedRegex(@", (\d+) kb/s")] private static partial Regex StreamBitratePattern();
    [GeneratedRegex(@"rotation of (-?[\d.]+) degrees")] private static partial Regex RotationPattern();

    public static async Task<MediaInfo> ProbeAsync(string file, CancellationToken cancel)
    {
        // With no output file FFmpeg prints the stream list to stderr and exits non-zero; that listing is all we need.
        var (_, text) = await ExecuteAsync(["-nostdin", "-hide_banner", "-i", file], null, cancel);
        static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);

        double duration = DurationPattern().Match(text) is { Success: true } d
            ? Number(d.Groups[1].Value) * 3600 + Number(d.Groups[2].Value) * 60 + Number(d.Groups[3].Value) : 0;
        double totalBitrate = TotalBitratePattern().Match(text) is { Success: true } b ? Number(b.Groups[1].Value) * 1000 : 0;

        var lines = text.Split('\n');
        // Cover art in audio files is listed as a video stream; it isn't one.
        var video = lines.FirstOrDefault(l => l.Contains("Video:") && l.Contains("Stream #") && !l.Contains("attached pic"));
        int width = 0, height = 0;
        double fps = 0, videoBitrate = 0;
        if (video is not null)
        {
            if (SizePattern().Match(video) is { Success: true } s) { width = int.Parse(s.Groups[1].Value); height = int.Parse(s.Groups[2].Value); }
            if (FpsPattern().Match(video) is { Success: true } f) fps = Number(f.Groups[1].Value);
            if (StreamBitratePattern().Match(video) is { Success: true } vb) videoBitrate = Number(vb.Groups[1].Value) * 1000;
            // Portrait phone footage is often stored landscape with a rotation displaymatrix; FFmpeg auto-rotates on decode.
            if (RotationPattern().Match(text) is { Success: true } r && Math.Abs(Number(r.Groups[1].Value)) % 180 is > 45 and < 135)
                (width, height) = (height, width);
        }
        return new(duration, video is not null, width, height, fps, videoBitrate > 0 ? videoBitrate : totalBitrate,
            lines.Any(l => l.Contains("Audio:") && l.Contains("Stream #")));
    }

    /// <summary>Runs ffmpeg with progress reporting; kills the whole process tree if cancelled.</summary>
    public static async Task RunAsync(IEnumerable<string> arguments, double durationSeconds, JobControl control, IProgress<double>? progress)
    {
        var full = new List<string> { "-nostdin", "-y", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1" };
        full.AddRange(arguments);
        var (exitCode, error) = await ExecuteAsync(full, line =>
        {
            // FFmpeg writes out_time_us=... (older builds: out_time_ms=..., also microseconds).
            if (progress is null || durationSeconds <= 0 || (!line.StartsWith("out_time_us=") && !line.StartsWith("out_time_ms="))) return;
            if (long.TryParse(line.AsSpan(12), out long us) && us > 0)
                progress.Report(Math.Clamp(us / 1_000_000.0 / durationSeconds, 0, 0.99));
        }, control.Token);

        control.Token.ThrowIfCancellationRequested();
        if (exitCode != 0)
        {
            var reason = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"exit code {exitCode}";
            throw new InvalidOperationException($"FFmpeg failed: {reason}");
        }
    }

    static async Task<(int ExitCode, string Error)> ExecuteAsync(IEnumerable<string> arguments, Action<string>? onOutput, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (ExePath is null) throw new InvalidOperationException("FFmpeg is not bundled in this build.");

        var start = new ProcessStartInfo(ExePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start FFmpeg.");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* exited already */ }
        using var onCancel = cancel.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });

        var errors = ReadBoundedTailAsync(process.StandardError, MaxStderrTailChars);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancel) is string line)
                onOutput?.Invoke(line);
            await process.WaitForExitAsync(cancel);
            return (process.ExitCode, await errors);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await errors; } catch { }
            throw;
        }
    }

    /// <summary>Reads stderr to completion without letting corrupt inputs allocate hundreds of MB in RAM.</summary>
    static async Task<string> ReadBoundedTailAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            sb.Append(buffer, 0, read);
            if (sb.Length > maxChars * 2)
                sb.Remove(0, sb.Length - maxChars);
        }
        return sb.Length > maxChars ? sb.ToString(sb.Length - maxChars, maxChars) : sb.ToString();
    }
}
