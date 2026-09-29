using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Session;

public class TurnLoopTests
{
    private readonly Profile _dummyProfile = new(
        ModelId: "test-model",
        Provider: new ProviderSettings("https://example.com", "key"),
        Protocol: "chat-completions",
        PromptVariant: "glm"
    );

    private readonly ChatMessage _dummyPrefix = new(ChatRole.System, "System prompt prefix");

    private class ScriptedStreamChatClient : IChatClient
    {
        private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _generator;

        public ChatClientMetadata Metadata { get; } = new("scripted", new Uri("https://example.com"), "scripted-model");

        public ScriptedStreamChatClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> generator)
        {
            _generator = generator;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return _generator(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task RunTurnAsync_StreamTextAnswer_RendersToTerminalAndCommitsUnits()
    {
        // Scenario 1: Stream text answer
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextContent("Hello, ")], Role = ChatRole.Assistant },
            new ChatResponseUpdate { Contents = [new TextContent("world!")], Role = ChatRole.Assistant }
        };

        var client = new ScriptedStreamChatClient(ct => updates.ToAsyncEnumerable());
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr);

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Say hello", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AssistantMessage);
        Assert.Equal("Hello, world!", result.AssistantMessage.Text);

        // Terminal received streamed text
        string output = swOut.ToString();
        Assert.Contains("Hello, world!", output);

        // Session transcript holds user message and assistant message
        Assert.Equal(2, session.Transcript.Count);
        Assert.Equal("Say hello", session.Transcript[0].Text);
        Assert.Equal("Hello, world!", session.Transcript[1].Text);
    }

    [Fact]
    public async Task RunTurnAsync_StreamReasoningContent_WhenReasoningOn_DimmedAndCollapsed()
    {
        // Scenario 2: Reasoning ON
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextReasoningContent("Thinking about code...")], Role = ChatRole.Assistant },
            new ChatResponseUpdate { Contents = [new TextContent("42")], Role = ChatRole.Assistant }
        };

        var client = new ScriptedStreamChatClient(ct => updates.ToAsyncEnumerable());
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr)
        {
            ReasoningVisible = true
        };

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Compute meaning", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AssistantMessage);

        var reasoningContent = result.AssistantMessage.Contents.OfType<TextReasoningContent>().FirstOrDefault();
        Assert.NotNull(reasoningContent);
        Assert.Equal("Thinking about code...", reasoningContent.Text);

        string output = swOut.ToString();
        // Dimmed reasoning
        Assert.Contains("\u001b[2mThinking about code...\u001b[0m", output);
        // Collapsed reasoning
        Assert.Contains("thought for", output);
        // Answer text
        Assert.Contains("42", output);
    }

    [Fact]
    public async Task RunTurnAsync_StreamReasoningContent_WhenReasoningOff_PreservedInTranscriptNotPrinted()
    {
        // Scenario 3: Reasoning OFF
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextReasoningContent("Secret internal chain of thought")], Role = ChatRole.Assistant },
            new ChatResponseUpdate { Contents = [new TextContent("Visible result")], Role = ChatRole.Assistant }
        };

        var client = new ScriptedStreamChatClient(ct => updates.ToAsyncEnumerable());
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr)
        {
            ReasoningVisible = false
        };

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Do task", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AssistantMessage);

        // Reasoning is still preserved on the assistant ChatMessage and transcript (AC, AD-3)
        var reasoningContent = result.AssistantMessage.Contents.OfType<TextReasoningContent>().FirstOrDefault();
        Assert.NotNull(reasoningContent);
        Assert.Equal("Secret internal chain of thought", reasoningContent.Text);

        // Terminal output must NOT contain reasoning or thought collapse
        string output = swOut.ToString();
        Assert.DoesNotContain("Secret internal chain of thought", output);
        Assert.DoesNotContain("thought for", output);
        Assert.Contains("Visible result", output);
    }

    [Fact]
    public async Task RunTurnAsync_ProviderFailure_DiscardsPartialAssistant_SessionUsable()
    {
        // Scenario 10: Provider failure mid-stream
        async IAsyncEnumerable<ChatResponseUpdate> FaultyGenerator([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatResponseUpdate { Contents = [new TextContent("Partial text")], Role = ChatRole.Assistant };
            await Task.Yield();
            throw new TurnFailureException("Stream interrupted by provider 500 error");
        }

        var client = new ScriptedStreamChatClient(FaultyGenerator);
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr);

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Question causing error", _dummyPrefix);

        Assert.False(result.IsSuccess);
        Assert.False(result.IsCancelled);
        Assert.IsType<TurnFailureException>(result.Error);

        // Error message written to stderr
        Assert.Contains("Stream interrupted by provider 500 error", swErr.ToString());

        // Partial assistant message discarded; only user message committed
        Assert.Single(session.Transcript);
        Assert.Equal(ChatRole.User, session.Transcript[0].Role);
        Assert.Equal("Question causing error", session.Transcript[0].Text);

        // Session stays usable: can run next turn successfully
        var recoveryClient = new ScriptedStreamChatClient(ct => new[]
        {
            new ChatResponseUpdate { Contents = [new TextContent("Recovered response")], Role = ChatRole.Assistant }
        }.ToAsyncEnumerable());

        var recoveryLoop = new TurnLoop(session, recoveryClient, terminal);
        var secondResult = await recoveryLoop.RunTurnAsync("Second try", _dummyPrefix);

        Assert.True(secondResult.IsSuccess);
        Assert.Equal(3, session.Transcript.Count); // User1, User2, Assistant2
    }

    [Fact]
    public async Task RunTurnAsync_CtrlCCancellation_DiscardsPartialAssistant_KeepsCompletedUnits()
    {
        // Scenario 11: Ctrl+C turn cancellation
        var cts = new CancellationTokenSource();

        async IAsyncEnumerable<ChatResponseUpdate> SlowGenerator([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatResponseUpdate { Contents = [new TextContent("First chunk")], Role = ChatRole.Assistant };
            cts.Cancel(); // Simulate Ctrl+C during streaming
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1000, ct);
        }

        var client = new ScriptedStreamChatClient(SlowGenerator);
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr);

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Cancel me", _dummyPrefix, cts.Token);

        Assert.True(result.IsCancelled);
        Assert.False(result.IsSuccess);

        // Completed user message is kept, partial assistant message discarded
        Assert.Single(session.Transcript);
        Assert.Equal("Cancel me", session.Transcript[0].Text);
    }

    [Fact]
    public void ConsoleTerminal_DoubleCtrlC_ExitsWithCode1OnSecondCtrlC()
    {
        // Scenario 12: Double Ctrl+C
        int exitCodeCalled = -1;
        var terminal = new ConsoleTerminal(
            outWriter: new StringWriter(),
            errorWriter: new StringWriter(),
            onExit: code => exitCodeCalled = code);

        var cts = new CancellationTokenSource();
        using (terminal.RegisterTurnCancellation(cts))
        {
            // First Ctrl+C: cancels CTS, does not exit
            terminal.HandleCancelKey();
            Assert.True(cts.IsCancellationRequested);
            Assert.Equal(-1, exitCodeCalled);

            // Second Ctrl+C: exits with code 1 (AC)
            terminal.HandleCancelKey();
            Assert.Equal(1, exitCodeCalled);
        }
    }
}
