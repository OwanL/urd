using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Execution;

internal enum Retraction { NoPendingTools, Stopping, UsagePresent, Refused, Uncertain, Retracted }
internal enum Replacement { PreparationFailed, ReadThrew, Failed, Cancelled, Completed, CompletedThenStopped, RefreshRequested }
internal enum ResponseSave { Refused, Uncertain, UncertainAfterInterrupt, Accepted }

// Only the replacement exchange, not a subsequent overflow retry or the fate of background work.
internal sealed record OutputRecovery(Guid RequestId, Guid? RecoveryId, Retraction? Retraction,
    Replacement? Replacement = null, ResponseSave? Save = null, Guid? RepeatedRecoveryId = null, FaultFacts? Fault = null) {
  internal static OutputRecovery? ReportRetraction(SessionBase session, Guid requestId, Guid? recoveryId,
      Retraction decision, Exception? failure = null) {
    OutputRecovery? entry = null;
    try {
      if (session.ReportOutputRecovery is not { } report)
        return null;
      entry = new OutputRecovery(requestId, recoveryId, decision, Fault: Facts(failure));
      report(entry);
    } catch (Exception) {
      // An observer failure does not invalidate the correlation for later observations.
    }
    return entry;
  }

  internal void ReportReplacement(SessionBase session, Replacement outcome, ResponseSave? save = null,
      Exception? failure = null) {
    try {
      session.ReportOutputRecovery?.Invoke(new(RequestId, RecoveryId, null, outcome, save,
          (failure as ProviderOperationException)?.OutputRecoveryId, Facts(failure)));
    } catch (Exception) {
      // Capture and delivery are best effort, including when recording another failure.
    }
  }

  private static FaultFacts? Facts(Exception? failure) =>
      failure is null or OperationCanceledException or ProviderOperationException ? null : FaultFacts.Capture(failure);
}
