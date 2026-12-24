using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Urd.Core.Tools;

internal sealed record SavedSite(string Origin, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name);
internal sealed record SiteCandidate(string Key, Guid First, Guid? Second = null);
internal enum SiteEvidence { Visit, SignIn, SavedLogin }

// One-off research can't displace sites we've already returned to. Keep only fingerprints
// and the distinct user requests needed to recognise a return, not navigation history.
internal sealed class BrowserSites {
  internal const int Capacity = 20;
  internal const int FirstVisitCapacity = 64;

  public List<SavedSite> Saved { get; init; } = [];
  public List<SiteCandidate> FirstVisits { get; init; } = [];
  public List<SiteCandidate> Returning { get; init; } = [];

  internal bool Observe(string origin, Guid? request, SiteEvidence evidence, string? name) {
    if (origin.Length > 2048 || BrowserLoginOrigin.FromUrl(origin) != origin)
      return false;
    if (evidence != SiteEvidence.SavedLogin && (request is null || request == Guid.Empty || IsPreview(origin)))
      return false;
    int index = Saved.FindIndex(site => site.Origin == origin);
    if (index >= 0) {
      SavedSite previous = Saved[index];
      string? label = AppName(name) ?? previous.Name;
      if (index == 0 && label == previous.Name)
        return false;
      Saved.RemoveAt(index);
      Saved.Insert(0, new(origin, label));
      return true;
    }

    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin)));
    if (evidence != SiteEvidence.SavedLogin && request is Guid id) {
      SiteCandidate? returning = Returning.Find(site => site.Key == key);
      if (returning is null)
        return RememberCandidate(key, id, evidence);
      if (returning.First == id || returning.Second == id)
        return false;
    }
    FirstVisits.RemoveAll(site => site.Key == key);
    Returning.RemoveAll(site => site.Key == key);
    Prepend(Saved, new(origin, AppName(name)), Capacity);
    return true;
  }

  private bool RememberCandidate(string key, Guid request, SiteEvidence evidence) {
    SiteCandidate? first = FirstVisits.Find(site => site.Key == key);
    if (first?.First == request && evidence == SiteEvidence.Visit)
      return false;
    if (first is null && evidence == SiteEvidence.Visit) {
      Prepend(FirstVisits, new(key, request), FirstVisitCapacity);
    } else {
      if (first is not null)
        FirstVisits.Remove(first);
      Prepend(Returning, new(key, request, first?.First == request ? null : first?.First), Capacity);
    }
    return true;
  }

  private static void Prepend<T>(List<T> list, T value, int limit) {
    list.Insert(0, value);
    if (list.Count > limit)
      list.RemoveAt(limit);
  }

  internal static bool IsPreview(string origin) {
    var uri = new Uri(origin);
    string host = uri.IdnHost.TrimEnd('.');
    return uri.IsLoopback || host is "localhost" or "0.0.0.0" or "::" || host.EndsWith(".localhost", StringComparison.Ordinal);
  }

  internal static string? AppName(string? name) {
    name = name?.Trim();
    return name is { Length: > 0 and <= 64 } && name.All(c => char.IsLetterOrDigit(c) || " .-&+'()".Contains(c))
        ? name : null;
  }
}
