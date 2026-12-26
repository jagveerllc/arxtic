using Jagveer.Platform.Runtime.Channels;

namespace Arxtic.Tests.Fakes;

/// <summary>Records what is posted to the projects' channels.</summary>
public sealed class RecordingChannels : IChannels
{
    public List<(Guid ProjectId, ChannelMessage Message)> Posts { get; } = [];

    public Task PostAsync(Guid ownerId, ChannelMessage message, CancellationToken ct)
    {
        Posts.Add((ownerId, message));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid ownerId, CancellationToken ct) => Task.CompletedTask;
}
