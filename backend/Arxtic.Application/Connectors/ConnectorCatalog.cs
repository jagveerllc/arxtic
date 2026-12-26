using Arxtic.Domain.Sources;

namespace Arxtic.Application.Connectors;

/// <summary>The catalog (CONTRACTS C31.4): every registered connector's <see cref="ISourceConnector.Describe"/>, in enum order.</summary>
public static class ConnectorCatalog
{
    /// <summary>The descriptors; a connector without one is left out (and is still usable through the API).</summary>
    public static IReadOnlyList<ConnectorDescriptor> Describe(IConnectorFactory connectors)
    {
        var descriptors = new List<ConnectorDescriptor>();
        foreach (var type in connectors.Types)
        {
            try
            {
                descriptors.Add(connectors.GetConnector(type).Describe());
            }
            catch (NotSupportedException)
            {
                // No catalog entry.
            }
        }
        return descriptors;
    }

    /// <summary>The connector types this server has set up (<c>features.connectors.available</c>).</summary>
    public static IReadOnlyList<ConnectorType> Available(IConnectorFactory connectors) =>
        Describe(connectors).Where(d => d.Available).Select(d => d.Type).ToList();
}
