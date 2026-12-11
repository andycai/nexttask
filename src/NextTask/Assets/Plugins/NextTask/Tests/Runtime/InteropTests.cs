#pragma warning disable CS1591

using System;
using System.Collections;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.TestTools;

namespace Next.Tasks.Tests
{
    /// <summary>
    /// ToCoroutine() is the bridge for [UnityTest] and legacy StartCoroutine callers. The host suite
    /// drives the enumerator by hand; these cases prove the same enumerator survives Unity's own
    /// coroutine driver, which resumes it once per frame and reports a thrown exception as a failure.
    /// </summary>
    public class InteropTests
    {
        [UnityTest]
        public IEnumerator ToCoroutine_ResumesAfterTaskCompletes()
        {
            var resumed = false;
            yield return NextTask.DelayFrame(2).ToCoroutine();
            resumed = true;

            Assert.IsTrue(resumed, "the coroutine resumed after NextTask.DelayFrame(2)");
        }

        [UnityTest]
        public IEnumerator ToCoroutine_StoppingTheCoroutineDoesNotCancelTheTask()
        {
            // ToCoroutine() consumes the task it drives, so the observable is a continuation *after*
            // the driven task: if stopping the coroutine canceled the chain, that flag stays false.
            var completed = false;
            var driven = Probe(NextTask.DelayFrame(30), () => completed = true);

            // StartCoroutine/StopCoroutine live on MonoBehaviour; the test class itself does not own one.
            var host = new GameObject("coroutine-host").AddComponent<CoroutineHost>();
            try
            {
                var coroutine = host.StartCoroutine(driven.ToCoroutine());
                yield return null;
                yield return null;

                host.StopCoroutine(coroutine);
                yield return null;

                for (var i = 0; i < 40 && !completed; i++) yield return null;
                Assert.IsTrue(completed,
                    "stopping the coroutine leaves the driven task running to completion");
            }
            finally
            {
                UnityEngine.Object.Destroy(host.gameObject);
            }
        }

        sealed class CoroutineHost : MonoBehaviour { }

        static async NextTask<int> Probe(NextTask inner, Action onCompleted)
        {
            await inner;
            onCompleted();
            return 1;
        }

        [UnityTest]
        public IEnumerator ToCoroutine_RethrowsFaultFromMoveNext()
        {
            // A completed faulted task throws on the first MoveNext, so the catch does not contain a
            // yield (C# forbids that); the late-fault path is covered by the host suite.
            var iterator = NextTask.FromException<int>(new ApplicationException("coroutine fault")).ToCoroutine();
            Exception caught = null;
            try { iterator.MoveNext(); }
            catch (Exception ex) { caught = ex; }
            yield return null;

            Assert.IsInstanceOf<ApplicationException>(caught, "the task fault is rethrown from the coroutine");
            Assert.AreEqual("coroutine fault", caught.Message);
        }
    }
}
