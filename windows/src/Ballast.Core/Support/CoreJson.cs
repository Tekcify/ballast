using System.Text.Json.Serialization;

namespace Ballast.Core;

/// <summary>
/// The shared sheets and gate files, read and written by code generated at
/// build time. The macOS build of the command-line tool is compiled ahead of
/// time and cannot use reflection-based JSON.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TuningSpec))]
[JsonSerializable(typeof(NamingSpec))]
[JsonSerializable(typeof(HeavyCommands))]
[JsonSerializable(typeof(HeavyAppsSheet))]
[JsonSerializable(typeof(SlotHolder))]
[JsonSerializable(typeof(GateStore.Lease))]
internal sealed partial class CoreJson : JsonSerializerContext;
