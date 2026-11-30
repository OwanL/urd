using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal interface IBrowserLoginFill {
  Task<string> FillAsync(IPage page, string origin, CancellationToken cancellation);
}
