using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

public class IqReplayRadioDeviceTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    [Fact]
    public void Convert_ComplexFloat32_IsABitwiseCast()
    {
        var samples = new[] { new Complex32(0.5f, -0.25f), new Complex32(-1f, 1f) };
        var bytes = new byte[samples.Length * 8];
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).CopyTo(bytes);

        var destination = new Complex32[samples.Length];
        IqReplayRadioDevice.Convert(bytes, destination, IqSampleFormat.ComplexFloat32);

        Assert.Equal(samples, destination);
    }

    [Fact]
    public void Convert_ComplexInt16_ScalesToUnitRange()
    {
        // +16384 -> +0.5, -16384 -> -0.5
        var bytes = new byte[] { 0x00, 0x40, 0x00, 0xC0 };
        var destination = new Complex32[1];

        IqReplayRadioDevice.Convert(bytes, destination, IqSampleFormat.ComplexInt16);

        Assert.Equal(0.5f, destination[0].Real, 4);
        Assert.Equal(-0.5f, destination[0].Imaginary, 4);
    }

    [Fact]
    public void Convert_ComplexUInt8_CentresOnZero()
    {
        var bytes = new byte[] { 255, 0 };
        var destination = new Complex32[1];

        IqReplayRadioDevice.Convert(bytes, destination, IqSampleFormat.ComplexUInt8);

        Assert.Equal(1f, destination[0].Real, 2);
        Assert.Equal(-1f, destination[0].Imaginary, 2);
    }

    [Fact]
    public async Task Replay_DeliversEveryRecordedSampleInOrder()
    {
        const int sampleCount = 40_000;
        var path = WriteCapture(sampleCount);

        await using var device = new IqReplayRadioDevice(new IqReplayOptions
        {
            Path = path,
            SampleRate = 48_000,
            CenterFrequency = 403_000_000,
            Format = IqSampleFormat.ComplexFloat32,
            Loop = false,
            RealTime = false,
        });

        await device.StartAsync();

        var received = new List<Complex32>();
        await foreach (var block in device.Samples.ReadAllAsync())
        {
            using (block)
            {
                received.AddRange(block.Span.ToArray());
            }
        }

        Assert.Equal(sampleCount, received.Count);
        Assert.Equal(new Complex32(0, 0), received[0]);
        Assert.Equal(new Complex32(1234, -1234), received[1234]);
    }

    [Fact]
    public async Task Replay_CanBeStoppedAndStartedAgain()
    {
        var path = WriteCapture(40_000);

        await using var device = new IqReplayRadioDevice(new IqReplayOptions
        {
            Path = path,
            SampleRate = 48_000,
            CenterFrequency = 403_000_000,
            Format = IqSampleFormat.ComplexFloat32,
            Loop = true,
            RealTime = false,
        });

        await device.StartAsync();
        (await device.Samples.ReadAsync()).Dispose();
        await device.StopAsync();

        Assert.False(device.Samples.Completion.IsCompleted, "stopping must not end the sample stream");

        await device.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var block = await device.Samples.ReadAsync(cts.Token);
        Assert.True(block.Length > 0);
    }

    [Fact]
    public async Task Replay_ReportsCaptureMetadataOnEachBlock()
    {
        var path = WriteCapture(8192);

        await using var device = new IqReplayRadioDevice(new IqReplayOptions
        {
            Path = path,
            SampleRate = 250_000,
            CenterFrequency = 404_100_000,
            Loop = false,
            RealTime = false,
        });

        await device.StartAsync();
        Assert.True(await device.Samples.WaitToReadAsync());
        Assert.True(device.Samples.TryRead(out var block));

        using (block)
        {
            Assert.Equal(250_000, block.SampleRate);
            Assert.Equal(404_100_000, block.CenterFrequency);
            Assert.Equal(0, block.SampleIndex);
        }
    }

    [Fact]
    public async Task Retuning_AwayFromTheCaptureFrequency_IsRejected()
    {
        var path = WriteCapture(1024);

        await using var device = new IqReplayRadioDevice(new IqReplayOptions
        {
            Path = path,
            SampleRate = 48_000,
            CenterFrequency = 403_000_000,
            Loop = false,
            RealTime = false,
        });

        Assert.Throws<NotSupportedException>(() => device.SetCenterFrequency(405_000_000));
        Assert.Throws<NotSupportedException>(() => device.SetSampleRate(96_000));

        // Re-applying the recorded settings is a no-op rather than an error.
        device.SetCenterFrequency(403_000_000);
        device.SetSampleRate(48_000);
    }

    [Fact]
    public void MissingCapture_FailsFast()
    {
        var options = new IqReplayOptions
        {
            Path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.cf32"),
            SampleRate = 48_000,
            CenterFrequency = 403_000_000,
        };

        Assert.Throws<FileNotFoundException>(() => new IqReplayRadioDevice(options));
    }

    private string WriteCapture(int sampleCount)
    {
        var path = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}.cf32");
        _tempFiles.Add(path);

        var samples = new Complex32[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = new Complex32(i, -i);
        }

        File.WriteAllBytes(path, System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).ToArray());
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles.Where(File.Exists))
        {
            File.Delete(file);
        }
    }
}
