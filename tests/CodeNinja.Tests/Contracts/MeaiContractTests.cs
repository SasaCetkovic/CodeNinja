using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Contracts;

public class MeaiContractTests
{
    private const string R1Fallback =
        "R1 failure: ChatMessage serialization/deserialization did not preserve expected content or properties. " +
        "Fallback: msg lines use our own DTO, and MEAI types are used only in memory.";

    private const string R2Fallback =
        "R2 failure: FICC streaming output did not emit intermediate round calls and results before the next request was issued. " +
        "Fallback: Run FICC with MaximumIterationsPerRequest=1 and have the turn loop drive the iterations itself.";

    private const string R3Fallback =
        "R3 failure: Tool was invoked before the inner stream for that round had completed. " +
        "Fallback: The choke point holds each call until the stream-end signal.";

    private const string R4Fallback =
        "R4 failure: FICC concurrent invocation failed to provide correct Iteration/FunctionCallIndex or did not emit results in call order. " +
        "Fallback: The sequencer derives each call's index from its CallId's position in the assistant message.";

    [Fact]
    public void R1_ChatMessageSerialization_PreservesContentAndOrigin()
    {
        // Given a ChatMessage containing TextReasoningContent (with Text and ProtectedData),
        // FunctionCallContent, FunctionResultContent and AdditionalProperties["cn.origin"]
        var reasoning = new TextReasoningContent("step-by-step thinking")
        {
            ProtectedData = "protected-signature-or-opaque-blob"
        };
        var functionCall = new FunctionCallContent(
            "call_abc_123",
            "Read",
            new Dictionary<string, object?> { ["file_path"] = "/path/to/file.cs" });
        var functionResult = new FunctionResultContent("call_abc_123", "public class Sample {}");

        var originalMessage = new ChatMessage(ChatRole.Assistant, [reasoning, functionCall, functionResult])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["cn.origin"] = "fireworks|deepseek-ai/DeepSeek-V3|chat-completions"
            }
        };

        // When it is serialized and deserialized with MEAI's AIJsonUtilities options
        string json = JsonSerializer.Serialize(originalMessage, AIJsonUtilities.DefaultOptions);
        var deserialized = JsonSerializer.Deserialize<ChatMessage>(json, AIJsonUtilities.DefaultOptions);

        // Then every content item, every CallId and the origin value survive, with AdditionalProperties values read back as JsonElement (R1)
        Assert.True(deserialized != null, $"{R1Fallback} (deserialized message was null)");
        Assert.True(deserialized.Role == ChatRole.Assistant, $"{R1Fallback} (role mismatch)");
        Assert.True(deserialized.Contents.Count == 3, $"{R1Fallback} (expected 3 contents, got {deserialized.Contents.Count})");

        var outReasoning = deserialized.Contents[0] as TextReasoningContent;
        Assert.True(outReasoning != null, $"{R1Fallback} (first content is not TextReasoningContent)");
        Assert.True(outReasoning.Text == "step-by-step thinking", $"{R1Fallback} (reasoning text mismatch)");
        Assert.True(outReasoning.ProtectedData == "protected-signature-or-opaque-blob", $"{R1Fallback} (protected data mismatch)");

        var outCall = deserialized.Contents[1] as FunctionCallContent;
        Assert.True(outCall != null, $"{R1Fallback} (second content is not FunctionCallContent)");
        Assert.True(outCall.CallId == "call_abc_123", $"{R1Fallback} (CallId mismatch on FunctionCallContent)");
        Assert.True(outCall.Name == "Read", $"{R1Fallback} (Name mismatch on FunctionCallContent)");

        var outResult = deserialized.Contents[2] as FunctionResultContent;
        Assert.True(outResult != null, $"{R1Fallback} (third content is not FunctionResultContent)");
        Assert.True(outResult.CallId == "call_abc_123", $"{R1Fallback} (CallId mismatch on FunctionResultContent)");
        Assert.True(outResult.Result?.ToString() == "public class Sample {}", $"{R1Fallback} (Result mismatch on FunctionResultContent)");

        Assert.True(deserialized.AdditionalProperties != null, $"{R1Fallback} (AdditionalProperties was null)");
        Assert.True(deserialized.AdditionalProperties.TryGetValue("cn.origin", out var originObj), $"{R1Fallback} (cn.origin key missing)");
        Assert.True(originObj is JsonElement, $"{R1Fallback} (AdditionalProperties value is not JsonElement)");
        Assert.True(((JsonElement)originObj!).GetString() == "fireworks|deepseek-ai/DeepSeek-V3|chat-completions", $"{R1Fallback} (cn.origin string value mismatch)");
    }

    [Fact]
    public async Task R2_FiccStreaming_EmitsIntermediateRoundsBeforeNextRequest()
    {
        // Given FICC wraps a scripted fake IChatClient that returns two tool-call rounds and then text
        var timeline = new List<string>();
        var lockObj = new object();

        void Record(string evt)
        {
            lock (lockObj)
            {
                timeline.Add(evt);
            }
        }

        var tool1 = AIFunctionFactory.Create(() =>
        {
            Record("Tool1:invoked");
            return "tool1_done";
        }, "tool1");

        var tool2 = AIFunctionFactory.Create(() =>
        {
            Record("Tool2:invoked");
            return "tool2_done";
        }, "tool2");

        var fakeClient = new ScriptedChatClient();
        int requestIndex = 0;

        fakeClient.OnGetStreamingResponse = (messages, options) =>
        {
            int req = Interlocked.Increment(ref requestIndex);
            Record($"Request{req}:started");

            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                if (req == 1)
                {
                    Record("Request1:streaming_call");
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new FunctionCallContent("call_r1", "tool1", new Dictionary<string, object?>())]
                    };
                    Record("Request1:stream_ended");
                }
                else if (req == 2)
                {
                    Record("Request2:streaming_call");
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new FunctionCallContent("call_r2", "tool2", new Dictionary<string, object?>())]
                    };
                    Record("Request2:stream_ended");
                }
                else
                {
                    Record("Request3:streaming_text");
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new TextContent("Final answer complete")]
                    };
                    Record("Request3:stream_ended");
                }
            }

            return Stream();
        };

        var ficc = new FunctionInvokingChatClient(fakeClient);
        var chatOptions = new ChatOptions { Tools = [tool1, tool2] };
        var inputMessages = new List<ChatMessage> { new(ChatRole.User, "Execute rounds") };

        // When the streaming API is consumed
        await foreach (var update in ficc.GetStreamingResponseAsync(inputMessages, chatOptions))
        {
            foreach (var content in update.Contents)
            {
                if (content is FunctionCallContent fcc)
                {
                    Record($"StreamYield:Call:{fcc.CallId}");
                }
                else if (content is FunctionResultContent frc)
                {
                    Record($"StreamYield:Result:{frc.CallId}");
                }
                else if (content is TextContent tc)
                {
                    Record($"StreamYield:Text:{tc.Text}");
                }
            }
        }

        // Then each round's assistant calls and their results appear in the stream before the next inner request is issued (R2)
        int call1Idx = timeline.IndexOf("StreamYield:Call:call_r1");
        int res1Idx = timeline.IndexOf("StreamYield:Result:call_r1");
        int req2Idx = timeline.IndexOf("Request2:started");

        int call2Idx = timeline.IndexOf("StreamYield:Call:call_r2");
        int res2Idx = timeline.IndexOf("StreamYield:Result:call_r2");
        int req3Idx = timeline.IndexOf("Request3:started");

        Assert.True(call1Idx != -1, $"{R2Fallback} (call_r1 not found in stream)");
        Assert.True(res1Idx != -1, $"{R2Fallback} (call_r1 result not found in stream)");
        Assert.True(req2Idx != -1, $"{R2Fallback} (Request2 was not initiated)");
        Assert.True(call1Idx < req2Idx, $"{R2Fallback} (Round 1 call was emitted after Request 2 started: call1Idx={call1Idx}, req2Idx={req2Idx})");
        Assert.True(res1Idx < req2Idx, $"{R2Fallback} (Round 1 result was emitted after Request 2 started: res1Idx={res1Idx}, req2Idx={req2Idx})");

        Assert.True(call2Idx != -1, $"{R2Fallback} (call_r2 not found in stream)");
        Assert.True(res2Idx != -1, $"{R2Fallback} (call_r2 result not found in stream)");
        Assert.True(req3Idx != -1, $"{R2Fallback} (Request3 was not initiated)");
        Assert.True(call2Idx < req3Idx, $"{R2Fallback} (Round 2 call was emitted after Request 3 started: call2Idx={call2Idx}, req3Idx={req3Idx})");
        Assert.True(res2Idx < req3Idx, $"{R2Fallback} (Round 2 result was emitted after Request 3 started: res2Idx={res2Idx}, req3Idx={req3Idx})");
        Assert.True(requestIndex == 3, $"{R2Fallback} (expected exactly 3 requests, got {requestIndex})");
    }

    [Fact]
    public async Task R3_FiccStreaming_InvokesToolsOnlyAfterInnerStreamEnds()
    {
        // Given FICC wraps a scripted fake IChatClient that returns two tool-call rounds and then text
        var timeline = new List<string>();
        var lockObj = new object();

        void Record(string evt)
        {
            lock (lockObj)
            {
                timeline.Add(evt);
            }
        }

        var tool1 = AIFunctionFactory.Create(() =>
        {
            Record("Tool1:invoked");
            return "tool1_done";
        }, "tool1");

        var tool2 = AIFunctionFactory.Create(() =>
        {
            Record("Tool2:invoked");
            return "tool2_done";
        }, "tool2");

        var fakeClient = new ScriptedChatClient();
        int requestIndex = 0;

        fakeClient.OnGetStreamingResponse = (messages, options) =>
        {
            int req = Interlocked.Increment(ref requestIndex);
            Record($"Request{req}:started");

            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                if (req == 1)
                {
                    Record("Request1:streaming_call");
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new FunctionCallContent("call_r1", "tool1", new Dictionary<string, object?>())]
                    };
                    Record("Request1:stream_ended");
                }
                else if (req == 2)
                {
                    Record("Request2:streaming_call");
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new FunctionCallContent("call_r2", "tool2", new Dictionary<string, object?>())]
                    };
                    Record("Request2:stream_ended");
                }
                else
                {
                    Record("Request3:streaming_text");
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new TextContent("Done")]
                    };
                    Record("Request3:stream_ended");
                }
            }

            return Stream();
        };

        var ficc = new FunctionInvokingChatClient(fakeClient);
        var chatOptions = new ChatOptions { Tools = [tool1, tool2] };
        var inputMessages = new List<ChatMessage> { new(ChatRole.User, "Run rounds") };

        // When the streaming API is consumed
        await foreach (var _ in ficc.GetStreamingResponseAsync(inputMessages, chatOptions))
        {
            // Consuming stream
        }

        // And no tool is invoked before the inner stream for that round has completed (R3)
        int stream1EndIdx = timeline.IndexOf("Request1:stream_ended");
        int tool1InvokeIdx = timeline.IndexOf("Tool1:invoked");

        int stream2EndIdx = timeline.IndexOf("Request2:stream_ended");
        int tool2InvokeIdx = timeline.IndexOf("Tool2:invoked");

        Assert.True(stream1EndIdx != -1, $"{R3Fallback} (Request 1 stream_ended not recorded)");
        Assert.True(tool1InvokeIdx != -1, $"{R3Fallback} (Tool 1 was not invoked)");
        Assert.True(stream1EndIdx < tool1InvokeIdx, $"{R3Fallback} (Tool 1 invoked before inner stream ended: streamEnd={stream1EndIdx}, toolInvoke={tool1InvokeIdx})");

        Assert.True(stream2EndIdx != -1, $"{R3Fallback} (Request 2 stream_ended not recorded)");
        Assert.True(tool2InvokeIdx != -1, $"{R3Fallback} (Tool 2 was not invoked)");
        Assert.True(stream2EndIdx < tool2InvokeIdx, $"{R3Fallback} (Tool 2 invoked before inner stream ended: streamEnd={stream2EndIdx}, toolInvoke={tool2InvokeIdx})");
    }

    [Fact]
    public async Task R4_FiccConcurrentInvocation_MaintainsIterationIndexAndCallOrder()
    {
        // Given AllowConcurrentInvocation=true and one assistant message with three calls
        var recordedInvocations = new List<(int iteration, int callIndex, string callId, int count, bool sameCall)>();
        var resultsOrder = new List<string>();
        var lockObj = new object();

        var tool1 = AIFunctionFactory.Create(() => "res1", "tool1");
        var tool2 = AIFunctionFactory.Create(() => "res2", "tool2");
        var tool3 = AIFunctionFactory.Create(() => "res3", "tool3");

        var fakeClient = new ScriptedChatClient();
        int req = 0;

        fakeClient.OnGetStreamingResponse = (msgs, opts) =>
        {
            req++;
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                if (req == 1)
                {
                    yield return new ChatResponseUpdate
                    {
                        Contents = [
                            new FunctionCallContent("call_0", "tool1", new Dictionary<string, object?>()),
                            new FunctionCallContent("call_1", "tool2", new Dictionary<string, object?>()),
                            new FunctionCallContent("call_2", "tool3", new Dictionary<string, object?>())
                        ]
                    };
                }
                else
                {
                    yield return new ChatResponseUpdate
                    {
                        Contents = [new TextContent("Finished")]
                    };
                }
            }

            return Stream();
        };

        // When FICC invokes them through a custom FunctionInvoker
        var ficc = new FunctionInvokingChatClient(fakeClient)
        {
            AllowConcurrentInvocation = true,
            FunctionInvoker = async (context, cancellationToken) =>
            {
                lock (lockObj)
                {
                    var batch = CodeNinja.Tools.WriteSequencer.CurrentBatch(context.Messages);
                    recordedInvocations.Add((context.Iteration, context.FunctionCallIndex, context.CallContent.CallId, context.FunctionCount,
                        batch.Count == 3 && ReferenceEquals(batch[context.FunctionCallIndex], context.CallContent) && ReferenceEquals(FunctionInvokingChatClient.CurrentContext, context)));
                }

                // Add inverted artificial delays so executions finish in reverse order (call_2 first, then call_1, then call_0)
                if (context.FunctionCallIndex == 0) await Task.Delay(40, cancellationToken);
                else if (context.FunctionCallIndex == 1) await Task.Delay(20, cancellationToken);
                else if (context.FunctionCallIndex == 2) await Task.Delay(5, cancellationToken);

                return await context.Function.InvokeAsync(context.Arguments, cancellationToken);
            }
        };

        var chatOptions = new ChatOptions { Tools = [tool1, tool2, tool3] };
        var inputMessages = new List<ChatMessage> { new(ChatRole.User, "Run concurrent calls") };

        await foreach (var update in ficc.GetStreamingResponseAsync(inputMessages, chatOptions))
        {
            foreach (var content in update.Contents)
            {
                if (content is FunctionResultContent frc)
                {
                    resultsOrder.Add(frc.CallId);
                }
            }
        }

        // Then Iteration and FunctionCallIndex are correct for each call, and the results come out in call order (R4)
        Assert.True(recordedInvocations.Count == 3, $"{R4Fallback} (expected 3 recorded invocations, got {recordedInvocations.Count})");

        Assert.All(recordedInvocations, invocation => Assert.True(invocation.count == 3 && invocation.sameCall, R4Fallback));
        var inv0 = recordedInvocations.FirstOrDefault(i => i.callId == "call_0");
        var inv1 = recordedInvocations.FirstOrDefault(i => i.callId == "call_1");
        var inv2 = recordedInvocations.FirstOrDefault(i => i.callId == "call_2");

        Assert.True(inv0.callId == "call_0", $"{R4Fallback} (call_0 not found in recorded invocations)");
        Assert.True(inv0.iteration == 0, $"{R4Fallback} (call_0 Iteration was {inv0.iteration}, expected 0)");
        Assert.True(inv0.callIndex == 0, $"{R4Fallback} (call_0 FunctionCallIndex was {inv0.callIndex}, expected 0)");

        Assert.True(inv1.callId == "call_1", $"{R4Fallback} (call_1 not found in recorded invocations)");
        Assert.True(inv1.iteration == 0, $"{R4Fallback} (call_1 Iteration was {inv1.iteration}, expected 0)");
        Assert.True(inv1.callIndex == 1, $"{R4Fallback} (call_1 FunctionCallIndex was {inv1.callIndex}, expected 1)");

        Assert.True(inv2.callId == "call_2", $"{R4Fallback} (call_2 not found in recorded invocations)");
        Assert.True(inv2.iteration == 0, $"{R4Fallback} (call_2 Iteration was {inv2.iteration}, expected 0)");
        Assert.True(inv2.callIndex == 2, $"{R4Fallback} (call_2 FunctionCallIndex was {inv2.callIndex}, expected 2)");

        Assert.True(resultsOrder.Count == 3, $"{R4Fallback} (expected 3 results yielded, got {resultsOrder.Count})");
        Assert.True(resultsOrder[0] == "call_0", $"{R4Fallback} (first yielded result was {resultsOrder[0]}, expected call_0)");
        Assert.True(resultsOrder[1] == "call_1", $"{R4Fallback} (second yielded result was {resultsOrder[1]}, expected call_1)");
        Assert.True(resultsOrder[2] == "call_2", $"{R4Fallback} (third yielded result was {resultsOrder[2]}, expected call_2)");
    }
}
