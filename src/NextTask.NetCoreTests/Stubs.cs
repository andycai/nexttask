// Host-side Unity API stubs — NOT shipped; only used to compile & behavior-test
// the Runtime sources outside the Unity editor (dotnet run).
#pragma warning disable CS1591

using System;
using System.Collections;

namespace UnityEngine
{
    public class Object
    {
        public string name;
        public static bool operator ==(Object a, Object b) => ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !ReferenceEquals(a, b);
        public override bool Equals(object obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => base.GetHashCode();
    }

    public class Component : Object
    {
        public GameObject gameObject { get; internal set; }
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

        public T AddComponent<T>() where T : Component, new()
        {
            var c = new T { gameObject = this };
            components.Add(c);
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

        // test-only: simulate engine destroy (calls OnDestroy via reflection).
        public void SimulateDestroy()
        {
            foreach (var c in components)
            {
                c.GetType().GetMethod("OnDestroy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(c, null);
            }
            components.Clear();
        }
    }

    public class Behaviour : Component { }

    public class MonoBehaviour : Behaviour { }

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
    }

    public class AsyncOperation : Object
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
    public class UnityWebRequest : Object
    {
        public string error;
        public bool isError => !string.IsNullOrEmpty(error);
        public bool aborted;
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
            currentLoop = loop;
        }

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
