namespace Urd.Core.Tools;

// Bounded names of live background calls in one execution, with one entry per call.
public sealed record BackgroundToolActivity(IReadOnlyList<string> Names, int AdditionalCount);
