using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _ReviewWorkflowKind = "review-workflow";
    private const string _ReviewWorkflowOpen = _ContextOpen + _ReviewWorkflowKind + "\">";
    private const string _FindingGuidance = "Open each actionable defect, blocker or missing check that needs a decision once. Include location/evidence, impact and next action. Use the existing issue ID when known. Don't open issues for progress, speculation, declined suggestions or a clean review.";
    private const string _ClaimGuidance = "Claim/release contested paths for edit coordination only; transfer explicitly. Claims do not grant permission and aren't needed for read-only work or every write.";
    private const string _ReportReceiptGuidance = "If a post is refused or unavailable, include the evidence and reporting gap in your concise final answer. Mention only someone who needs to act.";

    private int _reviewUnitsChecked;
    private bool _reviewWorkflowCommitted;

    private string? RootReviewWorkflowBlock()
    {
        if (_prefixParts.SystemPromptOverride != null || HasCommittedReviewWorkflow())
        {
            return null;
        }

        return ReviewWorkflowBlock(ReviewChatCapabilities(Tools, Gate), main: true);
    }

    private bool HasCommittedReviewWorkflow()
    {
        if (!_reviewWorkflowCommitted)
        {
            // Inspect only committed units. A canceled or failed append does not consume the block.
            var units = Session.ExchangeUnits;
            while (_reviewUnitsChecked < units.Count && !_reviewWorkflowCommitted)
            {
                _reviewWorkflowCommitted = units[_reviewUnitsChecked++] is UserExchangeUnit user && HasReviewWorkflowPrefix(user.UserMessage);
            }
        }

        return _reviewWorkflowCommitted;
    }

    internal static bool HasReviewWorkflowPrefix(ChatMessage message)
    {
        if (message.Role != ChatRole.User || !PromptProvenance.TryGetPromptStart(message, out var offset))
        {
            return false;
        }

        // Bound the walk by provenance: neither operator text nor assistant/tool output is harness context.
        var prefix = message.Text.AsSpan(0, offset);
        while (prefix.StartsWith(_ContextOpen, StringComparison.Ordinal))
        {
            var headerEnd = prefix.IndexOf('>');
            if (headerEnd <= _ContextOpen.Length || prefix[headerEnd - 1] != '"')
            {
                break;
            }

            var close = prefix[(headerEnd + 1)..].IndexOf(_ContextClose + "\n", StringComparison.Ordinal);
            if (close < 0)
            {
                break;
            }

            if (prefix[..(headerEnd + 1)].SequenceEqual(_ReviewWorkflowOpen))
            {
                return true;
            }

            prefix = prefix[(headerEnd + 1 + close + _ContextClose.Length + 1)..];
        }

        return false;
    }

    private static ChatPromptTools ReviewChatCapabilities(IReadOnlyList<AITool> tools, ModeGate gate)
    {
        return new ChatPromptTools(CanUse(ChatTools.PostName), CanUse(ChatTools.ReadName));

        bool CanUse(string name) => tools.OfType<AIFunction>().Any(tool => tool.Name == name && gate.Check(tool, new AIFunctionArguments()) is null);
    }

    internal static string? ReviewWorkflowBlock(ChatPromptTools tools, bool main)
    {
        var lines = new List<string>();
        if (tools.CanRead)
        {
            lines.Add(main
                ? "Before wrapping substantive delegated, implementation or review work, check ChatRead {\"issues\":\"open\"}. Check existing issues to avoid duplicate reports."
                : "Check existing issues with ChatRead {\"issues\":\"open\"} or an issue_id lookup to avoid duplicate reports.");
        }

        if (tools.CanPost)
        {
            lines.Add("Use ChatPost issue_action=open: " + _FindingGuidance);
            lines.Add(main
                ? "Assign, reassign/unassign or close with an explicit disposition; leave gaps that still need action open. At meaningful checkpoints or task completion, post one integration (passed, failed, partial or not_run) with checks, results and gaps. Don't claim unrun checks or report on greetings/read-only Q&A. Integration never closes an issue."
                : "Within scope, take unassigned work with issue_action=assign, assignee=self and its issue_id. After authorized work, post issue_action=ready on that issue with checks and gaps before returning. Only main closes issues and posts integration.");
            lines.Add("Use file_action for advisory claims. " + _ClaimGuidance);
            lines.Add(_ReportReceiptGuidance);
        }
        else if (tools.CanRead)
        {
            lines.Add("Include actionable evidence and any reporting gap in your final answer; you cannot store an issue here.");
        }

        return lines.Count == 0 ? null : _ReviewWorkflowOpen + "\n" + string.Join('\n', lines) + "\n" + _ContextClose;
    }

    private static string InteractiveReviewWorkflowBlock() =>
        _ReviewWorkflowOpen + "\n" +
        "Check `codeninja-chat read --issues open` (or `all`) or `codeninja-chat read --issue-id 12` before reporting duplicates.\n" +
        "Use `codeninja-chat post --issue open -- 'evidence, impact and next action'`. " + _FindingGuidance + "\n" +
        "Within scope, take unassigned work with `codeninja-chat post --issue assign --issue-id 12 --assignee self -- 'scope'`; wait for the receipt. " +
        "After authorized work, use `codeninja-chat post --issue ready --issue-id 12 -- 'checks and gaps'` before returning. Only main closes issues and posts integration.\n" +
        _ClaimGuidance + " " + _ReportReceiptGuidance + "\n" + _ContextClose;
}
