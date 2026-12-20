// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Assembles streaming tool call deltas into complete <see cref="FunctionCallContent" /> items.
///     Adapted from Microsoft.Extensions.AI OpenAIChatClient tool-call assembly.
/// </summary>
public sealed class ToolCallAccumulator
{
    private readonly Dictionary<int, ToolCallState> _callsByIndex = new();

    public bool HasCalls => _callsByIndex.Count > 0;

    public void AddDelta(int index, string? id, string? name, string? argumentsFragment)
    {
        if (!_callsByIndex.TryGetValue(index, out var state))
        {
            state = new ToolCallState { Index = index };
            _callsByIndex[index] = state;
        }

        if (!string.IsNullOrEmpty(id))
        {
            state.CallId = id;
        }

        if (!string.IsNullOrEmpty(name))
        {
            state.Name.Append(name);
        }

        if (argumentsFragment != null)
        {
            state.HasArgumentsFragment = true;
            state.Arguments.Append(argumentsFragment);
        }
    }

    public void AddDelta(JsonElement toolCallElement)
    {
        // A missing or malformed index must not silently fuse deltas into call 0; reject before any state change.
        var index = ReadIndex(toolCallElement);
        var id = StringProperty(toolCallElement, "id");

        string? name = null;
        string? arguments = null;

        if (toolCallElement.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
        {
            name = StringProperty(function, "name");
            arguments = StringProperty(function, "arguments");
        }

        AddDelta(index, id, name, arguments);
    }

    public List<FunctionCallContent> GetFunctionCalls(ISet<string>? sessionCallIds = null)
    {
        var result = new List<FunctionCallContent>(_callsByIndex.Count);

        var orderedStates = _callsByIndex.Values.OrderBy(s => s.Index).ToList();

        foreach (var state in orderedStates)
        {
            var callId = UniqueCallId(state.CallId?.Trim() ?? string.Empty, sessionCallIds);
            result.Add(CreateCall(callId, state));
        }

        return result;
    }

    /// <exception cref="InvalidDataException">The delta has no <c>index</c>, or one that is not a non-negative 32-bit integer.</exception>
    private static int ReadIndex(JsonElement toolCallElement)
    {
        if (!toolCallElement.TryGetProperty("index", out var indexProperty))
        {
            throw new InvalidDataException("Tool call delta is missing required 'index'.");
        }

        if (indexProperty.ValueKind != JsonValueKind.Number)
        {
            throw new InvalidDataException($"Tool call delta 'index' must be a JSON number but was {indexProperty.ValueKind}: {indexProperty.GetRawText()}");
        }

        if (!indexProperty.TryGetInt32(out var index) || index < 0)
        {
            throw new InvalidDataException($"Tool call delta 'index' must be a non-negative 32-bit integer but was {indexProperty.GetRawText()}.");
        }

        return index;
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>
    ///     Guarantee non-empty CallId unique within the session, synthesizing new IDs when wire IDs are empty or reused.
    ///     Without a session, only an empty id is replaced.
    /// </summary>
    private static string UniqueCallId(string callId, ISet<string>? sessionCallIds)
    {
        if (sessionCallIds == null)
        {
            return string.IsNullOrEmpty(callId) ? $"call_{Guid.NewGuid():N}" : callId;
        }

        lock (sessionCallIds)
        {
            if (string.IsNullOrEmpty(callId) || sessionCallIds.Contains(callId))
            {
                callId = $"call_{Guid.NewGuid():N}";
            }

            sessionCallIds.Add(callId);
        }

        return callId;
    }

    private static FunctionCallContent CreateCall(string callId, ToolCallState state)
    {
        var name = state.Name.ToString();
        var rawArguments = state.Arguments.ToString();

        IDictionary<string, object?>? arguments = null;
        JsonException? parseError = null;

        if (!string.IsNullOrWhiteSpace(rawArguments))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize(rawArguments, CommonJsonContext.AllowTrailingCommas.DictionaryStringJsonElement);
                if (parsed == null)
                {
                    parseError = new JsonException("Tool call arguments are not a JSON object.");
                }
                else
                {
                    arguments = new Dictionary<string, object?>(parsed.Count, StringComparer.Ordinal);
                    foreach (var (key, value) in parsed)
                    {
                        arguments[key] = value;
                    }
                }
            }
            catch (JsonException ex)
            {
                parseError = ex;
            }
        }

        if (arguments != null)
        {
            return new FunctionCallContent(callId, name, arguments)
            {
                RawRepresentation = rawArguments
            };
        }

        // Empty or invalid arguments preserved in RawRepresentation; unparseable ones also carry Exception.
        return new FunctionCallContent(callId, name)
        {
            RawRepresentation = rawArguments,
            Exception = parseError
        };
    }

    public void Clear()
    {
        _callsByIndex.Clear();
    }

    private sealed class ToolCallState
    {
        public int Index { get; set; }
        public string? CallId { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
        public bool HasArgumentsFragment { get; set; }
    }
}