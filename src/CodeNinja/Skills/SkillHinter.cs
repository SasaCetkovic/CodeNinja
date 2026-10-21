using CodeNinja.Decisions;

namespace CodeNinja.Skills;

/// <summary>Turns one user prompt into an optional <c>skill-hint</c> block.</summary>
public interface ISkillHinter
{
    /// <summary>The <c>skill-hint</c> block for <paramref name="prompt" />, or null. Only caller cancellation throws.</summary>
    Task<string?> HintBlockAsync(string prompt, SkillCatalog catalog, CancellationToken cancellationToken);
}

/// <summary>
///     <see cref="ISkillHinter" /> backed by the <c>skill.hint</c> decision. With an empty catalog it makes no call and logs
///     nothing; otherwise it makes exactly one fail-open decision. Only a confident fit yields a block.
/// </summary>
public sealed class SkillHinter : ISkillHinter
{
    private readonly IDecisionRunner _decisions;
    private readonly SkillHintPoint _point = new();

    public SkillHinter(IDecisionRunner decisions)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
    }

    public async Task<string?> HintBlockAsync(string prompt, SkillCatalog catalog, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (catalog.Entries.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return null;
        }

        var decision = await _decisions.RunAsync(_point, new SkillHintInput(prompt ?? string.Empty, catalog.Entries), cancellationToken);

        return !decision.FallbackUsed && decision.Value is { Length: > 0 } name ? SkillHintPoint.ContextBlock(name) : null;
    }
}
