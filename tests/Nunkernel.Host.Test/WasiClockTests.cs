namespace Nunkernel.Host.Test;

/// <summary>The kernel's clocksource: every scheduler decision and every guest clock_gettime reads it, so it must be cheap.</summary>
public class WasiClockTests
{
    [Theory]
    [InlineData(1_000_000_000L)] // Linux and macOS: a tick is a nanosecond
    [InlineData(10_000_000L)]    // Windows: 100 ns
    [InlineData(24_000_000L)]
    [InlineData(3_579_545L)]
    public void TicksConvertToNanosecondsExactly(long frequency)
    {
        long[] ticks = [0, 1, frequency - 1, frequency, frequency + 1, 12_345_678_901L, frequency * 86_400 * 365 * 50 + 7];
        foreach (long t in ticks)
        {
            long expected = (long)((Int128)t * 1_000_000_000 / frequency);
            Assert.Equal(expected, WasiHost.TicksToNanoseconds(t, frequency));
        }
    }
}
