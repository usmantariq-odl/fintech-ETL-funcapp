using System.Globalization;

namespace CSVReader;

// Immutable snapshot shared by the input-size check and extractor for each scan.
internal sealed record ArchiveExtractionLimits(int MaxEntries, long MaxEntryBytes, long MaxTotalBytes, long MaxInputBytes)
{
    public static ArchiveExtractionLimits Load()
    {
        long Read(string name, long fallback, long maximum)
        {
            var raw = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1 || value > maximum)
                throw new InvalidOperationException($"{name} must be an integer from 1 to {maximum} (byte limits use bytes).");
            return value;
        }
        var limits = new ArchiveExtractionLimits(
            (int)Read("EtlArchiveMaxEntries", ArchiveFiles.MaxEntries, 100000),
            Read("EtlArchiveMaxEntryBytes", ArchiveFiles.MaxEntryBytes, 2_000_000_000),
            Read("EtlArchiveMaxTotalBytes", ArchiveFiles.MaxTotalBytes, 4_000_000_000),
            Read("EtlArchiveMaxInputBytes", ArchiveFiles.MaxTotalBytes, 2_000_000_000));
        if (limits.MaxEntryBytes > limits.MaxTotalBytes)
            throw new InvalidOperationException("EtlArchiveMaxEntryBytes must not exceed EtlArchiveMaxTotalBytes.");
        return limits;
    }

    public void ValidateInput(long bytes)
    {
        if (bytes > MaxInputBytes)
            throw Exceeded("EtlArchiveMaxInputBytes", bytes, MaxInputBytes, null);
    }

    internal static InvalidDataException Exceeded(string setting, long observed, long limit, string entry) => new(
        $"Archive exceeds extraction limits: {setting}; observed={observed}; limit={limit}"
        + (entry == null ? "." : $"; entry='{entry}'."));
}
