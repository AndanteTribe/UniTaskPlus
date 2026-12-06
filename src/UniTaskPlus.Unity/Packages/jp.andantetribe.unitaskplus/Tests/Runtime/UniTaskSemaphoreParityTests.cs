#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace UniTaskPlus.Tests.Runtime
{
    public class UniTaskSemaphoreParityTests
    {
        public enum QueuePosition { Only, Head, Middle, Tail }

        private static readonly QueuePosition[] s_positions =
            { QueuePosition.Only, QueuePosition.Head, QueuePosition.Middle, QueuePosition.Tail };

        [UnityTest]
        public IEnumerator QueuedCancellation([ValueSource(nameof(s_positions))] QueuePosition position) =>
            UniTask.ToCoroutine(() => CompareRemoval(position, cancel: true));

        [UnityTest]
        public IEnumerator QueuedTimeout([ValueSource(nameof(s_positions))] QueuePosition position) =>
            UniTask.ToCoroutine(() => CompareRemoval(position, cancel: false));

        private static async UniTask CompareRemoval(QueuePosition position, bool cancel)
        {
            using var reference = new SemaphoreSlim(0, 2);
            using var actual = new UniTaskSemaphore(0, 2);
            using var cts = new CancellationTokenSource();
            var referenceSurvivors = new List<Task>();
            var actualSurvivors = new List<Task>();

            void QueueSurvivor()
            {
                referenceSurvivors.Add(reference.WaitAsync());
                actualSurvivors.Add(actual.WaitAsync().AsTask());
            }

            if (position is QueuePosition.Middle or QueuePosition.Tail)
            {
                QueueSurvivor();
            }

            var timeout = TimeSpan.FromMilliseconds(30);
            var referenceWait = cancel
                ? Acquired(reference.WaitAsync(cts.Token))
                : reference.WaitAsync(timeout);
            var actualWait = cancel
                ? Acquired(actual.WaitAsync(cts.Token).AsTask())
                : actual.WaitAsync(timeout).AsTask();

            if (position is QueuePosition.Middle or QueuePosition.Head)
            {
                QueueSurvivor();
            }
            if (cancel)
            {
                cts.Cancel();
            }

            await WaitForCompletion(referenceWait);
            await WaitForCompletion(actualWait);
            var expectedOutcome = WaitOutcome(() => referenceWait.GetAwaiter().GetResult());
            var actualOutcome = WaitOutcome(() => actualWait.GetAwaiter().GetResult());

            var permits = Math.Max(1, referenceSurvivors.Count);
            var previous = reference.Release(permits);
            var actualPrevious = actual.Release((uint)permits);
            var survivors = Task.WhenAll(actualSurvivors);
            var expectedSurvivors = Task.WhenAll(referenceSurvivors);
            await WaitForCompletion(expectedSurvivors);
            expectedSurvivors.GetAwaiter().GetResult();

            await WaitUntilSettledOrDeadline(survivors);
            Assert.That((actualOutcome, survivors.Status, (int)actualPrevious, (int)actual.CurrentCount),
                Is.EqualTo((expectedOutcome, expectedSurvivors.Status, previous, reference.CurrentCount)),
                "Removed wait (acquired, exception, token), remaining waits, Release return value, CurrentCount");
        }

        private static async Task<bool> Acquired(Task wait)
        {
            await wait;
            return true;
        }

        // Compare the public result, not the scheduling of continuations or the Task adapter's status.
        private static (bool? acquired, Type? exception, CancellationToken token) WaitOutcome(Func<bool> result)
        {
            try
            {
                return (result(), null, default);
            }
            catch (OperationCanceledException ex)
            {
                return (null, typeof(OperationCanceledException), ex.CancellationToken);
            }
            catch (Exception ex)
            {
                return (null, ex.GetType(), default);
            }
        }

        private static async UniTask WaitUntilSettledOrDeadline(Task task)
        {
            var elapsed = Stopwatch.StartNew();
            while (!task.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(3))
            {
                await UniTask.NextFrame();
            }
        }

        private static async UniTask WaitForCompletion(Task task)
        {
            await WaitUntilSettledOrDeadline(task);
            Assert.That(task.IsCompleted, Is.True, "Wait did not complete within the real-time test deadline.");
        }

        [TestCase(0, 0, false)]
        [TestCase(0, 1, false)]
        [TestCase(0, 1, true)]
        [TestCase(-1, 1, true)]
        [TestCase(-2, 1, true)]
        [TestCase(int.MaxValue, 1, false)]
        public void ImmediateWait(int milliseconds, int available, bool preCanceled)
        {
            using var reference = new SemaphoreSlim(available, 1);
            using var actual = new UniTaskSemaphore((uint)available, 1);
            var token = new CancellationToken(preCanceled);

            var expected = WaitOutcome(() => reference.WaitAsync(milliseconds, token).GetAwaiter().GetResult());
            Assert.That(WaitOutcome(() => actual.WaitAsync(milliseconds, token).GetAwaiter().GetResult()), Is.EqualTo(expected));
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount));
        }

        [TestCase(-20000L)]
        [TestCase(-19999L)]
        [TestCase(-1L)]
        [TestCase(9999L)]
        [TestCase(21474836479999L)]
        public void TimeSpanWaitUsesWholeMilliseconds(long ticks)
        {
            using var reference = new SemaphoreSlim(1, 1);
            using var actual = new UniTaskSemaphore(1, 1);
            var timeout = TimeSpan.FromTicks(ticks);

            var expected = WaitOutcome(() => reference.WaitAsync(timeout).GetAwaiter().GetResult());
            Assert.That(WaitOutcome(() => actual.WaitAsync(timeout).GetAwaiter().GetResult()), Is.EqualTo(expected));
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount));
        }

        // Unity's Mono uses the older Int32 TimeSpan ceiling; these boundaries are from .NET 11.
        [TestCase(2147483648L)]
        [TestCase(4294967294L)]
        public void LongTimerWaitAcquiresOnRelease(long milliseconds)
        {
            using var sem = new UniTaskSemaphore(0, 1);
            var wait = sem.WaitAsync(TimeSpan.FromMilliseconds(milliseconds));
            Assert.That(wait.Status, Is.EqualTo(UniTaskStatus.Pending));
            _ = sem.Release();
            Assert.That(wait.GetAwaiter().GetResult(), Is.True);
        }

        [Test]
        public void UnsupportedTimerFaultsOnlyWhenItIsNeeded()
        {
            using var sem = new UniTaskSemaphore(0, 1);
            var timeout = TimeSpan.FromMilliseconds(uint.MaxValue);
            var canceled = sem.WaitAsync(timeout, new CancellationToken(true));
            Assert.That(canceled.Status, Is.EqualTo(UniTaskStatus.Canceled));
            Assert.Catch<OperationCanceledException>(() => canceled.GetAwaiter().GetResult());

            var fault = sem.WaitAsync(timeout);
            Assert.That(fault.Status, Is.EqualTo(UniTaskStatus.Faulted));
            Assert.Throws<ArgumentOutOfRangeException>(() => fault.GetAwaiter().GetResult());
            _ = sem.Release();
            Assert.That(sem.WaitAsync(timeout).GetAwaiter().GetResult(), Is.True);
        }

        [Test]
        public void DisposedSemaphoreUsesNet11ArgumentValidationOrder()
        {
            var sem = new UniTaskSemaphore(1, 1);
            sem.Dispose();
            var canceled = new CancellationToken(true);
            Assert.Throws<ArgumentOutOfRangeException>(() => sem.WaitAsync(-2, canceled));
            Assert.Throws<ArgumentOutOfRangeException>(() => sem.WaitAsync(TimeSpan.FromMilliseconds(-2), canceled));
            Assert.Throws<ObjectDisposedException>(() => sem.WaitAsync(0, canceled));
            Assert.Throws<ObjectDisposedException>(() => sem.Release(0));
        }

        [UnityTest]
        public IEnumerator FailedBulkReleaseLeavesQueuedWaitsIntact() => UniTask.ToCoroutine(async () =>
        {
            using var reference = new SemaphoreSlim(0, 2);
            using var actual = new UniTaskSemaphore(0, 2);
            using var cts = new CancellationTokenSource();
            var expected = reference.WaitAsync(Timeout.Infinite, cts.Token);
            var wait = actual.WaitAsync(Timeout.Infinite, cts.Token).AsTask();

            Assert.Throws<SemaphoreFullException>(() => reference.Release(3));
            Assert.Throws<SemaphoreFullException>(() => actual.Release(3));
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount));
            Assert.That(actual.Release(2), Is.EqualTo(reference.Release(2)));
            cts.Cancel();
            await WaitForCompletion(expected);
            await WaitForCompletion(wait);
            Assert.That(wait.GetAwaiter().GetResult(), Is.EqualTo(expected.GetAwaiter().GetResult()));
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount));
        });

        [UnityTest]
        public IEnumerator PartialReleaseThenBulkReleaseDrainsQueue() => UniTask.ToCoroutine(async () =>
        {
            using var reference = new SemaphoreSlim(0, 2);
            using var actual = new UniTaskSemaphore(0, 2);
            var expected = new[] { reference.WaitAsync(), reference.WaitAsync(), reference.WaitAsync() };
            var waits = new[] { actual.WaitAsync().AsTask(), actual.WaitAsync().AsTask(), actual.WaitAsync().AsTask() };

            var previous = reference.Release();
            var actualPrevious = actual.Release();
            Assert.That(actualPrevious, Is.EqualTo(previous));
            await WaitForCompletion(Task.WhenAny(expected));
            await WaitForCompletion(Task.WhenAny(waits));
            Assert.That(actual.WaitAsync(0).GetAwaiter().GetResult(), Is.EqualTo(await reference.WaitAsync(0)));

            Assert.That(actual.Release(2), Is.EqualTo(reference.Release(2)));
            var expectedAll = Task.WhenAll(expected);
            var actualAll = Task.WhenAll(waits);
            await WaitForCompletion(expectedAll);
            await WaitForCompletion(actualAll);
            actualAll.GetAwaiter().GetResult();
            expectedAll.GetAwaiter().GetResult();
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount));
        });

        [UnityTest]
        public IEnumerator CancelingOneTokenRemovesEveryWaitUsingIt() => UniTask.ToCoroutine(async () =>
        {
            using var reference = new SemaphoreSlim(0, 2);
            using var actual = new UniTaskSemaphore(0, 2);
            using var cts = new CancellationTokenSource();
            var expected = new[] { reference.WaitAsync(-1, cts.Token), reference.WaitAsync(-1, cts.Token) };
            var waits = new[] { actual.WaitAsync(-1, cts.Token).AsTask(), actual.WaitAsync(-1, cts.Token).AsTask() };

            cts.Cancel();
            for (var i = 0; i < waits.Length; i++)
            {
                await WaitForCompletion(expected[i]);
                await WaitForCompletion(waits[i]);
                Assert.That(WaitOutcome(() => waits[i].GetAwaiter().GetResult()),
                    Is.EqualTo(WaitOutcome(() => expected[i].GetAwaiter().GetResult())));
            }
            Assert.That(actual.Release(2), Is.EqualTo(reference.Release(2)));
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount));
        });

        [UnityTest]
        public IEnumerator CanceledWaiterCannotTransferAPermitBetweenSemaphores() => UniTask.ToCoroutine(async () =>
        {
            using var first = new UniTaskSemaphore(0, 2);
            using var other = new UniTaskSemaphore(0, 2);
            using var cts = new CancellationTokenSource();
            var before = first.WaitAsync().AsTask();
            var canceled = first.WaitAsync(cts.Token).AsTask();
            var after = first.WaitAsync().AsTask();
            cts.Cancel();
            await WaitForCompletion(canceled);
            Assert.Catch<OperationCanceledException>(() => canceled.GetAwaiter().GetResult());

            var otherWait = other.WaitAsync().AsTask();
            var nextOtherWait = other.WaitAsync().AsTask();
            _ = first.Release(2);
            var originalWaits = Task.WhenAll(before, after);
            await WaitUntilSettledOrDeadline(originalWaits);
            Assert.That(otherWait.IsCompleted || nextOtherWait.IsCompleted, Is.False,
                $"The other semaphore has never been released; its waits are {otherWait.Status} and {nextOtherWait.Status}");
            Assert.That(originalWaits.Status, Is.EqualTo(TaskStatus.RanToCompletion));

            _ = other.Release(2);
            var otherWaits = Task.WhenAll(otherWait, nextOtherWait);
            await WaitForCompletion(otherWaits);
            otherWaits.GetAwaiter().GetResult();
        });

        [UnityTest]
        public IEnumerator WaiterCanReturnItsPermitInItsContinuation() => UniTask.ToCoroutine(async () =>
        {
            using var reference = new SemaphoreSlim(0, 1);
            using var actual = new UniTaskSemaphore(0, 1);

            async Task<int> ReferenceWorker()
            {
                await reference.WaitAsync();
                return reference.Release();
            }

            async UniTask<uint> ActualWorker()
            {
                await actual.WaitAsync();
                return actual.Release();
            }

            var expected = ReferenceWorker();
            var worker = ActualWorker().AsTask();
            Assert.That(actual.Release(), Is.EqualTo(reference.Release()));
            await WaitForCompletion(expected);
            await WaitForCompletion(worker);
            Assert.That(worker.GetAwaiter().GetResult(), Is.EqualTo(expected.GetAwaiter().GetResult()));
            Assert.That(actual.CurrentCount, Is.EqualTo(reference.CurrentCount), "Both releases have returned");
        });

        [Test]
        public void CancelThenReleaseLeavesThePermitForTheNextWait()
        {
            using var sem = new UniTaskSemaphore(0, 1);
            using var cts = new CancellationTokenSource();
            var wait = sem.WaitAsync(cts.Token);
            cts.Cancel();
            _ = sem.Release();

            Assert.That(wait.Status, Is.EqualTo(UniTaskStatus.Canceled));
            var error = Assert.Catch<OperationCanceledException>(() => wait.GetAwaiter().GetResult());
            Assert.That(error.CancellationToken, Is.EqualTo(cts.Token));
            Assert.That(sem.WaitAsync(0).GetAwaiter().GetResult(), Is.True);
            Assert.That(sem.CurrentCount, Is.Zero);
        }

        [UnityTest]
        public IEnumerator CanceledContinuationCanQueueANewWaitImmediately() => UniTask.ToCoroutine(async () =>
        {
            using var sem = new UniTaskSemaphore(0, 2);
            using var cts = new CancellationTokenSource();
            async UniTask RetryAfterCancellation()
            {
                try
                {
                    _ = await sem.WaitAsync(1000, cts.Token);
                    Assert.Fail("The first wait should have been canceled.");
                }
                catch (OperationCanceledException)
                {
                    await sem.WaitAsync();
                }
            }

            var retry = RetryAfterCancellation();
            var peer = sem.WaitAsync();
            cts.Cancel();
            _ = sem.Release();
            Assert.That(peer.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(retry.Status, Is.EqualTo(UniTaskStatus.Pending));
            _ = sem.Release();
            Assert.That(retry.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            await peer;
            await retry;
            Assert.That(sem.CurrentCount, Is.Zero);
        });

        [UnityTest]
        public IEnumerator BulkReleaseGrantsBothPermitsBeforeAWaiterCanCancelItsPeer() => UniTask.ToCoroutine(async () =>
        {
            using var sem = new UniTaskSemaphore(0, 2);
            using var cts = new CancellationTokenSource();

            async UniTask CancelPeerAfterAcquire()
            {
                await sem.WaitAsync();
                cts.Cancel();
            }

            var first = CancelPeerAfterAcquire().AsTask();
            var peer = sem.WaitAsync(cts.Token).AsTask();
            _ = sem.Release(2);

            var both = Task.WhenAll(first, peer);
            await WaitForCompletion(both);
            both.GetAwaiter().GetResult();
            Assert.That(sem.CurrentCount, Is.EqualTo(0u));
        });
    }
}