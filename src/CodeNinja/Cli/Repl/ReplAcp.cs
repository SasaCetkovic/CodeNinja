using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    internal string AcpSessionId => Session.SessionId;

    internal async Task StartAcpAsync(OpenedSession? opened, AcpTerminal terminal, CancellationToken cancellationToken)
    {
        using var logScope = _logger.BeginScope(_logContext);
        if (opened == null)
        {
            // Publish even an empty new session. Its exclusive lock lasts until disconnect.
            _store.EnsureCreated();
            await EnsureSessionStartAsync("startup", cancellationToken);
        }
        else
        {
            // Use the prevalidated, still locked file. Never adopt permissions from the transcript.
            var request = new ResumeRequest(opened.Store.FilePath, opened, CurrentProfileName, Mode, null);
            if (!await ResumeOpenedAsync(request, interactive: false, cancellationToken))
            {
                throw new AcpFault(-32006, "Cannot resume. Check profile, directory grants, policy and session storage.");
            }
        }

        terminal.Bind(AcpSessionId);
        if (opened != null) terminal.Replay(Session.Transcript, cancellationToken);
        ToolInvoker.CallStarted += terminal.Started;
        ToolInvoker.CallCompleted += terminal.Completed;
    }

    // ACP has a stable session ID, no command interpreter, interactive plan approval,
    // automatic session handoff or goal loop. All calls still use the ordinary root pipeline.
    internal async Task<string> RunAcpPromptAsync(string prompt, CancellationToken cancellationToken)
    {
        using var logScope = _logger.BeginScope(_logContext);
        using var checkpoints = await BeginCheckpointsAsync(cancellationToken);
        var submitted = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);
        if (submitted.IsBlocked) throw new AcpFault(-32008, "Prompt blocked by UserPromptSubmit hook.");
        var hint = await SkillHintAsync(prompt, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var blocks = PrepareTurnContextBlocks(submitted, skillHint: hint);
        StartChatWindow();
        using var wakes = cancellationToken.Register(() => _chat.Room.Scheduler.CancelAll());
        BeginRootRun();
        TurnResult result;
        try
        {
            result = await RunRootTurnAsync(prompt, blocks, cancellationToken: cancellationToken);
            result = await HandleStopHooksAsync(result, cancellationToken);
        }
        finally
        {
            EndRootRun();
            if (cancellationToken.IsCancellationRequested) _chat.Room.Scheduler.CancelAll();
            await WaitForChildWakeRunsAsync();
        }
        await CompleteCheckpointAsync(result, cancellationToken);
        if (result.IsCanceled || cancellationToken.IsCancellationRequested) return "cancelled";
        if (result.IsSuccess) return "end_turn";
        if (ContextOverflow.IsContextTooLong(result.Error)) return "max_tokens";
        throw new AcpFault(-32009, "Turn failed. Check provider credentials, settings and session storage.");
    }
}
