using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoRepairer.Core;
using VideoRepairer.Core.Ffmpeg;
using VideoRepairer.Core.Mp4;
using VideoRepairer.Core.Repair;

const int ExitOk = 0, ExitFailed = 1, ExitUsageOrDependency = 2;

var diagnoseFile = new Argument<FileInfo>("file") { Description = "The video file to inspect." };
var jsonOption = new Option<bool>("--json") { Description = "Print the diagnosis as JSON." };
var diagnose = new Command("diagnose", "Inspect a video file and report what is wrong with it. Does not need ffmpeg.")
{
    diagnoseFile, jsonOption,
};
diagnose.SetAction(parse => Diagnose(parse.GetValue(diagnoseFile)!, parse.GetValue(jsonOption)));

var repairFiles = new Argument<FileInfo[]>("files")
{
    Description = "One or more video files to repair.",
    Arity = ArgumentArity.OneOrMore,
};
var outputOption = new Option<FileInfo?>("--output", "-o") { Description = "Output file (single input only). Default: <name>.repaired.<ext> beside the input." };
var referenceOption = new Option<FileInfo?>("--reference", "-r") { Description = "A healthy file recorded by the same device with the same settings. Needed to rebuild an MP4/MOV with a missing index." };
var reencodeOption = new Option<bool>("--reencode") { Description = "If a lossless stream copy is not enough, decode and re-encode what is readable (slow, lossy)." };
var verifyOption = new Option<bool>("--verify") { Description = "Decode the whole output afterwards and report decode errors." };
var forceOption = new Option<bool>("--force") { Description = "Overwrite existing output files." };
var ffmpegOption = new Option<string?>("--ffmpeg") { Description = "Path to ffmpeg or the directory containing it." };
var keepStreamsOption = new Option<bool>("--keep-streams") { Description = "Keep the extracted elementary streams (.h264/.h265, .aac) beside the output." };
var fpsOption = new Option<string?>("--fps") { Description = "Frame rate for rebuilt files, e.g. 30 or 30000/1001. Overrides the reference." };

var repair = new Command("repair", "Repair video files. The input files are never modified.")
{
    repairFiles, outputOption, referenceOption, reencodeOption, verifyOption, forceOption, ffmpegOption, keepStreamsOption, fpsOption,
};
repair.SetAction(async (parse, cancellationToken) =>
{
    var files = parse.GetValue(repairFiles)!;
    var output = parse.GetValue(outputOption);
    if (output is not null && files.Length > 1)
    {
        Console.Error.WriteLine("--output can only be used with a single input file.");
        return ExitUsageOrDependency;
    }

    var options = new RepairOptions
    {
        OutputPath = output?.FullName,
        ReferencePath = parse.GetValue(referenceOption)?.FullName,
        AllowReencode = parse.GetValue(reencodeOption),
        DeepVerify = parse.GetValue(verifyOption),
        Overwrite = parse.GetValue(forceOption),
        FfmpegPath = parse.GetValue(ffmpegOption),
        KeepStreams = parse.GetValue(keepStreamsOption),
        FrameRate = parse.GetValue(fpsOption),
    };
    if (options.ReferencePath is not null && !File.Exists(options.ReferencePath))
    {
        Console.Error.WriteLine($"Reference file not found: {options.ReferencePath}");
        return ExitUsageOrDependency;
    }

    int worst = ExitOk;
    foreach (var file in files)
    {
        int code = await RepairOne(file, options, cancellationToken);
        if (code != ExitOk && worst != ExitFailed) worst = code;
    }
    return worst;
});

var root = new RootCommand("Diagnoses and repairs broken video files.") { diagnose, repair };
return await root.Parse(args).InvokeAsync();

static int Diagnose(FileInfo file, bool json)
{
    if (!file.Exists)
    {
        Console.Error.WriteLine($"File not found: {file.FullName}");
        return ExitUsageOrDependency;
    }

    var diagnosis = Diagnoser.Diagnose(file.FullName);
    if (json)
    {
        var jsonOptions = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
        Console.WriteLine(JsonSerializer.Serialize(diagnosis, jsonOptions));
        return ExitOk;
    }

    Console.WriteLine($"File:    {diagnosis.Path}");
    Console.WriteLine($"Size:    {diagnosis.FileSize:N0} bytes");
    Console.WriteLine($"Format:  {diagnosis.Format}");
    if (diagnosis.Mp4 is { } mp4)
    {
        Console.WriteLine("Boxes:");
        foreach (var box in mp4.Boxes) PrintBox(box, 1);
    }
    Console.WriteLine("Findings:");
    foreach (var issue in diagnosis.Issues)
        Console.WriteLine($"  [{issue.Severity.ToString().ToLowerInvariant()}] {issue.Message}");
    Console.WriteLine($"Repair:  {DescribeStrategy(diagnosis.RecommendedStrategy)}");
    if (FfmpegLocator.Find() is null)
        Console.WriteLine("Note:    " + FfmpegLocator.InstallHint);
    return ExitOk;
}

static void PrintBox(Mp4Box box, int depth)
{
    string flag = box.Truncated ? $"  TRUNCATED (header says {box.DeclaredSize:N0})" : "";
    Console.WriteLine($"{new string(' ', depth * 2)}{box.Type}  @{box.Offset:N0}  {box.Size:N0} bytes{flag}");
    if (depth < 2)
    {
        foreach (var child in box.Children) PrintBox(child, depth + 1);
    }
}

static string DescribeStrategy(string strategy) => strategy switch
{
    StrategyNames.Mp4IndexRebuild => "rebuild the missing index by scanning the media data (use --reference with a healthy file from the same device)",
    StrategyNames.Remux => "copy the streams into a fresh container with ffmpeg (add --reencode if that is not enough)",
    StrategyNames.Reencode => "decode and re-encode with ffmpeg",
    _ => "nothing can be done",
};

static async Task<int> RepairOne(FileInfo file, RepairOptions options, CancellationToken cancellationToken)
{
    Console.WriteLine($"Repairing {file.FullName}");
    bool live = !Console.IsOutputRedirected;
    string lastStage = "";
    var progress = new InlineProgress<RepairProgress>(p =>
    {
        if (live)
        {
            string percent = p.Fraction is { } f ? $" {f * 100,3:0}%" : "";
            string detail = p.Detail is { } d ? $" {d}" : "";
            Console.Write($"\r  {p.Stage}{percent}{detail}".PadRight(70));
        }
        else if (p.Stage != lastStage)
        {
            Console.WriteLine($"  {p.Stage}");
        }
        lastStage = p.Stage;
    });

    RepairResult result;
    try
    {
        result = await new RepairEngine().RepairAsync(file.FullName, options, progress, cancellationToken);
    }
    catch (OperationCanceledException)
    {
        if (live) Console.WriteLine();
        Console.Error.WriteLine("  Cancelled.");
        return ExitFailed;
    }
    if (live && lastStage.Length > 0) Console.Write("\r" + new string(' ', 70) + "\r");

    if (result.Diagnosis is { } diagnosis)
    {
        foreach (var issue in diagnosis.Issues.Where(i => i.Severity != IssueSeverity.Info))
            Console.WriteLine($"  Found: {issue.Message}");
    }
    foreach (var message in result.Messages) Console.WriteLine($"  {message}");

    switch (result.Status)
    {
        case RepairStatus.Repaired:
            Console.WriteLine($"  Repaired with {result.Strategy}: {result.OutputPath}");
            if (result.Probe is { } probe) Console.WriteLine($"  Output: {probe.Describe()}");
            if (result.DecodeErrors is { } errors)
                Console.WriteLine(errors == 0 ? "  Full decode check: no errors." : $"  Full decode check: {errors:N0} error lines; expect visible glitches at damaged spots.");
            return ExitOk;
        case RepairStatus.Partial:
            Console.WriteLine("  Partially recovered: no finished video file was produced.");
            return ExitFailed;
        case RepairStatus.MissingDependency:
            Console.WriteLine("  Not repaired: ffmpeg is required for this step.");
            return ExitUsageOrDependency;
        default:
            Console.WriteLine("  Not repaired.");
            return ExitFailed;
    }
}
