using System.Threading.Channels;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

public class IqRecorderTests : IDisposable
{
    private readonly List<string> _tempPaths = [];
    private readonly List<string> _tempDirectories = [];

    private string TempCapture()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}.cf32");
        _tempPaths.Add(path);
        _tempPaths.Add(IqCaptureMetadata.SidecarPathFor(path));
        return path;
    }

    private static IqBlock Block(int start, int length, double sampleRate, double centerFrequency)
    {
        var block = IqBlock.Rent(length, start, sampleRate, centerFrequency);
        var span = block.WritableSpan;
        for (var i = 0; i < length; i++)
        {
            span[i] = new Complex32(start + i, -(start + i));
        }

        return block;
    }

    [Fact]
    public void FileNameEncodesTuningAndTime()
    {
        var name = IqRecorder.BuildFileName(
            403_200_000, 2_048_000, new DateTimeOffset(2026, 8, 18, 14, 25, 30, TimeSpan.Zero));

        Assert.Equal("20260818-142530_403.200MHz_2048ksps.cf32", name);
    }

    [Fact]
    public async Task RecordThenReplay_ReturnsTheExactSamples()
    {
        const double sampleRate = 48_000;
        const double centerFrequency = 403_200_000;
        const int blockSize = 4096;
        const int blockCount = 6;

        var path = TempCapture();
        var source = Channel.CreateUnbounded<IqBlock>();

        await using (var recorder = new IqRecorder())
        {
            recorder.Start(source.Reader, path);

            for (var i = 0; i < blockCount; i++)
            {
                await source.Writer.WriteAsync(Block(i * blockSize, blockSize, sampleRate, centerFrequency));
            }

            source.Writer.Complete();
            await Task.Delay(300);
            await recorder.StopAsync();

            Assert.Equal(blockSize * blockCount, recorder.SampleCount);
        }

        // Replay the capture and confirm every sample survives the round trip.
        await using var device = new IqReplayRadioDevice(new IqReplayOptions
        {
            Path = path,
            SampleRate = sampleRate,
            CenterFrequency = centerFrequency,
            Loop = false,
            RealTime = false,
        });

        await device.StartAsync();

        var replayed = new List<Complex32>();
        await foreach (var block in device.Samples.ReadAllAsync())
        {
            using (block)
            {
                replayed.AddRange(block.Span.ToArray());
            }
        }

        Assert.Equal(blockSize * blockCount, replayed.Count);
        Assert.Equal(new Complex32(0, 0), replayed[0]);
        Assert.Equal(new Complex32(5000, -5000), replayed[5000]);
        Assert.Equal(
            new Complex32((blockSize * blockCount) - 1, -((blockSize * blockCount) - 1)),
            replayed[^1]);
    }

    [Fact]
    public async Task SidecarCapturesTheTuningNeededToReplay()
    {
        var path = TempCapture();
        var source = Channel.CreateUnbounded<IqBlock>();

        await using var recorder = new IqRecorder
        {
            Device = "SDRplay RSPdx-R2",
            Antenna = "Antenna B",
            Note = "RS41 test flight",
        };

        recorder.Start(source.Reader, path);
        await source.Writer.WriteAsync(Block(0, 1024, 2_048_000, 404_500_000));
        await Task.Delay(200);
        source.Writer.Complete();
        await recorder.StopAsync();

        var metadata = IqCaptureMetadata.TryLoad(path);

        Assert.NotNull(metadata);
        Assert.Equal(2_048_000, metadata.SampleRate);
        Assert.Equal(404_500_000, metadata.CenterFrequency);
        Assert.Equal(1024, metadata.SampleCount);
        Assert.Equal("SDRplay RSPdx-R2", metadata.Device);
        Assert.Equal("Antenna B", metadata.Antenna);
        Assert.Equal("RS41 test flight", metadata.Note);
        Assert.Equal("ComplexFloat32", metadata.Format);
    }

    [Fact]
    public async Task DurationTracksTheRecordedSampleCount()
    {
        var path = TempCapture();
        var source = Channel.CreateUnbounded<IqBlock>();

        await using var recorder = new IqRecorder();
        recorder.Start(source.Reader, path);

        // One second of audio-rate IQ.
        await source.Writer.WriteAsync(Block(0, 48_000, 48_000, 403e6));
        await Task.Delay(300);

        Assert.Equal(1.0, recorder.Duration.TotalSeconds, 2);
        Assert.Equal(48_000 * 8, recorder.BytesWritten);

        source.Writer.Complete();
        await recorder.StopAsync();
    }

    [Fact]
    public async Task RecordingCreatesMissingDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "nested", "capture.cf32");
        _tempDirectories.Add(root);

        var source = Channel.CreateUnbounded<IqBlock>();
        await using var recorder = new IqRecorder();
        recorder.Start(source.Reader, path);

        await source.Writer.WriteAsync(Block(0, 128, 48_000, 403e6));
        await Task.Delay(200);
        source.Writer.Complete();
        await recorder.StopAsync();

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task StartingASecondRecordingIsRejected()
    {
        var path = TempCapture();
        var source = Channel.CreateUnbounded<IqBlock>();

        await using var recorder = new IqRecorder();
        recorder.Start(source.Reader, path);

        Assert.Throws<InvalidOperationException>(() => recorder.Start(source.Reader, TempCapture()));

        source.Writer.Complete();
        await recorder.StopAsync();
    }

    [Fact]
    public async Task RecorderTakesItsOwnCopyFromTheDistributor()
    {
        // Recording must not consume blocks that the spectrum display also needs.
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();
        var path = TempCapture();

        var displayReader = distributor.Subscribe();
        var recorderReader = distributor.Subscribe();
        distributor.Start(source.Reader);

        await using var recorder = new IqRecorder();
        recorder.Start(recorderReader, path);

        for (var i = 0; i < 4; i++)
        {
            await source.Writer.WriteAsync(Block(i * 512, 512, 48_000, 403e6));
        }

        await Task.Delay(400);

        var displayed = 0;
        while (displayReader.TryRead(out var block))
        {
            using (block)
            {
                displayed += block.Length;
            }
        }

        await recorder.StopAsync();

        Assert.Equal(2048, displayed);
        Assert.Equal(2048, recorder.SampleCount);
    }

    [Fact]
    public async Task WriteFailure_StopsRecordingSurfacesTheErrorAndReleasesEverything()
    {
        var path = TempCapture();
        var source = Channel.CreateUnbounded<IqBlock>();

        await using var recorder = new IqRecorder();
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.RecordingFailed += (_, ex) => failed.TrySetResult(ex);

        // The recorder reads from a source that faults after one block, standing in for an I/O error.
        recorder.Start(source.Reader, path);

        await source.Writer.WriteAsync(Block(0, 256, 48_000, 403e6));
        source.Writer.Complete(new IOException("disk full"));

        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsType<IOException>(error);
        Assert.Same(error, recorder.LastError);
        Assert.False(recorder.IsRecording);

        // The file handle is released without waiting for StopAsync.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task WriteFailure_UnsubscribesAnOwnedSubscription()
    {
        await using var distributor = new IqDistributor();
        var faulting = Channel.CreateUnbounded<IqBlock>();
        ChannelReader<IqBlock>? subscription = null;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var recorder = new IqRecorder();
        recorder.Start(
            () =>
            {
                subscription = distributor.Subscribe();
                return faulting.Reader;
            },
            reader =>
            {
                Assert.Same(faulting.Reader, reader);
                distributor.Unsubscribe(subscription!);
                released.TrySetResult();
            },
            TempCapture());

        Assert.Equal(1, distributor.SubscriberCount);

        faulting.Writer.Complete(new IOException("boom"));
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, distributor.SubscriberCount);
        Assert.NotNull(recorder.LastError);
    }

    [Fact]
    public async Task FailedStart_LeavesNoSubscriberAttached()
    {
        await using var distributor = new IqDistributor();

        // A directory where the capture file should be makes opening it fail.
        var root = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "capture.cf32");
        Directory.CreateDirectory(path);
        _tempDirectories.Add(root);

        await using var recorder = new IqRecorder();

        // Opening a directory as a file throws UnauthorizedAccessException or IOException.
        Assert.ThrowsAny<Exception>(() => recorder.Start(distributor, path));

        Assert.Equal(0, distributor.SubscriberCount);
        Assert.Null(await recorder.StopAsync());
        Assert.False(recorder.IsRecording);
    }

    [Fact]
    public async Task Stop_ReleasesTheSubscriptionAndTheFileHandle()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();
        distributor.Start(source.Reader);
        var path = TempCapture();

        await using var recorder = new IqRecorder();
        recorder.Start(distributor, path);
        Assert.Equal(1, distributor.SubscriberCount);

        await source.Writer.WriteAsync(Block(0, 512, 48_000, 403e6));
        await Task.Delay(200);

        Assert.Equal(path, await recorder.StopAsync());
        Assert.Equal(0, distributor.SubscriberCount);
        Assert.Equal(512, recorder.SampleCount);
        Assert.Null(recorder.LastError);

        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Dispose_WithoutStop_ReleasesTheFileHandle()
    {
        var path = TempCapture();
        var source = Channel.CreateUnbounded<IqBlock>();

        var recorder = new IqRecorder();
        recorder.Start(source.Reader, path);
        await source.Writer.WriteAsync(Block(0, 128, 48_000, 403e6));
        await Task.Delay(100);

        await recorder.DisposeAsync();

        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    public void Dispose()
    {
        foreach (var path in _tempPaths.Where(File.Exists))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }

        foreach (var directory in _tempDirectories.Where(Directory.Exists))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
