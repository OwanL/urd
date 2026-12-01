using System.Globalization;

namespace Urd.Core.Usage;

// Metadata for an exact serving-provider entry, independent of the canonical model's rate card.
internal sealed record ModelCatalogMetadata(string Provider, string ModelId, string? CanonicalModelId,
    string? ReleaseDate, string? ModelSeries, bool? SupportsImages) {
  internal static bool ValidReleaseDate(string value) => value.Length switch {
    7 => DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
    10 => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
    _ => false
  };
}
