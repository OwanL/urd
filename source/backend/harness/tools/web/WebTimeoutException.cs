namespace Urd.Core.Tools;

// Keep the deadline that expired separate from the message shown to the caller.
internal sealed class WebTimeoutException : TimeoutException {
  private WebTimeoutException(string phase, string message) : base(message) => Phase = phase;

  public string Phase { get; }

  public static WebTimeoutException SlotQueue() => new("slot-queue", "Timed out waiting for a browser slot.");
  public static WebTimeoutException Setup() => new("browser-setup", "Chromium setup did not finish in time.");
  public static WebTimeoutException Operation() => new("browser-operation", "The browser operation timed out.");
  public static WebTimeoutException PdfExtraction() => new("pdf-extraction", "PDF extraction did not finish in time.");
}
