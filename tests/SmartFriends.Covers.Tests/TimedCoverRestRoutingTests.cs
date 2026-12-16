using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartFriends.Api;
using SmartFriends.Api.Interfaces;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using SmartFriends.Covers;
using SmartFriends.Covers.Configuration;
using SmartFriends.Covers.Models;
using SmartFriends.Covers.Persistence;
using SmartFriends.Covers.Tests.TestDoubles;
using SmartFriends.Host.Controllers;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class TimedCoverRestRoutingTests
{
    [Fact]
    public async Task ExistingSetRouteAndNewCoverRoutesUseTimedCoverStateAndCommands()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12,"EndstopMarginSeconds":0,"EndpointStrategy":"HardwareEndstop"}}]
            """);
        var fakeCoverSession = new FakeCoverSession([100]);
        await using var coordinator = new TimedCoverCoordinator(fakeCoverSession,
            new PositionStateStore(directory.Path, NullLogger.Instance),
            new CoverConfigurationLoader(NullLogger.Instance), directory.Path,
            NullLogger<TimedCoverCoordinator>.Instance, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        using var session = new Session(Options.Create(new SmartFriends.Api.Models.Configuration()), NullLogger<Session>.Instance, new NoopClient());
        var controller = new SmartFriendsController(NullLogger<SmartFriendsController>.Instance, session, coordinator);

        var corrected = await controller.CorrectCoverPosition(100, "25", TestContext.Current.CancellationToken);
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(corrected);
        Assert.Equal(25, coordinator.GetState(100)!.Position);

        Assert.False(await controller.Set(100, "position", "101", TestContext.Current.CancellationToken));
        Assert.Empty(fakeCoverSession.Commands);
        Assert.True(await controller.Set(100, "position", "75", TestContext.Current.CancellationToken));
        Assert.Equal((100, "rollingShutter", "Up"), Assert.Single(fakeCoverSession.Commands));
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        Assert.True(await controller.Set(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Equal([(100, "rollingShutter", "Up"), (100, "rollingShutter", "Up")],
            fakeCoverSession.Commands);
        Assert.Equal(100, coordinator.GetState(100)!.TargetPosition);

        var visibleCovers = Assert.Single(controller.Covers());
        Assert.Equal(100, visibleCovers.DeviceId);
        var detail = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.Cover(100).Result);
        Assert.Equal(100, Assert.IsType<TimedCoverSnapshot>(detail.Value).DeviceId);

        var invalidCorrection = await controller.CorrectCoverPosition(100, "101", TestContext.Current.CancellationToken);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(invalidCorrection);
        Assert.Equal(2, fakeCoverSession.Commands.Count);
    }

    private sealed class NoopClient : IClient
    {
        public bool Connected => false;
        public string? GatewayDevice => null;
        public event EventHandler<DeviceValue>? DeviceUpdated { add { } remove { } }
        public event EventHandler<Message>? MessageReceived { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged { add { } remove { } }
        public Task Close(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> Open(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task SendAndReceiveCommand<T>(CommandBase command, Action<T?> action, int timeout = 2500, CancellationToken cancellationToken = default)
        {
            action(default);
            return Task.CompletedTask;
        }
        public Task SendAndReceiveCommand<T>(CommandBase command, Func<T?, Task> action, int timeout = 2500, CancellationToken cancellationToken = default) => action(default);
        public Task SendCommand(CommandBase command, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cover-rest-{Guid.NewGuid():N}");
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
