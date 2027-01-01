using System.Diagnostics;
using Urd.Core.Security;
using Microsoft.Playwright;

namespace Urd.Core.Tools;

// The one shared persistent context behind BrowserHost. It launches the provisioned Chrome for
// Testing build headlessly, at 1280x800, in the existing "playwright-profile" directory so
// logins survive. Session cookies (no expiry) are restored on launch and staged beside the
// profile on every exit, including an empty file after the user signed out.
internal sealed class PersistentContext : IAsyncDisposable {
  private const int LaunchTimeoutMilliseconds = 12_000;
  private const int CloseTimeoutMilliseconds = 5_000;

  private readonly IProfileSecretProtector secretProtector;
  private readonly string profilePath;
  private readonly string cookiePath;
  private readonly string userAgentPath;
  private IPlaywright? ownedDriver;
  private IBrowserContext? context;
  private bool ready;
  private bool closed;

  private PersistentContext(string profilePath, string cookiePath, IProfileSecretProtector secretProtector) {
    this.secretProtector = secretProtector;
    this.profilePath = profilePath;
    this.cookiePath = cookiePath;
    userAgentPath = profilePath + ".user-agent";
  }

  internal IBrowserContext Context => ready && context is not null ? context : throw new InvalidOperationException("The browser is not running.");

  // True once the context closed or its browser disconnected; the host relaunches.
  internal bool IsClosed => closed || context?.IsClosed != false;

  internal static async Task<PersistentContext> StartAsync(string profilePath, string cookiePath, string browserCache,
      CancellationToken cancellation, IProfileSecretProtector? secretProtector = null, IBrowserLaunchSource? launchSource = null) {
    secretProtector ??= UnavailableProfileSecretProtector.Instance;
    if (!secretProtector.IsAvailable)
      throw new ProfileSecretException(ProfileSecretFailure.Unavailable);
    var (cookies, _, _) = SessionCookieFile.Read(cookiePath, secretProtector, allowLegacy: false);
    cancellation.ThrowIfCancellationRequested();
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH")))
      throw new InvalidOperationException("The agent browser requires Urd's password-redacting Playwright driver. Remove PLAYWRIGHT_DRIVER_SEARCH_PATH.");
    string executable = await WebBrowserInstall.EnsureAsync(browserCache, null, cancellation);
    cancellation.ThrowIfCancellationRequested();
    var browser = new PersistentContext(profilePath, cookiePath, secretProtector);
    try {
      await browser.LaunchAsync(executable, cookies, launchSource, cancellation);
      return browser;
    } catch {
      try {
        await browser.DisposeAsync();
      } catch (Exception) {
        // Preserve the launch failure; this context was never exposed or ready to save.
      }
      throw;
    }
  }

  private async Task LaunchAsync(string executable, SessionCookie[]? cookies, IBrowserLaunchSource? launchSource,
      CancellationToken cancellation) {
    IPlaywright started = launchSource is null ? await Playwright.CreateAsync() : await launchSource.GetDriverAsync();
    if (launchSource is null)
      ownedDriver = started;
    cancellation.ThrowIfCancellationRequested();
    string? browserVersion = FileVersionInfo.GetVersionInfo(executable).ProductVersion;
    string? userAgent = await ReadUserAgentAsync(browserVersion, cancellation) ?? launchSource?.ProbedUserAgent;
    IBrowserContext launched = await LaunchAsync(started, executable, userAgent);
    context = launched;
    if (userAgent is null) {
      IPage probe = launched.Pages.Count > 0 ? launched.Pages[0] : await launched.NewPageAsync();
      userAgent = (await probe.EvaluateAsync<string>("navigator.userAgent"))
          .Replace("HeadlessChrome", "Chrome", StringComparison.Ordinal)
          .Replace("Headless", "", StringComparison.Ordinal);
      await launched.CloseAsync();
      await SaveUserAgentAsync(browserVersion, userAgent, cancellation);
      if (launchSource is not null)
        launchSource.ProbedUserAgent = userAgent;
      launched = await LaunchAsync(started, executable, userAgent);
      context = launched;
    }
    launched.Close += (_, _) => this.closed = true;
    context = launched;
    cancellation.ThrowIfCancellationRequested();
    await RestoreSessionCookiesAsync(launched, cookies, cancellation);
    ready = true;
  }

  private Task<IBrowserContext> LaunchAsync(IPlaywright started, string executable, string? userAgent) {
    string audio = Path.Combine(AppContext.BaseDirectory, "browser-audio");
    // Chrome treats commas in extension switches as separators, not literal path characters.
    bool enableAudio = !audio.Contains(',') && File.Exists(Path.Combine(audio, "manifest.json"));
    List<string> args = ["--enable-gpu", "--disable-blink-features=AutomationControlled"];
    // Linux's default GL discovery needs a display. ANGLE can use Vulkan without one.
    if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) {
      args.Add("--use-angle=vulkan");
    }
    if (enableAudio)
      args.AddRange(["--disable-audio-output", $"--disable-extensions-except={audio}", $"--load-extension={audio}"]);
    return ChromiumLaunch.WithDiagnosticsAsync(started.Chromium.LaunchPersistentContextAsync(profilePath,
      new BrowserTypeLaunchPersistentContextOptions {
        ExecutablePath = executable,
        ChromiumSandbox = true,
        Headless = true,
        // --mute-audio silences tab capture too. Disable physical output instead.
        IgnoreDefaultArgs = enableAudio ? ["--enable-automation", "--disable-extensions", "--mute-audio"] : ["--enable-automation"],
        Args = args,
        UserAgent = userAgent,
        ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
        DeviceScaleFactor = 1, // Viewer frames and pointer coordinates use CSS pixels.
        AcceptDownloads = true,
        Timeout = LaunchTimeoutMilliseconds
      }));
  }

  internal static async Task RestoreSessionCookiesAsync(IBrowserContext launched,
      SessionCookie[]? cookies, CancellationToken cancellation) {
    if (cookies is { Length: > 0 }) {
      try {
        await launched.AddCookiesAsync(cookies.Select(ToCookie).ToArray());
      } catch (PlaywrightException) {
        // Playwright diagnostics may contain cookie values.
        throw new ProfileSecretException(ProfileSecretFailure.InvalidData);
      }
    }
    cancellation.ThrowIfCancellationRequested();
  }

  private async Task<string?> ReadUserAgentAsync(string? browserVersion, CancellationToken cancellation) {
    if (string.IsNullOrEmpty(browserVersion) || !File.Exists(userAgentPath))
      return null;
    try {
      string[] cached = await File.ReadAllLinesAsync(userAgentPath, cancellation);
      return cached is [var version, var userAgent] && version == browserVersion ? userAgent : null;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return null;
    }
  }

  private async Task SaveUserAgentAsync(string? browserVersion, string userAgent, CancellationToken cancellation) {
    if (string.IsNullOrEmpty(browserVersion))
      return;
    try {
      await File.WriteAllLinesAsync(userAgentPath, [browserVersion, userAgent], cancellation);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      // A read-only cache does not prevent this launch from using the detected value.
    }
  }

  // Saves session cookies, then closes the browser and releases the driver. Best effort: a
  // crashed browser keeps the last staged file, and a launch that never became ready cannot
  // overwrite it.
  internal async Task ExitAsync() {
    IBrowserContext? live = Interlocked.Exchange(ref context, (IBrowserContext?)null);
    try {
      List<SessionCookie>? saved = null;
      if (live is not null && ready && !live.IsClosed) {
        try {
          saved = SessionCookies(await live.CookiesAsync());
        } catch (PlaywrightException) {
          // The browser may have died; the previous cookie file stays authoritative.
        }
      }
      if (saved is not null)
        SessionCookieFile.WriteProtected(cookiePath, saved, secretProtector);
    } finally {
      try {
        if (live is not null)
          await live.CloseAsync().WaitAsync(TimeSpan.FromMilliseconds(CloseTimeoutMilliseconds));
      } catch (Exception error) when (error is PlaywrightException or TimeoutException) {
        // The browser may already be gone.
      } finally {
        closed = true;
        ownedDriver?.Dispose();
        ownedDriver = null;
      }
    }
  }

  public ValueTask DisposeAsync() => new(ExitAsync());

  // A cookie with no expiry holds the -1 sentinel and dies with the browser.
  private static List<SessionCookie> SessionCookies(IReadOnlyList<BrowserContextCookiesResult> cookies) => cookies
      .Where(cookie => cookie.Expires < 0)
      .Select(cookie => new SessionCookie(cookie.Name, cookie.Value, cookie.Domain, cookie.Path,
          cookie.Expires, cookie.HttpOnly, cookie.Secure,
          cookie.SameSite.ToString(), cookie.PartitionKey))
      .ToList();

  private static Cookie ToCookie(SessionCookie cookie) => new() {
    Name = cookie.Name,
    Value = cookie.Value,
    Domain = cookie.Domain,
    Path = cookie.Path,
    Expires = cookie.Expires,
    HttpOnly = cookie.HttpOnly,
    Secure = cookie.Secure,
    SameSite = Enum.TryParse<SameSiteAttribute>(cookie.SameSite, out SameSiteAttribute sameSite) ? sameSite : SameSiteAttribute.Lax,
    PartitionKey = cookie.PartitionKey
  };
}
