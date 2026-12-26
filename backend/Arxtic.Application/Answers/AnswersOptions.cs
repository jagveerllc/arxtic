using Microsoft.Extensions.Options;

namespace Arxtic.Application.Answers;

/// <summary>
/// Ask your workspace (<c>Answers:*</c>, CONTRACTS C49): a question answered from the workspace's documents. It runs as
/// one of the assistant's requests, so it also needs AI on (<c>Ai:Provider</c>) and the assistant on
/// (<c>Assistant:Enabled</c>), and shares the assistant's per-person and per-workspace limits.
/// </summary>
public sealed class AnswersOptions
{
    public const string SectionName = "Answers";

    /// <summary>Off hides Ask your workspace (503 on <c>/ask</c>, <c>features.answers: false</c>) while the assistant stays.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The documents a question reads, best matches first.</summary>
    public int MaxDocuments { get; set; } = 8;

    /// <summary>The most the documents' passages add to the prompt, in tokens (about four characters each).</summary>
    public int PassageTokenBudget { get; set; } = 8000;
}

public sealed class AnswersOptionsValidator : IValidateOptions<AnswersOptions>
{
    public const int MaxDocumentsLimit = 30;
    public const int MinPassageTokenBudget = 1000;
    public const int MaxPassageTokenBudget = 200_000;

    public ValidateOptionsResult Validate(string? name, AnswersOptions options)
    {
        var errors = new List<string>();
        if (options.MaxDocuments is < 1 or > MaxDocumentsLimit)
            errors.Add($"Answers:MaxDocuments must be 1 to {MaxDocumentsLimit}, not {options.MaxDocuments}.");
        if (options.PassageTokenBudget is < MinPassageTokenBudget or > MaxPassageTokenBudget)
            errors.Add($"Answers:PassageTokenBudget must be {MinPassageTokenBudget} to {MaxPassageTokenBudget}, not {options.PassageTokenBudget}.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
