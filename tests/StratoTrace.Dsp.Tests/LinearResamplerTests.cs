using StratoTrace.Dsp;

namespace StratoTrace.Dsp.Tests;

public class LinearResamplerTests
{
    [Fact]
    public void Output_count_follows_the_rate_ratio_across_calls()
    {
        // 3 MS/s / 62 = 48,387 S/s, the channel rate a 3 MS/s radio gives, to the sound card's 48 kHz.
        var resampler = new LinearResampler(48_387.1, 48_000);
        var input = new float[4_839];
        var output = new float[resampler.MaxOutputFor(input.Length)];
        var total = 0;
        for (var call = 0; call < 100; call++)
        {
            total += resampler.Process(input, output);
        }

        // The same length of time comes out as went in, to within a sample.
        var expected = input.Length * 100.0 * 48_000 / 48_387.1;
        Assert.InRange(total, expected - 1, expected + 1);
    }

    [Fact]
    public void A_tone_keeps_its_frequency()
    {
        const double inputRate = 48_387.1;
        const double tone = 1_000;
        var resampler = new LinearResampler(inputRate, 48_000);
        var input = Enumerable.Range(0, 48_387).Select(i => (float)Math.Sin(2 * Math.PI * tone * i / inputRate)).ToArray();
        var output = new float[resampler.MaxOutputFor(input.Length)];
        var count = resampler.Process(input, output);

        // Count upward zero crossings over the second: one per cycle.
        var crossings = 0;
        for (var i = 1; i < count; i++)
        {
            if (output[i - 1] < 0 && output[i] >= 0)
            {
                crossings++;
            }
        }

        Assert.InRange(crossings, 999, 1_001);
        Assert.All(output.Take(count), sample => Assert.InRange(sample, -1.0001f, 1.0001f));
    }

    [Fact]
    public void Joins_calls_without_a_step()
    {
        var resampler = new LinearResampler(2, 3);
        var output = new float[16];
        var first = resampler.Process([0f, 1f, 2f, 3f], output);
        var second = resampler.Process([4f, 5f, 6f, 7f], output.AsSpan(first));

        // A ramp stays a ramp, rising by 2/3 per output sample, across the join. (The first two
        // outputs lean on the zero the resampler starts from.)
        var all = output.Take(first + second).ToArray();
        Assert.True(first > 3 && second > 3);
        for (var i = 3; i < all.Length; i++)
        {
            Assert.Equal(2f / 3f, all[i] - all[i - 1], 3);
        }
    }
}
