using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace PersonalCloudLibrarySource.Tests.Transfers
{
    [TestFixture]
    public class TransferQueueServiceTests
    {
        [Test]
        public void WorkerRefusesExpiredAuthorizationBeforeReservationOrExecution()
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var manager = new CloudTransferManager(1);
                var executor = new BlockingExecutor(manager);
                var journalPath = Path.Combine(root, "journal");
                using (var queue = new TransferQueueService(manager, executor, new TransferRecoveryJournal(journalPath)))
                {
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Denied", Path.Combine(root, "source"),
                        Path.Combine(root, "destination"), "LocalFolder", false,
                        executionAuthorized: () => false);
                    Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(job.State, Is.EqualTo(CloudTransferState.Failed));
                    Assert.That(executor.ExecutedJobIds, Is.Empty);
                    Assert.That(Directory.Exists(journalPath), Is.False);
                }
            }
            finally { DeleteVerifiedTestRoot(root); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReservationWriteRechecksAuthorizationAndCancellationBeforeExecutor(bool cancel)
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var manager = new CloudTransferManager(1);
                var executor = new BlockingExecutor(manager);
                var journalPath = Path.Combine(root, "journal");
                var allowed = 1;
                var constructor = typeof(TransferRecoveryJournal).GetConstructor(
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, new[] { typeof(string), typeof(Action<FileStream, byte[]>) }, null);
                Assert.That(constructor, Is.Not.Null);
                Action<FileStream, byte[]> writer = (stream, bytes) =>
                {
                    stream.Write(bytes, 0, bytes.Length);
                    if (cancel) manager.Cancel(manager.Jobs.Single().Id);
                    else Volatile.Write(ref allowed, 0);
                };
                var journal = (TransferRecoveryJournal)constructor.Invoke(new object[] { journalPath, writer });
                using (var queue = new TransferQueueService(manager, executor, journal))
                {
                    var destination = Path.Combine(root, "destination");
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Revoked during reserve",
                        Path.Combine(root, "source"), destination, "LocalFolder", false,
                        executionAuthorized: () => Volatile.Read(ref allowed) == 1);
                    var completion = queue.GetCompletion(job.Id);
                    Assert.That(completion.Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(job.State, Is.EqualTo(cancel ? CloudTransferState.Cancelled : CloudTransferState.Failed));
                    Assert.That(executor.ExecutedJobIds, Is.Empty);
                    Assert.That(completion.Result.RequiresManualRecovery, Is.False);
                    Assert.That(Directory.GetFiles(journalPath, "*.pending"), Is.Empty);
                    Assert.That(File.Exists(destination) || Directory.Exists(destination), Is.False);
                }
            }
            finally { DeleteVerifiedTestRoot(root); }
        }

        [TestCase("replaced")]
        [TestCase("corrupt")]
        [TestCase("stage")]
        public void ChangedReservationAfterAuthorizationRefusesProviderExecution(string change)
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var manager = new CloudTransferManager(1);
                var executor = new BlockingExecutor(manager);
                var journalPath = Path.Combine(root, "journal");
                var destination = Path.Combine(root, "destination");
                var journal = new TransferRecoveryJournal(journalPath);
                var changed = false;
                using (var queue = new TransferQueueService(manager, executor, journal))
                {
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Changed before execution",
                        Path.Combine(root, "source"), destination, "LocalFolder", false,
                        executionAuthorized: () =>
                        {
                            if (!Directory.Exists(journalPath) || changed) return true;
                            var markers = Directory.GetFiles(journalPath, "*.pending");
                            if (markers.Length != 1) return true;
                            var marker = markers[0];
                            if (change == "replaced")
                            {
                                var displaced = Path.Combine(root, "displaced.pending");
                                File.Move(marker, displaced);
                                File.Copy(displaced, marker);
                            }
                            else if (change == "corrupt")
                                File.WriteAllText(marker, "preserve changed evidence");
                            else
                                File.WriteAllText(TransferPartialPathPolicy.Create(destination,
                                    manager.Jobs.Single().Id), "preserve staging");
                            changed = true;
                            return true;
                        });
                    var completion = queue.GetCompletion(job.Id);
                    Assert.That(completion.Wait(TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(changed, Is.True);
                    Assert.That(executor.ExecutedJobIds, Is.Empty);
                    Assert.That(job.RequiresManualRecovery, Is.True);
                    Assert.That(completion.Result.RequiresManualRecovery, Is.True);
                    Assert.That(job.CanRetry, Is.False);
                    Assert.That(Directory.GetFiles(journalPath, "*.pending").Length, Is.EqualTo(1));
                    Assert.That(new TransferRecoveryJournal(journalPath).IsClearForCatalogPublication(), Is.False);
                    if (change == "stage")
                        Assert.That(File.ReadAllText(TransferPartialPathPolicy.Create(destination, job.Id)),
                            Is.EqualTo("preserve staging"));
                    if (change == "corrupt")
                        Assert.That(File.ReadAllText(Directory.GetFiles(journalPath, "*.pending").Single()),
                            Is.EqualTo("preserve changed evidence"));
                }
            }
            finally { DeleteVerifiedTestRoot(root); }
        }

        [Test]
        public void RetryRetainsAuthorizationAndRefusesDrift()
        {
            var manager = new CloudTransferManager(1);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var allowed = 0;
                var job = queue.EnqueueLocal(Guid.NewGuid(), "Denied", "source", "destination",
                    "LocalFolder", false, executionAuthorized: () => Volatile.Read(ref allowed) == 1);
                Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                var retry = queue.Retry(job.Id);
                Assert.That(queue.GetCompletion(retry.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(retry.State, Is.EqualTo(CloudTransferState.Failed));
                Assert.That(executor.ExecutedJobIds, Is.Empty);
            }
        }

        [Test]
        public void SupersededFailedAttemptCannotBeRetriedByEitherRoute()
        {
            var manager = new CloudTransferManager(1);
            var executor = new ImmediateSuccessExecutor(manager);
            var settings = new PersonalCloudLibrarySourceSettingsV3 { Enabled = true, AllowDownloads = true };
            using (var queue = new TransferQueueService(manager, executor))
            {
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", "dest",
                    "LocalFolder", false, settings, () => false);
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                var next = queue.EnqueueLocal(first.GameId, "Next", "source", "dest",
                    "LocalFolder", false, settings, () => true);
                Assert.That(queue.GetCompletion(next.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(next.State, Is.EqualTo(CloudTransferState.Completed));
                Assert.Throws<TransferRetryRefusedException>(() => queue.Retry(first.Id, settings));
                Assert.Throws<TransferRetryRefusedException>(() => queue.PrepareHostedRetry(first.Id, settings));
                Assert.That(manager.Jobs.Count, Is.EqualTo(2));
            }
        }

        [Test]
        public void HistoryRetentionPreservesUnclaimedResultsAndLatestRetry()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new ImmediateSuccessExecutor(manager)))
            {
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", "dest",
                    "LocalFolder", false, executionAuthorized: () => false);
                var firstCompletion = queue.GetCompletion(first.Id);
                Assert.That(firstCompletion.Wait(TimeSpan.FromSeconds(3)), Is.True);
                var successor = queue.EnqueueLocal(first.GameId, "Success", "source", "dest",
                    "LocalFolder", false);
                Assert.That(queue.GetCompletion(successor.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                var latestFailure = queue.EnqueueLocal(Guid.NewGuid(), "Retryable", "source", "other",
                    "LocalFolder", false, executionAuthorized: () => false);
                Assert.That(queue.GetCompletion(latestFailure.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                var unclaimed = queue.EnqueueLocal(Guid.NewGuid(), "Unclaimed", "source", "last",
                    "LocalFolder", false);
                Assert.That(SpinWait.SpinUntil(() => unclaimed.IsTerminal, TimeSpan.FromSeconds(3)), Is.True);

                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var prune = typeof(TransferQueueService).GetMethod("TrimCompletedHistoryLocked", flags);
                var sync = typeof(TransferQueueService).GetField("syncRoot", flags);
                Assert.That(prune, Is.Not.Null);
                Assert.That(sync, Is.Not.Null);
                lock (sync.GetValue(queue)) prune.Invoke(queue, new object[] { 1 });

                Assert.That(manager.Jobs.Select(job => job.Id), Is.EquivalentTo(new[] { latestFailure.Id, unclaimed.Id }));
                Assert.That(manager.GetLatestRetryableJobForGame(first.GameId), Is.Null);
                Assert.That(manager.GetLatestRetryableJobForGame(latestFailure.GameId), Is.SameAs(latestFailure));
                Assert.That(firstCompletion.Result.Succeeded, Is.False);
                Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => queue.GetCompletion(first.Id));
                Assert.That(queue.Cancel(first.Id), Is.False);
                Assert.Throws<TransferRetryRefusedException>(() => queue.Retry(first.Id));
                Assert.That(queue.GetCompletion(unclaimed.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
            }
        }

        [Test]
        public void HistoryRetentionAutomaticallyBoundsObservedCompletedAttempts()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new ImmediateSuccessExecutor(manager)))
            {
                CloudTransferJob first = null;
                System.Threading.Tasks.Task<CloudTransferExecutionResult> firstCompletion = null;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (var index = 0; index < 550; index++)
                {
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "History " + index, "source",
                        "destination", "LocalFolder", false);
                    var completion = queue.GetCompletion(job.Id);
                    Assert.That(completion.Wait(TimeSpan.FromSeconds(3)), Is.True);
                    if (index == 0) { first = job; firstCompletion = completion; }
                }

                // Taking the queue lock also fences the final worker's
                // completion bookkeeping before inspecting retained history.
                Assert.That(queue.Cancel(first.Id), Is.False);
                Assert.That(manager.Jobs.Count, Is.LessThanOrEqualTo(543));
                Assert.That(manager.GetReservationSnapshot(), Is.Empty);
                Assert.That(manager.Jobs.All(job => job.State == CloudTransferState.Completed), Is.True);
                Assert.That(firstCompletion.Result.Succeeded, Is.True);
                Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => queue.GetCompletion(first.Id));
                TestContext.WriteLine("PCLS_HISTORY_RETENTION: 550 observed transfers, " +
                    manager.Jobs.Count + " retained, " + clock.Elapsed.TotalMilliseconds.ToString("F3") + " ms");
            }
        }

        [Test]
        public void HistoryRetentionNeverEvictsQuarantine()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new RecoveryRequiredExecutor()))
            {
                var job = queue.EnqueueLocal(Guid.NewGuid(), "Recovery", "source", "dest", "LocalFolder", false);
                Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var prune = typeof(TransferQueueService).GetMethod("TrimCompletedHistoryLocked", flags);
                var sync = typeof(TransferQueueService).GetField("syncRoot", flags);
                Assert.That(prune, Is.Not.Null);
                Assert.That(sync, Is.Not.Null);
                lock (sync.GetValue(queue)) prune.Invoke(queue, new object[] { 0 });
                Assert.That(manager.GetReservationSnapshot().Single(), Is.SameAs(job));
                Assert.That(manager.GetJob(job.Id), Is.SameAs(job));
                Assert.That(queue.GetCompletion(job.Id).Result.RequiresManualRecovery, Is.True);
            }
        }

        [Test]
        public void NewAttemptReleasesSupersededRetryContextButPreservesCompletion()
        {
            var manager = new CloudTransferManager(1);
            var executor = new ImmediateSuccessExecutor(manager);
            var settings = new PersonalCloudLibrarySourceSettingsV3 { Enabled = true, AllowDownloads = true };
            using (var queue = new TransferQueueService(manager, executor))
            {
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", "dest",
                    "LocalFolder", false, settings, () => false);
                var completion = queue.GetCompletion(first.Id);
                Assert.That(completion.Wait(TimeSpan.FromSeconds(3)), Is.True);
                var next = queue.Retry(first.Id, settings);
                Assert.That(queue.GetCompletion(next.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(next.State, Is.EqualTo(CloudTransferState.Failed));
                Assert.That(queue.GetCompletion(first.Id), Is.SameAs(completion));

                var field = typeof(TransferQueueService).GetField("requests",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.That(field, Is.Not.Null);
                var requests = (System.Collections.IDictionary)field.GetValue(queue);
                var oldRequest = requests[first.Id];
                var currentRequest = requests[next.Id];
                Assert.That(oldRequest.GetType().GetProperty("Settings").GetValue(oldRequest), Is.Null);
                Assert.That(oldRequest.GetType().GetProperty("ExecutionAuthorized").GetValue(oldRequest), Is.Null);
                Assert.That(currentRequest.GetType().GetProperty("Settings").GetValue(currentRequest), Is.Not.Null);
                Assert.That(currentRequest.GetType().GetProperty("ExecutionAuthorized").GetValue(currentRequest), Is.Not.Null);
                Assert.That(manager.GetLatestRetryableJobForGame(first.GameId), Is.SameAs(next));
            }
        }

        [Test]
        public void HostedRetryFreshActionPreservesAttemptIdentityAndRequiresNewGuard()
        {
            var manager = new CloudTransferManager(1);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var settings = new PersonalCloudLibrarySourceSettingsV3 { Enabled = true, AllowDownloads = true };
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", "dest", "LocalFolder", false,
                    settings, () => false);
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.PrepareHostedRetry(first.Id, settings), Is.EqualTo(first.GameId));
                var retry = queue.EnqueueLocal(first.GameId, "First", "source", "dest", "LocalFolder", false,
                    settings, () => false);
                Assert.That(retry.PreviousAttemptId, Is.EqualTo(first.Id));
                Assert.That(queue.GetCompletion(retry.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(executor.ExecutedJobIds, Is.Empty);
            }
        }

        [Test]
        public void ExternalLocalFileCannotReuseDirectRetryAuthorization()
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var manager = new CloudTransferManager(1);
                var executor = new BlockingExecutor(manager);
                var settings = new PersonalCloudLibrarySourceSettingsV3
                {
                    Enabled = true, AllowDownloads = true,
                    SourceProviderType = PersonalCloudLibrarySourceSettings.LocalFileProviderType,
                    LocalLibraryRoot = Path.Combine(root, "trusted")
                };
                var source = Path.Combine(root, "external", "game.zip");
                var destination = Path.Combine(root, "cache", "game.zip");
                using (var queue = new TransferQueueService(manager, executor))
                {
                    var first = queue.EnqueueLocal(Guid.NewGuid(), "External", source, destination,
                        settings.SourceProviderType, false, settings, () => false);
                    Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.Throws<TransferRetryRefusedException>(() => queue.Retry(first.Id, settings));
                    Assert.That(manager.Jobs.Count, Is.EqualTo(1));
                    Assert.That(queue.PrepareHostedRetry(first.Id, settings), Is.EqualTo(first.GameId));
                    var fresh = queue.EnqueueLocal(first.GameId, "External", source, destination,
                        settings.SourceProviderType, false, settings, () => false);
                    Assert.That(fresh.PreviousAttemptId, Is.EqualTo(first.Id));
                    Assert.That(queue.GetCompletion(fresh.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(executor.ExecutedJobIds, Is.Empty);
                }
            }
            finally { DeleteVerifiedTestRoot(root); }
        }

        [Test]
        public void HostedRetryRefusesDifferentFreshRouteWithoutStartingTransfer()
        {
            var manager = new CloudTransferManager(1);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var settings = new PersonalCloudLibrarySourceSettingsV3 { Enabled = true, AllowDownloads = true };
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", "dest", "LocalFolder", false,
                    settings, () => false);
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                queue.PrepareHostedRetry(first.Id, settings);
                Assert.Throws<TransferRetryRefusedException>(() => queue.EnqueueLocal(
                    first.GameId, "First", "different", "dest", "LocalFolder", false, settings, () => true));
                Assert.That(manager.Jobs.Count, Is.EqualTo(1));
                Assert.That(executor.ExecutedJobIds, Is.Empty);
            }
        }

        [Test]
        public void Workers_EnforceConfiguredConcurrencyAndObserveAllJobs()
        {
            var manager = new CloudTransferManager(2);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source-1", "dest-1", "LocalFolder", false);
                var second = queue.EnqueueLocal(Guid.NewGuid(), "Second", "source-2", "dest-2", "LocalFolder", false);
                var third = queue.EnqueueLocal(Guid.NewGuid(), "Third", "source-3", "dest-3", "LocalFolder", false);

                Assert.That(executor.TwoStarted.Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(executor.StartedCount, Is.EqualTo(2));
                Assert.That(third.State, Is.EqualTo(CloudTransferState.Queued));

                executor.Release.Set();
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.GetCompletion(second.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.GetCompletion(third.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(executor.MaximumConcurrent, Is.EqualTo(2));
                Assert.That(manager.Jobs.All(job => job.State == CloudTransferState.Completed), Is.True);
            }
        }

        [Test]
        public void Cancel_QueuedJob_CompletesCancelledWithoutExecuting()
        {
            var manager = new CloudTransferManager(1);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var active = queue.EnqueueLocal(Guid.NewGuid(), "Active", "source-1", "dest-1", "LocalFolder", false);
                Assert.That(executor.OneStarted.Wait(TimeSpan.FromSeconds(3)), Is.True);
                var queued = queue.EnqueueLocal(Guid.NewGuid(), "Queued", "source-2", "dest-2", "LocalFolder", false);

                Assert.That(queue.Cancel(queued.Id), Is.True);
                executor.Release.Set();

                Assert.That(queue.GetCompletion(active.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.GetCompletion(queued.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queued.State, Is.EqualTo(CloudTransferState.Cancelled));
                Assert.That(executor.ExecutedJobIds, Does.Not.Contain(queued.Id));
            }
        }

        [Test]
        public void Cancel_QueuedJobSignalsWorkerAndCompletesWhileActiveJobRemainsBlocked()
        {
            var manager = new CloudTransferManager(1);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var active = queue.EnqueueLocal(Guid.NewGuid(), "Active", "source-1", "dest-1", "LocalFolder", false);
                Assert.That(executor.OneStarted.Wait(TimeSpan.FromSeconds(3)), Is.True);
                var queued = queue.EnqueueLocal(Guid.NewGuid(), "Queued", "source-2", "dest-2", "LocalFolder", false);

                Assert.That(queue.Cancel(queued.Id), Is.True);
                Assert.That(queue.GetCompletion(queued.Id).Wait(TimeSpan.FromSeconds(3)), Is.True,
                    "queued cancellation must not wait for the active transfer to finish");
                Assert.That(queued.State, Is.EqualTo(CloudTransferState.Cancelled));
                Assert.That(executor.ExecutedJobIds, Does.Not.Contain(queued.Id));
                Assert.That(queue.GetCompletion(active.Id).IsCompleted, Is.False);

                executor.Release.Set();
                Assert.That(queue.GetCompletion(active.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
            }
        }

        [Test]
        public void CancelAcceptedBeforeExecutorReturnsSuccess_ReportsCancelledNotInstalled()
        {
            var manager = new CloudTransferManager(1);
            var executor = new BlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var job = queue.EnqueueLocal(Guid.NewGuid(), "Race", "source", "dest", "LocalFolder", false);
                Assert.That(executor.OneStarted.Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.Cancel(job.Id), Is.True);
                executor.Release.Set();

                var result = queue.GetCompletion(job.Id).Result;
                Assert.That(job.State, Is.EqualTo(CloudTransferState.Cancelled));
                Assert.That(result.Cancelled, Is.True);
                Assert.That(result.Succeeded, Is.False,
                    "A cancelled job must never signal Playnite that installation succeeded.");
            }
        }

        [Test]
        public void CancelDuringVerification_CancelsOnceAndLeavesNoPartialOrFinalData()
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var source = Path.Combine(root, "source.bin");
                var destination = Path.Combine(root, "cache", "game.bin");
                File.WriteAllText(source, "verified content");
                var manager = new CloudTransferManager(1);
                var executor = new PhaseRaceExecutor(manager, CloudTransferState.Verifying);
                using (var queue = new TransferQueueService(manager, executor))
                {
                    var terminalCount = 0;
                    queue.JobTerminated += (sender, args) => Interlocked.Increment(ref terminalCount);
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Verify race", source, destination, "LocalFolder", false);

                    Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(executor.CancelAccepted, Is.True);
                    Assert.That(job.State, Is.EqualTo(CloudTransferState.Cancelled));
                    Assert.That(terminalCount, Is.EqualTo(1));
                    Assert.That(File.Exists(destination), Is.False);
                    Assert.That(File.Exists(TransferPartialPathPolicy.Create(destination, job.Id)), Is.False);
                }
            }
            finally
            {
                DeleteVerifiedTestRoot(root);
            }
        }

        [Test]
        public void CancelAfterFinalizationCommit_IsRejectedAndCompletesOnceWithoutCorruption()
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var source = Path.Combine(root, "source.bin");
                var destination = Path.Combine(root, "cache", "game.bin");
                File.WriteAllText(source, "committed content");
                var manager = new CloudTransferManager(1);
                var executor = new PhaseRaceExecutor(manager, CloudTransferState.Finalizing);
                using (var queue = new TransferQueueService(manager, executor))
                {
                    var terminalCount = 0;
                    queue.JobTerminated += (sender, args) => Interlocked.Increment(ref terminalCount);
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Commit race", source, destination, "LocalFolder", false);

                    var result = queue.GetCompletion(job.Id).Result;
                    Assert.That(executor.CancelAccepted, Is.False);
                    Assert.That(result.Succeeded, Is.True);
                    Assert.That(job.State, Is.EqualTo(CloudTransferState.Completed));
                    Assert.That(terminalCount, Is.EqualTo(1));
                    Assert.That(File.ReadAllText(destination), Is.EqualTo("committed content"));
                    Assert.That(File.Exists(TransferPartialPathPolicy.Create(destination, job.Id)), Is.False);
                }
            }
            finally
            {
                DeleteVerifiedTestRoot(root);
            }
        }

        [Test]
        public void CancelBetweenVerificationCheckAndCommit_IsAcceptedAndLeavesNoData()
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var source = Path.Combine(root, "source.bin");
                var destination = Path.Combine(root, "cache", "game.bin");
                File.WriteAllText(source, "race content");
                var manager = new CloudTransferManager(1);
                var executor = new PhaseRaceExecutor(
                    manager,
                    CloudTransferState.Finalizing,
                    cancelBeforePhaseTransition: true);
                using (var queue = new TransferQueueService(manager, executor))
                {
                    var terminalCount = 0;
                    queue.JobTerminated += (sender, args) => Interlocked.Increment(ref terminalCount);
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Pre-commit race", source, destination, "LocalFolder", false);

                    var result = queue.GetCompletion(job.Id).Result;
                    Assert.That(executor.CancelAccepted, Is.True);
                    Assert.That(result.Cancelled, Is.True);
                    Assert.That(job.State, Is.EqualTo(CloudTransferState.Cancelled));
                    Assert.That(terminalCount, Is.EqualTo(1));
                    Assert.That(File.Exists(destination), Is.False);
                    Assert.That(File.Exists(TransferPartialPathPolicy.Create(destination, job.Id)), Is.False);
                }
            }
            finally
            {
                DeleteVerifiedTestRoot(root);
            }
        }

        [Test]
        public void WorkerException_FailsJobAndPublishesTerminalEventExactlyOnce()
        {
            var manager = new CloudTransferManager(1);
            var executor = new ThrowingExecutor();
            using (var queue = new TransferQueueService(manager, executor))
            {
                var terminalCount = 0;
                queue.JobTerminated += (sender, args) => Interlocked.Increment(ref terminalCount);

                var job = queue.EnqueueLocal(Guid.NewGuid(), "Broken", "source", "dest", "LocalFolder", false);
                Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);

                Assert.That(job.State, Is.EqualTo(CloudTransferState.Failed));
                Assert.That(job.ErrorSummary, Does.Contain("worker exploded"));
                Assert.That(terminalCount, Is.EqualTo(1));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ContradictoryExecutorSuccessRetainsDurableRecoveryEvidence(bool terminalCancelled)
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var manager = new CloudTransferManager(1);
                var directory = Path.Combine(root, "journal");
                var journal = new TransferRecoveryJournal(directory);
                using (var queue = new TransferQueueService(manager,
                    new ContradictorySuccessExecutor(manager, terminalCancelled), journal))
                {
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Invalid result",
                        "source", Path.Combine(root, "destination"), "LocalFolder", false);
                    var task = queue.GetCompletion(job.Id);
                    Assert.That(task.Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(task.Result.Succeeded, Is.False);
                    Assert.That(task.Result.RequiresManualRecovery, Is.True);
                    Assert.That(job.RequiresManualRecovery, Is.True);
                    Assert.That(job.CanRetry, Is.False);
                    Assert.That(journal.Inspect().Records.Count, Is.EqualTo(1));
                    Assert.That(new TransferRecoveryJournal(directory).IsClearForCatalogPublication(), Is.False);
                    Assert.That(queue.Shutdown(TimeSpan.FromSeconds(3)), Is.True);
                }
            }
            finally { DeleteVerifiedTestRoot(root); }
        }

        private sealed class ContradictorySuccessExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;
            private readonly bool terminalCancelled;
            public ContradictorySuccessExecutor(CloudTransferManager manager, bool terminalCancelled)
            {
                this.manager = manager;
                this.terminalCancelled = terminalCancelled;
            }
            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                if (terminalCancelled) manager.Transition(jobId, CloudTransferState.Cancelled);
                // Otherwise deliberately leave the job Preparing. Neither
                // state is consistent with a successful provider publication.
                return CloudTransferExecutionResult.Success(1, 1);
            }
            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
                => ExecuteLocal(jobId, false);
        }

        [Test]
        public void RepeatedExecutorExceptionsDoNotExhaustWorkerPool()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new ThrowingExecutor()))
            {
                var terminalCount = 0;
                queue.JobTerminated += (sender, args) => Interlocked.Increment(ref terminalCount);
                for (var index = 0; index < 12; index++)
                {
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Broken", "source",
                        "dest-" + index, "LocalFolder", false);
                    var completion = queue.GetCompletion(job.Id);
                    Assert.That(completion.Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(completion.Result.Succeeded, Is.False);
                    Assert.That(job.State, Is.EqualTo(CloudTransferState.Failed));
                }
                Assert.That(terminalCount, Is.EqualTo(12));
                Assert.That(manager.ActiveCount, Is.Zero);
                Assert.That(manager.QueuedCount, Is.Zero);
                Assert.That(queue.Shutdown(TimeSpan.FromSeconds(3)), Is.True);
            }
        }

        [Test]
        public void TerminalSubscriberException_DoesNotFaultWorkerOrStrandLaterJob()
        {
            var manager = new CloudTransferManager(1);
            var executor = new ImmediateSuccessExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                queue.JobTerminated += (sender, args) => throw new InvalidOperationException("subscriber failed");
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source-1", "dest-1", "LocalFolder", false);
                var second = queue.EnqueueLocal(Guid.NewGuid(), "Second", "source-2", "dest-2", "LocalFolder", false);

                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.GetCompletion(second.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(first.State, Is.EqualTo(CloudTransferState.Completed));
                Assert.That(second.State, Is.EqualTo(CloudTransferState.Completed));
            }
        }

        [Test]
        public void Retry_SuppressesDuplicateActiveAttemptAndIsQueueOwned()
        {
            var manager = new CloudTransferManager(1);
            var executor = new FailThenBlockExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var failed = queue.EnqueueLocal(Guid.NewGuid(), "Retry", "source", "dest", "LocalFolder", false);
                Assert.That(queue.GetCompletion(failed.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(failed.State, Is.EqualTo(CloudTransferState.Failed));

                var retry = queue.Retry(failed.Id);
                Assert.That(executor.RetryStarted.Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.Throws<InvalidOperationException>(() => queue.Retry(failed.Id));

                executor.Release.Set();
                Assert.That(queue.GetCompletion(retry.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(retry.State, Is.EqualTo(CloudTransferState.Completed));
                Assert.That(retry.PreviousAttemptId, Is.EqualTo(failed.Id));
            }
        }

        [Test]
        public void DifferentGamesCannotReserveOverlappingDestinations()
        {
            var manager = new CloudTransferManager(1);
            var executor = new CancellationAwareExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pcls-overlap-fixture");
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", root, "LocalFolder", true);
                Assert.Throws<TransferRetryRefusedException>(() =>
                    queue.EnqueueLocal(Guid.NewGuid(), "Second", "other",
                        System.IO.Path.Combine(root, "child.exe"), "LocalFolder", false));
                Assert.That(manager.Jobs.Count, Is.EqualTo(1));
                queue.Cancel(first.Id);
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
            }
        }

        [Test]
        public void Retry_RejectsChangedRemoteAndDisabledDownloads()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new ThrowingExecutor()))
            {
                var original = new PersonalCloudLibrarySourceSettings
                {
                    SourceProviderType = PersonalCloudLibrarySourceSettings.RcloneRemoteProviderType,
                    RcloneRemoteName = "original", LocalCacheFolder = "cache"
                };
                var job = queue.EnqueueRclone(Guid.NewGuid(), "Game", "source", "dest",
                    original.SourceProviderType, false, original);
                Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                // Mutating the caller's object cannot change the saved identity.
                original.RcloneRemoteName = "replacement";
                Assert.Throws<TransferRetryRefusedException>(() => queue.Retry(job.Id, original));
                original.RcloneRemoteName = "original";
                original.AllowDownloads = false;
                Assert.Throws<TransferRetryRefusedException>(() => queue.Retry(job.Id, original));
                Assert.That(manager.Jobs.Count, Is.EqualTo(1));
            }
        }

        [Test]
        public void RecoveryRequired_BlocksRetryAndNewAttempt()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new RecoveryRequiredExecutor()))
            {
                var game = Guid.NewGuid();
                var job = queue.EnqueueLocal(game, "Game", "source", "dest", "LocalFolder", false);
                Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(job.RequiresManualRecovery, Is.True);
                Assert.That(job.CanRetry, Is.False);
                Assert.That(manager.GetLatestRetryableJobForGame(game), Is.Null);
                Assert.That(manager.GetReservationSnapshot(), Does.Contain(job));
                Assert.Throws<TransferRetryRefusedException>(() => queue.Retry(job.Id));
                Assert.Throws<TransferRetryRefusedException>(() =>
                    queue.EnqueueLocal(game, "Game", "source", "dest", "LocalFolder", false));
                Assert.That(manager.Jobs.Count, Is.EqualTo(1));
            }
        }

        private sealed class RecoveryRequiredExecutor : ICloudTransferExecutor
        {
            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
                => CloudTransferExecutionResult.Failure("unconfirmed exit", requiresManualRecovery: true);
            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
                => ExecuteLocal(jobId, false);
        }

        [Test]
        public void ManagerQuarantineOverridesOrdinaryExecutorFailureAndRetainsJournal()
        {
            var root = CreateVerifiedTestRoot();
            try
            {
                var manager = new CloudTransferManager(1);
                var directory = Path.Combine(root, "journal");
                var journal = new TransferRecoveryJournal(directory);
                using (var queue = new TransferQueueService(manager, new QuarantiningExecutor(manager), journal))
                {
                    var job = queue.EnqueueLocal(Guid.NewGuid(), "Quarantined",
                        "source", Path.Combine(root, "destination"), "LocalFolder", false);
                    var task = queue.GetCompletion(job.Id);
                    Assert.That(task.Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(task.Result.Succeeded, Is.False);
                    Assert.That(task.Result.RequiresManualRecovery, Is.True);
                    Assert.That(job.RequiresManualRecovery, Is.True);
                    Assert.That(job.CanRetry, Is.False);
                    var restarted = new TransferRecoveryJournal(directory);
                    Assert.That(restarted.Inspect().Records.Count, Is.EqualTo(1));
                    Assert.That(restarted.IsClearForCatalogPublication(), Is.False);
                    Assert.That(queue.Shutdown(TimeSpan.FromSeconds(3)), Is.True);
                }
            }
            finally { DeleteVerifiedTestRoot(root); }
        }

        private sealed class QuarantiningExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;
            public QuarantiningExecutor(CloudTransferManager manager) { this.manager = manager; }
            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                var method = typeof(CloudTransferManager).GetMethod("MarkRequiresManualRecovery",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (method == null) throw new InvalidOperationException("Missing manager quarantine contract.");
                method.Invoke(manager, new object[] { jobId });
                return CloudTransferExecutionResult.Failure("ordinary failure");
            }
            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
                => ExecuteLocal(jobId, false);
        }

        [Test]
        public void Shutdown_IsBoundedIdempotentCancelsActiveAndRejectsNewWork()
        {
            var manager = new CloudTransferManager(1);
            var executor = new CancellationAwareExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var job = queue.EnqueueLocal(Guid.NewGuid(), "Active", "source", "dest", "LocalFolder", false);
                Assert.That(executor.Started.Wait(TimeSpan.FromSeconds(3)), Is.True);

                Assert.That(queue.Shutdown(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.Shutdown(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(job.State, Is.EqualTo(CloudTransferState.Cancelled));
                Assert.Throws<InvalidOperationException>(() =>
                    queue.EnqueueLocal(Guid.NewGuid(), "Late", "source", "dest", "LocalFolder", false));
            }
        }

        [Test]
        public void DisposeRejectsLateCancellationAndConcurrencyUpdatesWithoutFault()
        {
            var manager = new CloudTransferManager(1);
            var queue = new TransferQueueService(manager, new ImmediateSuccessExecutor(manager));
            var job = queue.EnqueueLocal(Guid.NewGuid(), "Complete", "source", "dest", "LocalFolder", false);
            Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
            queue.Dispose();
            Assert.DoesNotThrow(() => queue.Dispose());
            Assert.That(queue.Cancel(job.Id), Is.False);
            Assert.DoesNotThrow(() => queue.SetMaxConcurrentTransfers(4));
            Assert.That(manager.MaxConcurrentTransfers, Is.EqualTo(1));
            Assert.That(queue.Shutdown(TimeSpan.FromSeconds(1)), Is.True);
        }

        [Test]
        public void ThrowingCancellationCallbackDoesNotStrandShutdown()
        {
            var manager = new CloudTransferManager(1);
            var executor = new CancellationAwareExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var job = queue.EnqueueLocal(Guid.NewGuid(), "Active", "source", "dest", "LocalFolder", false);
                Assert.That(executor.Started.Wait(TimeSpan.FromSeconds(3)), Is.True);
                using (job.CancellationToken.Register(() => { throw new InvalidOperationException("fixture callback"); }))
                {
                    Assert.That(queue.Shutdown(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(queue.GetCompletion(job.Id).IsCompleted, Is.True);
                    Assert.That(job.State, Is.EqualTo(CloudTransferState.Cancelled));
                }
            }
        }

        [Test]
        public void TerminalObserverDoesNotReleaseDestinationBeforeCompletion()
        {
            var manager = new CloudTransferManager(1);
            using (var queue = new TransferQueueService(manager, new ImmediateSuccessExecutor(manager)))
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                queue.JobTerminated += (sender, args) =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                };
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source", "dest", "LocalFolder", false);
                try
                {
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);
                    Assert.That(first.State, Is.EqualTo(CloudTransferState.Completed));
                    Assert.Throws<TransferRetryRefusedException>(() =>
                        queue.EnqueueLocal(Guid.NewGuid(), "Conflict", "source", "dest", "LocalFolder", false));
                }
                finally { release.Set(); }
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
            }
        }

        [Test]
        public void CancellationCleanupFailure_RemainsFailedInsteadOfCancelled()
        {
            var manager = new CloudTransferManager(1);
            var executor = new CancellationCleanupFailureExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var job = queue.EnqueueLocal(Guid.NewGuid(), "Locked", "source", "dest", "LocalFolder", false);
                Assert.That(executor.Started.Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(queue.Cancel(job.Id), Is.True);
                Assert.That(queue.GetCompletion(job.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);

                Assert.That(job.State, Is.EqualTo(CloudTransferState.Failed));
                Assert.That(job.ErrorSummary, Does.Contain("cleanup failed"));
            }
        }

        [Test]
        public void SetMaxConcurrentTransfers_IncreaseStartsAnotherWorkerAndDecreaseAppliesToNextClaim()
        {
            var manager = new CloudTransferManager(1);
            var executor = new SelectiveBlockingExecutor(manager);
            using (var queue = new TransferQueueService(manager, executor))
            {
                var first = queue.EnqueueLocal(Guid.NewGuid(), "First", "source-1", "dest-1", "LocalFolder", false);
                var second = queue.EnqueueLocal(Guid.NewGuid(), "Second", "source-2", "dest-2", "LocalFolder", false);
                var third = queue.EnqueueLocal(Guid.NewGuid(), "Third", "source-3", "dest-3", "LocalFolder", false);
                Assert.That(executor.WaitForStartedCount(1), Is.True);

                queue.SetMaxConcurrentTransfers(2);
                Assert.That(executor.WaitForStartedCount(2), Is.True);
                queue.SetMaxConcurrentTransfers(1);

                executor.Release(first.Id);
                Assert.That(queue.GetCompletion(first.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(executor.StartedCount, Is.EqualTo(2), "decrease must prevent a third claim while one worker remains active");

                executor.Release(second.Id);
                Assert.That(queue.GetCompletion(second.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
                Assert.That(executor.WaitForStartedCount(3), Is.True);
                executor.Release(third.Id);
                Assert.That(queue.GetCompletion(third.Id).Wait(TimeSpan.FromSeconds(3)), Is.True);
            }
        }

        private sealed class BlockingExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;
            private int active;
            private int maximum;

            public BlockingExecutor(CloudTransferManager manager)
            {
                this.manager = manager;
            }

            public ManualResetEventSlim OneStarted { get; } = new ManualResetEventSlim();
            public ManualResetEventSlim TwoStarted { get; } = new ManualResetEventSlim();
            public ManualResetEventSlim Release { get; } = new ManualResetEventSlim();
            public ConcurrentBag<Guid> ExecutedJobIds { get; } = new ConcurrentBag<Guid>();
            private int startedCount;
            public int StartedCount => startedCount;
            public int MaximumConcurrent => maximum;

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                ExecutedJobIds.Add(jobId);
                var current = Interlocked.Increment(ref active);
                Interlocked.Increment(ref startedCount);
                UpdateMaximum(current);
                OneStarted.Set();
                if (Volatile.Read(ref startedCount) >= 2)
                {
                    TwoStarted.Set();
                }

                manager.Transition(jobId, CloudTransferState.Transferring);
                Release.Wait();
                Interlocked.Decrement(ref active);
                return CloudTransferExecutionResult.Success(1, 1);
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }

            private void UpdateMaximum(int value)
            {
                int observed;
                do
                {
                    observed = maximum;
                    if (observed >= value)
                    {
                        return;
                    }
                }
                while (Interlocked.CompareExchange(ref maximum, value, observed) != observed);
            }
        }

        private sealed class ThrowingExecutor : ICloudTransferExecutor
        {
            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                throw new InvalidOperationException("worker exploded");
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private sealed class ImmediateSuccessExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;

            public ImmediateSuccessExecutor(CloudTransferManager manager)
            {
                this.manager = manager;
            }

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                manager.Transition(jobId, CloudTransferState.Transferring);
                return CloudTransferExecutionResult.Success(1, 1);
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private sealed class FailThenBlockExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;
            private int calls;

            public FailThenBlockExecutor(CloudTransferManager manager)
            {
                this.manager = manager;
            }

            public ManualResetEventSlim RetryStarted { get; } = new ManualResetEventSlim();
            public ManualResetEventSlim Release { get; } = new ManualResetEventSlim();

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                manager.Transition(jobId, CloudTransferState.Transferring);
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return CloudTransferExecutionResult.Failure("first attempt failed");
                }

                RetryStarted.Set();
                Release.Wait();
                return CloudTransferExecutionResult.Success(1, 1);
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private sealed class CancellationAwareExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;

            public CancellationAwareExecutor(CloudTransferManager manager)
            {
                this.manager = manager;
            }

            public ManualResetEventSlim Started { get; } = new ManualResetEventSlim();

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                var job = manager.GetJob(jobId);
                manager.Transition(jobId, CloudTransferState.Transferring);
                Started.Set();
                job.CancellationToken.WaitHandle.WaitOne();
                return CloudTransferExecutionResult.CancelledResult();
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private sealed class SelectiveBlockingExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;
            private readonly ConcurrentDictionary<Guid, ManualResetEventSlim> releases =
                new ConcurrentDictionary<Guid, ManualResetEventSlim>();
            private readonly ConcurrentDictionary<int, ManualResetEventSlim> startedSignals =
                new ConcurrentDictionary<int, ManualResetEventSlim>();
            private int startedCount;

            public SelectiveBlockingExecutor(CloudTransferManager manager)
            {
                this.manager = manager;
            }

            public int StartedCount => Volatile.Read(ref startedCount);

            public bool WaitForStartedCount(int count)
            {
                var started = startedSignals.GetOrAdd(count, _ => new ManualResetEventSlim());
                if (StartedCount >= count)
                {
                    return true;
                }

                return started.Wait(TimeSpan.FromSeconds(3));
            }

            public void Release(Guid jobId)
            {
                releases.GetOrAdd(jobId, _ => new ManualResetEventSlim()).Set();
            }

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                manager.Transition(jobId, CloudTransferState.Transferring);
                var count = Interlocked.Increment(ref startedCount);
                ManualResetEventSlim started;
                if (startedSignals.TryGetValue(count, out started))
                {
                    started.Set();
                }
                releases.GetOrAdd(jobId, _ => new ManualResetEventSlim()).Wait();
                return CloudTransferExecutionResult.Success(1, 1);
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private sealed class CancellationCleanupFailureExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;

            public CancellationCleanupFailureExecutor(CloudTransferManager manager)
            {
                this.manager = manager;
            }

            public ManualResetEventSlim Started { get; } = new ManualResetEventSlim();

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                var job = manager.GetJob(jobId);
                manager.Transition(jobId, CloudTransferState.Transferring);
                Started.Set();
                job.CancellationToken.WaitHandle.WaitOne();
                return CloudTransferExecutionResult.Failure("cleanup failed");
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private sealed class PhaseRaceExecutor : ICloudTransferExecutor
        {
            private readonly CloudTransferManager manager;
            private readonly CloudTransferState cancelAt;
            private readonly bool cancelBeforePhaseTransition;

            public PhaseRaceExecutor(
                CloudTransferManager manager,
                CloudTransferState cancelAt,
                bool cancelBeforePhaseTransition = false)
            {
                this.manager = manager;
                this.cancelAt = cancelAt;
                this.cancelBeforePhaseTransition = cancelBeforePhaseTransition;
            }

            public bool CancelAccepted { get; private set; }

            public CloudTransferExecutionResult ExecuteLocal(Guid jobId, bool isDirectory)
            {
                var job = manager.GetJob(jobId);
                manager.Transition(jobId, CloudTransferState.Transferring);
                return new LocalTransferAdapter(4096).CopyFile(
                    job.Source,
                    job.Destination,
                    job.Id,
                    job.CancellationToken,
                    null,
                    phase =>
                    {
                        if (phase == cancelAt && cancelBeforePhaseTransition)
                        {
                            CancelAccepted = manager.Cancel(jobId);
                        }

                        manager.Transition(jobId, phase);
                        if (phase == cancelAt && !cancelBeforePhaseTransition)
                        {
                            CancelAccepted = manager.Cancel(jobId);
                        }
                    });
            }

            public CloudTransferExecutionResult ExecuteRclone(Guid jobId, PersonalCloudLibrarySourceSettings settings)
            {
                return ExecuteLocal(jobId, false);
            }
        }

        private static string CreateVerifiedTestRoot()
        {
            var parent = Path.Combine(Path.GetTempPath(), "PCLS-TransferQueueRaceTests");
            var root = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Assert.That(Path.GetFileName(root).Length, Is.EqualTo(32));
            Assert.That(Path.GetFullPath(root).StartsWith(Path.GetFullPath(parent) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase), Is.True);
            return root;
        }

        private static void DeleteVerifiedTestRoot(string root)
        {
            var parent = Path.Combine(Path.GetTempPath(), "PCLS-TransferQueueRaceTests");
            var fullRoot = Path.GetFullPath(root);
            if (!fullRoot.StartsWith(Path.GetFullPath(parent) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || Path.GetFileName(fullRoot).Length != 32)
            {
                throw new InvalidOperationException("Refusing to delete an unverified transfer test root.");
            }

            if (Directory.Exists(fullRoot))
            {
                Directory.Delete(fullRoot, true);
            }
        }
    }
}
