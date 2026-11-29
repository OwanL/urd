namespace Urd.Core.Tools;

internal interface IShellProcess : IAsyncDisposable {
  Task<int?> WaitForExitAsync();
  Task CancelAsync();
  void KeepBackgroundProcesses();
}
