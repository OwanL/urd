using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileSecretsLifecycleTests {
  private const string Purpose = "synthetic-test-purpose";
  private const string StatusPath = "/api/profile-secrets";
  private const string CookieFile = "playwright-profile.cookies.json";
  private const string CookiePrefix = "urd-secret-v1:";

  [Fact]
  public async Task RestartKeepsAnExistingNativeBindingEvenWithSystemdEnrollmentRequested() {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault();
    ProfileKeyBinding binding;
    byte[] plaintext = [1, 2, 3];
    byte[] ciphertext;
    ProviderConnection provider;
    var first = new ProfileSecrets(vault, Root(database));
    using (UrdStore store = OpenCurrentProfile(database, first)) {
      using var owned = first;
      provider = AddProvider(store);
      database.Execute("""
          UPDATE provider_connections SET credentials_json = '{"ApiKey":"vault-migration-test","Scopes":[]}';
          """);
      Assert.False(first.IsAvailable);
      first.Start(store.ProfileSecrets);
      await first.WhenAvailable.WaitAsync(TestTimeout);
      binding = Assert.IsType<ProfileKeyBinding>(store.ProfileSecrets.ReadKeyBinding());
      Assert.Equal(Assert.Single(vault.Writes), binding.SlotId);
      StoredProviderRow row = Assert.Single(StoredProviders.Read(database));
      Assert.Null(row.Credentials);
      Assert.NotNull(row.CredentialsProtected);
      ciphertext = first.Protect(plaintext, Purpose);
    }

    var systemd = new SystemdProfileCredential(true, "test.service", () => throw new NotSupportedException());
    var reopened = new ProfileSecrets(vault, Root(database), systemd: systemd);
    using UrdStore restarted = UrdStore.Open(database.Path, reopened);
    using var ownedRestart = reopened;
    reopened.Start(restarted.ProfileSecrets);
    await reopened.WhenAvailable.WaitAsync(TestTimeout);
    Assert.Contains("original system credential store", reopened.Status.Message, StringComparison.Ordinal);
    Assert.Equal(reopened.Status, reopened.Retry());
    Assert.Equal(plaintext, reopened.Unprotect(ciphertext, Purpose));
    Assert.Equal("vault-migration-test", restarted.Providers.Get(provider.Id).Credentials!.ApiKey);
    Assert.Equal(binding.SlotId, Assert.Single(vault.Writes));
    Assert.Equal([binding.SlotId, binding.SlotId], vault.Reads);
  }

  [Theory]
  [InlineData("set")]
  [InlineData("missing")]
  [InlineData("wrong")]
  [InlineData("binding")]
  public async Task FailureBeforeBindingLeavesNoBindingAndRetryUsesAnEntirelyNewSlot(string failure) {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault { FailSet = failure == "set", ReadMode = failure };
    var secrets = new ProfileSecrets(vault, Root(database));
    using UrdStore store = OpenCurrentProfile(database, secrets);
    using var owned = secrets;
    if (failure == "binding")
      database.Execute("""
          CREATE TRIGGER reject_test_binding BEFORE INSERT ON profile_key_binding BEGIN
            SELECT RAISE(ABORT, 'synthetic binding failure');
          END;
          """);

    secrets.Start(store.ProfileSecrets);
    await WaitForStatusAsync(secrets, ProfileSecretsState.Unavailable);
    Assert.False(secrets.Status.Pending);
    string orphan = Assert.Single(vault.Writes);
    Assert.Null(store.ProfileSecrets.ReadKeyBinding());
    Assert.False(secrets.IsAvailable);
    Assert.Equal(ProfileSecretFailure.Unavailable,
        Assert.Throws<ProfileSecretException>(() => secrets.Protect([1], Purpose)).Failure);

    vault.FailSet = false;
    vault.ReadMode = "normal";
    if (failure == "binding")
      database.Execute("DROP TRIGGER reject_test_binding;");
    secrets.Retry();
    await secrets.WhenAvailable.WaitAsync(TestTimeout);
    ProfileKeyBinding binding = Assert.IsType<ProfileKeyBinding>(store.ProfileSecrets.ReadKeyBinding());
    Assert.NotEqual(orphan, binding.SlotId);
    Assert.Equal([orphan, binding.SlotId], vault.Writes);
  }

  [Theory]
  [InlineData("missing", "KeyUnavailable")]
  [InlineData("error", "KeyUnavailable")]
  [InlineData("wrong", "InvalidData")]
  public async Task AFailedBoundKeyReadNeverReplacesTheKey(string mode, string expectedState) {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault { ReadMode = mode };
    var secrets = new ProfileSecrets(vault, Root(database));
    using UrdStore store = OpenCurrentProfile(database, secrets);
    using var owned = secrets;
    byte[] key = RandomNumberGenerator.GetBytes(32);
    var binding = new ProfileKeyBinding(Guid.NewGuid(), Guid.NewGuid().ToString("N"), SHA256.HashData(key));
    vault.Values[binding.SlotId] = key;
    store.ProfileSecrets.BindKey(binding);
    secrets.Start(store.ProfileSecrets);

    await WaitForStatusAsync(secrets, Enum.Parse<ProfileSecretsState>(expectedState));
    Assert.Equal(binding.SlotId, Assert.Single(vault.Reads));
    Assert.Empty(vault.Writes);
    Assert.Equal(binding.SlotId, store.ProfileSecrets.ReadKeyBinding()!.SlotId);
    Assert.False(secrets.IsAvailable);
    Assert.DoesNotContain(FakeVault.PrivateNativeError, secrets.Status.Message, StringComparison.Ordinal);

    vault.ReadMode = "normal";
    secrets.Retry();
    await secrets.WhenAvailable.WaitAsync(TestTimeout);
    Assert.Empty(vault.Writes);
    Assert.Equal([binding.SlotId, binding.SlotId], vault.Reads);
  }

  [Theory]
  [InlineData(CookiePrefix + "AQID", "KeyUnavailable")]
  [InlineData("not a cookie file", "InvalidData")]
  public async Task UnclassifiedOrProtectedCookiesWithoutBindingPreventAnyNativeOperation(string contents, string expectedState) {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault();
    var secrets = new ProfileSecrets(vault, Root(database));
    using UrdStore store = OpenCurrentProfile(database, secrets);
    using var owned = secrets;
    await File.WriteAllTextAsync(Path.Combine(Root(database), CookieFile), contents);
    secrets.Start(store.ProfileSecrets);

    await WaitForStatusAsync(secrets, Enum.Parse<ProfileSecretsState>(expectedState));
    Assert.Empty(vault.Writes);
    Assert.Empty(vault.Reads);
    Assert.Null(store.ProfileSecrets.ReadKeyBinding());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CookieCutoverAuthenticatesExistingCiphertextAndPermanentlyRejectsPlaintext(bool failMarker) {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault();
    string cookiePath = Path.Combine(Root(database), CookieFile);
    await File.WriteAllTextAsync(cookiePath, "[]");
    var secrets = new ProfileSecrets(vault, Root(database));
    using (UrdStore store = OpenCurrentProfile(database, secrets)) {
      using var owned = secrets;
      if (failMarker)
        database.Execute("""
            CREATE TRIGGER reject_cookie_marker BEFORE UPDATE OF cookies_protected ON profile_key_binding BEGIN
              SELECT RAISE(ABORT, 'synthetic cookie marker failure');
            END;
            """);
      secrets.Start(store.ProfileSecrets);
      if (failMarker) {
        await WaitForStatusAsync(secrets, ProfileSecretsState.Unavailable);
        Assert.False(secrets.IsAvailable);
        Assert.False(store.ProfileSecrets.CookiesProtected());
        Assert.StartsWith(CookiePrefix, await File.ReadAllTextAsync(cookiePath), StringComparison.Ordinal);
        database.Execute("DROP TRIGGER reject_cookie_marker;");
        secrets.Retry();
      }
      await secrets.WhenAvailable.WaitAsync(TestTimeout);
      Assert.True(store.ProfileSecrets.CookiesProtected());
      Assert.StartsWith(CookiePrefix, await File.ReadAllTextAsync(cookiePath), StringComparison.Ordinal);
    }

    // An old build or external edit must not be able to reintroduce plaintext.
    await File.WriteAllTextAsync(cookiePath, "[]");
    var restarted = new ProfileSecrets(vault, Root(database));
    using UrdStore reopened = UrdStore.Open(database.Path, restarted);
    using var ownedRestart = restarted;
    restarted.Start(reopened.ProfileSecrets);
    await WaitForStatusAsync(restarted, ProfileSecretsState.InvalidData);
    Assert.Equal("[]", await File.ReadAllTextAsync(cookiePath));
    Assert.True(reopened.ProfileSecrets.CookiesProtected());
    Assert.Single(vault.Writes);
  }

  [Fact]
  public async Task TimedOutAttemptStillCoalescesRetriesAndCanComplete() {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault();
    var entered = Signal();
    var release = Signal();
    vault.BeforeRead = () => {
      entered.TrySetResult();
      release.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
    };
    var secrets = new ProfileSecrets(vault, Root(database), TimeSpan.FromMilliseconds(100));
    using UrdStore store = OpenCurrentProfile(database, secrets);
    using var owned = secrets;
    try {
      secrets.Start(store.ProfileSecrets);
      await entered.Task.WaitAsync(TestTimeout);
      await WaitForStatusAsync(secrets, ProfileSecretsState.Unavailable);
      Assert.True(secrets.Status.Pending);
      ProfileSecretsStatus[] retries = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(secrets.Retry)));
      Assert.All(retries, status => Assert.Equal(ProfileSecretsState.Unavailable, status.State));
      Assert.Single(vault.Reads);
      Assert.Single(vault.Writes);
      Assert.Null(store.ProfileSecrets.ReadKeyBinding());
    } finally {
      release.TrySetResult();
    }
    await secrets.WhenAvailable.WaitAsync(TestTimeout);
    Assert.False(secrets.Status.Pending);
    Assert.Single(vault.Reads);
    Assert.Single(vault.Writes);
  }

  [Fact]
  public async Task HttpStaysResponsiveAndShutdownReleasesLeaseWhileNativeReadIsPending() {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault();
    var entered = Signal();
    var release = Signal();
    vault.BeforeRead = () => {
      entered.TrySetResult();
      release.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
    };
    ProviderConnection provider;
    using (UrdStore store = TestStore.Open(database))
      provider = AddProvider(store);
    await using var server = new RunningServer(RunningServer.OptionsFor(database), keyVault: vault);
    try {
      await server.WaitForReadyAsync();
      await entered.Task.WaitAsync(TestTimeout);
      using HttpResponseMessage missingMarker = await server.Client.GetAsync(StatusPath);
      Assert.Equal(HttpStatusCode.Forbidden, missingMarker.StatusCode);
      server.Client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
      using HttpResponseMessage health = await server.Client.GetAsync("/health");
      Assert.Equal(HttpStatusCode.NoContent, health.StatusCode);
      using HttpResponseMessage preferences = await server.Client.GetAsync("/api/preferences");
      Assert.Equal(HttpStatusCode.OK, preferences.StatusCode);
      using HttpResponseMessage status = await server.Client.GetAsync(StatusPath);
      Assert.Equal(HttpStatusCode.OK, status.StatusCode);
      Assert.True(status.Headers.CacheControl!.NoStore);
      JsonElement wireStatus = await status.Content.ReadFromJsonAsync<JsonElement>();
      Assert.Contains(wireStatus.GetProperty("state").GetString(), new[] { "initializing", "unavailable" });
      Assert.True(wireStatus.GetProperty("pending").GetBoolean());
      string providerPath = $"/api/providers/{provider.Id:D}";
      JsonElement credentials = await server.Client.GetFromJsonAsync<JsonElement>($"{providerPath}/credentials");
      Assert.True(credentials.GetProperty("credentialsUnavailable").GetBoolean());
      Assert.False(credentials.GetProperty("requiresSignIn").GetBoolean());
      using HttpResponseMessage set = await server.Client.PostAsJsonAsync($"{providerPath}/api-key",
          new { connection = provider, apiKey = "synthetic" }, new JsonSerializerOptions(JsonSerializerDefaults.Web) {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
          });
      await AssertCredentialsUnavailableAsync(set);
      using HttpResponseMessage disconnect = await server.Client.PostAsJsonAsync($"{providerPath}/disconnect", new { });
      await AssertCredentialsUnavailableAsync(disconnect);
      using HttpResponseMessage invalid = await server.Client.PostAsJsonAsync($"{StatusPath}/retry", new { extra = true });
      Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
      using HttpResponseMessage retry = await server.Client.PostAsJsonAsync($"{StatusPath}/retry", new { });
      Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
      Assert.Single(vault.Writes);
      Assert.Single(vault.Reads);

      server.Cancel();
      await server.WaitForCompletionAsync();
      using var lease = new FileStream(Path.Combine(Root(database), "urd.lock"), FileMode.Open,
          FileAccess.ReadWrite, FileShare.None);
      using UrdStore reopened = UrdStore.Open(database.Path);
      Assert.Null(reopened.ProfileSecrets.ReadKeyBinding());
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task ExplicitSystemdEnrollmentRetriesAndRestartsWithoutEverUsingNativeVault() {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault();
    byte[]? master = null;
    var requested = new SystemdProfileCredential(true, "test.service", () => master?.ToArray());
    const string site = "https://login.example.test";
    var login = new BrowserLogin("synthetic-user", "synthetic-password");
    using (var secrets = new ProfileSecrets(vault, Root(database), systemd: requested)) {
      using UrdStore store = OpenCurrentProfile(database, secrets);
      secrets.Start(store.ProfileSecrets);
      await WaitForStatusAsync(secrets, ProfileSecretsState.Unavailable);
      Assert.Null(secrets.Status.SetupCommand);
      Assert.Null(store.ProfileSecrets.ReadKeyBinding());
      master = RandomNumberGenerator.GetBytes(32);
      secrets.Retry();
      await secrets.WhenAvailable.WaitAsync(TestTimeout);
      Assert.Equal(ProfileKeyBackend.SystemdCredentialV1, store.ProfileSecrets.ReadKeyBinding()!.Backend);
      Assert.Contains("systemd service credential", secrets.Status.Message, StringComparison.Ordinal);
      store.BrowserLogins.Save(site, login);
    }

    byte[] original = master;
    var received = new SystemdProfileCredential(false, "test.service", () => master?.ToArray());
    using var restarted = new ProfileSecrets(vault, Root(database), systemd: received);
    using UrdStore reopened = UrdStore.Open(database.Path, restarted);
    master = RandomNumberGenerator.GetBytes(32);
    restarted.Start(reopened.ProfileSecrets);
    await WaitForStatusAsync(restarted, ProfileSecretsState.InvalidData);
    Assert.Null(restarted.Status.SetupCommand);
    Assert.False(reopened.BrowserLogins.IsAvailable);
    master = original;
    restarted.Retry();
    await restarted.WhenAvailable.WaitAsync(TestTimeout);
    master = null;
    Assert.Equal(restarted.Status, restarted.Retry());
    Assert.Equal(login, reopened.BrowserLogins.Read(site));
    Assert.Empty(vault.Writes);
    Assert.Empty(vault.Reads);
  }

  [Fact]
  public async Task SetupCommandIsOfferedOnlyWhenNativeEnrollmentFailsNotWhenTheOriginalKeyIsMissing() {
    using var database = new TemporaryDatabase();
    var vault = new FakeVault { FailSet = true };
    var systemd = new SystemdProfileCredential(false, "test.service", () => throw new NotSupportedException());
    using var secrets = new ProfileSecrets(vault, Root(database), systemd: systemd);
    using UrdStore store = OpenCurrentProfile(database, secrets);
    secrets.Start(store.ProfileSecrets);
    await WaitForStatusAsync(secrets, ProfileSecretsState.Unavailable);
    string command = Assert.IsType<string>(secrets.Status.SetupCommand);
    Assert.StartsWith("sudo /usr/bin/env -i /bin/bash --noprofile --norc -s -- test.service ", command, StringComparison.Ordinal);
    Assert.Null(store.ProfileSecrets.ReadKeyBinding());

    store.ProfileSecrets.BindKey(new ProfileKeyBinding(Guid.NewGuid(), "original-native-slot", new byte[32]));
    secrets.Retry();
    await WaitForStatusAsync(secrets, ProfileSecretsState.KeyUnavailable);
    Assert.Null(secrets.Status.SetupCommand);
    Assert.Equal("original-native-slot", Assert.Single(vault.Reads));
  }

  private static UrdStore OpenCurrentProfile(TemporaryDatabase database, ProfileSecrets secrets) {
    TestStore.Prepare(database);
    return UrdStore.Open(database.Path, secrets);
  }

  private static ProviderConnection AddProvider(UrdStore store) => store.Providers.Add(new(Guid.NewGuid(), "Synthetic",
      ProviderRoute.Custom, LlmApi.OpenAIResponses, new Uri("http://127.0.0.1:9"), AuthenticationMethod.ApiKey)).Connection;

  private static async Task AssertCredentialsUnavailableAsync(HttpResponseMessage response) {
    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("credentialsUnavailable", body.GetProperty("error").GetString());
  }

  private static string Root(TemporaryDatabase database) => Path.GetDirectoryName(database.Path)!;

  private static async Task WaitForStatusAsync(ProfileSecrets secrets, ProfileSecretsState state) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (secrets.Status.State != state)
      await Task.Delay(10, timeout.Token);
  }

  private sealed class FakeVault : IProfileKeyVault {
    internal const string PrivateNativeError = "synthetic private native error";
    internal ConcurrentDictionary<string, byte[]> Values { get; } = new(StringComparer.Ordinal);
    internal ConcurrentQueue<string> Writes { get; } = new();
    internal ConcurrentQueue<string> Reads { get; } = new();
    internal string ReadMode { get; set; } = "normal";
    internal bool FailSet { get; set; }
    internal Action? BeforeRead { get; set; }

    public void Set(string slotId, ReadOnlySpan<byte> key) {
      Writes.Enqueue(slotId);
      Assert.True(Values.TryAdd(slotId, key.ToArray()), "A vault slot was reused.");
      if (FailSet)
        throw new InvalidOperationException(PrivateNativeError);
    }

    public byte[]? GetBytes(string slotId) {
      Reads.Enqueue(slotId);
      BeforeRead?.Invoke();
      return ReadMode switch {
        "missing" => null,
        "error" => throw new InvalidOperationException(PrivateNativeError),
        "wrong" => new byte[32],
        _ => Values.TryGetValue(slotId, out byte[]? key) ? (byte[])key.Clone() : null
      };
    }
  }
}
