namespace Arxtic.Domain.Pipeline;

/// <summary>What calls the AI model for a workspace. Each has a daily cap of its own.</summary>
public enum ModelCaller
{
    /// <summary>What runs by itself: section runs, and weekly checks of documents.</summary>
    LiveSections,
    Assistant,

    /// <summary>Embedding documents, so that search finds them by what they mean.</summary>
    Search
}

/// <summary>How often a workspace called the AI model on one day (UTC), failed calls included.</summary>
public sealed class ModelCallCount
{
    public Guid WorkspaceId { get; private set; }
    public ModelCaller Caller { get; private set; }
    public DateOnly Day { get; private set; }
    public int Calls { get; private set; }
}

public interface IModelCallCounter
{
    Task<int> CountAsync(Guid workspaceId, ModelCaller caller, DateOnly day, CancellationToken cancellationToken);

    /// <summary>Counts one call atomically unless the day's cap has been reached. Null means no cap.</summary>
    Task<bool> TryAddAsync(Guid workspaceId, ModelCaller caller, DateOnly day, int? cap, CancellationToken cancellationToken);
}
