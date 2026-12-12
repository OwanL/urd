using System.Globalization;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed partial class TranscriptSyncPublisher {
  private const int TallViewportHeight = 1024;

  private void ObserveReadChange(TranscriptProjectionCompletion completion) {
    lock (gate) {
      if (chats.TryGetValue(completion.SessionId, out var chat)
          && chat.Watches.Any(watch => watch.IsActive && watch.ProjectionPending))
        Mark(chat, reconcile: true);
    }
  }

  private async Task ProjectWatchAsync(Watch watch, SessionBase? session, SessionSnapshot? retained,
      bool sessionChanged, Run run, TranscriptSyncSource source) {
    var chat = watch.Chat;
    var last = watch.Latest;
    var cursor = last?.Cursor ?? new(chat.Session, watch.Epoch, source.HistoryRevision, 0);
    try {
      if (last is not null && (run.Invalidated || Retracted(chat.Session, last, source))) {
        CheckRetained(watch, source);
        lock (gate) {
          if (Installed(watch, run))
            Reset(watch, cursor, "historyChanged");
        }
        return;
      }
      CheckRetained(watch, source);
      if (watch.Blocked)
        return; // A terminal watch only keeps checking held boards for retractions.
      bool readWindow = run.Reconcile || run.RowFactsDirty || source != last?.Source || watch.ProjectionPending;
      TranscriptBlockWindow? viewport = null;
      long? readVersion = null;
      if (readWindow) {
        bool retry;
        lock (gate) {
          if (!CanPublish(watch, run))
            return;
          retry = watch.RetryFormatting;
          watch.RetryFormatting = false;
        }
        TranscriptProjectionTarget target = !watch.Target.IsTail && last?.Anchor is { } anchor
            ? new(TranscriptProjectionTargetKind.Anchor, anchor) : watch.Target.Read(source.HistoryRevision);
        // A tall port can need more small rows; the window still has the same byte budget.
        int maximumBlocks = watch.Request.Coverage?.MaximumBlocks ?? (watch.Request.ViewportHeight > TallViewportHeight
            ? TranscriptProjectionReader.DenseWindowBlocks : TranscriptProjectionReader.WindowBlocks);
        bool shareTail = !retry && watch.Target.IsTail && watch.Folds.OpenExecutions.Count == 0;
        var shared = shareTail && run.SharedTail?.MaximumBlocks == maximumBlocks ? run.SharedTail : null;
        readVersion = shared?.ReadVersion ?? projection!.ReadVersion;
        var result = shared?.Result ?? await projection!.ReadWindowAsync(chat.Session, source.HistoryRevision, target, watch.Folds,
            maximumBlocks, run.Cancellation.Token, retry, watch.Request.Coverage?.BeforeBlocks ?? 0);
        if (shareTail && shared is null)
          run.SharedTail = new(maximumBlocks, readVersion.Value, result);
        if (!SourceMatches(chat.Session, source) || (result is TranscriptWindowResult.Ready candidate
            && candidate.Window.State.PositionVersion != source.PositionVersion)) {
          Retry(chat, run);
          return;
        }
        if (result is not TranscriptWindowResult.Ready projected) {
          ReportProjection(watch, run, cursor, (result as TranscriptWindowResult.Unavailable)?.Error, readVersion.Value);
          return;
        }
        viewport = projected.Window;
      }
      var control = await ReadControlAsync(chat.Session, session, retained, source, last, run,
          readSnapshot: sessionChanged || run.Reconcile || (viewport is not null && last?.EntryCount != viewport.State.EntryCount),
          run.Cancellation.Token);
      if (control.Snapshot.HistoryRevision != source.HistoryRevision) {
        Retry(chat, run);
        return;
      }
      Publish(watch, run, cursor, source, last, viewport, control, readVersion);
    } catch (KeyNotFoundException) when (session is { IsClosed: true } && watch.Request.Root is not null) {
      Retry(chat, run);
    } catch (Exception error) when ((error is InvalidOperationException or KeyNotFoundException or HistoryRevisionConflictException)
        && !SourceMatches(chat.Session, source)) {
      Retry(chat, run);
    } catch (Exception error) when (error is KeyNotFoundException or ArgumentException or HistoryRevisionConflictException) {
      lock (gate) {
        if (CanPublish(watch, run))
          Reset(watch, cursor, "targetUnavailable");
      }
    } catch (Exception error) when (error is SqliteException or InvalidDataException or InvalidOperationException) {
      onFailure(chat.Session, error);
      lock (gate) {
        if (CanPublish(watch, run))
          Reset(watch, cursor, error is InvalidDataException ? "frameTooLarge" : "readFailed");
      }
    }
  }

  private void ReportProjection(Watch watch, Run run, TranscriptFrameCursor cursor,
      TranscriptProjectionError? error, long readVersion) {
    lock (gate) {
      if (!CanPublish(watch, run))
        return;
      if (!watch.ProjectionPending || watch.ProjectionError != error) {
        watch.ProjectionPending = true;
        watch.ProjectionError = error;
        SendNotice(watch, cursor, TranscriptFrame.Projection(cursor, error, watch.FormatterVersion));
      }
      // Completion can precede registration of interest while the reader returns Deferred.
      if (error is null && readVersion != projection!.ReadVersion)
        Mark(watch.Chat, reconcile: true);
    }
  }

  private void Publish(Watch watch, Run run, TranscriptFrameCursor cursor, TranscriptSyncSource source,
      Publication? last, TranscriptBlockWindow? viewport, TranscriptControlFrame control, long? readVersion) {
    var chat = watch.Chat;
    var versions = viewport is null ? last!.Versions : TranscriptViewportUpdate.Versions(viewport);
    var rowVersions = last?.RowVersions;
    if (viewport is not null && watch.Request.RowSplices)
      rowVersions = new string[viewport.Rows.Count];
    var stamp = viewport is null ? last!.RowStamp : TranscriptFrameEncoding.Stamp(viewport.Rows, rowVersions);
    int formatter = viewport?.FormatterVersion ?? watch.FormatterVersion;
    bool windowChanged = last is null || (viewport is not null && (source != last.Source || stamp != last.RowStamp
        || !versions.SequenceEqual(last.Versions)));
    bool changed = last is null || windowChanged || (watch.ProjectionPending && viewport is not null && !viewport.ProjectionPending)
        || !SameControl(last.Control, control);
    string watermark = source.PositionVersion.ToString(CultureInfo.InvariantCulture);
    TranscriptFrame[] frames = [];
    if (changed) {
      long baseline = cursor.Sequence;
      cursor = cursor with { Sequence = baseline + 1 };
      TranscriptViewportUpdate? update = null;
      if (last is null)
        update = TranscriptViewportUpdate.Snapshot(viewport!, versions,
            watch.Request.RetainedBlocks is { } retained && retained.HistoryRevision == source.HistoryRevision
                && retained.FormatterVersion == formatter ? retained.Blocks : null);
      else if (windowChanged)
        update = TranscriptViewportUpdate.Replace(viewport!, versions, last.Versions, rowVersions, last.RowVersions);
      bool includeSnapshot = last is null || last.Control.SnapshotStamp != control.SnapshotStamp
          || last.Control.SnapshotVersion != control.SnapshotVersion;
      var data = TranscriptFrame.BatchData(cursor, formatter, update, watch.Target, control, includeSnapshot) with {
        Watermark = watermark, BaseSequence = last is null ? null : baseline,
        RowStamp = update is null ? null : stamp
      };
      frames = TranscriptFrameEncoding.Batch(last is null ? "transcriptSnapshot" : "transcriptDelta", data);
    } else if (run.Heartbeat) {
      frames = [TranscriptFrame.Encode("transcriptHeartbeat", new(cursor.Session, cursor.Epoch, cursor.HistoryRevision,
          formatter, cursor.Sequence, Watermark: watermark))];
    }

    if (!SourceMatches(chat.Session, source)) {
      Retry(chat, run);
      return;
    }
    lock (gate) {
      if (!CanPublish(watch, run))
        return;
      if (frames.Length != 0 && !watch.Queue.EnqueueTranscript(watch.Request.RequestId, frames)) {
        Reset(watch, cursor, "slowSubscriber");
        return;
      }
      watch.Latest = new(cursor, source, versions, stamp, rowVersions, control,
          viewport?.Rows.Select(row => row.EntryOrder).ToArray() ?? last!.Ordinals,
          viewport?.Anchor ?? last?.Anchor, viewport?.State.EntryCount ?? last!.EntryCount,
          viewport is not null ? ReadChildIds(viewport) : last!.Children);
      watch.FormatterVersion = formatter;
      watch.ProjectionPending = viewport?.ProjectionPending ?? watch.ProjectionPending;
      watch.ProjectionError = null;
      // Completion may race a ready provisional prefix before interest is registered.
      if (watch.ProjectionPending && readVersion != projection!.ReadVersion)
        Mark(chat, reconcile: true);
    }
  }

  private sealed record TailRead(int MaximumBlocks, long ReadVersion, TranscriptWindowResult Result);

  // Caller holds the publisher gate; a replaced watch or invalidated read cannot publish.
  private bool CanPublish(Watch watch, Run run) => !watch.Blocked && Installed(watch, run);

  private bool Installed(Watch watch, Run run) => !disposed && watch.IsRegistered && !watch.Queue.IsClosed
      && !run.Cancellation.IsCancellationRequested && watch.Chat.Fence == run.Fence;
}
