namespace Urd.Core.Tools;

// Owns every shell started by one chat, including descendants retained after a call returns.
internal interface IChatProcesses : IAsyncDisposable {
  string Executable { get; }
  IShellProcess StartBash(string command, string directory, IReadOnlyDictionary<string, string> environment,
      Action<ReadOnlyMemory<byte>> receiveOutput);
  Task KillAllAsync();
}
