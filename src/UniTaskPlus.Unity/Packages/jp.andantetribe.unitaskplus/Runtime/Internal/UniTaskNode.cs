#nullable enable

using System;
using System.Diagnostics;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace UniTaskPlus.Internal
{
    /// <summary>
    /// A single semaphore wait, pooled after its result is consumed.
    /// </summary>
    internal sealed class UniTaskNode : IUniTaskSource<bool>, ITaskPoolNode<UniTaskNode>
    {
        private static TaskPool<UniTaskNode> s_pool;
        private static readonly Action<object?> s_cancelOrTimeout = static state => ((UniTaskNode)state!).CancelOrTimeout();
        private UniTaskNode? _poolNextNode;
        ref UniTaskNode ITaskPoolNode<UniTaskNode>.NextNode => ref _poolNextNode!;

        private UniTaskSemaphore? _semaphore;
        private CancellationToken _cancellationToken;
        private TimeoutController? _timeoutController;
        private CancellationTokenRegistration _timeoutRegistration;
        private CancellationTokenRegistration _externalCancellationRegistration;

        private UniTaskCompletionSourceCore<bool> _core;

        public UniTaskNode? Prev { get; set; }
        public UniTaskNode? Next { get; set; }

        static UniTaskNode() => TaskPool.RegisterSizeGetter(typeof(UniTaskNode), static () => s_pool.Size);

        private UniTaskNode()
        {
        }

        [DebuggerHidden]
        public static UniTaskNode Create()
        {
            if (!s_pool.TryPop(out var result))
            {
                result = new UniTaskNode();
            }
            TaskTracker.TrackActiveTask(result, 2);
            return result;
        }

        public UniTask<bool> WaitAsync(UniTaskSemaphore semaphore, long millisecondsTimeout, CancellationToken cancellationToken)
        {
            var wait = new UniTask<bool>(this, _core.Version);
            if (millisecondsTimeout == Timeout.Infinite && !cancellationToken.CanBeCanceled)
            {
                return wait;
            }

            _semaphore = semaphore;
            _cancellationToken = cancellationToken;
            if (millisecondsTimeout != Timeout.Infinite)
            {
                _timeoutController ??= new TimeoutController();
                var timeoutToken = _timeoutController.Timeout(TimeSpan.FromMilliseconds(millisecondsTimeout));
                _timeoutRegistration = timeoutToken.UnsafeRegister(s_cancelOrTimeout, this);
            }
            if (cancellationToken.CanBeCanceled)
            {
                _externalCancellationRegistration = cancellationToken.UnsafeRegister(s_cancelOrTimeout, this);
            }
            return wait;
        }

        private void CancelOrTimeout()
        {
            var token = _cancellationToken;
            _semaphore!.RemoveAsyncWaiter(this);
            if (token.IsCancellationRequested)
            {
                _ = _core.TrySetCanceled(token);
            }
            else
            {
                _ = _core.TrySetResult(false);
            }
        }

        // Unregister before any continuation can reenter and cancel a waiter already granted a permit.
        public void UnregisterCancellation()
        {
            if (_semaphore == null)
            {
                return;
            }
            _externalCancellationRegistration.Dispose();
            _externalCancellationRegistration = default;
            _cancellationToken = default;
            _timeoutRegistration.Dispose();
            _timeoutRegistration = default;
            _timeoutController?.Reset();
            _semaphore = null;
        }

        [DebuggerHidden]
        public void SetAcquired() => _core.TrySetResult(true);

        [DebuggerHidden]
        public bool GetResult(short token)
        {
            bool result;
            try
            {
                result = _core.GetResult(token);
            }
            catch (OperationCanceledException)
            {
                ReturnToPool();
                throw;
            }
            ReturnToPool();
            return result;
        }

        [DebuggerHidden]
        void IUniTaskSource.GetResult(short token)
        {
            _ = GetResult(token);
        }

        [DebuggerHidden]
        public UniTaskStatus GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        [DebuggerHidden]
        public UniTaskStatus UnsafeGetStatus()
        {
            return _core.UnsafeGetStatus();
        }

        [DebuggerHidden]
        public void OnCompleted(Action<object> continuation, object state, short token)
        {
            _core.OnCompleted(continuation, state, token);
        }

        [DebuggerHidden]
        private void ReturnToPool()
        {
            TaskTracker.RemoveTracking(this);
            _core.Reset();
            _ = s_pool.TryPush(this);
        }
    }
}