using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>The diagnostic catalogue and the <c>Mauve.Storage</c> meter.</summary>
[TestClass]
public sealed class DiagnosticsTests
{
    private static readonly string[] Severities = ["Critical", "Error", "Information", "Warning"];

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-018 Diagnostics and logging")]
    public void Diagnostic_catalogue_is_complete_and_stable()
    {
        var codes = StorageErrorCodes.Definitions.Select(definition => definition.Code).ToArray();
        var constants = typeof(StorageErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToArray();

        Assert.HasCount(codes.Length, codes.Distinct(StringComparer.Ordinal));
        Check.All(codes, code => Assert.MatchesRegex("^MS-STORAGE-[0-9]{4}$", code));
        Assert.AreSequenceEqual(constants.Order(StringComparer.Ordinal), codes.Order(StringComparer.Ordinal));
        Check.All(StorageErrorCodes.Definitions, definition =>
        {
            Assert.StartsWith("FEAT-21-", definition.RequirementId, StringComparison.Ordinal);
            Assert.Contains(definition.Severity, Severities);
            Assert.IsFalse(string.IsNullOrWhiteSpace(definition.Description));
            Assert.IsFalse(string.IsNullOrWhiteSpace(definition.OperatorAction));
        });
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-018 Diagnostics and logging")]
    public void Exceptions_carry_their_code_in_the_message()
    {
        var exception = new StorageException(StorageErrorCodes.NotFound, "snapshot 'x' does not exist");

        Assert.AreEqual(StorageErrorCodes.NotFound, exception.Code);
        Assert.AreEqual("[MS-STORAGE-0004] snapshot 'x' does not exist", exception.Message);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-018 Diagnostics and logging")]
    public async Task Meter_records_ingested_bytes_unpack_outcomes_and_reclaimed_bytes()
    {
        var measurements = new ConcurrentBag<(string Instrument, long Value, string? Tag)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Mauve.Storage")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? tag = null;
            foreach (var item in tags)
            {
                tag = item.Value as string;
            }

            measurements.Add((instrument.Name, value, tag));
        });
        listener.Start();

        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().Directory("etc").File("etc/metrics-test", "metrics").BuildAsync(OciCompression.Gzip).ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);

        _ = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = OciLayerStoreTests.PortablePolicy }, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        _ = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = OciLayerStoreTests.PortablePolicy }, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var result = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) }, TestContext.CancellationToken).ConfigureAwait(false);
        listener.RecordObservableInstruments();

        Assert.Contains(m => m is { Instrument: "mauve.storage.blob.ingested" } && m.Value >= layer.Descriptor.Size, measurements);
        Assert.Contains(m => m is { Instrument: "mauve.storage.layer.unpacks", Tag: "unpacked", Value: 1 }, measurements);
        Assert.Contains(m => m is { Instrument: "mauve.storage.layer.unpacks", Tag: "reused", Value: 1 }, measurements);
        Assert.IsGreaterThan(0, result.ReclaimedBytes);
        Assert.Contains(m => m.Instrument == "mauve.storage.gc.reclaimed" && m.Tag is "blob" or "snapshot", measurements);
    }

    public TestContext TestContext { get; set; } = null!;
}
