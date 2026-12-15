namespace Urd.Server;

internal static class CommandLine {
  internal const string Usage = """
      Usage: urd <command>  (or Urd.Server --cli <command>)
        build [--source <directory>]            Build the checkout, without activation
        package [--source <directory>] [--target <rid>]  Archive all platforms or one target
        test [--source <directory>]             Test the checkout (Linux x64)
        setup [--master <absolute repo root>]   Register this command
        remove                                  Remove the unchanged command and PATH entry
      Running profile (Linux x64; append --data-root <absolute directory> to override):
        status | open | builds | logs | doctor | settings
        settings set alwaysAnimate|attentionSounds true|false
        settings set compactionTriggerTokenCount <positive integer>|default
        settings set workingDirectory <absolute directory>|default
      Foreground Host.sh --standalone only:
        stop | restart | switch <build-id> | keep | rollback
      Exit: 0 success, 1 failure or unverified result, 2 invalid arguments or unavailable checkout.
      Checkout commands pass through the child exit code. Do not retry an unconfirmed write without checking settings.
      """;

  internal static async Task<int> RunAsync(string[] args) {
    if (args is ["--help"]) {
      await Console.Out.WriteLineAsync(Usage);
      return 0;
    }
    if (args is ["setup" or "remove", ..])
      return CommandSetup.Run(args);
    if (args is ["test" or "build" or "package", ..])
      return await CheckoutCommand.RunAsync(args);
    return await ProfileCommand.RunAsync(args, Console.Out, Console.Error);
  }
}
