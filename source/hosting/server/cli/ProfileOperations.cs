using System.Text.Json;
using Urd.Core.Preferences;
using Urd.Core.Storage;

namespace Urd.Server;

internal sealed class ProfileOperations(string root, BuildManagement builds, PreferenceManager preferences, UrdStore store) {
  internal SqlReader Sql { get; } = new(root);

  internal async Task<byte[]> HostAsync(Stream client, string[] args) {
    HostRoute route = HostRoute.Current();
    if (args is not [_, var generation, var descriptor, .. var command] || generation != route.Generation ||
        !HostRoute.Valid(command) ||
        !int.TryParse(descriptor, out int fd) || ProfileChannel.Peer(client) != route.Parent ||
        !ProfileChannel.Verify(client, root, fd, hostLease: true))
      throw new InvalidOperationException();
    return JsonSerializer.SerializeToUtf8Bytes(await builds.ApplyAsync(command));
  }

  internal async Task<byte[]> RunAsync(string[] args) {
    switch (args) {
      case ["portable-stop"]:
        return JsonSerializer.SerializeToUtf8Bytes(builds.StopPortable());
      case ["route"]:
        return JsonSerializer.SerializeToUtf8Bytes(HostRoute.Current());
      case ["builds"]:
        return ProfileCommand.BuildSummary(await builds.StatusAsync());
      case ["logs"]:
        return JsonSerializer.SerializeToUtf8Bytes(ProfileLog.Read(root));
      case ["doctor"]:
        ProfileLog log = ProfileLog.Read(root);
        BuildsStatus buildsStatus = await builds.StatusAsync();
        return JsonSerializer.SerializeToUtf8Bytes(new { Protocol = ProfileDiscovery.Version, buildsStatus.Supervised, LogAvailable = log.Available, log.Omitted });
      case ["settings"]:
        UserPreferences current = preferences.Read();
        return JsonSerializer.SerializeToUtf8Bytes(new {
          current.Ui.AlwaysAnimate, current.Ui.AttentionSounds, current.CompactionTriggerTokenCount, current.WorkingDirectory
        });
      case ["settings", "set", var name, var value] when name is not null && value is not null:
        try {
          if (Set(name, value))
            return "{\"Saved\":true}"u8.ToArray();
        } catch (ArgumentException) {
          // Never echo rejected settings or local paths.
        }
        return "{\"Saved\":false}"u8.ToArray();
      default:
        throw new ArgumentException("Invalid request.");
    }
  }

  private bool Set(string name, string value) {
    switch (name) {
      case "alwaysAnimate" when bool.TryParse(value, out bool animate):
        preferences.SetUi(animate, null);
        break;
      case "attentionSounds" when bool.TryParse(value, out bool sounds):
        preferences.SetUi(null, sounds);
        break;
      case "compactionTriggerTokenCount" when value == "default":
        preferences.SetCompactionTriggerTokenCount(null);
        break;
      case "compactionTriggerTokenCount" when int.TryParse(value, out int count):
        preferences.SetCompactionTriggerTokenCount(count);
        break;
      case "workingDirectory":
        preferences.SetWorkingDirectory(value == "default" ? null : value);
        if (value != "default")
          store.WarmInstructionResources();
        break;
      default:
        return false;
    }
    return true;
  }
}
