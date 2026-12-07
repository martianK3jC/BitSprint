namespace BitSprint.IntegrationTests;

internal sealed class TestClock(DateTimeOffset? initialUtc = null) : TimeProvider
{
    private readonly DateTimeOffset origin = initialUtc ?? DateTimeOffset.UtcNow;
    private long elapsedTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref elapsedTicks);

    public override DateTimeOffset GetUtcNow() => origin.AddTicks(GetTimestamp());

    public void Advance(TimeSpan duration) => Interlocked.Add(ref elapsedTicks, duration.Ticks);
}
