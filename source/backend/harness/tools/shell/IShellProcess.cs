namespace Urd.Core.Tools;

internal interface IShellProcess : IAsyncDisposable {
  Task<int?> WaitForExitAsync();
  // False means stop was requested but the owner did not confirm cleanup before its deadline.
  Task<bool> CancelAsync();
  void KeepBackgroundProcesses();
}
