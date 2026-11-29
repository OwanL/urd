namespace Urd.Server;

internal interface IBrowserLoginStore {
  BrowserLogin? Read(string origin);
  void Save(string origin, BrowserLogin login);
  bool Forget(string origin);
}

internal sealed record BrowserLogin(string Username, string Password) {
  public override string ToString() => "BrowserLogin { Credentials = [redacted] }";
}
