namespace Urd.Server;

internal static class CommandLine {
  internal static string? GroupDescription(string name) => name switch {
    "sessions" => "List, read and manage chats in the running profile",
    "providers" => "Manage connections, credentials, sign-in and models",
    "mcp" => "Manage remote MCP servers",
    "onboarding" => "Check or complete initial setup",
    _ => null
  };

  internal static readonly string Usage = $"""
      Usage: urd <command>  (or Urd.Server --cli <command>)

      Running profile (append --data-root <absolute directory> to select one):
        status [--verbose]        Verified URL or profile, setup, build and log status
        open                      Open the verified URL in a browser
        builds                    Inspect builds and the active trial
        logs [--since <window>]   Inspect server events, e.g. --since 24h or --since build
        sessions                  {GroupDescription("sessions")}
        settings                  Read or change preferences, models and instruction sources
        providers                 {GroupDescription("providers")}
        mcp                       {GroupDescription("mcp")}
        onboarding                {GroupDescription("onboarding")}
        sql                       Query profile databases (read-only, potentially sensitive)

      Checkout (nearest Urd source tree, or add --source <root>):
        build                     Stage local edits without activating them
        test                      Run the full suite with installed dependencies (Linux x64)
        package [--target <rid>]  Archive a clean Git commit (linux-x64, win-x64, osx-arm64)

      Local:
        setup | remove            Register or remove the owned urd command and PATH entry
        --version                 Show this CLI's build

      Use urd <command> --help, e.g. urd providers --help or urd providers add --help.
      Urd Bash targets its own profile. Other shells default to the OS user's profile.
      Exit: 0 success, 1 failed or unverified, 2 invalid usage. Checkout scripts return their own exit codes.
      """;

  internal static Task<int> RunAsync(string[] args) => RunAsync(args, Console.Out);

  internal static async Task<int> RunAsync(string[] args, TextWriter output) {
    if (args is ["--version"]) {
      await output.WriteLineAsync($"urd {CliVersion.Value}");
      return 0;
    }
    if (args is [] or ["--help" or "-h"]) {
      await output.WriteLineAsync(Usage);
      return 0;
    }
    if (args is ["setup" or "remove" or "test" or "build" or "package", "--help" or "-h"]) {
      string help = args[0] switch {
        "setup" => "\nRegister or repair this copy's urd command on the user's PATH.",
        "remove" => "\nRemove the owned urd command and PATH entry, not the profile or application.",
        "test" => " [--source <directory>]\nRun the checkout's local tests (Linux x64, installed dependencies).",
        "build" => " [--source <directory>]\nStage a build from local edits without activating it.",
        _ => " [--source <directory>] [--target <rid>]\nArchive a clean Git commit for linux-x64, win-x64 or osx-arm64."
      };
      await output.WriteLineAsync($"Usage: urd {args[0]}{help}");
      return 0;
    }
    if (args is ["setup" or "remove", ..])
      return CommandSetup.Run(args);
    if (args is ["test" or "build" or "package", ..])
      return await CheckoutCommand.RunAsync(args);
    return await ProfileCommand.RunAsync(args, output, Console.Error,
        input: Console.IsInputRedirected ? Console.In : null);
  }
}
