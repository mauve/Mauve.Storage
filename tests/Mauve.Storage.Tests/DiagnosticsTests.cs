using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>The diagnostic catalogue and the <c>Mauve.Storage</c> meter.</summary>
public sealed class DiagnosticsTests
{
    private static readonly string[] Severities = ["Critical", "Error", "Information", "Warning"];

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-018")]
    public void Diagnostic_catalogue_is_complete_and_stable()
    {
        var codes = StorageErrorCodes.Definitions.Select(definition => definition.Code).ToArray();
        var constants = typeof(StorageErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToArray();

        Assert.Equal(codes.Length, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.Matches("^MS-STORAGE-[0-9]{4}$", code));
        Assert.Equal(constants.Order(StringComparer.Ordinal), codes.Order(StringComparer.Ordinal));
        Assert.All(StorageErrorCodes.Definitions, definition =>
        {
            Assert.StartsWith("FEAT-21-", definition.RequirementId, StringComparison.Ordinal);
            Assert.Contains(definition.Severity, Severities);
            Assert.False(string.IsNullOrWhiteSpace(definition.Description));
            Assert.False(string.IsNullOrWhiteSpace(definition.OperatorAction));
        });
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-018")]
    public void Exceptions_carry_their_code_in_the_message()
    {
        var exception = new StorageException(StorageErrorCodes.NotFound, "snapshot 'x' does not exist");

        Assert.Equal(StorageErrorCodes.NotFound, exception.Code);
        Assert.Equal("[MS-STORAGE-0004] snapshot 'x' does not exist", exception.Message);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-018")]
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

        _ = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = OciLayerStoreTests.PortablePolicy }, test.Lease).ConfigureAwait(false);
        _ = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = OciLayerStoreTests.PortablePolicy }, test.Lease).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var result = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) }).ConfigureAwait(false);
        listener.RecordObservableInstruments();

        Assert.Contains(measurements, m => m is { Instrument: "mauve.storage.blob.ingested" } && m.Value >= layer.Descriptor.Size);
        Assert.Contains(measurements, m => m is { Instrument: "mauve.storage.layer.unpacks", Tag: "unpacked", Value: 1 });
        Assert.Contains(measurements, m => m is { Instrument: "mauve.storage.layer.unpacks", Tag: "reused", Value: 1 });
        Assert.True(result.ReclaimedBytes > 0);
        Assert.Contains(measurements, m => m.Instrument == "mauve.storage.gc.reclaimed" && m.Tag is "blob" or "snapshot");
    }
}
