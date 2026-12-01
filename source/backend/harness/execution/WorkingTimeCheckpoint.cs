using Urd.Core.Sessions;

namespace Urd.Core.Execution;

// The closed measured intervals of one live driver, committed once on settlement or drained interrupt.
internal sealed record WorkingTimeCheckpoint(long Milliseconds, IReadOnlyList<SessionWorkingTimeBucket> Buckets);
