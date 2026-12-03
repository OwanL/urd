using System.Globalization;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

internal sealed partial class TranscriptSyncPublisher {
  private const int TallViewportHeight = 1024;

  private void ObserveSimpleReadChange(TranscriptExactCompletion completion) {
    lock (gate) {
      if (chats.TryGetValue(completion.SessionId, out var chat)
          && chat.Watches.Any(watch => watch.IsActive && watch.Request.IsSimple && watch.ProjectionPending))
        Mark(chat, reconcile: true);
    }
  }

  private async Task ProjectSimpleAsync(Watch watch, PrimarySession session, Run run, TranscriptSyncSource source) {
    var chat = watch.Chat;
    var last = watch.Latest;
    var cursor = last?.Cursor ?? new(chat.Session, watch.Epoch, source.HistoryRevision, 0);
    try {
      if (last is not null && (run.Invalidated || Retracted(chat.Session, last, source))) {
        CheckRetained(watch, source);
        lock (gate) {
          if (SimpleInstalled(watch, run))
            Reset(watch, cursor, "historyChanged");
        }
        return;
      }
      CheckRetained(watch, source);
      if (watch.Blocked)
        return; // A terminal watch only keeps checking held boards for retractions.
      bool readWindow = run.Reconcile || source != last?.Source || watch.ProjectionPending;
      TranscriptViewport? viewport = null;
      long? readVersion = null;
      if (readWindow) {
        bool retry;
        lock (gate) {
          if (!SimpleCurrent(watch, run))
            return;
          retry = watch.RetryFormatting;
          watch.RetryFormatting = false;
        }
        var target = !watch.Target.IsTail && last?.Anchor is { } anchor ? anchor : watch.Target;
        // A tall port can need more small rows; the window still has the same byte budget.
        int maximumBlocks = watch.Request.ViewportHeight > TallViewportHeight
            ? TranscriptProjectionReader.DenseWindowBlocks : TranscriptProjectionReader.WindowBlocks;
        bool shareTail = !retry && target.IsTail && watch.Folds.OpenExecutions.Count == 0;
        var shared = shareTail && run.SharedSimpleTail?.MaximumBlocks == maximumBlocks ? run.SharedSimpleTail : null;
        readVersion = shared?.ReadVersion ?? projection!.SimplifiedReadVersion;
        var result = shared?.Result ?? await viewports!.ReadFoldedAsync(chat.Session, source.HistoryRevision, target, watch.Folds,
            maximumBlocks, null, retry, run.Cancellation.Token, simple: true);
        if (shareTail && shared is null)
          run.SharedSimpleTail = new(maximumBlocks, readVersion.Value, result);
        if (!SourceMatches(chat.Session, source) || (result.Viewport is { } candidate
            && candidate.Window.State.PositionVersion != source.PositionVersion)) {
          Retry(chat, run);
          return;
        }
        if (result.Viewport is null) {
          ReportSimpleProjection(watch, run, cursor, result.Error, readVersion.Value);
          return;
        }
        viewport = result.Viewport with { Target = watch.Target };
        if (viewport.Window.Support is { Count: > 0 } || viewport.Window.Blocks.Any(block =>
            block.Markdown?.Values.Any(value => value.Key is not null) == true))
          throw new InvalidOperationException("A simplified transcript block has external dependencies.");
      }
      var control = await ReadControlAsync(session, source, last, run,
          readSnapshot: run.Reconcile || (viewport is not null && last?.EntryCount != viewport.Window.State.EntryCount),
          run.Cancellation.Token, simple: true);
      if (control.Snapshot.HistoryRevision != source.HistoryRevision) {
        Retry(chat, run);
        return;
      }
      PublishSimple(watch, run, cursor, source, last, viewport, control, readVersion);
    } catch (Exception error) when ((error is InvalidOperationException or KeyNotFoundException or HistoryRevisionConflictException)
        && !SourceMatches(chat.Session, source)) {
      Retry(chat, run);
    } catch (Exception error) when (error is KeyNotFoundException or ArgumentException or HistoryRevisionConflictException) {
      lock (gate) {
        if (SimpleCurrent(watch, run))
          Reset(watch, cursor, "targetUnavailable");
      }
    } catch (Exception error) when (error is SqliteException or InvalidDataException or InvalidOperationException) {
      onFailure(chat.Session, error);
      lock (gate) {
        if (SimpleCurrent(watch, run))
          Reset(watch, cursor, error is InvalidDataException ? "frameTooLarge" : "readFailed");
      }
    }
  }

  private void ReportSimpleProjection(Watch watch, Run run, TranscriptFrameCursor cursor,
      TranscriptProjectionError? error, long readVersion) {
    lock (gate) {
      if (!SimpleCurrent(watch, run))
        return;
      if (!watch.ProjectionPending || watch.ProjectionError != error) {
        watch.ProjectionPending = true;
        watch.ProjectionError = error;
        SendNotice(watch, cursor, TranscriptFrame.Projection(cursor, error, watch.SimpleFormatter));
      }
      // Completion can precede registration of interest while the reader returns Deferred.
      if (error is null && readVersion != projection!.SimplifiedReadVersion)
        Mark(watch.Chat, reconcile: true);
    }
  }

  private void PublishSimple(Watch watch, Run run, TranscriptFrameCursor cursor, TranscriptSyncSource source,
      Publication? last, TranscriptViewport? viewport, TranscriptControlFrame control, long? readVersion) {
    var chat = watch.Chat;
    var versions = viewport is null ? last!.Versions : TranscriptViewportUpdate.Versions(viewport);
    var stamp = viewport is null ? last!.RowStamp : SimpleTranscriptFrames.Stamp(viewport.Window.Rows);
    int formatter = viewport?.Window.FormatterVersion ?? watch.SimpleFormatter!.Value;
    bool windowChanged = last is null || (viewport is not null && (source != last.Source || stamp != last.RowStamp
        || !versions.SequenceEqual(last.Versions)));
    bool changed = last is null || windowChanged || (watch.ProjectionPending && viewport is not null && !viewport.Window.ProjectionPending)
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
        update = TranscriptViewportUpdate.Replace(viewport!, versions, last.Versions, referencePrevious: false);
      bool includeSnapshot = last is null || last.Control.SnapshotStamp != control.SnapshotStamp
          || last.Control.SnapshotVersion != control.SnapshotVersion;
      var data = TranscriptFrame.BatchData(cursor, formatter, update, control, includeSnapshot) with {
        Watermark = watermark, BaseSequence = last is null ? null : baseline,
        RowStamp = update is null ? null : stamp
      };
      frames = SimpleTranscriptFrames.Batch(last is null ? "transcriptSnapshot" : "transcriptDelta", data);
    } else if (run.Heartbeat) {
      frames = [TranscriptFrame.Encode("transcriptHeartbeat", new(cursor.Session, cursor.Epoch, cursor.HistoryRevision,
          formatter, cursor.Sequence, Watermark: watermark))];
    }

    if (!SourceMatches(chat.Session, source)) {
      Retry(chat, run);
      return;
    }
    lock (gate) {
      if (!SimpleCurrent(watch, run))
        return;
      if (frames.Length != 0 && !watch.Queue.EnqueueTranscript(watch.Request.RequestId, frames)) {
        Reset(watch, cursor, "slowSubscriber");
        return;
      }
      watch.Latest = new(cursor, source, null, versions, stamp, control,
          viewport?.Window.Rows.Select(row => row.EntryOrder).ToArray() ?? last!.Ordinals,
          viewport?.Anchor ?? last?.Anchor, viewport?.Window.State.EntryCount ?? last!.EntryCount,
          viewport is not null ? ReadChildIds(viewport) : last!.Children, Support: null);
      watch.SimpleFormatter = formatter;
      watch.ProjectionPending = viewport?.Window.ProjectionPending ?? watch.ProjectionPending;
      watch.ProjectionError = null;
      // Completion may race a ready provisional prefix before interest is registered.
      if (watch.ProjectionPending && readVersion != projection!.SimplifiedReadVersion)
        Mark(chat, reconcile: true);
      SetChildren(chat);
    }
  }

  private sealed record SimpleRead(int MaximumBlocks, long ReadVersion, TranscriptViewportResult Result);

  // Caller holds the publisher gate; a replaced watch or invalidated read cannot publish.
  private bool SimpleCurrent(Watch watch, Run run) => !watch.Blocked && SimpleInstalled(watch, run);

  private bool SimpleInstalled(Watch watch, Run run) => !disposed && watch.IsRegistered && !watch.Queue.IsClosed
      && !run.Cancellation.IsCancellationRequested && watch.Chat.Fence == run.Fence;
}
