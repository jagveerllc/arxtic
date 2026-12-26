using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Common;

/// <summary>409: someone else changed the same thing first. Callers that can try again catch it.</summary>
public sealed class ConflictException(string message) : ProblemException("conflict", 409, "Conflict", message);
