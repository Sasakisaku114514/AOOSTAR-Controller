using AOOSTAR.AgentService.Composition;
using AOOSTAR.Application.Safety;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Guardian.Tests;

public sealed class CpuSamplingTests
{
    [Fact]
    public async Task MissingWholeFrameUsesOnlyFreshPackageSample()
    {
        var clock = new FakeTimeProvider();
        var source = new Source();
        var policy = SafetyPolicy.Default;
        var requests = 0;
        var sample = Temp(clock.GetUtcNow());
        await using var provider = new CriticalTemperatureRetentionProvider(source, policy.CriticalSensors, policy, clock)
        {
            ReadCpuOnly = _ => { requests++; return Task.FromResult<SensorReading?>(sample); }
        };
        source.Frame = [sample];
        await provider.ReadAsync(default);
        Assert.Equal(0, requests);

        clock.Advance(TimeSpan.FromSeconds(2));
        source.Frame = [];
        sample = Temp(clock.GetUtcNow()) with { Value = 68 };
        Assert.Equal(sample, Assert.Single(await provider.ReadAsync(default)));
        Assert.Equal(1, requests);

        clock.Advance(TimeSpan.FromSeconds(4));
        sample = sample with { Id = new SensorId("gpu.igpu.temperature"), Timestamp = clock.GetUtcNow() };
        var retained = Assert.Single(await provider.ReadAsync(default));
        Assert.Equal(SafetyPolicy.DefaultCriticalSensor, retained.Id);
        var monitor = new CriticalTemperatureMonitor(policy.CriticalSensors, policy);
        monitor.Record(clock.GetUtcNow(), [retained]);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(monitor.IsCurrentlyValid(clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(monitor.IsCurrentlyValid(clock.GetUtcNow()));
        Assert.Empty(await provider.ReadAsync(default));
        sample = Temp(clock.GetUtcNow().AddSeconds(-6));
        Assert.Empty(await provider.ReadAsync(default));
        sample = Temp(clock.GetUtcNow()) with { Value = double.NaN };
        Assert.Empty(await provider.ReadAsync(default));
    }

    private static SensorReading Temp(DateTimeOffset at) =>
        new(SafetyPolicy.DefaultCriticalSensor, SensorKind.Temperature, 53, "°C", at, CapabilityState.Supported, ErrorCode.Ok, "CPU");

    private sealed class Source : ISensorProvider
    {
        public IReadOnlyList<SensorReading> Frame = [];
        public string ProviderName => "test";
        public ProviderHealth Health => ProviderHealth.Healthy;
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct) => Task.FromResult(Frame);
        public Task ReinitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
