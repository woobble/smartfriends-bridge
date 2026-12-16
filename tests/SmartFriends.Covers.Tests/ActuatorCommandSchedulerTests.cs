using Microsoft.Extensions.Logging.Abstractions;
using SmartFriends.Api;
using SmartFriends.Covers.Tests.TestDoubles;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class ActuatorCommandSchedulerTests
{
    [Fact]
    public async Task ManualAndDeadlineStopsPrecedeQueuedMovementsInDeterministicOrder()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(0, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var first = scheduler.Enqueue(new(1, "Movement", 1, SessionGeneration: 1), async token =>
        {
            order.Add("first");
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        var movement = scheduler.Enqueue(new(2, "Movement", 1, SessionGeneration: 1), _ =>
        {
            order.Add("movement");
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);
        var laterDeadline = scheduler.Enqueue(new(3, "ScheduledStop", 2,
            ActuatorCommandPriority.DeadlineStop,
            RequestedDispatchDeadlineTimestamp: time.GetTimestamp() + 20,
            SessionGeneration: 1), _ =>
        {
            order.Add("late-stop");
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);
        var earlierDeadline = scheduler.Enqueue(new(4, "ScheduledStop", 3,
            ActuatorCommandPriority.DeadlineStop,
            RequestedDispatchDeadlineTimestamp: time.GetTimestamp() + 10,
            SessionGeneration: 1), _ =>
        {
            order.Add("early-stop");
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);
        var manualStop = scheduler.Enqueue(new(5, "ManualStop", 4,
            ActuatorCommandPriority.SafetyStop, SessionGeneration: 1), _ =>
        {
            order.Add("manual-stop");
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);

        release.TrySetResult();
        await Task.WhenAll(first, movement, laterDeadline, earlierDeadline, manualStop)
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Equal(["first", "manual-stop", "early-stop", "late-stop", "movement"], order);
    }

    [Fact]
    public async Task MinimumIntervalUsesMonotonicTimeAndDoesNotDelayAnIdleScheduler()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(250, time, NullLogger.Instance);
        scheduler.SetConnection(7, ready: true);
        var starts = new List<long>();
        var dispatchWait = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.DispatchWaitScheduled += timestamp => dispatchWait.TrySetResult(timestamp);
        var first = scheduler.Enqueue(new(1, "Movement", SessionGeneration: 7), _ =>
        {
            starts.Add(time.GetTimestamp());
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(firstResult.Succeeded);
        Assert.Equal(0, starts[0]);

        var second = scheduler.Enqueue(new(2, "Movement", SessionGeneration: 7), _ =>
        {
            starts.Add(time.GetTimestamp());
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, scheduler.QueueDepth);
        Assert.Equal(TimeSpan.FromMilliseconds(250).Ticks,
            await dispatchWait.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.False(second.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(250));

        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(secondResult.Succeeded);
        Assert.Equal(TimeSpan.FromMilliseconds(250).Ticks, starts[1]);
    }

    [Fact]
    public async Task ScheduledStopReportsLatenessAtActualWriteStart()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(500, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        Assert.True((await scheduler.Enqueue(new(1, "Movement", SessionGeneration: 1), _ =>
            Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken)).Succeeded);

        var wait = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.DispatchWaitScheduled += timestamp => wait.TrySetResult(timestamp);
        var stop = scheduler.Enqueue(new(2, "ScheduledStop", 1, ActuatorCommandPriority.DeadlineStop,
            RequestedDispatchDeadlineTimestamp: TimeSpan.FromMilliseconds(100).Ticks,
            SessionGeneration: 1), _ => Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);

        var nextDispatch = await wait.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromTicks(nextDispatch - time.GetTimestamp()));
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Equal(ActuatorCommandOutcome.Transmitted, result.Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(400), result.DeadlineLateness);
        Assert.Equal(TimeSpan.FromMilliseconds(500).Ticks, result.Transmission.WriteStartTimestamp);
    }

    [Fact]
    public async Task ConcurrentProducersDispatchEveryAcceptedCommandExactlyOnce()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(0, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var sentDevices = new System.Collections.Concurrent.ConcurrentBag<int>();
        var producers = Enumerable.Range(1, 32).Select(deviceId => Task.Run(async () =>
            await scheduler.Enqueue(new ActuatorCommandOptions(deviceId, "Movement", 1, SessionGeneration: 1), _ =>
            {
                sentDevices.Add(deviceId);
                return Task.FromResult(Succeeded(time));
            }, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)).ToArray();

        var results = await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.All(results, result => Assert.Equal(ActuatorCommandOutcome.Transmitted, result.Outcome));
        Assert.Equal(Enumerable.Range(1, 32), sentDevices.Order());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(60_001)]
    public void UnsupportedCommandSpacingIsRejected(int intervalMilliseconds)
    {
        var time = new ManualTimeProvider();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ActuatorCommandScheduler(intervalMilliseconds, time, NullLogger.Instance));
    }

    [Fact]
    public async Task CancellationSessionInvalidationAndQueueCapacityHaveExplicitResults()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(0, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = scheduler.Enqueue(new(1, "Movement", SessionGeneration: 1), async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        using var cancellation = new CancellationTokenSource();
        var invoked = false;
        var cancelled = scheduler.Enqueue(new(2, "Movement", SessionGeneration: 1), _ =>
        {
            invoked = true;
            return Task.FromResult(Succeeded(time));
        }, cancellation.Token);
        cancellation.Cancel();
        Assert.Equal(ActuatorCommandOutcome.Cancelled, (await cancelled).Outcome);
        Assert.False(invoked);

        var invalidated = scheduler.Enqueue(new(3, "Movement", SessionGeneration: 1), _ =>
            Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);
        scheduler.SetConnection(2, ready: false);
        Assert.Equal(ActuatorCommandOutcome.SessionInvalidated, (await invalidated).Outcome);

        scheduler.SetConnection(2, ready: true);
        var activeAgainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeAgainRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeAgain = scheduler.Enqueue(new(4, "Movement", SessionGeneration: 2), async token =>
        {
            activeAgainEntered.TrySetResult();
            await activeAgainRelease.Task.WaitAsync(token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await activeAgainEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var queued = Enumerable.Range(0, 224)
            .Select(index => scheduler.Enqueue(new(100 + index, "Movement", SessionGeneration: 2), _ =>
                Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken))
            .ToArray();
        Assert.Equal(ActuatorCommandOutcome.QueueFull,
            (await scheduler.Enqueue(new(999, "Movement", SessionGeneration: 2), _ =>
                Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken)).Outcome);
        var safetyStop = scheduler.Enqueue(new(1000, "ManualStop", Priority: ActuatorCommandPriority.SafetyStop,
            SessionGeneration: 2), _ => Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);
        Assert.Equal(225, scheduler.QueueDepth);
        var reservedStops = Enumerable.Range(1001, 31)
            .Select(deviceId => scheduler.Enqueue(new(deviceId, "ManualStop",
                    Priority: ActuatorCommandPriority.SafetyStop, SessionGeneration: 2), _ =>
                Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken))
            .ToArray();
        Assert.Equal(256, scheduler.QueueDepth);
        Assert.Equal(ActuatorCommandOutcome.QueueFull,
            (await scheduler.Enqueue(new(2000, "ManualStop", Priority: ActuatorCommandPriority.SafetyStop,
                SessionGeneration: 2), _ => Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken)).Outcome);

        activeAgainRelease.TrySetResult();
        await Task.WhenAll(active, activeAgain, Task.WhenAll(queued), safetyStop, Task.WhenAll(reservedStops))
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ExpiredMovementIsRejectedBeforeDispatch()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(60_000, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = scheduler.Enqueue(new(1, "Movement", SessionGeneration: 1), async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        var invoked = false;
        var queued = scheduler.Enqueue(new(2, "Movement", SessionGeneration: 1), _ =>
        {
            invoked = true;
            return Task.FromResult(Succeeded(time));
        }, TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(31));
        release.TrySetResult();

        Assert.Equal(ActuatorCommandOutcome.Expired,
            (await queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Outcome);
        Assert.False(invoked);
        Assert.True((await active.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Succeeded);
    }

    [Fact]
    public async Task ShutdownRejectsQueuedCommandsAndCancelsInFlightDispatch()
    {
        var time = new ManualTimeProvider();
        var scheduler = new ActuatorCommandScheduler(0, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = scheduler.Enqueue(new(1, "Movement", SessionGeneration: 1), async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var queued = scheduler.Enqueue(new(2, "Movement", SessionGeneration: 1), _ =>
            Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);

        await scheduler.DisposeAsync();

        Assert.Equal(ActuatorCommandOutcome.SchedulerStopped, (await queued).Outcome);
        Assert.Equal(ActuatorCommandOutcome.SessionInvalidated, (await active).Outcome);
        Assert.Equal(ActuatorCommandOutcome.SchedulerStopped,
            (await scheduler.Enqueue(new(3, "Movement", SessionGeneration: 1), _ =>
                Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken)).Outcome);
    }

    [Fact]
    public async Task NewMovementGenerationSupersedesQueuedStartAndScheduledStop()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(0, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = scheduler.Enqueue(new(1, "Movement", 1, SessionGeneration: 1), async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        var obsoleteStart = scheduler.Enqueue(new(2, "Movement", 1, SessionGeneration: 1), _ =>
            Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);
        var obsoleteStop = scheduler.Enqueue(new(2, "ScheduledStop", 1,
            ActuatorCommandPriority.DeadlineStop, RequestedDispatchDeadlineTimestamp: 1,
            SessionGeneration: 1), _ => Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);
        var newStart = scheduler.Enqueue(new(2, "Movement", 2, SessionGeneration: 1), _ =>
            Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);

        Assert.Equal(ActuatorCommandOutcome.Superseded, (await obsoleteStart).Outcome);
        Assert.Equal(ActuatorCommandOutcome.Superseded, (await obsoleteStop).Outcome);
        release.TrySetResult();
        Assert.True((await newStart.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await active).Succeeded);
    }

    [Fact]
    public async Task RetargetedMovementCanAdvanceItsScheduledStopGenerationWithoutAnotherStartWrite()
    {
        var time = new ManualTimeProvider();
        await using var scheduler = new ActuatorCommandScheduler(0, time, NullLogger.Instance);
        scheduler.SetConnection(1, ready: true);
        var transmittedMovement = scheduler.Enqueue(new(2, "Movement", 1, SessionGeneration: 1), _ =>
            Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);
        Assert.True((await transmittedMovement).Succeeded);

        var blockerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.Enqueue(new(1, "Movement", 1, SessionGeneration: 1), async token =>
        {
            blockerEntered.TrySetResult();
            await releaseBlocker.Task.WaitAsync(token);
            return Succeeded(time);
        }, TestContext.Current.CancellationToken);
        await blockerEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        var obsoleteStop = scheduler.Enqueue(new(2, "ScheduledStop", 1,
            ActuatorCommandPriority.DeadlineStop, RequestedDispatchDeadlineTimestamp: 10,
            SessionGeneration: 1), _ => Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);
        var retargetedStop = scheduler.Enqueue(new(2, "ScheduledStop", 2,
            ActuatorCommandPriority.DeadlineStop, RequestedDispatchDeadlineTimestamp: 20,
            SessionGeneration: 1), _ => Task.FromResult(Succeeded(time)), TestContext.Current.CancellationToken);

        Assert.Equal(ActuatorCommandOutcome.Superseded, (await obsoleteStop).Outcome);
        releaseBlocker.TrySetResult();
        Assert.True((await blocker.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await retargetedStop.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Succeeded);
    }

    [Fact]
    public async Task SyntheticGroupSchedulingMatrixUsesTransmissionTimestampsForOneToTenCovers()
    {
        foreach (var coverCount in new[] { 1, 2, 5, 10 })
            foreach (var spacingMilliseconds in new[] { 0, 250, 500, 1_000, 2_000 })
            {
                var time = new ManualTimeProvider();
                await using var scheduler = new ActuatorCommandScheduler(spacingMilliseconds, time, NullLogger.Instance);
                scheduler.SetConnection(1, ready: true);
                var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var dispatchWaits = System.Threading.Channels.Channel.CreateUnbounded<long>();
                scheduler.DispatchWaitScheduled += timestamp => dispatchWaits.Writer.TryWrite(timestamp);
                var writeStarts = new long[coverCount];

                Task<ActuatorCommandTransmissionResult> Queue(int index) => scheduler.Enqueue(
                    new ActuatorCommandOptions(index + 1, "Movement", 1, SessionGeneration: 1),
                    async token =>
                    {
                        writeStarts[index] = time.GetTimestamp();
                        if (index == 0)
                        {
                            firstWriteStarted.TrySetResult();
                            await releaseFirstWrite.Task.WaitAsync(token);
                        }
                        var timestamp = time.GetTimestamp();
                        return new ClientCommandTransmission(true, true, timestamp, timestamp);
                    }, TestContext.Current.CancellationToken);

                var commands = new Task<ActuatorCommandTransmissionResult>[coverCount];
                commands[0] = Queue(0);
                await firstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                for (var index = 1; index < coverCount; index++) commands[index] = Queue(index);
                var collisionDeadline = 60L * time.TimestampFrequency;
                var stops = Enumerable.Range(0, coverCount).Select(index => scheduler.Enqueue(
                    new ActuatorCommandOptions(index + 1, "ScheduledStop", 1,
                        ActuatorCommandPriority.DeadlineStop,
                        EarliestDispatchTimestamp: collisionDeadline,
                        RequestedDispatchDeadlineTimestamp: collisionDeadline,
                        SessionGeneration: 1), _ =>
                    {
                        var timestamp = time.GetTimestamp();
                        return Task.FromResult(new ClientCommandTransmission(true, true, timestamp, timestamp));
                    }, TestContext.Current.CancellationToken)).ToArray();
                Assert.Equal(2 * coverCount - 1, scheduler.QueueDepth);
                releaseFirstWrite.TrySetResult();

                for (var index = 1; index < coverCount && spacingMilliseconds > 0; index++)
                {
                    var nextDispatch = await dispatchWaits.Reader.ReadAsync(TestContext.Current.CancellationToken)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                    time.Advance(TimeSpan.FromTicks(nextDispatch - time.GetTimestamp()));
                }

                var results = await Task.WhenAll(commands).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                for (var index = 0; index < coverCount; index++)
                {
                    var expectedWait = TimeSpan.FromMilliseconds((long)index * spacingMilliseconds);
                    Assert.Equal(expectedWait, results[index].QueueWait);
                    Assert.Equal(expectedWait.Ticks, writeStarts[index]);
                    Assert.Equal(writeStarts[index], results[index].Transmission.WriteCompletionTimestamp);
                }

                for (var index = 1; index < coverCount; index++)
                    Assert.True(TimeSpan.FromTicks(writeStarts[index] - writeStarts[index - 1])
                        >= TimeSpan.FromMilliseconds(spacingMilliseconds));

                if (spacingMilliseconds > 0)
                {
                    var nextDispatch = await dispatchWaits.Reader.ReadAsync(TestContext.Current.CancellationToken)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                    time.Advance(TimeSpan.FromTicks(collisionDeadline - time.GetTimestamp()));
                    Assert.True(nextDispatch >= collisionDeadline);
                    for (var index = 1; index < coverCount; index++)
                    {
                        nextDispatch = await dispatchWaits.Reader.ReadAsync(TestContext.Current.CancellationToken)
                            .AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                        time.Advance(TimeSpan.FromTicks(nextDispatch - time.GetTimestamp()));
                    }
                }
                else
                {
                    var deadlineWait = await dispatchWaits.Reader.ReadAsync(TestContext.Current.CancellationToken)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                    time.Advance(TimeSpan.FromTicks(deadlineWait - time.GetTimestamp()));
                }

                ActuatorCommandTransmissionResult[] stopResults;
                try
                {
                    stopResults = await Task.WhenAll(stops).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                }
                catch (TimeoutException exception)
                {
                    throw new InvalidOperationException(
                        $"Synthetic matrix timed out for {coverCount} covers at {spacingMilliseconds} ms; queue depth {scheduler.QueueDepth}, pending clock notifications {dispatchWaits.Reader.Count}.",
                        exception);
                }
                for (var index = 0; index < coverCount; index++)
                {
                    var expectedLateness = TimeSpan.FromMilliseconds((long)index * spacingMilliseconds);
                    Assert.Equal(expectedLateness, stopResults[index].DeadlineLateness);
                    Assert.Equal(TimeSpan.FromTicks(collisionDeadline + expectedLateness.Ticks), stopResults[index].QueueWait);
                }
            }
    }

    private static ClientCommandTransmission Succeeded(TimeProvider time)
    {
        var timestamp = time.GetTimestamp();
        return new ClientCommandTransmission(true, true, timestamp, timestamp);
    }
}
