using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

public partial class Repl
{
    // The existing blocked-state list is also the registry of open questions. Only RequestInput
    // questions explicitly assigned to this panel have an address; other blocked prompts never do.
    private sealed record HerdrPanelQuestion(ChatRoom Room, string Agent, bool FollowUps, CancellationToken Cancellation)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string? Reply { get; set; }
        public bool Pending { get; set; }
    }

    private bool CanShowPanelQuestion(QuestionVerdict verdict)
    {
        // Bound the snapshot even if maxPerWindow is high. Never truncate a choice or accept an
        // option whose actual text differs from the button label.
        if (verdict.Text.Length == 0 || verdict.Options.Count > 10 || verdict.Text.Length + verdict.Options.Sum(o => (long)o.Length) > 4096 ||
            verdict.Options.Any(o => DisplayText.Safe(o) != o))
        {
            return false;
        }

        // _questionForks serializes new openings. Other questions can only close in the meantime.
        lock (_herdrLock)
        {
            return _herdrQuestions.Count < 8;
        }
    }

    private OpenQuestion? OpenHerdrPanelQuestion(QuestionAsker asker, QuestionVerdict verdict, ForkTurn fork, CancellationToken cancellationToken)
    {
        // input.escalate may have run while the user switched sessions or closed the panel.
        if (!HerdrPanelConnected || cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested || !ReferenceEquals(asker.Room, _chat.Room))
        {
            return null;
        }

        var minutes = QuestionLimits.EffectiveTimeoutMinutes;
        var question = new OpenQuestion(null, verdict, fork, minutes, QuestionTimeout(minutes), _questionTime)
        {
            Panel = new HerdrPanelQuestion(asker.Room, asker.Agent, _decisions.CanAsk(_inputReplyPoint), cancellationToken)
        };
        question.Start(token => WatchPanelConnectionAsync(question, token), _lifetime.Token);
        return question;
    }

    private async Task WatchPanelConnectionAsync(OpenQuestion question, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _questionTime);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (!HerdrPanelConnected)
            {
                question.Disconnect();
                return;
            }
        }
    }

    private void PublishPanelReply(HerdrPanelQuestion panel, string? reply)
    {
        var text = PanelText(reply ?? QuestionPane.NoReplyLine, 1536);
        lock (_herdrLock)
        {
            panel.Reply = text;
            panel.Pending = false;
            _herdrPanel?.RequestRefresh();
        }
    }

    // Called under _herdrLock for both presentation and dispatch, including on a session change.
    private bool LivePanelQuestion(HerdrPanelQuestion panel) => !_lifetime.IsCancellationRequested && !panel.Cancellation.IsCancellationRequested &&
        ReferenceEquals(panel.Room, _chat.Room) && panel.Room.Chat.SessionId == Session.SessionId;

    private JsonArray HerdrPanelQuestions()
    {
        var result = new JsonArray();
        lock (_herdrLock)
        {
            foreach (var (key, message) in _herdrQuestions)
            {
                if (key is not OpenQuestion { Panel: { } panel, Settled: false } open || !LivePanelQuestion(panel))
                {
                    continue;
                }

                var options = new JsonArray([.. open.Verdict.Options.Select(option => (JsonNode?)option)]);
                result.Add((JsonNode)new JsonObject
                {
                    ["id"] = panel.Id,
                    ["agent"] = panel.Agent,
                    ["text"] = message,
                    ["options"] = options,
                    ["default"] = open.Verdict.Default is null ? null : QuestionPane.DefaultNumber(open.Verdict),
                    ["timeoutMinutes"] = open.TimeoutMinutes,
                    ["followUps"] = panel.FollowUps,
                    ["reply"] = panel.Reply
                });
            }
        }
        return result;
    }

    private string? AnswerHerdrPanelQuestion(string session, string question, string text)
    {
        if (text.Length > 4000 || string.IsNullOrWhiteSpace(text) || DisplayText.Safe(text) != text)
        {
            return "Enter a single line of up to 4000 characters.";
        }

        lock (_herdrLock)
        {
            foreach (var (key, _) in _herdrQuestions)
            {
                if (key is OpenQuestion { Panel: { } panel, Settled: false } open && panel.Id == question &&
                    panel.Room.Chat.SessionId == session && LivePanelQuestion(panel) && HerdrPanelConnected)
                {
                    return open.TrySubmit(text) ? null : "The question is closing or a reply is already in progress.";
                }
            }
        }
        return "This question is no longer available.";
    }
}
