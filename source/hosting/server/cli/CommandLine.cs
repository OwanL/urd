namespace Urd.Server;

internal static class CommandLine {
  internal const string Usage = """
      Usage: urd <command>  (or Urd.Server --cli <command>)

      Checkout (nearest Urd source tree, or add --source <root>):
        build                     Stage local edits without activating them
        test                      Run the full suite with installed dependencies (Linux x64)
        package [--target <rid>]  Archive a clean Git commit, without publishing
                                  All targets by default: linux-x64, win-x64, osx-arm64

      Profile (append --data-root <absolute directory> to select one):
        status | open | builds | logs | doctor | settings
        sql --help                Inspect profile databases with read-only SQL
        settings set alwaysAnimate|attentionSounds true|false
        settings set compactionTriggerTokenCount <positive integer>|default
        settings set workingDirectory <absolute directory>|default

        Use status for the verified URL, open to launch a browser, builds for trial details.
        Use doctor for connectivity and log availability, logs for event names and times.

      Portable launch or standalone host (same profile selection):
        start                     Show the running URL or resume the last launch
        stop | restart

      Standalone host only:
        switch <build-id> | keep [attempt-id] | rollback [attempt-id]

      Command registration:
        setup [--master <absolute repo root>]   Register urd (--master is Unix only)
        remove                                  Remove the unchanged command and PATH entry

      Exit: 0 success, 1 failed or unverified, 2 invalid arguments or missing checkout.
      Checkout scripts return their own exit codes. Check settings or builds before retrying a change.
      """;

  internal static Task<int> RunAsync(string[] args) => RunAsync(args, Console.Out);

  internal static async Task<int> RunAsync(string[] args, TextWriter output) {
    if (args is ["--version"]) {
      await output.WriteLineAsync($"urd {CliVersion.Value}");
      return 0;
    }
    if (args is ["--help"]) {
      await output.WriteLineAsync(Usage);
      return 0;
    }
    if (args is ["setup" or "remove", ..])
      return CommandSetup.Run(args);
    if (args is ["test" or "build" or "package", ..])
      return await CheckoutCommand.RunAsync(args);
    return await ProfileCommand.RunAsync(args, Console.Out, Console.Error);
  }
}
