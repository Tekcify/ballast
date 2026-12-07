using System.Text.Json.Serialization;

namespace Ballast.Cli;

/// <summary>
/// JSON written by the command line, generated at build time so the macOS
/// build can be compiled ahead of time. Output matches the default serializer.
/// </summary>
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(HookReply))]
internal sealed partial class CliJson : JsonSerializerContext;

/// <summary>What the Claude Code hook prints when it holds a job back.</summary>
internal sealed record HookReply([property: JsonPropertyName("hookSpecificOutput")] HookDecision HookSpecificOutput);

internal sealed record HookDecision(
    [property: JsonPropertyName("hookEventName")] string HookEventName,
    [property: JsonPropertyName("permissionDecision")] string PermissionDecision,
    [property: JsonPropertyName("permissionDecisionReason")] string PermissionDecisionReason);
