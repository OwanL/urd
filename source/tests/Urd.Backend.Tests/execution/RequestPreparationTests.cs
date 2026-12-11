using Microsoft.Extensions.AI;
using SkiaSharp;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

public sealed class RequestPreparationTests {
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task OtherChatCanFinishWhileImagesLoadAndRestartDoesNotSendPartialContext(bool resume) {
    using var database = new TemporaryDatabase();
    using var firstClient = new ScriptedChatClient(Complete);
    using var otherClient = new ScriptedChatClient(Complete);
    var initialRead = new ImageReadBarrier(2);
    Guid chatA = Guid.NewGuid();
    var selection = TestLlmSelection.Default with { SupportsImages = true };
    Guid[] images = [Guid.NewGuid(), Guid.NewGuid()];
    var original = new UserMessageSubmission(Guid.NewGuid(), 0, "original input", selection, images);
    Guid runId;
    Guid requestId;

    using (var store = UrdStore.Open(database.Path, beforeUserImageRead: _ => initialRead.BeforeRead())) {
      var a = new PrimarySession(store.Sessions.CreatePrimary(chatA), store, _ => firstClient);
      var b = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => otherClient);
      Task? otherWork = null;
      try {
        await a.SaveUserImageAsync(images[0], Png(8));
        await a.SaveUserImageAsync(images[1], Png(9));
        runId = await SubmitAsync(a, original);
        await initialRead.Entered.Task.WaitAsync(TestTimeout);
        Assert.Equal(0, firstClient.Calls);

        // Run on another worker so a regression that blocks in the shared database still times out.
        otherWork = Task.Run(async () => {
          Guid otherRun = await SubmitAsync(b, new(Guid.NewGuid(), 0, "independent input", selection));
          Assert.Equal(ExecutionOutcome.Completed, (await b.WaitForExecutionFinishAsync(otherRun)).Outcome);
        });
        await otherWork.WaitAsync(TestTimeout);
        Assert.Equal(1, otherClient.Calls);
        Assert.Equal(0, firstClient.Calls);
        requestId = Assert.IsType<Guid>(ReadDelivery(database, original).RequestId);
        Assert.Equal(1L, ReadAttempt(database, requestId));

        Task<SessionExecutionResult> draining = Task.Run(() => a.WaitForExecutionFinishAsync(runId));
        StopReceipt stop = await Task.Run(() => a.RequestStopAsync(runId, StopAction.Interrupt)).WaitAsync(TestTimeout);
        Assert.Equal(StopStatus.Requested, stop.Status);
        Assert.Equal(StopAction.Interrupt, stop.Action);
        Assert.False(draining.IsCompleted);
        initialRead.Release.TrySetResult();
        await WaitForPauseAsync(a, runId, draining);
        Assert.Equal(0, firstClient.Calls);
        Assert.Equal(1L, ReadAttempt(database, requestId));
        Assert.Empty((await a.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0))).Entries);
      } finally {
        initialRead.Release.TrySetResult();
        await Task.WhenAll(a.StopExecutionAsync(), b.StopExecutionAsync(), otherWork ?? Task.CompletedTask).WaitAsync(TestTimeout);
      }
    }

    using var restartedClient = new ScriptedChatClient(Complete);
    var resumedRead = new ImageReadBarrier(2);
    using var reopened = UrdStore.Open(database.Path, beforeUserImageRead: _ => resumedRead.BeforeRead());
    reopened.RecoverInterruptedExecutions();
    var recovered = new PrimarySession(reopened.Sessions.Read(chatA)!, reopened, _ => restartedClient);
    try {
      Assert.Equal(0, restartedClient.Calls);
      SessionSnapshot paused = await recovered.ReadSnapshotAsync();
      Assert.Equal(runId, paused.UnsettledExecutionId);
      Assert.Equal(requestId, ReadDelivery(database, original).RequestId);
      Assert.Equal(1L, ReadAttempt(database, requestId));
      if (!resume) {
        Assert.Equal(StopStatus.Requested, (await recovered.RequestStopAsync(runId, StopAction.EndPaused,
            expectedInterruptId: paused.InterruptId)).Status);
        Assert.Equal(ExecutionOutcome.Cancelled, (await recovered.WaitForExecutionFinishAsync(runId)).Outcome);
        Assert.Equal(0, restartedClient.Calls);
        Assert.Equal(1L, ReadAttempt(database, requestId));
        Assert.Equal(new NotSentInput(original.SubmissionId, runId, original.Text),
            Assert.Single((await recovered.ReadNotSentInputsAsync()).Inputs));
        return;
      }

      var continuation = new ContinuationSubmission(Guid.NewGuid(), 0, runId, selection,
          ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
      Assert.Equal(runId, (await recovered.ContinueAsync(continuation))!.ExecutionId);
      await resumedRead.Entered.Task.WaitAsync(TestTimeout);
      Assert.Equal(1L, ReadAttempt(database, requestId));
      var steering = new UserMessageSubmission(Guid.NewGuid(), 0, "later steering", selection);
      Assert.Equal(runId, await Task.Run(() => SubmitAsync(recovered, steering)).WaitAsync(TestTimeout));
      Assert.Null(ReadDelivery(database, steering).RequestId);
      Assert.Equal(0, restartedClient.Calls);
      resumedRead.Release.TrySetResult();
      Assert.Equal(ExecutionOutcome.Completed, (await recovered.WaitForExecutionFinishAsync(runId).WaitAsync(TestTimeout)).Outcome);

      Assert.Equal(requestId, ReadDelivery(database, original).RequestId);
      Assert.Equal(2L, ReadAttempt(database, requestId));
      Assert.NotEqual(requestId, Assert.IsType<Guid>(ReadDelivery(database, steering).RequestId));
      Assert.Equal(2, restartedClient.Calls);
      ChatMessage sent = Assert.Single(restartedClient.Requests[0], message => message.Role == ChatRole.User);
      Assert.Equal(original.Text, sent.Text);
      DataContent[] sentImages = sent.Contents.OfType<DataContent>().ToArray();
      Assert.Equal(2, sentImages.Length);
      for (int index = 0; index < sentImages.Length; index++) {
        var saved = Assert.IsType<DataContent>(await recovered.ReadUserImageAsync(images[index]));
        Assert.Equal(saved.MediaType, sentImages[index].MediaType);
        Assert.Equal(saved.Data.ToArray(), sentImages[index].Data.ToArray());
      }
      Assert.Equal(steering.Text, restartedClient.Requests[1][^1].Text);
    } finally {
      resumedRead.Release.TrySetResult();
      await recovered.StopExecutionAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task StopAndAnotherChatCanProceedWhileCompactionReadsItsHistory() {
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Complete);
    var read = new ImageReadBarrier(2);
    using var store = UrdStore.Open(database.Path, beforeUserImageRead: _ => read.BeforeRead());
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => client);
    var other = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => client);
    Guid imageId = Guid.NewGuid();
    await session.SaveUserImageAsync(imageId, Png(8));
    var selection = TestLlmSelection.Default with { SupportsImages = true };
    try {
      Guid older = await SubmitAsync(session, new(Guid.NewGuid(), 0, new string('x', 100_000), selection));
      await session.WaitForExecutionFinishAsync(older).WaitAsync(TestTimeout);
      Guid latest = await SubmitAsync(session, new(Guid.NewGuid(), 0, "latest", selection, [imageId]));
      await session.WaitForExecutionFinishAsync(latest).WaitAsync(TestTimeout);
      int calls = client.Calls;
      CompactionReceipt receipt = Assert.IsType<CompactionReceipt>(await session.CompactAsync(
          new(Guid.NewGuid(), 0, selection with { ContextWindow = 8_192 })));
      await read.Entered.Task.WaitAsync(TestTimeout);
      Assert.Null((await Task.Run(() => other.ReadSnapshotAsync()).WaitAsync(TestTimeout)).UnsettledExecutionId);
      var stop = await Task.Run(() => session.RequestStopAsync(receipt.ExecutionId, StopAction.Interrupt)).WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested, stop.Status);
      read.Release.TrySetResult();
      await EndInterruptedExecutionAsync(session, receipt.ExecutionId);
      Assert.Equal(calls, client.Calls);
      Assert.Null(store.Compactions.ReadContext(session.Id, 0).PreviousCompaction);
    } finally {
      read.Release.TrySetResult();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task ACorruptImageDuringStopIsAFaultNotAResumablePause() {
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Complete);
    var read = new ImageReadBarrier(1);
    using var store = UrdStore.Open(database.Path, beforeUserImageRead: _ => read.BeforeRead());
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => client);
    Guid imageId = Guid.NewGuid();
    await session.SaveUserImageAsync(imageId, Png(8));
    await File.WriteAllBytesAsync(Assert.Single(Directory.GetFiles(database.Path + ".user-images")), new byte[] { 0 });
    var selection = TestLlmSelection.Default with { SupportsImages = true };
    var input = new UserMessageSubmission(Guid.NewGuid(), 0, "inspect image", selection, [imageId]);
    try {
      Guid run = await SubmitAsync(session, input);
      await read.Entered.Task.WaitAsync(TestTimeout);
      var stop = await session.RequestStopAsync(run, StopAction.Interrupt).WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested, stop.Status);
      read.Release.TrySetResult();
      await Assert.ThrowsAsync<InvalidDataException>(() => session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout));
      Assert.Equal(0, client.Calls);
      Assert.Equal(1L, ReadAttempt(database, Assert.IsType<Guid>(ReadDelivery(database, input).RequestId)));
      SessionSnapshot snapshot = await session.ReadSnapshotAsync();
      Assert.True(snapshot.RequiresRecovery);
      Assert.False(snapshot.CanContinue);
    } finally {
      read.Release.TrySetResult();
      try {
        await session.StopExecutionAsync().WaitAsync(TestTimeout);
      } catch (AggregateException failure) when (failure.Flatten().InnerExceptions.All(error => error is InvalidDataException)) {
        // Shutdown rejoins the same failed driver.
      }
    }
  }

  private static async Task<Guid> SubmitAsync(PrimarySession session, UserMessageSubmission submission) {
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(submission);
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    return Assert.IsType<Guid>(receipt.ExecutionId);
  }

  private static StoredDelivery ReadDelivery(TemporaryDatabase database, UserMessageSubmission submission) =>
      Assert.Single(StoredDeliveries.Read(database), delivery => delivery.SubmissionId == submission.SubmissionId);

  // Observe the attempt marker for this exact claim before/after provider contact.
  private static long ReadAttempt(TemporaryDatabase database, Guid requestId) => Assert.IsType<long>(database.Scalar(
      $"SELECT attempt FROM execution_requests WHERE request_id = '{requestId:D}';")); // raw-sql: verify attempt transition

  private static byte[] Png(int width) {
    using var bitmap = new SKBitmap(width, 6);
    using var image = SKImage.FromBitmap(bitmap);
    using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
    return encoded.ToArray();
  }

  private sealed class ImageReadBarrier(int heldRead) {
    private int reads;
    internal TaskCompletionSource Entered { get; } = Signal();
    internal TaskCompletionSource Release { get; } = Signal();

    internal void BeforeRead() {
      if (Interlocked.Increment(ref reads) != heldRead)
        return;
      Entered.SetResult();
      Release.Task.GetAwaiter().GetResult();
    }
  }
}
