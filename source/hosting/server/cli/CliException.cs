namespace Urd.Server;

// Only deliberate, input-free messages are safe to show verbatim.
internal sealed class CliException(string message) : ArgumentException(message);
