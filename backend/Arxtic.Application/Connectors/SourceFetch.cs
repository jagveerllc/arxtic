using Arxtic.Domain.Sources;

namespace Arxtic.Application.Connectors;

public static class SourceFetch
{
    /// <summary>
    /// Fetches <paramref name="source"/> within <paramref name="timeout"/>, cancelling the connector's token when it
    /// runs out and failing with a <see cref="SourceReadException"/>. The caller's own cancellation (the worker
    /// stopping) propagates as it is.
    /// </summary>
    public static async Task<ConnectorFetch> FetchAsync(
        ISourceConnector connector,
        Source source,
        ConnectorValidators? previous,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await connector.FetchAsync(source, previous, deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SourceReadException($"Fetching the source took longer than {timeout.TotalSeconds:0.#} seconds.", ex);
        }
    }
}
