using System.Text;

namespace Urd.Server;

internal sealed record CommandRegistration(string Server, string? Startup, bool Removed = false, bool Installing = false) {
  internal byte[] Shim => Encoding.UTF8.GetBytes($"#!/bin/sh\nexec '{Server.Replace("'", "'\\''", StringComparison.Ordinal)}' --cli \"$@\"\n");

  internal byte[] Block => Encoding.UTF8.GetBytes("\n# Urd command\n" + (Startup == ".config/fish/config.fish"
      ? "fish_add_path --path --append \"$HOME/.local/bin\"\n"
      : "case :${PATH-}: in *:\"$HOME/.local/bin\":*) ;; *) export PATH=\"${PATH:+$PATH:}$HOME/.local/bin\" ;; esac\n"));
}
