namespace AhsAnnotate.Foundation;

/// <summary>
/// Foundation interface layer (item 3, 2026-12-27; the reported
/// Note structure in AnyInk's own code): modules talk through
/// service interfaces registered in one registry, composed once
/// by the shell/Platform composition root, instead of every
/// feature reaching for another module's static class directly.
///
/// Honest scope: this registry + the interfaces in
/// FoundationTouch/Ink/Geometry/Screen/Dock (their own module
/// DLLs) and Services/FoundationPureServices +
/// FoundationPlatformServices (AnyInk.Platform) are the middle
/// layer. Every interface has a real adapter over the existing
/// implementation (behaviour identical, adapters only forward)
/// and at least one real consumer migrated to it. Direct
/// couplings that remain are listed in the item-3 report, not
/// hidden: hot per-sample paths, WPF window construction
/// (ScreenUi stays lazy), and static policy constants.
///
/// Registration is lazy: Register stores a factory and nothing
/// is constructed (and no lazy module DLL is touched) until the
/// first Resolve. Resolved services are singletons for the
/// process. Re-registering replaces the previous registration
/// (tests install fakes this way).
/// </summary>
public interface IServiceRegistry
{
    void Register<T>(Func<T> factory) where T : class;
    void RegisterInstance<T>(T instance) where T : class;
    T Resolve<T>() where T : class;
    bool TryResolve<T>(out T? service) where T : class;
    bool IsRegistered<T>() where T : class;
    /// <summary>Interface names registered so far (diagnostics;
    /// listing names constructs nothing).</summary>
    IReadOnlyList<string> RegisteredNames { get; }
}

/// <summary>Thread-safe lazy singleton registry (audit fix:
/// per-slot Lazy, so two threads racing the first resolve
/// construct exactly once and both get that instance —
/// previously both could construct and one was silently
/// discarded, which for stateful services meant two live
/// copies). Factories run outside the registry lock (a
/// factory may resolve another service); re-registering
/// replaces the slot, in-flight resolves of the old slot
/// still return the old instance.</summary>
public sealed class ServiceRegistry : IServiceRegistry
{
    private sealed class Slot
    {
        public required Lazy<object> Lazy;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Type, Slot> _slots = new();

    public void Register<T>(Func<T> factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
            _slots[typeof(T)] = new Slot
            {
                Lazy = new Lazy<object>(() => factory()),
            };
    }

    public void RegisterInstance<T>(T instance) where T : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_gate)
            _slots[typeof(T)] = new Slot
            {
                Lazy = new Lazy<object>(() => instance),
            };
    }

    public T Resolve<T>() where T : class
    {
        if (TryResolve<T>(out var service) && service != null)
            return service;
        throw new InvalidOperationException(
            $"AnyInk Foundation: no service registered for " +
            $"{typeof(T).FullName}. The composition root " +
            $"(FoundationComposition.RegisterAll) must run " +
            $"before consumers resolve services.");
    }

    public bool TryResolve<T>(out T? service) where T : class
    {
        Slot? slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue(typeof(T), out slot))
            {
                service = null;
                return false;
            }
        }
        // Lazy (ExecutionAndPublication): exactly one
        // construction per slot however many threads race,
        // and every racer receives that same instance.
        service = (T)slot.Lazy.Value;
        return true;
    }

    public bool IsRegistered<T>() where T : class
    {
        lock (_gate) return _slots.ContainsKey(typeof(T));
    }

    public IReadOnlyList<string> RegisteredNames
    {
        get
        {
            lock (_gate)
                return _slots.Keys
                    .Select(t => t.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
        }
    }
}

/// <summary>Process-wide holder the composition root installs
/// into at startup, before any window is created. Consumers
/// resolve through here (cached after first use on hot paths);
/// tests install their own registry with fakes.</summary>
public static class AnyInkServices
{
    private static IServiceRegistry _current = new ServiceRegistry();

    public static IServiceRegistry Current => _current;

    public static void Install(IServiceRegistry registry) =>
        _current = registry
            ?? throw new ArgumentNullException(nameof(registry));

    public static T Resolve<T>() where T : class =>
        _current.Resolve<T>();

    public static bool TryResolve<T>(out T? service)
        where T : class => _current.TryResolve(out service);
}
