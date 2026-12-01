using Urd.Core.Providers;
using Urd.Core.Usage;
using Xunit;

namespace Urd.Backend.Tests.Usage;

public sealed class ModelPriceIdentityTests {
  private static readonly DateTimeOffset Capture = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly UsageRates BaseRate = new("openai/example-2.1", "fixture", Capture, 1m, 2m, null);
  private static readonly ProviderConnection OpenAI = Connection("https://api.openai.com/v1");
  private static readonly ProviderConnection Other = Connection("https://example.invalid/v1");
  private const string Requested = "example-2.1";
  private const string Dated = "example-2.1-2026-03-05";

  [Fact]
  public void DatedResponseUsesExactRequestedFeedIdOnlyForOfficialOpenAI() {
    var snapshot = Snapshot([new("openai", Requested, BaseRate.Model, IsId: true)]);
    Assert.Equal(BaseRate, snapshot.FindRates(OpenAI, Dated, out bool inferred, requestedModel: Requested));
    Assert.True(inferred);
    Assert.Equal(BaseRate, snapshot.FindRates(OpenAI, Requested, out inferred));
    Assert.False(inferred);
    Assert.Null(snapshot.FindRates(OpenAI, Dated));
    Assert.Null(snapshot.FindRates(Other, Dated, requestedModel: Requested));
    Assert.Null(snapshot.FindRates(OpenAI, Dated, requestedModel: "example-2"));
    Assert.Null(snapshot.FindRates(OpenAI, "example-2.1-2026-02-30", requestedModel: Requested));
    Assert.Null(snapshot.FindRates(OpenAI, "example-2.1-preview", requestedModel: Requested));
    Assert.Null(snapshot.FindRates(OpenAI, "example-2.1-2026-03-05-extra", requestedModel: Requested));
  }

  [Fact]
  public void RequestedDisplayAliasOrAmbiguousIdentityCannotEstablishFallback() {
    var display = Snapshot([new("openai", Requested, BaseRate.Model)]);
    Assert.Null(display.FindRates(OpenAI, Dated, requestedModel: Requested));
    var ambiguous = Snapshot([new("openai", Requested, BaseRate.Model, true),
        new("openai", Requested, "other/model", true)]);
    Assert.Null(ambiguous.FindRates(OpenAI, Dated, requestedModel: Requested));
    var normalizedCollision = Snapshot([new("openai", Requested, BaseRate.Model, true),
        new("openai", "example 2.1", "other/model")]);
    Assert.Null(normalizedCollision.FindRates(OpenAI, Dated, requestedModel: Requested));
  }

  [Fact]
  public void ExplicitDatedIdentitiesIncludingUnpricedAndAmbiguousAlwaysWin() {
    var datedRate = BaseRate with { Model = "openai/snapshot", Input = 9m };
    var aliases = new ModelPriceAlias[] { new("openai", Requested, BaseRate.Model, true),
        new("openai", Dated, datedRate.Model, true) };
    var snapshot = Snapshot(aliases, [BaseRate, datedRate]);
    Assert.Equal(datedRate, snapshot.FindRates(OpenAI, Dated, out bool inferred, requestedModel: Requested));
    Assert.False(inferred);
    snapshot = Snapshot(aliases);
    Assert.Null(snapshot.FindRates(OpenAI, Dated, requestedModel: Requested));
    snapshot = Snapshot([.. aliases, new("openai", Dated, BaseRate.Model, true)], [BaseRate, datedRate]);
    Assert.Null(snapshot.FindRates(OpenAI, Dated, requestedModel: Requested));
    snapshot = Snapshot([aliases[0], new("", Dated, datedRate.Model)], [BaseRate, datedRate]);
    Assert.Equal(datedRate, snapshot.FindRates(OpenAI, Dated, requestedModel: Requested));
  }

  [Fact]
  public void ScopedAliasesAreDataDerivedAndNormalizationRetainsVersionBoundaries() {
    var snapshot = Snapshot([new("openai", "Example 2.1 Pro", BaseRate.Model),
        new("openai", Requested, BaseRate.Model, true)]);
    Assert.Equal(BaseRate, snapshot.FindRates(OpenAI, "example-2.1-pro"));
    Assert.Null(snapshot.FindRates(Other, "example-2.1-pro"));
    Assert.Null(snapshot.FindRates(OpenAI, "example-21-pro"));
    Assert.Null(snapshot.FindRates(OpenAI, "example-2.1-pro-fast"));
  }

  private static ModelPriceSnapshot Snapshot(ModelPriceAlias[] aliases, UsageRates[]? rates = null) =>
      new(new(ModelPriceData.CurrentVersion, Capture, rates ?? [BaseRate], aliases));

  private static ProviderConnection Connection(string endpoint) =>
      new(Guid.NewGuid(), "test", ProviderRoute.Custom, LlmApi.OpenAIResponses, new Uri(endpoint), AuthenticationMethod.None);
}
