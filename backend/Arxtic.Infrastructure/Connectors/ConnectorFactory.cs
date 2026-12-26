using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Resolves connectors as keyed services (the key is their <see cref="ConnectorType"/>), so each connector registers
/// with one <c>services.Add&lt;X&gt;Connector(configuration)</c> line (<see cref="ConnectorRegistration"/>).
/// </summary>
public sealed class ConnectorFactory(IServiceProvider services, IEnumerable<ConnectorRegistration> registrations) : IConnectorFactory
{
    private readonly HashSet<ConnectorType> _types = registrations.Select(r => r.Type).ToHashSet();

    public ISourceConnector GetConnector(ConnectorType type) =>
        services.GetKeyedService<ISourceConnector>(type)
        ?? throw new NotSupportedException($"Connector type '{type}' is not supported.");

    public bool Supports(ConnectorType type) => _types.Contains(type);

    public IReadOnlyList<ConnectorType> Types => Enum.GetValues<ConnectorType>().Where(_types.Contains).ToList();
}

/// <summary>Marks a connector type as registered, for <see cref="ConnectorFactory.Supports"/> and the catalog.</summary>
public sealed record ConnectorRegistration(ConnectorType Type);
