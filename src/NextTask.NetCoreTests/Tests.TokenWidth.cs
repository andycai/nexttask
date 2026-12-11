// Lease/token width. A pooled source hands the same instance to the next tenant, so a handle that
// outlives its task must be rejected. With a 16-bit counter that window is 65 536 reuses of one
// instance, which a busy pool reaches; with 32 bits it is 2^31, which a session does not.
#pragma warning disable CS1591

using System;
using System.Reflection;
using System.Threading;
using Next.Tasks;

static partial class Tests
{
    static void RunTokenWidth()
    {
        MarkTrackerBaseline();

        // 1. The published surface carries 32-bit handles. This is the assertion that fails if a future
        //    change narrows them again, which is the whole point of the slice.
        {
            var getStatus = typeof(INextTaskSource).GetMethod("GetStatus");
            Check(getStatus != null, "token width: INextTaskSource.GetStatus exists");
            Check(getStatus.GetParameters()[0].ParameterType == typeof(int),
                $"token width: tokens are int (got {getStatus.GetParameters()[0].ParameterType.Name})");

            var onCompleted = typeof(INextTaskSource).GetMethod("OnCompleted");
            var parameters = onCompleted.GetParameters();
            Check(parameters[parameters.Length - 1].ParameterType == typeof(int),
                "token width: OnCompleted takes an int token");

            var getResult = typeof(INextTaskSource).GetMethod("GetResult");
            Check(getResult.GetParameters()[0].ParameterType == typeof(int),
                "token width: GetResult takes an int token");
        }

        // 2. The source's own version counter is 31 bits packed above the return claim in one int,
        //    checked on the type rather than through a behavioural probe: forcing 65 536 reuses of one
        //    instance in a test would be slow and would measure the pool, not the width. One packed
        //    word is what makes "this token is current and nobody claimed the return" a single CAS;
        //    a separate claim field is a double-push bug (see Tests.Lifecycle pool return race).
        {
            var core = typeof(NextTask).Assembly.GetType("Next.Tasks.NextTaskCompletionSourceCore`1");
            Check(core != null, "token width: the promise core type is reachable");
            var packed = core.GetField("claimAndVersion", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(packed != null, "token width: the core keeps its claim and version in one word");
            Check(packed != null && packed.FieldType == typeof(int),
                $"token width: the packed word is int (got {packed?.FieldType.Name})");
            Check(core.GetField("returnClaim", BindingFlags.Instance | BindingFlags.NonPublic) == null,
                "token width: the claim is not a separate field again");
        }

        // 3. Wrap-around behaviour itself: the lease skips 0 both when it would land there and when it
        //    would overflow. Driven through the real type, so it keeps working if the field is renamed.
        {
            var wrapperType = typeof(NextTask).GetNestedType("AsyncUnitSource", BindingFlags.NonPublic);
            Check(wrapperType != null, "token width: the pooled wrapper type is reachable");
            var nextLease = wrapperType.GetMethod("NextLease", BindingFlags.Static | BindingFlags.NonPublic);
            Check(nextLease != null, "token width: NextLease is reachable");
            var versionField = wrapperType.GetField("version", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(versionField != null && versionField.FieldType == typeof(int),
                "token width: the wrapper lease counter is int");

            var instance = Activator.CreateInstance(wrapperType, nonPublic: true);

            // A released wrapper must never match: 0 is the sentinel and is never issued.
            versionField.SetValue(instance, -1); // ++ => 0, must be skipped
            var afterOverflow = (int)nextLease.Invoke(null, new object[] { instance });
            Check(afterOverflow != 0, $"token width: overflowing to 0 skips it (got {afterOverflow})");

            versionField.SetValue(instance, int.MaxValue - 1); // ++ => max, fine
            var atMax = (int)nextLease.Invoke(null, new object[] { instance });
            Check(atMax == int.MaxValue, $"token width: the counter reaches int.MaxValue (got {atMax})");
        }

        // 4. A stale handle is still rejected with the documented message, so the width change did not
        //    soften the guard it protects.
        {
            var source = AutoResetNextTaskCompletionSource<int>.Create();
            var task = new NextTask<int>(source, source.Version);
            source.TrySetResult(9);
            Check(task.GetAwaiter().GetResult() == 9, "token width: first consume succeeds");
            var thrown = false;
            try { task.GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) { thrown = ex.Message.Contains("mismatch"); }
            Check(thrown, "token width: a consumed handle is still rejected by the version check");
        }

        CheckTrackerDrained("token width scenarios drained");
    }
}
