namespace Urd.Core.Tools;

internal interface IBrowserLoginStore {
  bool IsAvailable { get; }
  bool Contains(string origin) => Read(origin) is not null;
  BrowserLogin? Read(string origin);
  void Save(string origin, BrowserLogin login);
  bool Forget(string origin);
}

internal sealed record BrowserLogin(string Username, string Password) {
  internal const int MaximumPasswordLength = 1280;

  internal void Validate() {
    if (Username is not { Length: <= 512 } || Username.Contains('\0') || Password is not { Length: <= MaximumPasswordLength })
      throw new ArgumentException("Invalid browser login.");
  }

  public override string ToString() => "BrowserLogin { Credentials = [redacted] }";
}
