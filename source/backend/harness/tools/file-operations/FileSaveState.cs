namespace Urd.Core.Tools;

// Identity, revision and access metadata for a Unix file eligible for atomic replacement.
internal sealed record FileSaveState(ulong Volume, ulong FileId, long ChangeTime, long ChangePart,
    UnixFileMode Mode, uint Owner, uint Group, string? Quarantine = null) {
  internal void CheckStage(FileSaveState staged) {
    if (Volume != staged.Volume || !SameAccess(staged))
      throw new IOException("The target's ownership or security cannot be preserved by atomic replacement.");
  }

  internal bool Matches(FileSaveState current) => this == current;

  private bool SameAccess(FileSaveState other) => Owner == other.Owner && Group == other.Group;
}
