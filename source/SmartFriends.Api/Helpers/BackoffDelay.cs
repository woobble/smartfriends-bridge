namespace SmartFriends.Api.Helpers;

public static class BackoffDelay
{
    public static TimeSpan Get(int attempt, TimeSpan minimum, TimeSpan maximum, Random? random = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minimum, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, minimum);

        var exponentialTicks = minimum.Ticks * Math.Pow(2, Math.Min(attempt, 30));
        var cappedTicks = Math.Min(exponentialTicks, maximum.Ticks);
        var jitter = 0.8 + (random ?? Random.Shared).NextDouble() * 0.4;
        var jitteredTicks = Math.Clamp(cappedTicks * jitter, minimum.Ticks, maximum.Ticks);
        return TimeSpan.FromTicks((long)jitteredTicks);
    }
}
