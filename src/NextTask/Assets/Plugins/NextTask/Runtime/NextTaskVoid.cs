#pragma warning disable CS1591

using System.Runtime.CompilerServices;
using Next.Tasks.CompilerServices;

namespace Next.Tasks
{
    /// <summary>Return type of fire-and-forget async methods. Exceptions go to NextTaskScheduler.UnobservedTaskException. Call .Forget() to be explicit.</summary>
    [AsyncMethodBuilder(typeof(AsyncNextTaskVoidMethodBuilder))]
    public readonly struct NextTaskVoid
    {
        public void Forget() { }
    }
}
