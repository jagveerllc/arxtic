using Arxtic.Domain.Sources;

namespace Arxtic.Application.Connectors;

/// <summary>
/// Resolves the <see cref="ISourceConnector"/> registered for a <see cref="ConnectorType"/> (CONTRACTS C31.1). Each
/// connector registers itself with its own <c>services.Add&lt;X&gt;Connector(configuration)</c> extension.
/// </summary>
public interface IConnectorFactory
{
    /// <summary>The connector for <paramref name="type"/>; <see cref="NotSupportedException"/> when none is registered.</summary>
    ISourceConnector GetConnector(ConnectorType type);

    /// <summary>Whether a connector is registered for <paramref name="type"/>.</summary>
    bool Supports(ConnectorType type) => true;

    /// <summary>Every type with a registered connector, in enum order.</summary>
    IReadOnlyList<ConnectorType> Types => Enum.GetValues<ConnectorType>().Where(Supports).ToList();
}
