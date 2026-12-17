using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>
/// Critical-path regression evidence for layer unpack, container preparation, and commit export
/// (FEAT-11-011, FEAT-21). Every measurement is compared with the pinned <c>performance-baseline.json</c>
/// and its explicit tolerance, and the measured values are written with environment and artifact identity
/// to <c>artifacts/perf/mauve-storage-&lt;arch&gt;.json</c>. Allocation budgets are process-wide and run in
/// a collection that disables parallelization; latency medians use a wide tolerance for host noise.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PerformanceTests
{
    private const int Entries = 2_000;
    private const int LatencyIterations = 9;

    private static readonly string PerformanceOutputDirectory = typeof(PerformanceTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "StoragePerformanceOutputDirectory").Value!;

    private static readonly Lock ResultsLock = new();

    [TestMethod(Requires = StorageTestLane.OptimizedBuild)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-020 Bounded streaming and performance evidence")]
    public async Task Layer_unpack_stays_within_the_allocation_and_latency_baselines()
    {
        var layer = await RepresentativeLayer().BuildAsync(OciCompression.Uncompressed).ConfigureAwait(false);
        _ = await UnpackOnceAsync(layer).ConfigureAwait(false);

        var samples = new double[LatencyIterations];
        var allocated = new long[LatencyIterations];
        for (var index = 0; index < samples.Length; index++)
        {
            (samples[index], allocated[index]) = await UnpackOnceAsync(layer).ConfigureAwait(false);
        }

        AssertWithinBaseline("unpackAllocatedBytesPerEntry", Median(allocated) / Entries);
        AssertWithinBaseline("unpackMicrosecondsPerEntryMedian", (long)(Median(samples) / Entries));
    }

    [TestMethod(Requires = StorageTestLane.OptimizedBuild)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-020 Bounded streaming and performance evidence")]
    public async Task Overlay_container_preparation_stays_within_the_latency_baseline()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var layer = await RepresentativeLayer().BuildAsync(OciCompression.Uncompressed).ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, layer).ConfigureAwait(false);
        var image = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = OciLayerStoreTests.PortablePolicy }, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);

        var samples = new double[LatencyIterations];
        for (var index = -1; index < samples.Length; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var container = await layers.CreateContainerAsync(SnapshotKey.Create("container/" + (index + 1)), image.ChainId, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
            await using (container.ConfigureAwait(false))
            {
                _ = container.GetMountPlan();
                if (index >= 0)
                {
                    samples[index] = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
                }
            }
        }

        AssertWithinBaseline("overlayPrepareMicrosecondsMedian", (long)Median(samples));
    }

    [TestMethod(Requires = StorageTestLane.OptimizedBuild)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-020 Bounded streaming and performance evidence")]
    public async Task Commit_export_stays_within_the_allocation_baseline()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var container = await layers.CreateContainerAsync(SnapshotKey.Create("work"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        using (var writer = container.OpenWriter(SnapshotStoreTests.WriterOptions))
        {
            for (var index = 0; index < Entries; index++)
            {
                await SnapshotStoreTests.WriteAsync(writer, "f" + index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture), "content").ConfigureAwait(false);
            }

            writer.Complete();
        }

        var options = new OciCommitOptions { Compression = OciCompression.Uncompressed };
        _ = await layers.ExportDiffAsync(container.Key, Stream.Null, options, TestContext.CancellationToken).ConfigureAwait(false);
        var allocated = new long[LatencyIterations];
        for (var index = 0; index < allocated.Length; index++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            _ = await layers.ExportDiffAsync(container.Key, Stream.Null, options, TestContext.CancellationToken).ConfigureAwait(false);
            allocated[index] = GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        AssertWithinBaseline("exportAllocatedBytesPerEntry", Median(allocated) / Entries);
    }

    private static LayerBuilder RepresentativeLayer()
    {
        var builder = new LayerBuilder();
        for (var directory = 0; directory < 20; directory++)
        {
            var name = "d" + directory.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            _ = builder.Directory(name);
            for (var file = 0; file < (Entries / 20) - 1; file++)
            {
                _ = builder.File(name + "/f" + file.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), "content of a small file");
            }
        }

        return builder;
    }

    private static async Task<(double Microseconds, long AllocatedBytes)> UnpackOnceAsync(LayerBuilder.Layer layer)
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var options = new OciUnpackOptions { Policy = OciLayerStoreTests.PortablePolicy };
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        _ = await layers.UnpackAsync([layer.Descriptor], options, test.Lease).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
        return (elapsed, GC.GetTotalAllocatedBytes(precise: true) - before);
    }

    private static T Median<T>(T[] samples)
    {
        var sorted = samples.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static void AssertWithinBaseline(string metric, long measured)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "performance-baseline.json");
        using var baseline = JsonDocument.Parse(File.ReadAllBytes(path));
        var entry = baseline.RootElement.GetProperty("metrics").GetProperty(metric);
        var expected = entry.GetProperty("baseline").GetInt64();
        var tolerance = entry.GetProperty("tolerance").GetDouble();
        var limit = (long)Math.Ceiling(expected * tolerance);
        RecordResult(metric, measured, expected, limit);
        Assert.IsLessThanOrEqualTo(
            limit, measured,
            $"{metric} measured {measured}, above the pinned baseline {expected} x {tolerance} = {limit}.");
    }

    private static void RecordResult(string metric, long measured, long baseline, long limit)
    {
        var directory = PerformanceOutputDirectory;
        var path = Path.Combine(directory, RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "mauve-storage-arm64.json" : "mauve-storage-x64.json");
        lock (ResultsLock)
        {
            _ = Directory.CreateDirectory(directory);
            var previous = new Dictionary<string, (long Measured, long Baseline, long Limit)>(StringComparer.Ordinal);
            if (File.Exists(path))
            {
                using var existing = JsonDocument.Parse(File.ReadAllBytes(path));
                foreach (var property in existing.RootElement.GetProperty("metrics").EnumerateObject())
                {
                    previous[property.Name] = (
                        property.Value.GetProperty("measured").GetInt64(),
                        property.Value.GetProperty("baseline").GetInt64(),
                        property.Value.GetProperty("limit").GetInt64());
                }
            }

            previous[metric] = (measured, baseline, limit);
            using var stream = File.Create(path);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteStartObject("environment");
            writer.WriteString("kernel", File.ReadAllText("/proc/sys/kernel/osrelease").Trim());
            writer.WriteString("architecture", RuntimeInformation.ProcessArchitecture.ToString());
            writer.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            writer.WriteNumber("processorCount", Environment.ProcessorCount);
            writer.WriteString("testRoot", StorageTestEnvironment.TestRoot);
            writer.WriteEndObject();
            writer.WriteStartObject("artifacts");
            writer.WriteString("storageAssemblyMvid", typeof(StorageStore).Assembly.ManifestModule.ModuleVersionId.ToString());
            writer.WriteString("storageOciAssemblyMvid", typeof(OciLayerStore).Assembly.ManifestModule.ModuleVersionId.ToString());
            writer.WriteEndObject();
            writer.WriteStartObject("metrics");
            foreach (var (name, value) in previous.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(name);
                writer.WriteNumber("measured", value.Measured);
                writer.WriteNumber("baseline", value.Baseline);
                writer.WriteNumber("limit", value.Limit);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
