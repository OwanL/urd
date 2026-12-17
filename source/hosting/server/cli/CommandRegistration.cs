using System.Text;

namespace Urd.Server;

internal sealed record CommandRegistration(string Server, string? Startup, bool Removed = false, bool Installing = false, string? Pending = null) {
  internal static ReadOnlySpan<byte> Shim => """
      #!/bin/sh
      if ! IFS= read -r server < "${0%/*}/.urd-target" || [ ! -x "$server" ]; then
        echo 'Missing Urd runtime. Start a build or run Urd.Server --cli setup.' >&2
        exit 1
      fi
      exec "$server" --cli "$@"

      """u8;

  internal byte[] LegacyShim => Encoding.UTF8.GetBytes($"#!/bin/sh\nexec '{Server.Replace("'", "'\\''", StringComparison.Ordinal)}' --cli \"$@\"\n");

  internal byte[] Block => Encoding.UTF8.GetBytes("\n# Urd command\n" + (Startup == ".config/fish/config.fish"
      ? "fish_add_path --path --append \"$HOME/.local/bin\"\n"
      : "case :${PATH-}: in *:\"$HOME/.local/bin\":*) ;; *) export PATH=\"${PATH:+$PATH:}$HOME/.local/bin\" ;; esac\n"));
}
