#if !NET5_0_OR_GREATER
#nullable enable

using System.Runtime.CompilerServices;
using Cysharp.Threading.Tasks;

namespace System.Threading
{
    internal static class CancellationTokenExtensions
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static CancellationTokenRegistration UnsafeRegister(this CancellationToken cancellationToken, Action<object?> callback, object? state)
        {
            return cancellationToken.RegisterWithoutCaptureExecutionContext(callback, state);
        }
    }
}

#endif