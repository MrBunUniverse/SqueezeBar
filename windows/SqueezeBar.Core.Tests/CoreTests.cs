using SqueezeBar.Core;
using Xunit;

namespace SqueezeBar.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("sb-test-").FullName;
    public string File(string name, string content = "x")
    {
        var path = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

// Ported from macOS/Tests/SqueezeBarTests/OutputSafetyTests.swift
public class DestinationNamingTests : IDisposable
{
    readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    string Unique(string suffix, string source, IReadOnlySet<string>? reserved = null) =>
        Path.GetFileName(MediaCompressionEngine.UniqueDestination(_dir.Path, "clip", suffix, "mp4", source, reserved));

    [Theory]
    [InlineData("_small", "_small")]
    [InlineData("*min", "min")]   // what the watch folder must look for, not the raw text
    [InlineData("?", "_min")]
    [InlineData("", "_min")]
    [InlineData(null, "_min")]
    public void SuffixIsWhatOutputNamesActuallyGet(string? typed, string expected) =>
        Assert.Equal(expected, MediaCompressionEngine.OutputSuffix(typed));

    [Fact]
    public void PlainNameGetsSuffix() =>
        Assert.Equal("clip_min.mp4", Unique("_min", Path.Combine(_dir.Path, "clip.mp4")));

    [Fact]
    public void ExistingFileIsNotOverwritten()
    {
        _dir.File("clip_min.mp4");
        Assert.Equal("clip_min (1).mp4", Unique("_min", Path.Combine(_dir.Path, "clip.mp4")));
    }

    [Fact]
    public void ReservedPathIsSkipped()
    {
        var reserved = new HashSet<string> { Path.Combine(_dir.Path, "clip_min.mp4") };
        Assert.Equal("clip_min (1).mp4", Unique("_min", Path.Combine(_dir.Path, "clip.mp4"), reserved));
    }

    /// Regression carried over from the Mac app: an empty suffix used to return the source path itself.
    [Fact]
    public void DestinationNeverEqualsSource() =>
        Assert.Equal("clip (1).mp4", Unique("", _dir.File("clip.mp4")));
}

public class ClassificationTests
{
    [Theory]
    [InlineData("sample.png", MediaType.Image)]
    [InlineData("sample.JPG", MediaType.Image)]
    [InlineData("sample.mov", MediaType.Video)]
    [InlineData("sample.mp4", MediaType.Video)]
    [InlineData("sample.mp3", MediaType.Audio)]
    [InlineData("sample.wav", MediaType.Audio)]
    [InlineData("sample.flac", MediaType.Audio)]
    [InlineData("sample.m4a", MediaType.Audio)]
    [InlineData("sample.pdf", MediaType.Pdf)]
    [InlineData("sample.txt", MediaType.Unsupported)]
    [InlineData("noextension", MediaType.Unsupported)]
    public void Classify(string name, MediaType expected) => Assert.Equal(expected, MediaTypes.Classify(name));

    [Theory]
    [InlineData(ImageFormatPolicy.WebpModern, "webp")]
    [InlineData(ImageFormatPolicy.AvifModern, "avif")]
    [InlineData(ImageFormatPolicy.HeicModern, "heic")]
    [InlineData(ImageFormatPolicy.PngLossless, "png")]
    [InlineData(ImageFormatPolicy.JpegStandard, "jpg")]
    [InlineData(ImageFormatPolicy.PreserveOriginal, "png")]
    public void ImageExtensionFollowsPolicy(ImageFormatPolicy policy, string expected) =>
        Assert.Equal(expected, MediaCompressionEngine.OutputExtension("a.PNG", MediaType.Image, new() { ImageFormatPolicy = policy }));

    [Fact]
    public void UnencodableImageFormatFallsBackToJpeg() =>
        Assert.Equal("jpg", MediaCompressionEngine.OutputExtension(
            "a.png", MediaType.Image, new() { ImageFormatPolicy = ImageFormatPolicy.AvifModern }, ext => ext != "avif"));

    [Fact]
    public void VideoAudioPdfExtensions()
    {
        Assert.Equal("mp4", MediaCompressionEngine.OutputExtension("a.mov", MediaType.Video, new()));
        Assert.Equal("gif", MediaCompressionEngine.OutputExtension("a.mov", MediaType.Video, new() { VideoCodec = VideoCodecPreference.Gif }));
        Assert.Equal("m4a", MediaCompressionEngine.OutputExtension("a.wav", MediaType.Audio, new()));
        Assert.Equal("pdf", MediaCompressionEngine.OutputExtension("a.pdf", MediaType.Pdf, new()));
    }
}

// Ported from macOS/Tests/SqueezeBarTests/JobControlTests.swift
public class JobControlTests
{
    [Fact]
    public void CheckpointPassesWhenNotPaused() => Assert.True(new JobControl().Checkpoint());

    [Fact]
    public async Task PausedCheckpointBlocksUntilResume()
    {
        var control = new JobControl();
        control.Pause();
        var task = Task.Run(control.Checkpoint);
        await Assert.ThrowsAsync<TimeoutException>(() => task.WaitAsync(TimeSpan.FromMilliseconds(300)));
        control.Resume();
        Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CancelWakesPausedCheckpointAndReportsCancelled()
    {
        var control = new JobControl();
        control.Pause();
        var task = Task.Run(control.Checkpoint);
        await Task.Delay(100);
        control.Cancel();
        Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(control.IsCancelled);
        Assert.False(control.IsPaused);
        Assert.True(control.Token.IsCancellationRequested);
    }

    [Fact]
    public void CannotPauseAfterCancel()
    {
        var control = new JobControl();
        control.Cancel();
        control.Pause();
        Assert.False(control.IsPaused);
        Assert.False(control.Checkpoint());
    }
}

public class EncodePlanTests
{
    // 1080p, 60 s, 10 Mbps source.
    static VideoPlan Plan(CompressionConfiguration c) => VideoPlan.For(c, 1920, 1080, 60, 10_000_000);

    [Fact]
    public void ManualModeScalesBitrateWithQualityAndCodec()
    {
        // 10 Mbps * (0.10 + 0.8*0.8) * 0.70 HEVC
        Assert.Equal(new VideoPlan(1920, 1080, 5_180_000, 128_000), Plan(new()));
        Assert.Equal(7_400_000, Plan(new() { VideoCodec = VideoCodecPreference.H264 }).VideoBitrate);
    }

    [Fact]
    public void ManualModeHalvesResolutionToEvenSizeAndFloorsBitrate()
    {
        var plan = VideoPlan.For(new() { VideoResolutionScale = 0.5, VideoQuality = 0 }, 1918, 1078, 60, 300_000);
        Assert.Equal((958, 538, 200_000), (plan.Width, plan.Height, plan.VideoBitrate));
    }

    [Fact]
    public void TargetModeFitsBudgetAndStepsResolutionDown()
    {
        // 25 MB over 60 s: 25*1048576*0.92*8/60 - 96k audio = 3,119,633 bps -> 1080p tier.
        var plan = Plan(new() { TargetSizeMode = TargetSizeMode.Discord25 });
        Assert.Equal(new VideoPlan(1920, 1080, 3_119_633, 96_000), plan);

        // 2 MB: 48k mono audio, 209,250 bps -> 360p tier (640 long edge).
        var small = Plan(new() { TargetSizeMode = TargetSizeMode.Web2 });
        Assert.Equal(new VideoPlan(640, 360, 209_250, 48_000), small);
        Assert.Equal((1, 32_000), (small.AudioChannels, small.AudioSampleRate));
    }

    [Fact]
    public void TargetModeHonoursLocksAndRemovedAudio()
    {
        var plan = Plan(new()
        {
            TargetSizeMode = TargetSizeMode.Web2,
            PreserveResolutionInTargetMode = true,
            VideoRemoveAudio = true,
        });
        Assert.Equal((1920, 1080, 0), (plan.Width, plan.Height, plan.AudioBitrate));
    }

    [Fact]
    public void TargetModeNeverExceedsSourceBitrate() =>
        Assert.Equal(950_000, VideoPlan.For(new() { TargetSizeMode = TargetSizeMode.Discord50 }, 1280, 720, 10, 1_000_000).VideoBitrate);

    [Fact]
    public void AudioPlan()
    {
        Assert.Equal(new AudioPlan(128_000, 2, 44_100), Core.AudioPlan.For(new(), 300));
        Assert.Equal(new AudioPlan(16_000, 1, 16_000), Core.AudioPlan.For(new() { AudioBitrate = AudioBitratePreference.K16 }, 300));
        // 2 MB over an hour would be ~4.4 kbps; clamped to the 32 kbps floor.
        Assert.Equal(new AudioPlan(32_000, 1, 22_050), Core.AudioPlan.For(new() { TargetSizeMode = TargetSizeMode.Web2 }, 3600));
        // Zero-length input must not overflow.
        Assert.Equal(320_000, Core.AudioPlan.For(new() { TargetSizeMode = TargetSizeMode.Discord50 }, 0).Bitrate);
    }
}

public class ImageAndPdfPlanTests
{
    static ImagePlan Image(CompressionConfiguration c, string ext, long size = 10_000_000, int w = 4000, int h = 3000) =>
        ImagePlan.For(c, ext, size, w, h);

    [Fact]
    public void ManualJpegCapsResolutionOnlyAtLowQuality()
    {
        Assert.Equal(new ImagePlan(null, 0.85, false), Image(new(), "jpg"));
        Assert.Equal(new ImagePlan(2048, 0.5, false), Image(new() { ImageQuality = 0.5 }, "jpg"));
        Assert.Equal(0.512, Image(new() { ImageQuality = 0.5 }, "jpg").Scale(1.0, 4000), 3);
    }

    [Fact]
    public void PngIsLosslessWhenHighQualityAndJpegInsideWhenLow()
    {
        Assert.Equal(new ImagePlan(null, 1.0, false), Image(new(), "png"));
        Assert.True(Image(new() { ImageQuality = 0.3 }, "png").JpegInsidePng);
        // An explicit PNG choice must stay a real PNG (Mac test: testExplicitPNGStaysPNGAtLowQuality).
        Assert.False(Image(new() { ImageQuality = 0.3, ImageFormatPolicy = ImageFormatPolicy.PngLossless }, "png").JpegInsidePng);
    }

    [Fact]
    public void TargetSizeLeavesSmallFilesAloneAndSqueezesLargeOnes()
    {
        var target = new CompressionConfiguration { TargetSizeMode = TargetSizeMode.Web2 };
        Assert.Equal(new ImagePlan(null, 0.95, false), Image(target, "jpg", size: 1_000_000));
        var big = Image(target, "jpg", size: 20_000_000);   // ratio ~0.0996 (< 0.10 -> 1920 cap)
        Assert.Equal(1920, big.MaxLongEdge);
        Assert.Equal(0.268, big.Quality, 3);
        Assert.Null(Image(target with { PreserveResolutionInTargetMode = true }, "jpg", size: 20_000_000).MaxLongEdge);
    }

    [Fact]
    public void PdfTargetSizeLowersDpiAndQualityByPageBudget()
    {
        Assert.Equal(new PdfPlan(150, 0.70), PdfPlan.For(new(), 50_000_000, 10));
        var target = new CompressionConfiguration { TargetSizeMode = TargetSizeMode.Web2, PdfDpi = PdfDpiOption.Dpi300 };
        Assert.Equal(new PdfPlan(300, 0.70), PdfPlan.For(target, 1_000_000, 100));   // already under target
        Assert.Equal(new PdfPlan(72, 0.50), PdfPlan.For(target, 50_000_000, 100));    // ~21 KB per page
        Assert.Equal(new PdfPlan(150, 0.70), PdfPlan.For(target, 50_000_000, 8));     // ~262 KB per page
    }
}

public class FolderWatchTests : IDisposable
{
    readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task NewMediaFilesAreReportedButOutputsAndOtherFilesAreNot()
    {
        var seen = new List<string>();
        using var watch = new FolderWatch();
        watch.Start(_dir.Path, () => "_min", path => { lock (seen) seen.Add(Path.GetFileName(path)); });

        _dir.File("photo.png", "pixels");
        _dir.File("photo_min.png", "our own output");
        _dir.File("notes.txt", "not media");
        File.Move(_dir.File("download.tmp", "video bytes"), Path.Combine(_dir.Path, "clip.mp4")); // browser-style rename

        for (int i = 0; i < 80 && seen.Count < 2; i++) await Task.Delay(100);
        await Task.Delay(300);
        lock (seen) Assert.Equal(["clip.mp4", "photo.png"], seen.Order());
    }
}

public class StagedQueueItemTests
{
    [Fact]
    public void OverridesApplyOnlyToTheItemsMediaType()
    {
        var baseConfig = new CompressionConfiguration { Suffix = "_x" };
        var item = new StagedQueueItem("a.mp4", 10, MediaType.Video, baseConfig)
        {
            CustomQuality = 0.4,
            CustomImageFormat = ImageFormatPolicy.PngLossless,
            CustomTargetSizeMode = TargetSizeMode.Email10,
        };
        var config = item.BuildConfiguration(baseConfig);
        Assert.Equal(0.4, config.VideoQuality);
        Assert.Equal(baseConfig.ImageQuality, config.ImageQuality);
        Assert.Equal(ImageFormatPolicy.PreserveOriginal, config.ImageFormatPolicy);
        Assert.Equal(10.0, config.EffectiveTargetSizeMB);
        Assert.Equal("_x", config.Suffix);
    }
}

public class EngineTests : IDisposable
{
    readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    static MediaCompressionEngine Engine(CompressFn fn, List<(CompressionResult? Result, string? Error)> finished)
    {
        var engine = new MediaCompressionEngine(Enum.GetValues<MediaType>().ToDictionary(t => t, _ => fn));
        engine.JobFinished += (_, result, error) => { lock (finished) finished.Add((result, error)); };
        return engine;
    }

    static readonly CompressFn Copy = (src, dst, _, _, progress) =>
    {
        File.WriteAllText(dst, "small");
        progress.Report(1.0);
        return Task.CompletedTask;
    };

    [Fact]
    public async Task DropExpandsFoldersSkipsUnsupportedAndWritesBesideSource()
    {
        var png = _dir.File("in/a.png", "original bytes");
        _dir.File("in/sub/b.mp3", "original bytes");
        _dir.File("in/notes.txt");
        var finished = new List<(CompressionResult? Result, string? Error)>();
        var batches = 0;
        var engine = Engine(Copy, finished);
        engine.BatchFinished += () => batches++;

        await engine.ProcessDroppedAsync([Path.Combine(_dir.Path, "in"), png], new());

        Assert.Equal(2, finished.Count);
        Assert.All(finished, f => Assert.Null(f.Error));
        Assert.True(File.Exists(Path.Combine(_dir.Path, "in", "a_min.png")));
        Assert.True(File.Exists(Path.Combine(_dir.Path, "in", "sub", "b_min.m4a")));
        Assert.Equal("original bytes", File.ReadAllText(png));
        var result = finished.Single(f => f.Result!.MediaType == MediaType.Image).Result!;
        Assert.Equal((14, 5, 9), (result.OriginalSize, result.CompressedSize, result.BytesSaved));
        Assert.Equal(1, batches);
    }

    [Fact]
    public async Task SameNamedInputsGetDistinctOutputs()
    {
        // a.png and a.jpg both become a_min.jpg; the second must not overwrite the first.
        var inputs = new[] { _dir.File("a.png"), _dir.File("a.jpg") };
        var finished = new List<(CompressionResult? Result, string? Error)>();
        await Engine(Copy, finished).ProcessDroppedAsync(inputs, new() { ImageFormatPolicy = ImageFormatPolicy.JpegStandard });
        Assert.Equal(["a_min (1).jpg", "a_min.jpg"], finished.Select(f => Path.GetFileName(f.Result!.OutputPath)).Order());
    }

    [Fact]
    public async Task SubfolderAndCustomFolderAreUsed()
    {
        var src = _dir.File("in/a.png");
        var custom = Directory.CreateDirectory(Path.Combine(_dir.Path, "out")).FullName;
        var finished = new List<(CompressionResult? Result, string? Error)>();
        await Engine(Copy, finished).ProcessDroppedAsync([src],
            new() { CustomOutputFolder = custom, ExportToSubfolder = true, SubfolderName = " " });
        Assert.Equal(Path.Combine(custom, "Squeezed", "a_min.png"), finished.Single().Result!.OutputPath);
    }

    [Fact]
    public async Task ForbiddenCharactersInSuffixAndSubfolderAreDropped()
    {
        var src = _dir.File("in/a.png");
        var finished = new List<(CompressionResult? Result, string? Error)>();
        await Engine(Copy, finished).ProcessDroppedAsync([src],
            new() { Suffix = "_s:m/a*ll", ExportToSubfolder = true, SubfolderName = "out<put>?" });
        Assert.Equal(Path.Combine(_dir.Path, "in", "output", "a_small.png"), finished.Single().Result!.OutputPath);
    }

    [Fact]
    public async Task WriteFailureFallsBackToDownloadsFolder()
    {
        var src = _dir.File("in/a.png");
        var fallback = Directory.CreateDirectory(Path.Combine(_dir.Path, "downloads")).FullName;
        var finished = new List<(CompressionResult? Result, string? Error)>();
        var engine = Engine((s, dst, c, ctl, p) =>
            dst.StartsWith(fallback) ? Copy(s, dst, c, ctl, p) : throw new UnauthorizedAccessException("read-only"), finished);
        engine.FallbackFolder = fallback;

        await engine.ProcessDroppedAsync([src], new());

        Assert.Equal(Path.Combine(fallback, "a_min.png"), finished.Single().Result!.OutputPath);
    }

    [Fact]
    public async Task FailureInBothPlacesReportsErrorAndLeavesNoPartialFile()
    {
        var src = _dir.File("in/a.png");
        var fallback = Directory.CreateDirectory(Path.Combine(_dir.Path, "downloads")).FullName;
        var finished = new List<(CompressionResult? Result, string? Error)>();
        var engine = Engine((_, dst, _, _, _) => { File.WriteAllText(dst, "partial"); throw new IOException("encoder failed"); }, finished);
        engine.FallbackFolder = fallback;

        await engine.ProcessDroppedAsync([src], new());

        Assert.Equal("encoder failed", finished.Single().Error);
        Assert.Empty(Directory.GetFiles(fallback));
        Assert.Equal(["a.png"], Directory.GetFiles(Path.Combine(_dir.Path, "in")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task CancelStopsJobDeletesOutputAndSkipsFallback()
    {
        var src = _dir.File("in/a.mp4");
        var fallback = Directory.CreateDirectory(Path.Combine(_dir.Path, "downloads")).FullName;
        var finished = new List<(CompressionResult? Result, string? Error)>();
        var started = new TaskCompletionSource();
        var engine = Engine(async (_, dst, _, control, _) =>
        {
            File.WriteAllText(dst, "partial");
            started.SetResult();
            await Task.Delay(Timeout.Infinite, control.Token);
        }, finished);
        engine.FallbackFolder = fallback;
        Guid id = default;
        engine.JobAdded += (jobId, _, _) => id = jobId;

        var run = engine.ProcessDroppedAsync([src], new());
        await started.Task;
        engine.Cancel(id);
        await run;

        Assert.Equal(MediaCompressionEngine.Cancelled, finished.Single().Error);
        Assert.False(File.Exists(Path.Combine(_dir.Path, "in", "a_min.mp4")));
        Assert.Empty(Directory.GetFiles(fallback));
    }

    [Fact]
    public async Task SeparateCallsShareOneConcurrencyLimit()
    {
        // Six single-file submissions (as the watch folder or Explorer menu make) must not run six encodes at once.
        int running = 0, peak = 0;
        var finished = new List<(CompressionResult? Result, string? Error)>();
        var engine = Engine(async (_, dst, _, _, _) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(60);
            File.WriteAllText(dst, "x");
            Interlocked.Decrement(ref running);
        }, finished);
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => engine.ProcessDroppedAsync([_dir.File($"f{i}.png")], new())));
        Assert.Equal(6, finished.Count);
        Assert.InRange(peak, 1, Environment.ProcessorCount <= 8 ? 2 : 4);

        static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }
    }

    [Fact]
    public async Task StagedItemsUsePerFileConfiguration()
    {
        var baseConfig = new CompressionConfiguration();
        var item = new StagedQueueItem(_dir.File("a.png"), 1, MediaType.Image, baseConfig) { CustomImageFormat = ImageFormatPolicy.JpegStandard };
        var finished = new List<(CompressionResult? Result, string? Error)>();
        await Engine(Copy, finished).ProcessStagedAsync([item, new StagedQueueItem(_dir.File("b.png"), 1, MediaType.Image, baseConfig)], baseConfig);
        Assert.Equal(["a_min.jpg", "b_min.png"], finished.Select(f => Path.GetFileName(f.Result!.OutputPath)).Order());
    }

    [Fact]
    public void CompressionProfileApplyAndMatch()
    {
        var defaults = CompressionProfile.DefaultProfiles();
        Assert.Equal(["Balanced", "Compact", "High Quality"], defaults.Select(p => p.Name));

        var compact = defaults[1];
        var applied = compact.ApplyTo(new CompressionConfiguration(), ext => ext != "heic");
        Assert.Equal(ImageFormatPolicy.PreserveOriginal, applied.ImageFormatPolicy);
        Assert.Equal(TargetSizeMode.Off, applied.TargetSizeMode);

        var exact = compact.ApplyTo(new CompressionConfiguration());
        Assert.True(compact.Matches(exact));
        Assert.False(compact.Matches(exact with { ImageQuality = 0.70 }));
    }

    [Fact]
    public void AudioPlanHandles8Kbps()
    {
        var plan = AudioPlan.For(new CompressionConfiguration { AudioBitrate = AudioBitratePreference.K8 }, 30);
        Assert.Equal(8_000, plan.Bitrate);
        Assert.Equal(1, plan.Channels);
        Assert.Equal(11_025, plan.SampleRate);
    }

    [Fact]
    public void UpdateCheckerValidatesUrlsAndVersions()
    {
        Assert.Equal(ReleaseVersion.Parse("1.2.6"), ReleaseVersion.Parse("v1.2.6"));
        Assert.Equal(ReleaseVersion.Parse("1.2.0"), ReleaseVersion.Parse("1.2"));
        Assert.True(ReleaseVersion.Parse("v1.2.6")!.Value > ReleaseVersion.Parse("1.2.5")!.Value);
        Assert.True(ReleaseVersion.Parse("1.10.0")!.Value > ReleaseVersion.Parse("1.2.6")!.Value);
        Assert.Null(ReleaseVersion.Parse("invalid"));
        Assert.Null(ReleaseVersion.Parse("+1.2.3"));

        Assert.NotNull(UpdateChecker.ValidateReleaseUrl("https://github.com/MrBunUniverse/SqueezeBar/releases/tag/v1.2.6"));
        Assert.NotNull(UpdateChecker.ValidateReleaseUrl("https://github.com/MrBunUniverse/SqueezeBar/releases/download/v1.2.6/SqueezeBar-windows-x64.zip"));
        Assert.Null(UpdateChecker.ValidateReleaseUrl("http://github.com/MrBunUniverse/SqueezeBar/releases/tag/v1.2.6"));
        Assert.Null(UpdateChecker.ValidateReleaseUrl("https://evil.example/MrBunUniverse/SqueezeBar/releases/tag/v1.2.6"));
        Assert.Null(UpdateChecker.ValidateReleaseUrl("https://github.com/Other/Repo/releases/tag/v1.2.6"));

        var winRel = new GitHubRelease("v1.2.7", "https://github.com/MrBunUniverse/SqueezeBar/releases/tag/v1.2.7", false, false,
            [new GitHubReleaseAsset("SqueezeBar-windows-x64.zip", "https://github.com/MrBunUniverse/SqueezeBar/releases/download/v1.2.7/SqueezeBar-windows-x64.zip")]);
        var macOnlyRel = new GitHubRelease("v1.2.8", "https://github.com/MrBunUniverse/SqueezeBar/releases/tag/v1.2.8", false, false,
            [new GitHubReleaseAsset("SqueezeBar.dmg", "https://github.com/MrBunUniverse/SqueezeBar/releases/download/v1.2.8/SqueezeBar.dmg")]);
        var x86Rel = new GitHubRelease("v1.2.9", "https://github.com/MrBunUniverse/SqueezeBar/releases/tag/v1.2.9", false, false,
            [new GitHubReleaseAsset("SqueezeBar-windows-x86.zip", "https://github.com/MrBunUniverse/SqueezeBar/releases/download/v1.2.9/SqueezeBar-windows-x86.zip")]);

        Assert.True(UpdateChecker.HasWindowsAsset(winRel, "x64"));
        Assert.False(UpdateChecker.HasWindowsAsset(winRel, "arm64"));
        Assert.False(UpdateChecker.HasWindowsAsset(macOnlyRel, "x64"));
        Assert.False(UpdateChecker.HasWindowsAsset(x86Rel, "x64"));

        // Picks latest valid Windows x64 release even when a newer macOS-only release exists above it.
        var picked = UpdateChecker.PickLatestWindowsRelease([x86Rel, macOnlyRel, winRel], "1.2.6", "x64");
        Assert.Equal("v1.2.7", picked?.TagName);
        Assert.Equal("1.2.7", picked?.CleanVersion);
    }
}
