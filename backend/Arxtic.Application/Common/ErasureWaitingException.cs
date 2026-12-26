namespace Arxtic.Application.Common;

/// <summary>
/// An erasure (docs/workspaces.md "Account deletion", "Team deletion") can't go on yet because something still runs
/// for what it erases (an export or an import, a source check, an embedding) and would write after it. Nothing is
/// wrong: what is erased stays hidden, and the next sweep goes on once the work has ended.
/// </summary>
public sealed class ErasureWaitingException(string waitingFor) : Exception($"Waiting for {waitingFor} to end.");
