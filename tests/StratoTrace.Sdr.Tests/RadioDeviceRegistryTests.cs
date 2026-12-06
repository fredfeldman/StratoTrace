using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

public class RadioDeviceRegistryTests
{
    private static RadioDeviceInfo Info(string id) => new()
    {
        Driver = "fake",
        Label = $"Fake {id}",
        DeviceString = $"driver=fake,id={id}",
    };

    [Fact]
    public async Task OpenAsync_FailsWhenNoBackendOffersTheDevice()
    {
        var factory = new FakeFactory(Info("a"));
        var registry = new RadioDeviceRegistry([factory], NullLogger<RadioDeviceRegistry>.Instance);

        var ex = await Assert.ThrowsAsync<SoapyException>(() => registry.OpenAsync(Info("missing")));

        Assert.Contains("not found", ex.Message);
        Assert.Equal(0, factory.OpenCount);
        Assert.Null(registry.Current);
    }

    [Fact]
    public async Task OpenAsync_UsesTheBackendThatEnumeratesTheDevice()
    {
        var first = new FakeFactory(Info("a"));
        var second = new FakeFactory(Info("b"));
        var registry = new RadioDeviceRegistry([first, second], NullLogger<RadioDeviceRegistry>.Instance);

        var device = await registry.OpenAsync(Info("b"));

        Assert.Equal(0, first.OpenCount);
        Assert.Equal(1, second.OpenCount);
        Assert.Same(device, registry.Current);
        await registry.CloseAsync();
    }

    [Fact]
    public async Task ConcurrentOpens_AreSerializedAndLeaveOneDeviceOpen()
    {
        var factory = new FakeFactory(Info("a")) { OpenDelay = TimeSpan.FromMilliseconds(50) };
        var registry = new RadioDeviceRegistry([factory], NullLogger<RadioDeviceRegistry>.Instance);

        var opens = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => registry.OpenAsync(Info("a"))))
            .ToArray();
        var devices = await Task.WhenAll(opens);

        Assert.Equal(1, factory.MaxConcurrentOpens);
        Assert.Equal(4, factory.OpenCount);

        var stillOpen = devices.Cast<FakeDevice>().Where(d => !d.IsDisposed).ToArray();
        var survivor = Assert.Single(stillOpen);
        Assert.Same(survivor, registry.Current);

        await registry.CloseAsync();
        Assert.True(survivor.IsDisposed);
    }

    private sealed class FakeFactory(params RadioDeviceInfo[] devices) : IRadioDeviceFactory
    {
        private int _concurrent;

        public TimeSpan OpenDelay { get; init; }

        public int OpenCount;

        public int MaxConcurrentOpens;

        public string Name => "fake";

        public bool IsAvailable => true;

        public IReadOnlyList<RadioDeviceInfo> Enumerate() => devices;

        public IRadioDevice Open(RadioDeviceInfo info)
        {
            var now = Interlocked.Increment(ref _concurrent);
            InterlockedMax(ref MaxConcurrentOpens, now);
            Interlocked.Increment(ref OpenCount);

            Thread.Sleep(OpenDelay);

            Interlocked.Decrement(ref _concurrent);
            return new FakeDevice(info);
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)) &&
                   Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }

    private sealed class FakeDevice(RadioDeviceInfo info) : IRadioDevice
    {
        private readonly Channel<IqBlock> _samples = Channel.CreateUnbounded<IqBlock>();

        public bool IsDisposed { get; private set; }

        public RadioDeviceInfo Info => info;

        public RadioDeviceCapabilities Capabilities => throw new NotSupportedException();

        public bool IsStreaming => false;

        public double CenterFrequency => 0;

        public double SampleRate => 0;

        public ChannelReader<IqBlock> Samples => _samples.Reader;

        public void SetCenterFrequency(double hertz)
        {
        }

        public void SetSampleRate(double samplesPerSecond)
        {
        }

        public void SetAntenna(string antenna)
        {
        }

        public void SetGain(double decibels)
        {
        }

        public void SetGain(string element, double decibels)
        {
        }

        public void SetAutomaticGain(bool enabled)
        {
        }

        public void SetFrequencyCorrection(double partsPerMillion)
        {
        }

        public void WriteDriverSetting(string key, string value)
        {
        }

        public string? ReadDriverSetting(string key) => null;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
