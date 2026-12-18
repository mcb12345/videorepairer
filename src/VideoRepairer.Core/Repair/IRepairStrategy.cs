using VideoRepairer.Core.Ffmpeg;

namespace VideoRepairer.Core.Repair;

public sealed record RepairOptions
{
    /// <summary>Output file. Default: "&lt;name&gt;.repaired.&lt;ext&gt;" beside the input.</summary>
    public string? OutputPath { get; init; }
    /// <summary>A healthy file from the same device and settings; needed to rebuild a missing MP4 index.</summary>
    public string? ReferencePath { get; init; }
    /// <summary>Allow a slow, lossy re-encode when a stream copy does not produce a valid file.</summary>
    public bool AllowReencode { get; init; }
    /// <summary>Decode the whole output afterwards and count errors.</summary>
    public bool DeepVerify { get; init; }
    public bool Overwrite { get; init; }
    /// <summary>Keep the extracted elementary streams beside the output.</summary>
    public bool KeepStreams { get; init; }
    /// <summary>Path to ffmpeg or its directory.</summary>
    public string? FfmpegPath { get; init; }
    /// <summary>Frame rate for rebuilt files (e.g. "30000/1001"); overrides the reference.</summary>
    public string? FrameRate { get; init; }
}

public sealed record RepairProgress(string Stage, double? Fraction = null, string? Detail = null);

public sealed class RepairContext
{
    public required string InputPath { get; init; }
    /// <summary>Where the strategy must write its result; the engine verifies it and moves it into place.</summary>
    public required string TempOutputPath { get; init; }
    public required string FinalOutputPath { get; init; }
    /// <summary>Scratch directory on the output volume, removed when the repair ends.</summary>
    public required string WorkDirectory { get; init; }
    public required Diagnosis Diagnosis { get; init; }
    public required RepairOptions Options { get; init; }
    public required FfmpegTools? Tools { get; init; }
    public IProgress<RepairProgress>? Progress { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

public enum StrategyStatus
{
    /// <summary>A file was written to <see cref="RepairContext.TempOutputPath"/>.</summary>
    Completed,
    /// <summary>Something useful was saved, but not a finished video file.</summary>
    Partial,
    Failed,
}

public sealed record StrategyResult(StrategyStatus Status, IReadOnlyList<string> Notes)
{
    public static StrategyResult Failed(params string[] notes) => new(StrategyStatus.Failed, notes);
}

public interface IRepairStrategy
{
    string Name { get; }
    bool RequiresFfmpeg { get; }
    /// <summary>Extension of the file this strategy produces for a given input extension.</summary>
    string OutputExtension(string inputExtension);
    Task<StrategyResult> RepairAsync(RepairContext context);
}
