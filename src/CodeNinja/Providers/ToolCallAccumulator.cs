// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
/// Assembles streaming tool call deltas into complete <see cref="FunctionCallContent"/> items.
/// Adapted from Microsoft.Extensions.AI OpenAIChatClient tool-call assembly.
/// </summary>
public sealed class ToolCallAccumulator
{
    private readonly Dictionary<int, ToolCallState> _callsByIndex = new();

    private sealed class ToolCallState
    {
        public int Index { get; set; }
        public string? CallId { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
        public bool HasArgumentsFragment { get; set; }
    }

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
        if (!toolCallElement.TryGetProperty("index", out var idxProp))
        {
            throw new InvalidDataException("Tool call delta is missing required 'index'.");
        }

        if (idxProp.ValueKind != JsonValueKind.Number)
        {
            throw new InvalidDataException($"Tool call delta 'index' must be a JSON number but was {idxProp.ValueKind}: {idxProp.GetRawText()}");
        }

        if (!idxProp.TryGetInt32(out int index) || index < 0)
        {
            throw new InvalidDataException($"Tool call delta 'index' must be a non-negative 32-bit integer but was {idxProp.GetRawText()}.");
        }

        string? id = null;
        if (toolCallElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
        {
            id = idProp.GetString();
        }

        string? name = null;
        string? arguments = null;

        if (toolCallElement.TryGetProperty("function", out var fnProp) && fnProp.ValueKind == JsonValueKind.Object)
        {
            if (fnProp.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
            {
                name = nameProp.GetString();
            }

            if (fnProp.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String)
            {
                arguments = argsProp.GetString();
            }
        }

        AddDelta(index, id, name, arguments);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowTrailingCommas = true
    };

    public List<FunctionCallContent> GetFunctionCalls(ISet<string>? sessionCallIds = null)
    {
        var result = new List<FunctionCallContent>(_callsByIndex.Count);

        var orderedStates = _callsByIndex.Values.OrderBy(s => s.Index).ToList();

        foreach (var state in orderedStates)
        {
            string callId = state.CallId?.Trim() ?? string.Empty;

            // Guarantee non-empty CallId unique within the session, synthesizing new IDs when wire IDs are empty or reused.
            if (sessionCallIds != null)
            {
                lock (sessionCallIds)
                {
                    if (string.IsNullOrEmpty(callId) || sessionCallIds.Contains(callId))
                    {
                        callId = $"call_{Guid.NewGuid():N}";
                    }

                    sessionCallIds.Add(callId);
                }
            }
            else if (string.IsNullOrEmpty(callId))
            {
                callId = $"call_{Guid.NewGuid():N}";
            }

            string name = state.Name.ToString();
            string rawArguments = state.Arguments.ToString();

            IDictionary<string, object?>? arguments = null;
            bool parsedSuccessfully = false;
            JsonException? parseError = null;

            if (!string.IsNullOrWhiteSpace(rawArguments))
            {
                try
                {
                    arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(rawArguments, JsonOptions);
                    parsedSuccessfully = arguments != null;
                    if (!parsedSuccessfully)
                    {
                        parseError = new JsonException("Tool call arguments are not a JSON object.");
                    }
                }
                catch (JsonException ex)
                {
                    parsedSuccessfully = false;
                    parseError = ex;
                }
            }

            FunctionCallContent functionCall;
            if (parsedSuccessfully && arguments != null)
            {
                functionCall = new FunctionCallContent(callId, name, arguments)
                {
                    RawRepresentation = rawArguments
                };
            }
            else
            {
                // Empty or invalid arguments preserved in RawRepresentation; unparseable ones also carry Exception.
                functionCall = new FunctionCallContent(callId, name, null)
                {
                    RawRepresentation = rawArguments,
                    Exception = parseError
                };
            }

            result.Add(functionCall);
        }

        return result;
    }

    public void Clear()
    {
        _callsByIndex.Clear();
    }
}
