using System.Diagnostics;

namespace Arxtic.Tests.TestSupport;

/// <summary>
/// The hosts of the HTTP requests this process starts meanwhile (HttpClient's diagnostics). With
/// <c>thisFlowOnly</c>, only those started from the async flow that made it, so a test running at the same time doesn't
/// show up; leave it off where the requests start on flows of their own (a test server's).
/// </summary>
public sealed class OutgoingRequests : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private static readonly AsyncLocal<OutgoingRequests?> Flow = new();

    private readonly IDisposable _all;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly bool _thisFlowOnly;

    public List<string> Hosts { get; } = [];

    public OutgoingRequests(bool thisFlowOnly = false)
    {
        _thisFlowOnly = thisFlowOnly;
        // Set in a synchronous method, it stays set for the caller's flow (and what that flow starts) until it ends.
        if (thisFlowOnly)
            Flow.Value = this;
        _all = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "HttpHandlerDiagnosticListener")
            lock (_subscriptions)
                _subscriptions.Add(listener.Subscribe(this));
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (_thisFlowOnly && !ReferenceEquals(Flow.Value, this))
            return;
        if (value.Value?.GetType().GetProperty("Request")?.GetValue(value.Value) is HttpRequestMessage { RequestUri: { } uri })
            lock (Hosts)
                Hosts.Add(uri.Host);
    }

    public void OnCompleted() { }
    public void OnError(Exception error) { }

    public void Dispose()
    {
        _all.Dispose();
        lock (_subscriptions)
            _subscriptions.ForEach(s => s.Dispose());
    }
}
