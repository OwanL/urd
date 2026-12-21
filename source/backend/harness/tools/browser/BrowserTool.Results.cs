using Microsoft.Extensions.AI;
using Microsoft.Playwright;

namespace Urd.Core.Tools;

// Builds the tool result: notes, owner notices, page events and the page view or blocking dialog.
internal sealed partial class BrowserTool {
  private Task<ToolOutput> ResultAsync(Guid owner, List<string> notes, CancellationToken cancellation,
      bool full = false, string? @ref = null, BrowserPage<IPage>? target = null) =>
      ResultAsync(owner, notes, [], withSnapshot: true, cancellation, full, @ref, target);

  private async Task<ToolOutput> ResultAsync(Guid owner, List<string> notes, IReadOnlyList<DataContent> images,
      bool withSnapshot, CancellationToken cancellation, bool full = false, string? @ref = null,
      BrowserPage<IPage>? target = null, bool keepMetadata = false) {
    // Opening another tab during navigation must not redirect its snapshot or drain that tab's events.
    BrowserPage<IPage>? active = target ?? host.Pages.Selected(owner);
    List<string> lines = [.. notes];
    if (active is null) {
      lines.Add("No pages are open.");
      lines.AddRange(Notices(owner));
      return new ToolOutput(Body(lines), images);
    }
    BrowserInteraction interaction = BrowserInteraction.For(active.Page);
    host.Touch(owner, active.Id);
    lines.AddRange(Notices(owner));
    if (interaction.PendingDialog is { } open) {
      lines.Add(DialogBlock(open));
      return new ToolOutput(Body(lines), images);
    }

    (string[] errors, string[] failed) = interaction.DrainEvents();
    try {
      var events = failed.Concat(errors.Select(text => $"Console error: {text}"));
      if (!withSnapshot)
        return new ToolOutput(Body(lines.Concat(events)), images);

      int document = interaction.Document;
      string url = active.Page.Url;
      int? status = interaction.Navigation.StatusFor(url);
      string? brief = !keepMetadata && !full && errors.Length == 0 && failed.Length == 0
          && status is >= 200 and < 300 ? Body(lines) : null;
      if (status is not null)
        lines.Add($"Page HTTP status: {status}");
      lines.Add(url);
      if (full && @ref is null)
        lines.Add($"urd:browser/{active.Id:D}");
      lines.AddRange(events);
      var header = new BrowserSnapshots.PageHeader(url, document, status, Body(lines), brief);
      try {
        string text = await snapshots.DescribeAsync(active.Page, interaction, header, full, @ref,
            cancellation).ConfigureAwait(false);
        return new ToolOutput(text, images);
      } catch (Exception error) when (error is PlaywrightException or TimeoutException) {
        // The page may have opened a dialog while the action ran; that stays the headline.
        if (interaction.PendingDialog is not { } appeared)
          throw;
        lines.Add(DialogBlock(appeared));
        return new ToolOutput(Body(lines), images);
      }
    } catch {
      // A result was not built, so deduplicated events must be available to the next action.
      interaction.RestoreEvents(errors, failed);
      throw;
    }
  }

  private string[] Notices(Guid owner) {
    string drained = host.DrainNotices(owner);
    return drained.Length == 0 ? [] : drained.Split(Environment.NewLine);
  }

  private static string DialogBlock(PendingDialog open) {
    string detail = string.IsNullOrEmpty(open.DefaultValue) ? "" : $" (default \"{open.DefaultValue}\")";
    return $"A dialog blocks this page: {open.Type} \"{open.Message}\"{detail}. "
        + "The viewer cannot show or answer it. Use action=dialog. New page interactions are rejected, "
        + "not queued. Retry rejected actions only if still needed. The action that opened the dialog may resume.";
  }

  private static string Body(IEnumerable<string> lines) => string.Join('\n', lines.Where(line => line.Length > 0));
}
