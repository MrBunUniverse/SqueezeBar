namespace SqueezeBar.Core;

// Ported from macOS/Sources/SqueezeBar/Models/CompressionModels.swift.
// Enum member names are persisted in settings; never rename them without a migration.

public enum MediaType { Image, Video, Audio, Pdf, Unsupported }

public static class MediaTypes
{
    static readonly HashSet<string> Image = new(StringComparer.OrdinalIgnoreCase)
        { "jpg", "jpeg", "png", "webp", "heic", "heif", "tiff", "tif", "bmp", "gif", "avif" };
    static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { "mov", "mp4", "m4v", "mkv", "webm", "avi", "wmv", "flv", "ts" };
    static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
        { "mp3", "m4a", "wav", "aac", "flac", "aiff", "aif", "caf", "alac", "ogg" };

    public static MediaType Classify(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.');
        if (Image.Contains(ext)) return MediaType.Image;
        if (Video.Contains(ext)) return MediaType.Video;
        if (Audio.Contains(ext)) return MediaType.Audio;
        if (ext.Equals("pdf", StringComparison.OrdinalIgnoreCase)) return MediaType.Pdf;
        return MediaType.Unsupported;
    }
}

public enum PdfDpiOption { Dpi72 = 72, Dpi150 = 150, Dpi200 = 200, Dpi300 = 300 }

public enum ImageFormatPolicy { PreserveOriginal, HeicModern, WebpModern, AvifModern, PngLossless, JpegStandard }

/// <summary>Value is the bitrate in bits per second.</summary>
public enum AudioBitratePreference
{
    K8 = 8_000, K16 = 16_000, K32 = 32_000, K64 = 64_000, K128 = 128_000, K192 = 192_000, K256 = 256_000, K320 = 320_000
}

public enum VideoCodecPreference { Hevc, H264, Gif }

/// <summary>Value is the target FPS; 0 keeps the source frame rate.</summary>
public enum VideoFramerateOption { Original = 0, Fps60 = 60, Fps50 = 50, Fps30 = 30, Fps25 = 25, Fps24 = 24, Fps15 = 15, Fps12 = 12 }

/// <summary>Value is the FPS cap; 0 keeps the source frame rate.</summary>
public enum GifFramerateOption { Full = 0, Smooth24 = 24, Half15 = 15, Compact10 = 10 }

public enum TargetSizeMode { Off, Discord50, Discord25, Email10, Web2, Custom }

/// <summary>Per-run settings snapshot. A record so per-file overrides can use <c>with</c>.</summary>
public sealed record CompressionConfiguration
{
    public double ImageQuality { get; init; } = 0.85;
    public double ImageResolutionScale { get; init; } = 1.0;
    public ImageFormatPolicy ImageFormatPolicy { get; init; } = ImageFormatPolicy.PreserveOriginal;
    public double VideoQuality { get; init; } = 0.80;
    public double VideoResolutionScale { get; init; } = 1.0;
    public VideoCodecPreference VideoCodec { get; init; } = VideoCodecPreference.Hevc;
    public VideoFramerateOption VideoFramerate { get; init; } = VideoFramerateOption.Original;
    public bool VideoRemoveAudio { get; init; }
    public GifFramerateOption GifFramerate { get; init; } = GifFramerateOption.Half15;
    public AudioBitratePreference AudioBitrate { get; init; } = AudioBitratePreference.K128;
    public PdfDpiOption PdfDpi { get; init; } = PdfDpiOption.Dpi150;
    public double PdfImageQuality { get; init; } = 0.70;
    public bool PdfGrayscale { get; init; }
    public bool PdfStripMetadata { get; init; } = true;
    public TargetSizeMode TargetSizeMode { get; init; } = TargetSizeMode.Off;
    public double CustomTargetSizeMB { get; init; } = 25.0;
    public bool PreserveResolutionInTargetMode { get; init; }
    public bool PreserveAudioQualityInTargetMode { get; init; }
    public string Suffix { get; init; } = "_min";
    public string? CustomOutputFolder { get; init; }
    public bool ExportToSubfolder { get; init; }
    public string SubfolderName { get; init; } = "Squeezed";
    public bool StripMetadata { get; init; }

    public double? EffectiveTargetSizeMB => TargetSizeMode switch
    {
        TargetSizeMode.Off => null,
        TargetSizeMode.Discord50 => 50.0,
        TargetSizeMode.Discord25 => 25.0,
        TargetSizeMode.Email10 => 10.0,
        TargetSizeMode.Web2 => 2.0,
        _ => CustomTargetSizeMB,
    };
}

public sealed record CompressionResult(
    Guid Id,
    string OriginalPath,
    string OutputPath,
    long OriginalSize,
    long CompressedSize,
    TimeSpan Duration,
    MediaType MediaType,
    DateTimeOffset Timestamp,
    string? OriginalDimensions = null,
    string? OutputDimensions = null,
    Guid? FolderId = null)
{
    public long BytesSaved => Math.Max(0, OriginalSize - CompressedSize);
    public double PercentSaved => OriginalSize > 0 ? Math.Max(0.0, (double)(OriginalSize - CompressedSize) / OriginalSize * 100.0) : 0.0;
    public string FileName => Path.GetFileName(OriginalPath);
}

/// <summary>A file waiting in the staged queue, with per-file overrides on the base configuration.</summary>
public sealed class StagedQueueItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public string FilePath { get; }
    public long OriginalSize { get; }
    public MediaType MediaType { get; }

    public double CustomQuality { get; set; }
    public double CustomResolutionScale { get; set; }
    public ImageFormatPolicy CustomImageFormat { get; set; }
    public VideoCodecPreference CustomVideoCodec { get; set; }
    public VideoFramerateOption CustomVideoFramerate { get; set; }
    public bool CustomVideoRemoveAudio { get; set; }
    public GifFramerateOption CustomGifFramerate { get; set; }
    public AudioBitratePreference CustomAudioBitrate { get; set; }
    public PdfDpiOption CustomPdfDpi { get; set; }
    public double CustomPdfImageQuality { get; set; }
    public bool CustomPdfGrayscale { get; set; }
    public TargetSizeMode CustomTargetSizeMode { get; set; }
    public double CustomTargetSizeMB { get; set; }
    public bool StripMetadata { get; set; }

    public StagedQueueItem(string filePath, long originalSize, MediaType mediaType, CompressionConfiguration baseConfig)
    {
        FilePath = filePath;
        OriginalSize = originalSize;
        MediaType = mediaType;

        (CustomQuality, CustomResolutionScale) = mediaType switch
        {
            MediaType.Image => (baseConfig.ImageQuality, baseConfig.ImageResolutionScale),
            MediaType.Video => (baseConfig.VideoQuality, baseConfig.VideoResolutionScale),
            MediaType.Pdf => (baseConfig.PdfImageQuality, 1.0),
            _ => (0.80, 1.0),
        };
        CustomImageFormat = baseConfig.ImageFormatPolicy;
        CustomVideoCodec = baseConfig.VideoCodec;
        CustomVideoFramerate = baseConfig.VideoFramerate;
        CustomVideoRemoveAudio = baseConfig.VideoRemoveAudio;
        CustomGifFramerate = baseConfig.GifFramerate;
        CustomAudioBitrate = baseConfig.AudioBitrate;
        CustomPdfDpi = baseConfig.PdfDpi;
        CustomPdfImageQuality = baseConfig.PdfImageQuality;
        CustomPdfGrayscale = baseConfig.PdfGrayscale;
        CustomTargetSizeMode = baseConfig.TargetSizeMode;
        CustomTargetSizeMB = baseConfig.CustomTargetSizeMB;
        StripMetadata = baseConfig.StripMetadata;
    }

    public CompressionConfiguration BuildConfiguration(CompressionConfiguration baseConfig)
    {
        var config = MediaType switch
        {
            MediaType.Image => baseConfig with
            {
                ImageQuality = CustomQuality,
                ImageResolutionScale = CustomResolutionScale,
                ImageFormatPolicy = CustomImageFormat,
            },
            MediaType.Video => baseConfig with
            {
                VideoQuality = CustomQuality,
                VideoResolutionScale = CustomResolutionScale,
                VideoCodec = CustomVideoCodec,
                VideoFramerate = CustomVideoFramerate,
                VideoRemoveAudio = CustomVideoRemoveAudio,
                GifFramerate = CustomGifFramerate,
            },
            MediaType.Audio => baseConfig with { AudioBitrate = CustomAudioBitrate },
            MediaType.Pdf => baseConfig with
            {
                PdfDpi = CustomPdfDpi,
                PdfImageQuality = CustomPdfImageQuality,
                PdfGrayscale = CustomPdfGrayscale,
            },
            _ => baseConfig,
        };
        return config with
        {
            TargetSizeMode = CustomTargetSizeMode,
            CustomTargetSizeMB = CustomTargetSizeMB,
            StripMetadata = StripMetadata,
        };
    }
}

/// <summary>Saved cross-category compression profile, ported from macOS v1.2.6 CompressionProfile.</summary>
public sealed record CompressionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Balanced";
    public double ImageQuality { get; init; } = 0.80;
    public double ImageResolutionScale { get; init; } = 1.0;
    public ImageFormatPolicy ImageFormatPolicy { get; init; } = ImageFormatPolicy.PreserveOriginal;
    public double VideoQuality { get; init; } = 0.75;
    public double VideoResolutionScale { get; init; } = 1.0;
    public VideoCodecPreference VideoCodec { get; init; } = VideoCodecPreference.Hevc;
    public VideoFramerateOption VideoFramerate { get; init; } = VideoFramerateOption.Original;
    public bool VideoRemoveAudio { get; init; }
    public GifFramerateOption GifFramerate { get; init; } = GifFramerateOption.Half15;
    public AudioBitratePreference AudioBitrate { get; init; } = AudioBitratePreference.K128;
    public PdfDpiOption PdfDpi { get; init; } = PdfDpiOption.Dpi150;
    public double PdfImageQuality { get; init; } = 0.75;
    public bool PdfGrayscale { get; init; }
    public bool PdfStripMetadata { get; init; } = true;

    public CompressionConfiguration ApplyTo(CompressionConfiguration config, Func<string, bool>? canEncodeImage = null)
    {
        var imgPolicy = ImageFormatPolicy;
        if (canEncodeImage is not null)
        {
            string? ext = imgPolicy switch
            {
                ImageFormatPolicy.HeicModern => "heic",
                ImageFormatPolicy.WebpModern => "webp",
                ImageFormatPolicy.AvifModern => "avif",
                _ => null,
            };
            if (ext is not null && !canEncodeImage(ext)) imgPolicy = ImageFormatPolicy.PreserveOriginal;
        }
        return config with
        {
            TargetSizeMode = TargetSizeMode.Off,
            ImageQuality = ImageQuality,
            ImageResolutionScale = ImageResolutionScale,
            ImageFormatPolicy = imgPolicy,
            VideoQuality = VideoQuality,
            VideoResolutionScale = VideoResolutionScale,
            VideoCodec = VideoCodec,
            VideoFramerate = VideoFramerate,
            VideoRemoveAudio = VideoRemoveAudio,
            GifFramerate = GifFramerate,
            AudioBitrate = AudioBitrate,
            PdfDpi = PdfDpi,
            PdfImageQuality = PdfImageQuality,
            PdfGrayscale = PdfGrayscale,
            PdfStripMetadata = PdfStripMetadata,
        };
    }

    public bool Matches(CompressionConfiguration c) =>
        Math.Abs(ImageQuality - c.ImageQuality) < 0.005
        && Math.Abs(ImageResolutionScale - c.ImageResolutionScale) < 0.005
        && ImageFormatPolicy == c.ImageFormatPolicy
        && Math.Abs(VideoQuality - c.VideoQuality) < 0.005
        && Math.Abs(VideoResolutionScale - c.VideoResolutionScale) < 0.005
        && VideoCodec == c.VideoCodec
        && VideoFramerate == c.VideoFramerate
        && VideoRemoveAudio == c.VideoRemoveAudio
        && GifFramerate == c.GifFramerate
        && AudioBitrate == c.AudioBitrate
        && PdfDpi == c.PdfDpi
        && Math.Abs(PdfImageQuality - c.PdfImageQuality) < 0.005
        && PdfGrayscale == c.PdfGrayscale
        && PdfStripMetadata == c.PdfStripMetadata;

    public static CompressionProfile FromConfiguration(string name, CompressionConfiguration c, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = string.IsNullOrWhiteSpace(name) ? "Custom Profile" : name.Trim(),
        ImageQuality = c.ImageQuality,
        ImageResolutionScale = c.ImageResolutionScale,
        ImageFormatPolicy = c.ImageFormatPolicy,
        VideoQuality = c.VideoQuality,
        VideoResolutionScale = c.VideoResolutionScale,
        VideoCodec = c.VideoCodec,
        VideoFramerate = c.VideoFramerate,
        VideoRemoveAudio = c.VideoRemoveAudio,
        GifFramerate = c.GifFramerate,
        AudioBitrate = c.AudioBitrate,
        PdfDpi = c.PdfDpi,
        PdfImageQuality = c.PdfImageQuality,
        PdfGrayscale = c.PdfGrayscale,
        PdfStripMetadata = c.PdfStripMetadata,
    };

    public static List<CompressionProfile> DefaultProfiles() =>
    [
        new()
        {
            Id = new Guid("11111111-1111-1111-1111-111111111111"),
            Name = "Balanced",
            ImageQuality = 0.80, ImageResolutionScale = 1.0, ImageFormatPolicy = ImageFormatPolicy.PreserveOriginal,
            VideoQuality = 0.75, VideoResolutionScale = 1.0, VideoCodec = VideoCodecPreference.Hevc, VideoFramerate = VideoFramerateOption.Original,
            GifFramerate = GifFramerateOption.Half15, AudioBitrate = AudioBitratePreference.K128,
            PdfDpi = PdfDpiOption.Dpi150, PdfImageQuality = 0.75, PdfGrayscale = false, PdfStripMetadata = true,
        },
        new()
        {
            Id = new Guid("22222222-2222-2222-2222-222222222222"),
            Name = "Compact",
            ImageQuality = 0.60, ImageResolutionScale = 0.75, ImageFormatPolicy = ImageFormatPolicy.HeicModern,
            VideoQuality = 0.55, VideoResolutionScale = 0.75, VideoCodec = VideoCodecPreference.Hevc, VideoFramerate = VideoFramerateOption.Fps30,
            GifFramerate = GifFramerateOption.Compact10, AudioBitrate = AudioBitratePreference.K64,
            PdfDpi = PdfDpiOption.Dpi72, PdfImageQuality = 0.55, PdfGrayscale = false, PdfStripMetadata = true,
        },
        new()
        {
            Id = new Guid("33333333-3333-3333-3333-333333333333"),
            Name = "High Quality",
            ImageQuality = 0.90, ImageResolutionScale = 1.0, ImageFormatPolicy = ImageFormatPolicy.PreserveOriginal,
            VideoQuality = 0.90, VideoResolutionScale = 1.0, VideoCodec = VideoCodecPreference.Hevc, VideoFramerate = VideoFramerateOption.Original,
            GifFramerate = GifFramerateOption.Smooth24, AudioBitrate = AudioBitratePreference.K256,
            PdfDpi = PdfDpiOption.Dpi300, PdfImageQuality = 0.90, PdfGrayscale = false, PdfStripMetadata = false,
        },
    ];
}

/// <summary>A retained failed job card so errors stay visible until dismissed.</summary>
public sealed record FailedJob(Guid Id, string FileName, string Message, DateTimeOffset Timestamp);
