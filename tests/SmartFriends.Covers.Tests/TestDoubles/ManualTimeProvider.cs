namespace SmartFriends.Covers.Tests.TestDoubles;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private long _timestamp;
    private DateTimeOffset _utcNow = DateTimeOffset.UnixEpoch;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _utcNow;
    }

    public override long GetTimestamp()
    {
        lock (_gate) return _timestamp;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        if (amount < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(amount));
        List<(TimerCallback Callback, object? State)> due = [];
        lock (_gate)
        {
            _timestamp += amount.Ticks;
            _utcNow += amount;
            foreach (var timer in _timers)
            {
                if (timer.Disposed || timer.DueTimestamp is not long next || next > _timestamp) continue;
                due.Add((timer.Callback, timer.State));
                if (timer.PeriodTicks > 0) timer.DueTimestamp = _timestamp + timer.PeriodTicks;
                else timer.DueTimestamp = null;
            }
        }

        foreach (var timer in due) timer.Callback(timer.State);
    }

    public void AdjustWallClock(TimeSpan amount)
    {
        lock (_gate) _utcNow += amount;
    }

    private bool Change(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (timer.Disposed) return false;
            timer.PeriodTicks = period <= TimeSpan.Zero ? 0 : period.Ticks;
            timer.DueTimestamp = dueTime < TimeSpan.Zero ? null : _timestamp + dueTime.Ticks;
            return true;
        }
    }

    private void Remove(ManualTimer timer)
    {
        lock (_gate)
        {
            timer.Disposed = true;
            timer.DueTimestamp = null;
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public long? DueTimestamp { get; set; }
        public long PeriodTicks { get; set; }
        public bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => owner.Change(this, dueTime, period);
        public void Dispose() => owner.Remove(this);
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
