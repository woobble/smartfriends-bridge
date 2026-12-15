namespace SmartFriends.Api;

public sealed record SessionStateChangedEventArgs(long Revision, bool TopologyChanged);
