#nullable enable

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using UniTaskPlus.Internal;
using UnityEngine.Assertions;

namespace UniTaskPlus
{
    /// <summary>
    /// A <see cref="SemaphoreSlim"/>-like semaphore for Unity's main thread.
    /// </summary>
    /// <remarks>
    /// Access the semaphore, dispose its handles and cancel its tokens on the main thread.
    /// Release and cancellation can run waiting continuations inline. Timeouts use game time.
    /// </remarks>
    /// <example>
    /// <code>
    /// <![CDATA[
    /// using System;
    /// using Cysharp.Threading.Tasks;
    /// using UniTaskPlus;
    /// using UnityEngine;
    ///
    /// public class SemaphoreExample : MonoBehaviour
    /// {
    ///     private async UniTaskVoid Start()
    ///     {
    ///         // Semaphore that allows a maximum of 2 concurrent operations
    ///         var semaphore = new UniTaskSemaphore(2, 2);
    ///
    ///         // Start 5 workers in parallel, but allow a maximum of 2 concurrent executions
    ///         var tasks = new UniTask[5];
    ///         for (int i = 0; i < 5; i++)
    ///         {
    ///             int idx = i;
    ///             tasks[i] = WorkerAsync(idx, semaphore);
    ///         }
    ///
    ///         await UniTask.WhenAll(tasks);
    ///     }
    ///
    ///     private async UniTask WorkerAsync(int id, UniTaskSemaphore sem)
    ///     {
    ///         // Await the slot, then use the handle to release it when the scope ends.
    ///         using (await sem.WaitScopeAsync())
    ///         {
    ///             Debug.Log($"Start {id}");
    ///             await UniTask.Delay(TimeSpan.FromSeconds(1));
    ///             Debug.Log($"End {id}");
    ///         }
    ///     }
    /// }
    /// ]]>
    /// </code>
    /// </example>
    [DebuggerDisplay("Current Count = {CurrentCount}")]
    public class UniTaskSemaphore : IDisposable
    {
        private const long MaxTimerMilliseconds = uint.MaxValue - 1L;

        /// <summary>
        /// The number of remaining tasks that can pass through (available slots).
        /// </summary>
        /// <seealso cref="SemaphoreSlim.CurrentCount"/>
        public uint CurrentCount { get; private set; }

        private readonly uint _maxCount;
        private bool _disposed;
        private UniTaskNode? _asyncHead;
        private UniTaskNode? _asyncTail;

        /// <summary>
        /// Initialize a new instance of the <see cref="UniTaskSemaphore"/> class.
        /// </summary>
        /// <param name="initialCount">The initial number of tasks allowed to proceed simultaneously.</param>
        /// <param name="maxCount">The maximum number of tasks allowed to proceed simultaneously.</param>
        /// <exception cref="ArgumentOutOfRangeException">initialCount is greater than maxCount, or maxCount is 0.</exception>
        /// <seealso cref="SemaphoreSlim(int)"/>
        /// <seealso cref="SemaphoreSlim(int,int)"/>
        public UniTaskSemaphore(uint initialCount, uint maxCount = uint.MaxValue)
        {
            if (initialCount > maxCount)
            {
                throw new ArgumentOutOfRangeException(nameof(initialCount), initialCount, "The initialCount argument must be non-negative and less than or equal to the maximumCount.");
            }

            if (maxCount == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCount), maxCount, "The maximumCount argument must be a positive number. If a maximum is not required, use the constructor without a maxCount parameter.");
            }

            CurrentCount = initialCount;
            _maxCount = maxCount;
        }

        /// <summary>
        /// Asynchronously waits for the semaphore.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that represents the asynchronous wait operation.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public UniTask WaitAsync(in CancellationToken cancellationToken = default)
        {
            return WaitCoreAsync(Timeout.Infinite, cancellationToken).AsUniTask();
        }

        /// <summary>
        /// Asynchronously waits for the semaphore and gets a release handle.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>An awaitable that yields a release handle when the semaphore is acquired. Await it only once.</returns>
        /// <exception cref="ObjectDisposedException">The semaphore has been disposed.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ScopeAwaitable WaitScopeAsync(CancellationToken cancellationToken = default) =>
            new(this, WaitCoreAsync(Timeout.Infinite, cancellationToken));

        /// <summary>
        /// Asynchronously waits for the semaphore with timeout.
        /// </summary>
        /// <param name="timeout">The timeout duration.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that returns true if the semaphore was acquired successfully, false if it timed out.</returns>
        /// <exception cref="ArgumentOutOfRangeException">timeout is outside the valid range.</exception>
        public UniTask<bool> WaitAsync(in TimeSpan timeout, in CancellationToken cancellationToken = default)
        {
            var totalMilliseconds = (long)timeout.TotalMilliseconds;
            if (totalMilliseconds < Timeout.Infinite)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be non-negative or -1 milliseconds for an infinite wait.");
            }

            return WaitCoreAsync(totalMilliseconds, cancellationToken);
        }

        /// <summary>
        /// Asynchronously waits for the semaphore with timeout in milliseconds.
        /// </summary>
        /// <param name="millisecondsTimeout">The timeout in milliseconds.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that returns true if the semaphore was acquired successfully, false if it timed out.</returns>
        /// <exception cref="ObjectDisposedException">The semaphore has been disposed.</exception>
        /// <exception cref="ArgumentOutOfRangeException">millisecondsTimeout is outside the valid range.</exception>
        public UniTask<bool> WaitAsync(in int millisecondsTimeout, in CancellationToken cancellationToken = default)
        {
            if (millisecondsTimeout < Timeout.Infinite)
            {
                throw new ArgumentOutOfRangeException(nameof(millisecondsTimeout), millisecondsTimeout, "The timeout must be non-negative or -1 for an infinite wait.");
            }

            return WaitCoreAsync(millisecondsTimeout, cancellationToken);
        }

        private UniTask<bool> WaitCoreAsync(long millisecondsTimeout, CancellationToken cancellationToken)
        {
            CheckDispose();
            if (cancellationToken.IsCancellationRequested)
            {
                return UniTask.FromCanceled<bool>(cancellationToken);
            }

            if (CurrentCount > 0)
            {
                CurrentCount--;
                return UniTask.FromResult(true);
            }

            if (millisecondsTimeout == 0)
            {
                return UniTask.FromResult(false);
            }

            // Task.WaitAsync validates the timer range only when a timer is needed.
            if (millisecondsTimeout > MaxTimerMilliseconds)
            {
                return UniTask.FromException<bool>(new ArgumentOutOfRangeException(
                    "timeout", $"A finite timer cannot exceed {MaxTimerMilliseconds} milliseconds."));
            }

            var node = UniTaskNode.Create();
            // Registration can fail (e.g. if the timeout PlayerLoop timing is unavailable).
            // On the main thread nobody can release a permit before the waiter is linked.
            var wait = node.WaitAsync(this, millisecondsTimeout, cancellationToken);
            if (_asyncHead == null)
            {
                Assert.IsTrue(_asyncTail == null, "If head is null, so too should be tail");
                _asyncHead = node;
                _asyncTail = node;
            }
            else
            {
                Assert.IsFalse(_asyncTail == null, "If head is not null, neither should be tail");
                _asyncTail!.Next = node;
                node.Prev = _asyncTail;
                _asyncTail = node;
            }

            return wait;
        }

        internal void RemoveAsyncWaiter(UniTaskNode node)
        {
            if (node.Next != null)
            {
                node.Next.Prev = node.Prev;
            }
            if (node.Prev != null)
            {
                node.Prev.Next = node.Next;
            }
            if (_asyncHead == node)
            {
                _asyncHead = node.Next;
            }
            if (_asyncTail == node)
            {
                _asyncTail = node.Prev;
            }
            Assert.IsTrue((_asyncHead, _asyncTail) is (null, null) or (not null, not null), "Head is null iff tail is null");

            node.Next = node.Prev = null;
            node.UnregisterCancellation();
        }

        /// <summary>
        /// Releases the semaphore.
        /// </summary>
        /// <param name="releaseCount">The number of semaphore slots to release.</param>
        /// <returns>The previous count.</returns>
        /// <exception cref="ObjectDisposedException">The semaphore has been disposed.</exception>
        /// <exception cref="ArgumentOutOfRangeException">releaseCount is less than 1.</exception>
        /// <exception cref="SemaphoreFullException">The semaphore is already at maximum capacity.</exception>
        public uint Release(uint releaseCount = 1)
        {
            CheckDispose();
            if (releaseCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(releaseCount), releaseCount, "The releaseCount argument must be greater than zero.");
            }
            var previousCount = CurrentCount;
            if (_maxCount - previousCount < releaseCount)
            {
                throw new SemaphoreFullException();
            }

            // Commit the entire grant before running even the first continuation: it may call
            // WaitAsync, Release or Cancel inline and can immediately reuse its own pooled node.
            var granted = _asyncHead;
            var available = previousCount + releaseCount;
            UniTaskNode? last = null;
            while (available > 0 && _asyncHead != null)
            {
                var waiter = _asyncHead;
                RemoveAsyncWaiter(waiter);
                if (last != null)
                {
                    last.Next = waiter;
                }
                last = waiter;
                available--;
            }
            CurrentCount = available;

            while (granted != null)
            {
                var next = granted.Next;
                granted.Next = null;
                granted.SetAcquired();
                granted = next;
            }
            return previousCount;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the semaphore's resources. Overrides should call the base implementation.
        /// </summary>
        /// <param name="disposing">True for explicit disposal; false to release only unmanaged resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                _asyncHead = null;
                _asyncTail = null;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CheckDispose()
        {
            if (_disposed)
            {
                ThrowObjectDisposed(this);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            static void ThrowObjectDisposed(UniTaskSemaphore semaphore) =>
                throw new ObjectDisposedException(semaphore.GetType().FullName);
        }

        /// <summary>
        /// A wait for a semaphore slot that yields a <see cref="Handle"/> when awaited.
        /// </summary>
        public readonly struct ScopeAwaitable
        {
            private readonly Awaiter _awaiter;

            internal ScopeAwaitable(UniTaskSemaphore semaphore, UniTask<bool> wait) =>
                _awaiter = new Awaiter(semaphore, wait.GetAwaiter());

            /// <summary>Gets the awaiter for this wait.</summary>
            public Awaiter GetAwaiter() => _awaiter;

            /// <summary>Awaits the underlying wait and returns a release handle on success.</summary>
            public readonly struct Awaiter : ICriticalNotifyCompletion
            {
                private readonly UniTaskSemaphore _semaphore;
                private readonly UniTask<bool>.Awaiter _waitAwaiter;

                internal Awaiter(UniTaskSemaphore semaphore, UniTask<bool>.Awaiter waitAwaiter)
                {
                    _semaphore = semaphore;
                    _waitAwaiter = waitAwaiter;
                }

                /// <summary>Whether the wait has completed.</summary>
                public bool IsCompleted => _waitAwaiter.IsCompleted;

                /// <summary>Gets the release handle or propagates the wait's exception.</summary>
                public Handle GetResult()
                {
                    _ = _waitAwaiter.GetResult();
                    return new Handle(_semaphore);
                }

                /// <inheritdoc/>
                public void OnCompleted(Action continuation) => _waitAwaiter.OnCompleted(continuation);

                /// <inheritdoc/>
                public void UnsafeOnCompleted(Action continuation) => _waitAwaiter.UnsafeOnCompleted(continuation);
            }
        }

        /// <summary>
        /// Release handle for the semaphore.
        /// </summary>
        public readonly struct Handle : IDisposable
        {
            private readonly UniTaskSemaphore _semaphore;

            internal Handle(UniTaskSemaphore semaphore) => _semaphore = semaphore;

            void IDisposable.Dispose() => _semaphore.Release();
        }
    }
}