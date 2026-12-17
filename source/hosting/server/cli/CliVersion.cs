using System.Reflection;

namespace Urd.Server;

internal static class CliVersion {
  internal static string Value => typeof(CliVersion).Assembly
      .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
      ?? typeof(CliVersion).Assembly.GetName().Version?.ToString()
      ?? "unknown";
}
