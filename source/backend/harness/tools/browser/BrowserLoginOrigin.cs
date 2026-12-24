namespace Urd.Core.Tools;

internal static class BrowserLoginOrigin {
  internal static string? FromUrl(string url) {
    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
        uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
      return null;
    string host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost.Trim('[', ']')}]" : uri.IdnHost;
    return uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : $"{uri.Scheme}://{host}:{uri.Port}";
  }
}
