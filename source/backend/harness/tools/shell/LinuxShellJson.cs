using System.Text.Json.Serialization;

namespace Urd.Core.Tools;

[JsonSerializable(typeof(LinuxShellRequest))]
[JsonSerializable(typeof(string))]
internal sealed partial class LinuxShellJson : JsonSerializerContext;
