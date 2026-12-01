using System.Text.Json;
using Microsoft.Extensions.AI;
using static Urd.Core.Providers.AnthropicJson;

namespace Urd.Core.Providers;

// Claude reports cumulative counts; UsageStream expects additive updates.
internal sealed class AnthropicUsage {
  private long? regularInput, output, cacheReads, cacheWrites, writes5m, writes1h;
  private long? input, total;
  private bool invalidWrites, writesTotalKnown;

  internal UsageDetails? Append(JsonElement envelope, bool stopping) {
    if (!envelope.TryGetProperty("usage", out var usage)) return null;
    if (usage.ValueKind != JsonValueKind.Object) throw Invalid("invalid Anthropic usage");
    long? cachedDelta = Read(usage, "cache_read_input_tokens", ref cacheReads);
    var counts = ReadWrites(usage);
    long? outputDelta = Read(usage, "output_tokens", ref output, confirmUnchanged: stopping);
    Read(usage, "input_tokens", ref regularInput);
    long? nextInput = writesTotalKnown && regularInput is long count && cacheReads is long reads && cacheWrites is long writes
        ? Add(Add(count, reads), writes) : null;
    long? inputDelta = Advance(ref input, nextInput);
    long? totalDelta = Advance(ref total, nextInput is long prompt && output is long completion ? Add(prompt, completion) : null);
    var details = new UsageDetails {
      InputTokenCount = inputDelta,
      CachedInputTokenCount = cachedDelta,
      OutputTokenCount = outputDelta,
      TotalTokenCount = totalDelta,
      AdditionalCounts = counts
    };
    return (inputDelta, cachedDelta, outputDelta, totalDelta) == (null, null, null, null) && counts is null ? null : details;
  }

  private AdditionalPropertiesDictionary<long>? ReadWrites(JsonElement usage) {
    bool hasTotal = usage.TryGetProperty("cache_creation_input_tokens", out var totalValue) && totalValue.ValueKind != JsonValueKind.Null;
    bool hasBreakdown = usage.TryGetProperty("cache_creation", out var breakdown) && breakdown.ValueKind != JsonValueKind.Null;
    if (!hasTotal && !hasBreakdown) return null;

    long? aggregate = hasTotal ? Count(totalValue) : null;
    bool validAggregate = !hasTotal || aggregate is long reported && reported >= (cacheWrites ?? 0);
    if (hasTotal) {
      writesTotalKnown = validAggregate;
      if (validAggregate) Advance(ref cacheWrites, aggregate);
    }
    if (invalidWrites) {
      if (!hasTotal) writesTotalKnown = false;
      return null;
    }
    // Any unattributed increase uses the only TTL this route sends. Keep earlier explicit one-hour counts.
    long prior1h = writes1h ?? 0;
    (long FiveMinutes, long OneHour)? split = null;
    if (hasBreakdown) split = ReadWriteBreakdown(breakdown, aggregate == 0);
    else if (aggregate is long cumulative) split = (cumulative - prior1h, prior1h);
    if (!validAggregate || split is not { } counts || counts.FiveMinutes < (writes5m ?? 0) || counts.OneHour < prior1h ||
        counts.FiveMinutes > long.MaxValue - counts.OneHour ||
        (aggregate is long expected && expected != counts.FiveMinutes + counts.OneHour)) {
      if (!hasTotal) writesTotalKnown = false;
      invalidWrites = true;
      return new() { [ProviderTokenUsage.InvalidCacheWrites] = 1, ["unsupported_pricing_tokens"] = 1 };
    }

    long? delta5m = Advance(ref writes5m, counts.FiveMinutes);
    long? delta1h = Advance(ref writes1h, counts.OneHour);
    if (!hasTotal) {
      Advance(ref cacheWrites, counts.FiveMinutes + counts.OneHour);
      writesTotalKnown = true;
    }
    if (delta5m is null && delta1h is null) return null;
    return new() {
      ["cache_write_5m_tokens"] = delta5m ?? 0,
      ["cache_write_1h_tokens"] = delta1h ?? 0,
      ["cache_write_30m_tokens"] = 0,
      ["cache_write_12h_tokens"] = 0
    };
  }

  private static (long FiveMinutes, long OneHour)? ReadWriteBreakdown(JsonElement breakdown, bool knownZero) {
    if (breakdown.ValueKind != JsonValueKind.Object) return null;
    long? fiveMinutes = knownZero ? 0 : null;
    long? oneHour = knownZero ? 0 : null;
    foreach (JsonProperty field in breakdown.EnumerateObject()) {
      if (Count(field.Value) is not long count) return null;
      switch (field.Name) {
        case "ephemeral_5m_input_tokens": fiveMinutes = count; break;
        case "ephemeral_1h_input_tokens": oneHour = count; break;
        default: return null;
      }
    }
    return fiveMinutes is long shortWrite && oneHour is long longWrite ? (shortWrite, longWrite) : null;
  }

  private static long? Count(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
      value.TryGetInt64(out long count) && count >= 0 ? count : null;

  private static long? Read(JsonElement usage, string key, ref long? previous, bool confirmUnchanged = false) {
    if (!usage.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
    if (Count(value) is not long count) throw Invalid("invalid Anthropic token count");
    // A final count equal to the opening count still confirms usage; a missing count does not.
    return confirmUnchanged && count == previous ? 0 : Advance(ref previous, count);
  }

  private static long? Advance(ref long? previous, long? next) {
    if (next is not long count || next == previous) return null;
    if (count < previous) throw Invalid("decreasing cumulative Anthropic token count");
    long delta = count - (previous ?? 0);
    previous = count;
    return delta;
  }

  private static long Add(long count, long delta) => count <= long.MaxValue - delta
      ? count + delta : throw Invalid("Anthropic token count overflow");
}
