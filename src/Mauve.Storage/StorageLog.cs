using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Mauve.Storage;

internal static partial class StorageLog
{
    [LoggerMessage(EventId = 3001, Level = LogLevel.Error, Message = "[MS-STORAGE-0001] Storage store {Root} could not be opened: {Detail}.")]
    public static partial void StoreOpenFailed(ILogger logger, string root, string detail);

    [LoggerMessage(EventId = 3011, Level = LogLevel.Information, Message = "[MS-STORAGE-0011] Garbage collection removed {Blobs} blobs and {Snapshots} snapshots, reclaiming {Bytes} bytes in {ElapsedMilliseconds} ms.")]
    public static partial void GarbageCollected(ILogger logger, int blobs, int snapshots, long bytes, long elapsedMilliseconds);

    [LoggerMessage(EventId = 3012, Level = LogLevel.Warning, Message = "[MS-STORAGE-0012] Discarded incomplete store entry {Entry}: {Reason}.")]
    public static partial void EntryDiscarded(ILogger logger, string entry, string reason);

    [LoggerMessage(EventId = 3016, Level = LogLevel.Information, Message = "[MS-STORAGE-0016] Unpacked layer {Digest} into snapshot {Key} ({Entries} entries, {Bytes} bytes) in {ElapsedMilliseconds} ms.")]
    public static partial void LayerUnpacked(ILogger logger, string digest, string key, long entries, long bytes, long elapsedMilliseconds);

    [LoggerMessage(EventId = 3018, Level = LogLevel.Warning, Message = "[MS-STORAGE-0018] Garbage collection could not reach its target; {RemainingBytes} bytes remain in use and {FreeBytes} bytes are free.")]
    public static partial void CapacityExhausted(ILogger logger, long remainingBytes, long freeBytes);
}

/// <summary>Mauve.Storage instrumentation (<c>Mauve.Storage</c> meter).</summary>
public static class StorageMetrics
{
    /// <summary>The meter name.</summary>
    public const string MeterName = "Mauve.Storage";

    private static readonly Meter Meter = new(MeterName);

    internal static Counter<long> BlobIngested { get; } = Meter.CreateCounter<long>(
        "mauve.storage.blob.ingested",
        unit: "By",
        description: "Verified bytes published into the blob store.");

    internal static Counter<long> LayerUnpacks { get; } = Meter.CreateCounter<long>(
        "mauve.storage.layer.unpacks",
        unit: "{layer}",
        description: "Layer unpack attempts by outcome (unpacked, reused, or an MS-STORAGE code).");

    internal static Histogram<double> LayerUnpackDuration { get; } = Meter.CreateHistogram<double>(
        "mauve.storage.layer.unpack.duration",
        unit: "s",
        description: "Time spent unpacking one layer into a committed snapshot.");

    internal static Counter<long> GcReclaimed { get; } = Meter.CreateCounter<long>(
        "mauve.storage.gc.reclaimed",
        unit: "By",
        description: "Bytes reclaimed by garbage collection by kind (blob or snapshot).");

    /// <summary>Records one layer unpack outcome. Intended for <c>Mauve.Storage.Oci</c> and other unpackers.</summary>
    /// <param name="outcome"><c>unpacked</c>, <c>reused</c>, or an <c>MS-STORAGE-NNNN</c> code.</param>
    /// <param name="elapsed">Elapsed time, recorded only for <c>unpacked</c>.</param>
    public static void RecordLayerUnpack(string outcome, TimeSpan elapsed)
    {
        ArgumentException.ThrowIfNullOrEmpty(outcome);
        LayerUnpacks.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (outcome == "unpacked")
        {
            LayerUnpackDuration.Record(elapsed.TotalSeconds);
        }
    }

    internal static void RecordReclaimed(string kind, long bytes)
    {
        if (bytes > 0)
        {
            GcReclaimed.Add(bytes, new KeyValuePair<string, object?>("kind", kind));
        }
    }
}
