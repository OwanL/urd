using Microsoft.Playwright;

namespace Urd.Core.Tools;

// Borrowed for sequential launches of the same Chrome build. The source owns the driver,
// never the persistent contexts or their profiles.
internal interface IBrowserLaunchSource {
  Task<IPlaywright> GetDriverAsync();
  string? ProbedUserAgent { get; set; }
}
