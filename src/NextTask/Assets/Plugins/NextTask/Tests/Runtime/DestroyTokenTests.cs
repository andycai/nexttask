#pragma warning disable CS1591

using System.Collections;
using NUnit.Framework;
using Next.Tasks;
using UnityEngine;
using UnityEngine.TestTools;

namespace Next.Tasks.Tests
{
    /// <summary>
    /// The destroy token has two engine paths, and only one of them was covered before: an object that
    /// was active gets OnDestroy, while an object that never activated gets nothing at all. The second
    /// path is the one a pool of disabled prefabs takes, so it is measured against the engine here.
    /// </summary>
    public class DestroyTokenTests
    {
        [UnityTest]
        public IEnumerator TokenOnNeverActivatedObject_IsCanceledOnDestroy()
        {
            var go = new GameObject();
            go.SetActive(false); // Awake and OnDestroy are never called for this object

            var token = go.GetCancellationTokenOnDestroy();
            Assert.IsFalse(token.IsCancellationRequested, "a never-activated object's token starts active");

            Object.Destroy(go);
            yield return null;
            yield return null;

            Assert.IsTrue(token.IsCancellationRequested,
                "the loop notices the destroyed object and cancels its token");
        }

        [UnityTest]
        public IEnumerator TokenOnActivatedObject_IsCanceledOnDestroy()
        {
            var go = new GameObject();
            var token = go.GetCancellationTokenOnDestroy();
            Assert.IsFalse(token.IsCancellationRequested, "an active object's token starts active");

            Object.Destroy(go);
            yield return null;

            Assert.IsTrue(token.IsCancellationRequested, "OnDestroy cancels the token");
        }

        [UnityTest]
        public IEnumerator TokenReadAfterDestroy_IsAlreadyCanceled()
        {
            var go = new GameObject();
            go.GetCancellationTokenOnDestroy(); // create the hook component

            Object.Destroy(go);
            yield return null;

            var afterDestroy = go.GetCancellationTokenOnDestroy();
            Assert.IsTrue(afterDestroy.IsCancellationRequested, "a token read after destroy is already canceled");
        }
    }
}
