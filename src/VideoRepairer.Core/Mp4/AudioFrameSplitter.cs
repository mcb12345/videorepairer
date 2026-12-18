using System.Buffers.Binary;

namespace VideoRepairer.Core.Mp4;

public sealed record AudioSplitResult(List<ByteRange> Frames, long DroppedBytes);

/// <summary>
/// Raw AAC frames carry no length, so without an index their boundaries have to be inferred.
/// Each non-video region is cut into frames by picking the cheapest chain of plausible frame starts:
/// starts whose first two bytes were seen in the reference are free, starts matching only the first
/// byte cost more, and frame sizes far from the reference's mean cost a little.
/// </summary>
public static class AudioFrameSplitter
{
    private const int MaxRegionBytes = 64 * 1024 * 1024;
    private const int MaxAdtsPayload = 8191 - 7;
    private const double WeakStartCost = 3;
    private const double UnknownStartCost = 6;
    private const double SkippedStartCost = 2;
    private const double MissingEndMarkerCost = 4;

    public static AudioSplitResult SplitAac(Stream stream, IReadOnlyList<ByteRange> regions, AacModel model, CancellationToken cancellationToken = default)
    {
        var frames = new List<ByteRange>();
        long dropped = 0;

        // The broken file itself is the best witness: it may use constant-size frames even when the reference does not.
        int fixedSize = DetectFixedFrameSize(stream, regions, model);
        if (fixedSize == 0) fixedSize = model.FixedFrameSize;
        if (fixedSize > 0) model = model with { MinSize = fixedSize, MaxSize = fixedSize, MeanSize = fixedSize };

        foreach (var region in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (region.Length < 2 || region.Length > MaxRegionBytes)
            {
                dropped += region.Length;
                continue;
            }
            if (fixedSize > 0 && region.Length % fixedSize == 0)
            {
                for (long p = region.Start; p < region.End; p += fixedSize)
                    frames.Add(new ByteRange(p, p + fixedSize));
                continue;
            }
            var data = new byte[region.Length];
            stream.Position = region.Start;
            stream.ReadExactly(data);

            int covered = 0;
            foreach (var (start, end) in SplitRegion(data, model))
            {
                frames.Add(new ByteRange(region.Start + start, region.Start + end));
                covered = end;
            }
            dropped += region.Length - covered;
        }
        return new AudioSplitResult(frames, dropped);
    }

    /// <summary>
    /// Constant-bitrate encoders pad every frame to one size. That shows up as audio regions whose lengths
    /// share a common divisor, with a plausible frame start at every multiple of it. Returns 0 if not found.
    /// </summary>
    public static int DetectFixedFrameSize(Stream stream, IReadOnlyList<ByteRange> regions, AacModel model)
    {
        const int minFrame = 32, regionsToCheck = 50;

        var lengths = regions.Where(r => r.Length is >= minFrame and <= MaxRegionBytes)
            .GroupBy(r => r.Length).OrderByDescending(g => g.Count()).ToList();
        int total = lengths.Sum(g => g.Count());
        if (total < 8) return 0;

        // Common divisor of the lengths that occur often. One-off lengths are regions where audio is
        // mixed with something else, and must not spoil the divisor.
        long divisor = 0;
        int covered = 0;
        int frequent = Math.Max(3, total / 200);
        foreach (var group in lengths.Where(g => g.Count() >= frequent))
        {
            divisor = Gcd(divisor, group.Key);
            covered += group.Count();
        }
        if (covered < total * 0.6 || divisor < minFrame || divisor > MaxAdtsPayload) return 0;

        // The divisor could be several frames long; take the smallest step at which every position looks like a frame start.
        Span<byte> lead = stackalloc byte[1];
        for (int size = minFrame; size <= divisor; size++)
        {
            if (divisor % size != 0) continue;
            int checkedStarts = 0, plausible = 0;
            foreach (var region in regions.Where(r => r.Length >= size && r.Length % size == 0 && r.Length <= MaxRegionBytes).Take(regionsToCheck))
            {
                for (long p = region.Start; p < region.End; p += size)
                {
                    stream.Position = p;
                    if (stream.Read(lead) != 1) return 0;
                    checkedStarts++;
                    if (model.LeadBytes.Contains(lead[0])) plausible++;
                }
            }
            if (checkedStarts >= 16 && plausible >= checkedStarts * 0.98) return size;
        }
        return 0;
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    /// <summary>Returns frame [start, end) offsets covering a prefix of <paramref name="data"/> (all of it when a full tiling exists).</summary>
    public static List<(int Start, int End)> SplitRegion(ReadOnlySpan<byte> data, AacModel model)
    {
        int n = data.Length;
        int lo = Math.Max(2, (int)(model.MinSize * 0.6));
        int hi = Math.Min(MaxAdtsPayload, (int)(model.MaxSize * 1.5) + 16);

        // Candidate frame starts, in offset order; the region end is the final node.
        var offsets = new List<int> { 0 };
        var nodeCosts = new List<double> { StartCost(data, 0, model, unknown: UnknownStartCost) };
        for (int i = 1; i + 1 < n; i++)
        {
            double c = StartCost(data, i, model, unknown: double.PositiveInfinity);
            if (double.IsPositiveInfinity(c)) continue;
            offsets.Add(i);
            nodeCosts.Add(c);
        }
        offsets.Add(n);
        nodeCosts.Add(0);

        int count = offsets.Count;

        // strongBefore[k]: how many confident frame starts sit among nodes [0, k). A frame that swallows one is suspect.
        var strongBefore = new int[count + 1];
        for (int k = 0; k < count; k++)
            strongBefore[k + 1] = strongBefore[k] + (k < count - 1 && nodeCosts[k] == 0 ? 1 : 0);
        var best = new double[count];
        var previous = new int[count];
        Array.Fill(best, double.PositiveInfinity);
        Array.Fill(previous, -1);
        best[0] = nodeCosts[0];

        for (int i = 0; i < count - 1; i++)
        {
            if (double.IsPositiveInfinity(best[i])) continue;
            for (int j = i + 1; j < count; j++)
            {
                int size = offsets[j] - offsets[i];
                if (size > hi) break;
                if (size < lo) continue;
                int skippedStarts = strongBefore[j] - strongBefore[i + 1];
                double cost = best[i] + Math.Abs(size - model.MeanSize) / model.MeanSize + nodeCosts[j] + skippedStarts * SkippedStartCost;
                if (model.EndMarkerReliable && !EndsWithEndMarker(data.Slice(offsets[j] - 2, 2))) cost += MissingEndMarkerCost;
                if (cost < best[j])
                {
                    best[j] = cost;
                    previous[j] = i;
                }
            }
        }

        // Prefer a tiling that reaches the end; otherwise keep the longest reachable prefix.
        int last = count - 1;
        while (last > 0 && double.IsPositiveInfinity(best[last])) last--;

        var frames = new List<(int, int)>();
        for (int node = last; previous[node] >= 0; node = previous[node])
            frames.Add((offsets[previous[node]], offsets[node]));
        frames.Reverse();
        return frames;
    }

    /// <summary>
    /// An AAC frame finishes with the 3-bit END element (111) followed by zero bits up to the byte boundary.
    /// Random bytes pass this about one time in eight, so it is a cheap check on where a frame may end.
    /// </summary>
    public static bool EndsWithEndMarker(ReadOnlySpan<byte> lastTwoBytes)
    {
        byte last = lastTwoBytes[1];
        if (last == 0) return false;
        int value = (lastTwoBytes[0] << 8) | last;
        return ((value >> System.Numerics.BitOperations.TrailingZeroCount(last)) & 7) == 7;
    }

    private static double StartCost(ReadOnlySpan<byte> data, int offset, AacModel model, double unknown)
    {
        if (offset + 1 < data.Length && model.Prefixes.Contains(BinaryPrimitives.ReadUInt16BigEndian(data[offset..])))
            return 0;
        return model.LeadBytes.Contains(data[offset]) ? WeakStartCost : unknown;
    }
}
