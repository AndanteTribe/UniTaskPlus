#nullable enable

using System;
using NUnit.Framework;

namespace UniTaskPlus.Tests.Editor
{
    public class UniTaskSemaphoreEditorTests
    {
        [Test]
        public void ReleaseAfterDisposeOutsidePlayModeThrows()
        {
            Assert.That(UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode, Is.False);

            var sem = new UniTaskSemaphore(0, 2);
            sem.Dispose();

            Assert.Throws<ObjectDisposedException>(() => sem.Release());
            Assert.That(sem.CurrentCount, Is.EqualTo(0u));
        }
    }
}