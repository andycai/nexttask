// Host-side Unity API stubs — NOT shipped; only used to compile & behavior-test
// the Runtime sources outside the Unity editor (dotnet run).
#pragma warning disable CS1591

using System;
using System.Collections;
using System.Collections.Generic;

namespace UnityEngine
{
    public class Object
    {
        public string name;

        // Test-only: mirrors Unity's "fake null" — a destroyed object compares equal to null while
        // the reference is still non-null. Code that guards `if (x == null)` must therefore also be
        // tested against a destroyed-but-referenced instance, not just a real null.
        internal bool destroyedByStub;

        static bool IsNull(Object o) => ReferenceEquals(o, null) || o.destroyedByStub;

        public static bool operator ==(Object a, Object b)
        {
            var aNull = IsNull(a);
            var bNull = IsNull(b);
            if (aNull || bNull) return aNull && bNull;
            return ReferenceEquals(a, b);
        }

        public static bool operator !=(Object a, Object b) => !(a == b);

        public override bool Equals(object obj) => obj is Object other && this == other;

        public override int GetHashCode() => base.GetHashCode();
    }

    public class Component : Object
    {
        GameObject owner;

        // Unity throws MissingReferenceException when a destroyed component's gameObject is read.
        // Keeping that here means a test can prove our code checks the component first instead of
        // walking into a dead object.
        public GameObject gameObject
        {
            get
            {
                if (this == null) throw new InvalidOperationException("MissingReferenceException: the component was destroyed");
                return owner;
            }
            internal set => owner = value;
        }
        public T GetComponent<T>() where T : Component => gameObject != null ? gameObject.GetComponent<T>() : null;
        public bool TryGetComponent<T>(out T component) where T : Component
        {
            component = GetComponent<T>();
            return component != null;
        }
    }

    public class GameObject : Object
    {
        readonly System.Collections.Generic.List<Component> components = new System.Collections.Generic.List<Component>();

        // Unity's Awake/OnDestroy pairing: a component added to an active object is awakened at once; a
        // component on an object that never activated is neither awakened nor told about its destroy.
        public bool activeSelf = true;
        bool everActivated;

        public void SetActive(bool value)
        {
            activeSelf = value;
            if (!value) return;
            everActivated = true;
            foreach (var c in components)
            {
                c.GetType().GetMethod("Awake", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(c, null);
            }
        }

        public T AddComponent<T>() where T : Component, new()
        {
            var c = new T { gameObject = this };
            components.Add(c);
            if (activeSelf)
            {
                everActivated = true;
                c.GetType().GetMethod("Awake", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(c, null);
            }
            return c;
        }

        public T GetComponent<T>() where T : Component
        {
            foreach (var c in components)
            {
                if (c is T t) return t;
            }
            return null;
        }

        public bool TryGetComponent<T>(out T component) where T : Component
        {
            component = GetComponent<T>();
            return component != null;
        }

        // test-only: simulate engine destroy (calls OnDestroy via reflection on objects that were
        // active at least once, then makes the object — and its components — compare equal to null the
        // way Unity does). A never-activated object is destroyed without OnDestroy, exactly like Unity.
        public void SimulateDestroy()
        {
            if (everActivated)
            {
                foreach (var c in components)
                {
                    c.GetType().GetMethod("OnDestroy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(c, null);
                }
            }
            destroyedByStub = true;
            foreach (var c in components) c.destroyedByStub = true;
            components.Clear();
        }
    }

    public class Behaviour : Component { }

    public class MonoBehaviour : Behaviour
    {
        // Unity 2022.2+ exposes a per-object token that fires when the object is destroyed. The stub
        // carries it so code that bridges a coroutine to a host's lifetime can be compiled (and its
        // null/ordering assumptions tested) outside the editor.
        private readonly System.Threading.CancellationTokenSource destroySource =
            new System.Threading.CancellationTokenSource();

        public System.Threading.CancellationToken destroyCancellationToken => destroySource.Token;

        public void CancelDestroyToken() => destroySource.Cancel();
    }

    public sealed class DisallowMultipleComponentAttribute : Attribute { }

    public enum RuntimeInitializeLoadType { BeforeSceneLoad, AfterAssembliesLoaded }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class RuntimeInitializeOnLoadMethodAttribute : Attribute
    {
        public RuntimeInitializeLoadType loadType;
        public RuntimeInitializeOnLoadMethodAttribute() { }
        public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType loadType) { this.loadType = loadType; }
    }

    // Compile shim for sample code: the sample is built by this project so it cannot drift from
    // the real API surface (see NextTask.NetCoreTests.csproj).
    [System.AttributeUsage(System.AttributeTargets.Field)]
    public sealed class SerializeFieldAttribute : System.Attribute { }

    public static class Debug
    {
        public static System.Collections.Generic.List<Exception> LoggedExceptions = new System.Collections.Generic.List<Exception>();

        public static void Log(object message) { }
        public static void LogWarning(object message) { }
        public static void LogError(object message) { }
        public static void LogException(Exception ex) => LoggedExceptions.Add(ex);
    }

    public static class Time
    {
        public static int frameCount;
        public static float deltaTime;
        public static float unscaledDeltaTime;

        // Double-precision clocks: delay/deadline maths compares absolute timestamps instead of
        // accumulating float deltas, so a long wait cannot drift and a dropped frame cannot shrink it.
        public static double timeAsDouble;
        public static double unscaledTimeAsDouble;
        public static double realtimeSinceStartupAsDouble;
    }

    /// <summary>Base class of the built-in (engine-supplied) yield instructions.</summary>
    public class YieldInstruction { }

    public class WaitForSeconds : YieldInstruction
    {
        // Same shape as the real type: no public accessor, so a coroutine bridge has to read the
        // private field. Kept private here so the host tests exercise that exact path.
        readonly float m_Seconds;
        public WaitForSeconds(float seconds) => m_Seconds = seconds;
    }

    public class WaitForSecondsRealtime : CustomYieldInstruction
    {
        // Real Unity starts the deadline when the instruction is first evaluated; starting it in the
        // constructor keeps the host loop deterministic (one frame of difference at most) while still
        // going through the same keepWaiting poll the bridge uses for every custom instruction.
        readonly double waitUntil;

        public float waitTime { get; set; }

        public WaitForSecondsRealtime(float time)
        {
            waitTime = time;
            waitUntil = Time.realtimeSinceStartupAsDouble + time;
        }

        public override bool keepWaiting => Time.realtimeSinceStartupAsDouble < waitUntil;
    }

    public class WaitForEndOfFrame : YieldInstruction { }

    public class WaitForFixedUpdate : YieldInstruction { }

    // Real Unity: `AsyncOperation : YieldInstruction` (it is NOT a UnityEngine.Object, so `== null`
    // is a plain reference check). The stub used to derive from Object, which hid the fact that the
    // coroutine bridge saw an AsyncOperation as an uninterpretable YieldInstruction and threw.
    public class AsyncOperation : YieldInstruction
    {
        public bool isDone;
        public float progress;
        public event Action<AsyncOperation> completed;
        public void InvokeCompleted() => completed?.Invoke(this);
        // test-only
        public void Complete()
        {
            if (isDone) return;
            isDone = true;
            progress = 1f;
            InvokeCompleted();
        }
    }

    public class ResourceRequest : AsyncOperation
    {
        public Object asset;
    }

    public class CustomYieldInstruction : IEnumerator
    {
        public virtual bool keepWaiting => true;
        public object Current => null;
        public bool MoveNext() => keepWaiting;
        public void Reset() { }
    }
}

namespace UnityEngine.Networking
{
    public class DownloadHandler { public string text; }
    public sealed class DownloadHandlerBuffer : DownloadHandler { }

    public class UnityWebRequest : Object
    {
        /// <summary>Mirror of UnityEngine.Networking.UnityWebRequest.Result (2020.2+).</summary>
        public enum Result
        {
            InProgress = 0,
            Success = 1,
            ConnectionError = 2,
            ProtocolError = 3,
            DataProcessingError = 4,
        }

        public string error;
        public long responseCode;
        public string url;
        public DownloadHandler downloadHandler;
        public Result result;
        // The legacy pair, modelled the way Unity defines them: each one covers only its own result.
        public bool isNetworkError => result == Result.ConnectionError;
        public bool isHttpError => result == Result.ProtocolError;
        public bool aborted;
        public Dictionary<string, string> GetResponseHeaders() => null;
        public void Abort()
        {
            aborted = true;
            error = "Request aborted";
        }
    }

    public class UnityWebRequestAsyncOperation : AsyncOperation
    {
        public UnityWebRequest webRequest;
    }
}

namespace UnityEngine.LowLevel
{
    using PlayerLoopType = UnityEngine.PlayerLoop;

    public struct PlayerLoopSystem
    {
        public Type type;
        public Action updateDelegate;
        public PlayerLoopSystem[] subSystemList;
    }

    public static class PlayerLoop
    {
        public static PlayerLoopSystem currentLoop;

        public static PlayerLoopSystem GetCurrentPlayerLoop()
        {
            if (currentLoop.type == null) return CreateDefault();
            return currentLoop;
        }

        public static void SetPlayerLoop(PlayerLoopSystem loop)
        {
            // Test-only hook: Unity throws for a loop it rejects, and the library must stay usable
            // (i.e. not publish runner state) when that happens.
            setPlayerLoopHook?.Invoke(loop);
            currentLoop = loop;
        }

        /// <summary>Test-only: runs before the assignment, so a test can make the call throw.</summary>
        public static System.Action<PlayerLoopSystem> setPlayerLoopHook;

        public static PlayerLoopSystem CreateDefault()
        {
            return new PlayerLoopSystem
            {
                type = typeof(PlayerLoop),
                subSystemList = new PlayerLoopSystem[]
                {
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.Initialization) },
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.EarlyUpdate) },
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.FixedUpdate) },
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.PreUpdate) },
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.Update) },
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.PreLateUpdate) },
                    new PlayerLoopSystem { type = typeof(PlayerLoopType.PostLateUpdate) },
                }
            };
        }
    }
}

namespace UnityEngine.PlayerLoop
{
    public struct Initialization { }
    public struct EarlyUpdate { }
    public struct FixedUpdate { }
    public struct PreUpdate { }
    public struct Update { }
    public struct PreLateUpdate { }
    public struct PostLateUpdate { }
}
