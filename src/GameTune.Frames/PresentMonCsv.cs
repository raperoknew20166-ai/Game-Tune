using System.Globalization;

namespace GameTune.Frames;

internal static class PresentMonCsv
{
    internal const string Header =
        "Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped,TimeInSeconds,msInPresentAPI,msBetweenPresents";

    private const int MaxSwapChains = 128;

    internal static FrameCaptureResult Summarize(string csv, int processId, CancellationToken cancellationToken)
    {
        var chains = new Dictionary<ulong, List<double>>();
        bool foundHeader = false;
        foreach (var range in csv.AsSpan().Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = csv.AsSpan(range).Trim();
            if (line.IsEmpty)
                continue;

            if (!foundHeader)
            {
                if (!line.TrimStart('\uFEFF').SequenceEqual(Header))
                    return new(FrameCaptureStatus.InvalidOutput);

                foundHeader = true;
                continue;
            }

            if (!TryReadRow(line, processId, out ulong chain, out double milliseconds))
                return new(FrameCaptureStatus.InvalidOutput);
            if (milliseconds <= 0 || !double.IsFinite(milliseconds))
                continue;

            if (!chains.TryGetValue(chain, out var samples))
            {
                if (chains.Count >= MaxSwapChains)
                    return new(FrameCaptureStatus.OutputLimitExceeded);

                chains.Add(chain, samples = []);
            }
            samples.Add(milliseconds);
        }

        if (chains.Count == 0)
            return new(FrameCaptureStatus.NoSamples);

        // Each interval belongs to one swap chain; mixing chains overstates the presentation rate.
        var dominant = chains.OrderByDescending(entry => entry.Value.Count).ThenBy(entry => entry.Key).First().Value;
        dominant.Sort();
        int count = dominant.Count;
        int slowestCount = (count + 99) / 100;
        double mean = dominant.Average();
        double slowestMean = dominant.Skip(count - slowestCount).Average();
        double? tail = count >= 1000 ? 1000 / dominant.Skip(count - (count + 999) / 1000).Average() : null;
        double fps = 1000 / mean;
        double lowFps = 1000 / slowestMean;
        if (!double.IsFinite(fps) || !double.IsFinite(lowFps) || fps <= 0 || lowFps <= 0)
            return new(FrameCaptureStatus.InvalidOutput);

        double median = Percentile(dominant, 50);
        var longThresholdMs = Math.Max(50, 2.5 * median);
        return new(FrameCaptureStatus.Success, new(count, mean, median,
            Percentile(dominant, 95), Percentile(dominant, 99), fps, lowFps, tail, dominant.Count(ms => ms > longThresholdMs)));
    }

    private static double Percentile(List<double> sorted, int percent) =>
        sorted[(sorted.Count * percent + 99) / 100 - 1];

    private static bool TryReadRow(ReadOnlySpan<char> row, int processId, out ulong chain, out double milliseconds)
    {
        chain = 0;
        milliseconds = 0;

        // Upstream writes the application name without CSV escaping. Read the fixed suffix
        // from the right, so commas in a filename cannot shift the PID or metric columns.
        for (int column = 9; column >= 1; column--)
        {
            int separator = row.LastIndexOf(',');
            if (separator < 0)
                return false;

            var field = row[(separator + 1)..];
            row = row[..separator];
            switch (column)
            {
                case 9:
                    double.TryParse(field, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out milliseconds);
                    break;
                case 2:
                    if (!field.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                        !ulong.TryParse(field[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out chain))
                        return false;
                    break;
                case 1:
                    if (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid != processId)
                        return false;
                    break;
            }
        }

        return true;
    }
}
