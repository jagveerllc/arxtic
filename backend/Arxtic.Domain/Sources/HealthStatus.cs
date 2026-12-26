namespace Arxtic.Domain.Sources;

/// <summary>Whether the last check of a source could read it.</summary>
public enum HealthStatus
{
    /// <summary>No check has run yet.</summary>
    Unknown,
    Healthy,
    Unhealthy
}
