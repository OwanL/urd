using System.Text.Json.Serialization;

namespace Urd.Core.Tools;

[JsonSerializable(typeof(UnixShellRequest))]
[JsonSerializable(typeof(string))]
internal sealed partial class UnixShellJson : JsonSerializerContext;
