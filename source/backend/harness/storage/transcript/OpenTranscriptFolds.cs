using static Urd.Core.Storage.TranscriptFoldIndex;

namespace Urd.Core.Storage;

// An open fold inserts extent after its first projected coordinate. The cumulative
// inserts let us translate back to the closed indexes without walking intervening folds.
internal sealed class OpenTranscriptFolds {
  private readonly Opening[] openings;

  internal OpenTranscriptFolds(List<Fold> folds) {
    openings = new Opening[folds.Count];
    long rankAdded = 0, weightAdded = 0;
    for (int index = 0; index < folds.Count; index++) {
      Opening opening = new(folds[index], rankAdded, weightAdded);
      openings[index] = opening;
      rankAdded = opening.RankAddedThrough;
      weightAdded = opening.WeightAddedThrough;
    }
  }

  internal long RankAdded => openings.Length == 0 ? 0 : openings[^1].RankAddedThrough;
  internal long WeightAdded => openings.Length == 0 ? 0 : openings[^1].WeightAddedThrough;

  internal Opening? ThroughProjectedRank(long rank) => Through(rank, static opening => opening.FirstRank);
  internal Opening? ThroughProjectedWeight(long weight) => Through(weight, static opening => opening.FirstWeight);
  internal Opening? ThroughRawRank(long rank) => Through(rank, static opening => opening.Fold.RawRank);

  private Opening? Through(long coordinate, Func<Opening, long> first) {
    int low = 0, high = openings.Length;
    while (low < high) {
      int middle = low + (high - low) / 2;
      if (first(openings[middle]) <= coordinate)
        low = middle + 1;
      else
        high = middle;
    }
    return low == 0 ? null : openings[low - 1];
  }

  internal sealed record Opening(Fold Fold, long RankAddedBefore, long WeightAddedBefore) {
    internal long FirstRank => Fold.ClosedRank + RankAddedBefore;
    internal long EndRank => Fold.ClosedRank + RankAddedThrough + (Fold.Primary ? 1 : 0);
    internal long FirstWeight => Fold.ClosedWeight + WeightAddedBefore;
    internal long EndWeight => Fold.ClosedWeight + WeightAddedThrough + (Fold.Primary ? HeaderWeight : 0);
    internal long RankAddedThrough => RankAddedBefore + Fold.RankReduction;
    internal long WeightAddedThrough => WeightAddedBefore + Fold.WeightReduction + (Fold.Primary ? HeaderWeight : 0);
  }
}
