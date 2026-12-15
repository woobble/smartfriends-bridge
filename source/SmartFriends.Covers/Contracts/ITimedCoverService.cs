using SmartFriends.Covers.Models;

namespace SmartFriends.Covers.Contracts;

public interface ITimedCoverService
{
    event EventHandler<TimedCoverSnapshot>? StateChanged;

    bool IsManaged(int deviceId);
    bool IsTimedCover(int deviceId);
    string? GetConfigurationError(int deviceId);
    TimedCoverSnapshot? GetState(int deviceId);
    IReadOnlyList<TimedCoverSnapshot> GetStates();

    Task<bool> HandleCommandAsync(int deviceId, string? kind, string payload, CancellationToken cancellationToken = default);
    Task<bool> CorrectPositionAsync(int deviceId, double position, CancellationToken cancellationToken = default);
    Task<bool> CalibrateToEndstopAsync(int deviceId, CoverEndpoint endpoint, CancellationToken cancellationToken = default);
}
