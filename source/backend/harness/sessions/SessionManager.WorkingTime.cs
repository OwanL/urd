using Urd.Core.Execution;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  internal Task<SessionWorkingTime?> ReadAgentTimeAsync(PrimarySession primary, CancellationToken cancellation) =>
      registry.WithTreeAsync(primary, tree => {
        cancellation.ThrowIfCancellationRequested();
        primary.ThrowIfClosed();
        // Keep checkpoints and their in-memory owners on the same side of settlement.
        var owners = tree.Skip(1).Where(session => session.CurrentExecution?.WorkingTime is not null)
            .ToDictionary(session => session.Id, session => session.CurrentExecution!);
        return store.Snapshots.ReadAgentTime(primary.Id, owners.Count == 0 ? null : Sample, cancellation);

        WorkingTimeCheckpoint? Sample(Guid session, Guid run) =>
            owners.TryGetValue(session, out SessionExecutionDriver? owner) && owner.ExecutionId == run
                ? owner.WorkingTime?.Sample() : null;
      });
}
