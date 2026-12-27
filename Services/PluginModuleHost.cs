using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Services;

/// <summary>Settings-facing snapshot of one module (built-in,
/// discovered, awaiting consent, or broken). Plain data only —
/// safe to bind in UI and to keep after an external assembly
/// unloads. Sha256/NeedsConsent let Settings show exactly
/// which file the user is being asked to trust.</summary>
public sealed record PluginModuleInfo(
    string Id,
    string Name,
    string Description,
    string Category,
    bool Enabled,
    bool IsBuiltIn,
    string Source,
    IReadOnlyList<PluginFeature> Features,
    string? Error,
    string? Sha256 = null,
    bool NeedsConsent = false);

/// <summary>
/// Plug-in module host (2026-12-27; security audit fix same
/// day): discovers feature modules, enables/disables them,
/// and never lets a missing or broken module crash the core.
///
/// SECURITY MODEL (audit fix): external DLLs are DISABLED by
/// default and are not even loaded — no assembly load, no
/// static constructor, no module constructor, no property
/// getter runs — until the user gives explicit per-module
/// consent in Settings for that exact file (name + SHA-256,
/// shown in Settings). Discovery only enumerates files and
/// hashes their bytes. Consenting (SetEnabled on an
/// awaiting-consent entry) loads the exact hashed bytes
/// (LoadFromStream, so the file cannot be swapped between
/// hash and load), constructs the module(s) and enables
/// them. Replacing/updating the DLL changes the hash and
/// silently revokes consent. Built-in modules are enabled by
/// default. No signature infrastructure: consent + disabled
/// default + shown hash is the gate, and a consented module
/// still runs in-process with full trust (no sandbox) —
/// Settings says so.
///
/// LOCKING (audit fix): plugin constructors, property
/// getters, OnEnable/OnDisable, file I/O and persistence
/// callbacks NEVER run under the host state lock. A separate
/// operation lock serializes Discover/SetEnabled/Dispose;
/// the state lock is held only for brief snapshots/updates,
/// so IsEnabled/Modules can never deadlock behind plugin
/// code. OnEnable throwing calls OnDisable (guarded) so a
/// half-enabled module can release what it grabbed.
///
/// Sources, in order:
///   1. Built-in modules registered in code below (Eraser,
///      Export, PPTX animation) — descriptors over the
///      existing features; the shell gates those features on
///      IsEnabled(moduleId) / EnabledFeatures().
///   2. External DLLs in %AppData%\AnyInk\modules and
///      &lt;app folder&gt;\modules. Each consented DLL loads
///      in its own collectible AssemblyLoadContext with an
///      AssemblyDependencyResolver. AnyInk.Core (the contract
///      assembly) and every other already-loaded host
///      assembly resolve to the host's copy, which is what
///      makes the IAnyInkFeatureModule type identity match.
///
/// Failure rule: every folder, DLL, type, constructor,
/// property getter and OnEnable/OnDisable call is
/// individually guarded. Failures become broken
/// PluginModuleInfo entries (Error set, always disabled, no
/// features) plus a log line — Discover, SetEnabled and
/// IsEnabled never throw because of a module.
///
/// Persistence is the caller's: the host loads/saves the
/// disabled-id and consent lists through constructor
/// callbacks. Both lists are loaded in the constructor so
/// DisabledIds/ConsentedIds are truthful before discovery
/// (a settings save can never wipe them — audit fix), and
/// ids/consents of absent or broken modules are preserved.
/// </summary>
public sealed class PluginModuleHost : IDisposable
{
    /// <summary>AnyInk's own assemblies: never treated as
    /// plug-ins if copies land in a modules folder.</summary>
    private static readonly HashSet<string> CoreAssemblies =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "AnyInk", "AnyInk.Core", "AnyInk.Touch",
            "AnyInk.Geometry", "AnyInk.Screen", "AnyInk.Dock",
            "AnyInk.Canvas", "AnyInk.Platform", "AnyInk.Controls",
            "AnyInk.WindowsInput", "AnyInk.ScreenUi",
            "AnyInk.MainUi", "AnyInk.Resource",
            "AnyInk.Resource.Uhd", "AnyInk.Pptx",
            "AnyInk.SubjectShapes", "AnyInk.UI",
        };

    /// <summary>External DLLs larger than this are listed as
    /// broken without being read into memory for hashing.</summary>
    private const long MaxPluginDllBytes = 128L * 1024 * 1024;

    private sealed class Entry
    {
        public required PluginModuleDescriptor Descriptor;
        public IAnyInkFeatureModule? Instance;
        public bool Enabled;
        /// <summary>External DLL path (placeholder and loaded
        /// entries); null for built-ins.</summary>
        public string? DllPath;
        public string? Sha256;
    }

    private readonly Action<string, string> _log;
    private readonly Func<IReadOnlyList<string>> _loadDisabledIds;
    private readonly Action<IReadOnlyList<string>> _saveDisabledIds;
    private readonly Func<IReadOnlyList<string>> _loadConsents;
    private readonly Action<IReadOnlyList<string>> _saveConsents;
    private readonly object _gate = new();
    private readonly object _opGate = new();
    private readonly IPluginHostContext _context;
    private List<Entry> _entries = new();
    private List<PluginLoadContext> _contexts = new();
    private HashSet<string> _disabledIds = new(StringComparer.Ordinal);
    private HashSet<string> _consents = new(StringComparer.Ordinal);
    private bool _discovered;
    private bool _disposed;

    /// <param name="log">Diagnostics sink (kind, detail).</param>
    /// <param name="loadDisabledIds">Reads persisted disabled
    /// module ids. Null/throwing = none disabled.</param>
    /// <param name="saveDisabledIds">Persists disabled ids
    /// after every toggle.</param>
    /// <param name="loadConsents">Reads persisted consent keys
    /// (PluginModuleLogic.ConsentKey). Null = no consents,
    /// i.e. every external DLL stays unloaded.</param>
    /// <param name="saveConsents">Persists consent keys after
    /// a consent is given.</param>
    public PluginModuleHost(
        Action<string, string>? log,
        Func<IReadOnlyList<string>>? loadDisabledIds,
        Action<IReadOnlyList<string>>? saveDisabledIds,
        Func<IReadOnlyList<string>>? loadConsents = null,
        Action<IReadOnlyList<string>>? saveConsents = null)
    {
        _log = log ?? ((_, _) => { });
        _loadDisabledIds = loadDisabledIds ??
            (() => Array.Empty<string>());
        _saveDisabledIds = saveDisabledIds ?? (_ => { });
        _loadConsents = loadConsents ??
            (() => Array.Empty<string>());
        _saveConsents = saveConsents ?? (_ => { });
        _context = new HostContext(this);
        // Truthful before discovery: a settings save that
        // writes DisabledIds/ConsentedIds back must preserve
        // what was persisted, never wipe it.
        ReloadPersistedLists();
    }

    /// <summary>Raised after Discover and after every
    /// successful enable/disable/consent. Subscriber
    /// exceptions are logged and swallowed.</summary>
    public event Action? ModulesChanged;

    /// <summary>True once Discover has completed at least
    /// once. Before that, IsEnabled is false for everything
    /// and the shell must treat built-ins as default-enabled
    /// rather than gating features off.</summary>
    public bool Discovered
    {
        get { lock (_gate) return _discovered; }
    }

    /// <summary>Current modules: built-ins first, then
    /// discovered sorted by id, broken/awaiting included.</summary>
    public IReadOnlyList<PluginModuleInfo> Modules
    {
        get
        {
            lock (_gate)
                return _entries.Select(e => new PluginModuleInfo(
                    e.Descriptor.Id, e.Descriptor.Name,
                    e.Descriptor.Description, e.Descriptor.Category,
                    e.Enabled && !e.Descriptor.IsBroken
                        && !e.Descriptor.NeedsConsent,
                    e.Descriptor.IsBuiltIn, e.Descriptor.Source,
                    e.Descriptor.Features, e.Descriptor.Error,
                    e.Sha256, e.Descriptor.NeedsConsent))
                    .ToList();
        }
    }

    /// <summary>The persisted disabled-id list as held
    /// (including ids of absent/broken modules).</summary>
    public IReadOnlyList<string> DisabledIds
    {
        get
        {
            lock (_gate)
                return PluginModuleLogic.NormalizeDisabledIds(
                    _disabledIds);
        }
    }

    /// <summary>The persisted consent keys as held
    /// (including consents for absent DLLs).</summary>
    public IReadOnlyList<string> ConsentedIds
    {
        get
        {
            lock (_gate)
                return PluginModuleLogic.NormalizeConsents(_consents);
        }
    }

    /// <summary>Default module folders:
    /// %AppData%\AnyInk\modules, then &lt;app folder&gt;\modules.</summary>
    public static IReadOnlyList<string> DefaultModuleFolders()
    {
        string appData = Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData);
        return new[]
        {
            Path.Combine(appData, "AnyInk", "modules"),
            Path.Combine(AppContext.BaseDirectory, "modules"),
        };
    }

    /// <summary>Discover built-ins + external modules from the
    /// default folders. Call from a background thread: file
    /// hashing and consented-module constructors run here,
    /// never on the UI/writing path and never triggered by a
    /// settings colour/theme save. Safe to call again
    /// (Settings rescan).</summary>
    public void Discover() => Discover(DefaultModuleFolders());

    /// <summary>Discover from explicit folders (tests,
    /// portable layouts). Missing folders are skipped.</summary>
    public void Discover(IEnumerable<string> searchFolders)
    {
        lock (_opGate)
        {
            lock (_gate) { if (_disposed) return; }
            Teardown();
            ReloadPersistedLists();

            var builtIn = new List<Entry>();
            foreach (IAnyInkFeatureModule module in BuiltInModules())
                builtIn.Add(new Entry
                {
                    Descriptor = DescribeModule(module,
                        isBuiltIn: true, source: "built-in"),
                    Instance = module,
                });

            var discovered = new List<Entry>();
            var newContexts = new List<PluginLoadContext>();
            foreach (string folder in
                     searchFolders ?? Array.Empty<string>())
                DiscoverFolder(folder, discovered, newContexts);

            // Merge adds exactly one state per input, built-ins
            // in order then discovered sorted by id (stable),
            // so pre-sorting the same way lets states zip back
            // to their entries index-for-index.
            var orderedDiscovered = discovered
                .OrderBy(e => e.Descriptor.Id,
                         StringComparer.Ordinal)
                .ToList();
            HashSet<string> disabled;
            lock (_gate) disabled = new HashSet<string>(
                _disabledIds, StringComparer.Ordinal);
            IReadOnlyList<PluginModuleState> states =
                PluginModuleLogic.Merge(
                    builtIn.Select(e => e.Descriptor),
                    orderedDiscovered.Select(e => e.Descriptor),
                    disabled);
            var candidates = builtIn
                .Concat(orderedDiscovered).ToList();
            var entries = new List<Entry>();
            for (int i = 0; i < states.Count; i++)
            {
                Entry entry = candidates[i];
                entry.Descriptor = states[i].Descriptor;
                entry.Enabled = states[i].Enabled
                    && !entry.Descriptor.IsBroken
                    && !entry.Descriptor.NeedsConsent;
                if (entry.Descriptor.IsBroken)
                    SafeLog("plugin-broken",
                        $"{entry.Descriptor.Source}: " +
                        entry.Descriptor.Error);
                entries.Add(entry);
            }

            lock (_gate)
            {
                _entries = entries;
                _contexts = newContexts;
                _discovered = true;
            }
            SafeLog("plugin-discover",
                $"{entries.Count} module(s), " +
                $"{entries.Count(e => e.Descriptor.NeedsConsent)} " +
                "awaiting consent (not loaded), " +
                $"{entries.Count(e => e.Descriptor.IsBroken)} broken");

            // Enable outside the state lock: OnEnable is
            // plugin code and may call back into the host.
            foreach (Entry entry in entries)
                if (entry.Enabled)
                    EnableEntry(entry, persist: false);
        }
        RaiseModulesChanged();
    }

    /// <summary>True only for a known, non-broken, enabled
    /// module. The shell gates real features on this (after
    /// discovery; see <see cref="Discovered"/>).</summary>
    public bool IsEnabled(string moduleId)
    {
        lock (_gate)
        {
            Entry? entry = FindLocked(moduleId);
            return entry is { Enabled: true }
                   && !entry.Descriptor.IsBroken
                   && !entry.Descriptor.NeedsConsent;
        }
    }

    /// <summary>Switch a module on/off. For an
    /// awaiting-consent external DLL, switching ON is the
    /// explicit consent: the exact hashed bytes are loaded,
    /// its module(s) constructed and enabled, and the consent
    /// persisted. Switching a consented module off keeps the
    /// consent (same hash may be re-enabled) but persists the
    /// disabled id. Returns false for unknown/broken modules
    /// and when OnEnable throws. Never throws because of a
    /// module. Call from a background thread when enabling an
    /// external module (constructors run here).</summary>
    public bool SetEnabled(string moduleId, bool enabled)
    {
        bool changed = false;
        bool result;
        lock (_opGate)
        {
            Entry? entry;
            lock (_gate) entry = FindLocked(moduleId);
            if (entry == null || entry.Descriptor.IsBroken)
                return false;

            if (entry.Descriptor.NeedsConsent)
            {
                if (!enabled) return true; // already off, unloaded
                result = ConsentAndEnable(entry);
                changed = true; // entry list changed either way
            }
            else if (entry.Enabled == enabled)
            {
                return true;
            }
            else if (enabled)
            {
                result = EnableEntry(entry, persist: true);
                changed = result;
            }
            else
            {
                DisableEntry(entry);
                lock (_gate) _disabledIds.Add(entry.Descriptor.Id);
                PersistDisabled();
                changed = true;
                result = true;
            }
        }
        if (changed) RaiseModulesChanged();
        return result;
    }

    /// <summary>Features of all enabled modules, first
    /// registration of a feature id winning.</summary>
    public IReadOnlyList<PluginFeature> EnabledFeatures()
    {
        lock (_gate)
            return PluginModuleLogic.EnabledFeatures(
                _entries.Select(e => new PluginModuleState(
                    e.Descriptor, e.Enabled)));
    }

    /// <summary>Disable everything and ask external load
    /// contexts to unload. The host cannot be reused after.</summary>
    public void Dispose()
    {
        lock (_opGate)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            Teardown();
        }
    }

    // ----- internals -----

    private void ReloadPersistedLists()
    {
        HashSet<string> disabled, consents;
        try
        {
            disabled = new HashSet<string>(
                PluginModuleLogic.NormalizeDisabledIds(
                    _loadDisabledIds()),
                StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            disabled = new HashSet<string>(StringComparer.Ordinal);
            SafeLog("plugin-broken",
                $"loading disabled module ids failed: {Describe(ex)}");
        }
        try
        {
            consents = new HashSet<string>(
                PluginModuleLogic.NormalizeConsents(_loadConsents()),
                StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            consents = new HashSet<string>(StringComparer.Ordinal);
            SafeLog("plugin-broken",
                $"loading module consents failed: {Describe(ex)}");
        }
        lock (_gate)
        {
            _disabledIds = disabled;
            _consents = consents;
        }
    }

    private Entry? FindLocked(string moduleId) =>
        _entries.FirstOrDefault(e =>
            string.Equals(e.Descriptor.Id, moduleId,
                StringComparison.Ordinal) && !e.Descriptor.IsBroken)
        ?? _entries.FirstOrDefault(e =>
            string.Equals(e.Descriptor.Id, moduleId,
                StringComparison.Ordinal));

    /// <summary>Enable one entry: flag first (the module sees
    /// itself enabled via the context), OnEnable outside the
    /// state lock, OnDisable cleanup if OnEnable throws.</summary>
    private bool EnableEntry(Entry entry, bool persist)
    {
        lock (_gate) entry.Enabled = true;
        try
        {
            entry.Instance?.OnEnable(_context);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                entry.Enabled = false;
                entry.Descriptor = entry.Descriptor with
                {
                    Error = $"OnEnable failed: {Describe(ex)}",
                    Features = Array.Empty<PluginFeature>(),
                };
            }
            SafeLog("plugin-broken",
                $"{entry.Descriptor.Id}: OnEnable failed: " +
                Describe(ex));
            // Half-enabled module gets its cleanup call.
            try { entry.Instance?.OnDisable(); }
            catch (Exception disableEx)
            {
                SafeLog("plugin-broken",
                    $"{entry.Descriptor.Id}: OnDisable after " +
                    $"failed OnEnable also failed: " +
                    Describe(disableEx));
            }
            return false;
        }
        lock (_gate) _disabledIds.Remove(entry.Descriptor.Id);
        if (persist) PersistDisabled();
        SafeLog("plugin-enabled", entry.Descriptor.Id);
        return true;
    }

    private void DisableEntry(Entry entry)
    {
        lock (_gate) entry.Enabled = false;
        try { entry.Instance?.OnDisable(); }
        catch (Exception ex)
        {
            SafeLog("plugin-broken",
                $"{entry.Descriptor.Id}: OnDisable failed: " +
                Describe(ex));
        }
        SafeLog("plugin-disabled", entry.Descriptor.Id);
    }

    /// <summary>Snapshot + clear under the lock, then
    /// OnDisable/unload outside it.</summary>
    private void Teardown()
    {
        List<Entry> oldEntries;
        List<PluginLoadContext> oldContexts;
        lock (_gate)
        {
            oldEntries = _entries;
            oldContexts = _contexts;
            _entries = new List<Entry>();
            _contexts = new List<PluginLoadContext>();
        }
        foreach (Entry entry in oldEntries)
            if (entry.Enabled)
                DisableEntry(entry);
        foreach (PluginLoadContext context in oldContexts)
        {
            try { context.Unload(); }
            catch (Exception ex)
            {
                SafeLog("plugin-broken",
                    $"unload failed: {Describe(ex)}");
            }
        }
    }

    /// <summary>The consent action: record consent for this
    /// exact file, load its hashed bytes, replace the
    /// placeholder with the real module entries, enable them.
    /// All plugin code runs outside the state lock.</summary>
    private bool ConsentAndEnable(Entry placeholder)
    {
        string dll = placeholder.DllPath ?? placeholder.Descriptor.Source;
        string? key = PluginModuleLogic.ConsentKey(
            Path.GetFileName(dll), placeholder.Sha256);
        if (key == null) return false;

        // Re-read + re-hash at consent time: consent binds to
        // the bytes actually loaded, so a file swapped since
        // discovery is a different file needing its own
        // consent (its placeholder appears on next rescan).
        byte[]? bytes = ReadDllBytes(dll, out string? hash,
                                      out string? readError);
        if (bytes == null || hash == null
            || hash != placeholder.Sha256)
        {
            ReplacePlaceholder(placeholder, new List<Entry>
            {
                BrokenEntry(dll, hash,
                    readError ?? "file changed since discovery; " +
                    "rescan and consent to the new file"),
            });
            return false;
        }

        lock (_gate) _consents.Add(key);
        PersistConsents();
        SafeLog("plugin-consent",
            $"{Path.GetFileName(dll)} sha256={hash}");

        var loaded = new List<Entry>();
        var contexts = new List<PluginLoadContext>();
        LoadDll(dll, bytes, hash, loaded, contexts);
        lock (_gate) _contexts.AddRange(contexts);
        if (loaded.Count == 0)
            loaded.Add(BrokenEntry(dll, hash,
                "no feature module found in this DLL"));
        ReplacePlaceholder(placeholder, loaded);

        bool anyEnabled = false;
        foreach (Entry entry in loaded)
        {
            if (entry.Descriptor.IsBroken) continue;
            // Fresh consent means enable, even if an old
            // disabled id happens to match.
            lock (_gate) _disabledIds.Remove(entry.Descriptor.Id);
            if (EnableEntry(entry, persist: false))
                anyEnabled = true;
        }
        PersistDisabled();
        return anyEnabled;
    }

    private void ReplacePlaceholder(
        Entry placeholder, List<Entry> replacement)
    {
        lock (_gate)
        {
            int index = _entries.IndexOf(placeholder);
            if (index < 0)
            {
                _entries.AddRange(replacement);
                return;
            }
            _entries.RemoveAt(index);
            // Duplicate-id guard against everything already
            // present (built-ins win, first module wins).
            var seen = _entries
                .Where(e => !e.Descriptor.IsBroken)
                .Select(e => e.Descriptor.Id)
                .ToHashSet(StringComparer.Ordinal);
            foreach (Entry entry in replacement)
            {
                if (!entry.Descriptor.IsBroken
                    && !seen.Add(entry.Descriptor.Id))
                {
                    entry.Descriptor = entry.Descriptor with
                    {
                        Error = $"duplicate module id " +
                                $"'{entry.Descriptor.Id}' — the " +
                                "first module with this id wins",
                        Features = Array.Empty<PluginFeature>(),
                    };
                    entry.Enabled = false;
                }
                _entries.Insert(index++, entry);
            }
        }
    }

    private void PersistDisabled()
    {
        IReadOnlyList<string> ids;
        lock (_gate)
            ids = PluginModuleLogic.NormalizeDisabledIds(_disabledIds);
        try { _saveDisabledIds(ids); }
        catch (Exception ex)
        {
            SafeLog("plugin-broken",
                $"saving disabled module ids failed: {Describe(ex)}");
        }
    }

    private void PersistConsents()
    {
        IReadOnlyList<string> consents;
        lock (_gate)
            consents = PluginModuleLogic.NormalizeConsents(_consents);
        try { _saveConsents(consents); }
        catch (Exception ex)
        {
            SafeLog("plugin-broken",
                $"saving module consents failed: {Describe(ex)}");
        }
    }

    private void RaiseModulesChanged()
    {
        try { ModulesChanged?.Invoke(); }
        catch (Exception ex)
        {
            SafeLog("plugin-broken",
                $"ModulesChanged subscriber failed: {Describe(ex)}");
        }
    }

    private void SafeLog(string kind, string detail)
    {
        try { _log(kind, detail); }
        catch { /* logging must never break the host */ }
    }

    private static string Describe(Exception ex) =>
        $"{ex.GetType().Name}: {ex.Message}";

    /// <summary>Read a module's descriptor; a throwing
    /// property getter becomes a broken entry, not a crash.
    /// Only ever called for built-ins and consented modules.</summary>
    private PluginModuleDescriptor DescribeModule(
        IAnyInkFeatureModule module, bool isBuiltIn, string source,
        string? sha256 = null)
    {
        try
        {
            return new PluginModuleDescriptor(
                Id: module.Id ?? "",
                Name: module.Name ?? "",
                Description: module.Description ?? "",
                Category: module.Category ?? "",
                IsBuiltIn: isBuiltIn,
                Source: source,
                Features: module.Features == null
                    ? Array.Empty<PluginFeature>()
                    : module.Features.ToList(),
                Sha256: sha256);
        }
        catch (Exception ex)
        {
            return PluginModuleLogic.Broken(source,
                $"reading module descriptor failed: {Describe(ex)}")
                with { Sha256 = sha256 };
        }
    }

    private static Entry BrokenEntry(
        string dll, string? sha256, string error) =>
        new()
        {
            Descriptor = PluginModuleLogic.Broken(dll, error)
                with { Sha256 = sha256 },
            DllPath = dll,
            Sha256 = sha256,
        };

    private byte[]? ReadDllBytes(
        string dll, out string? sha256, out string? error)
    {
        sha256 = null;
        error = null;
        try
        {
            var info = new FileInfo(dll);
            if (!info.Exists)
            {
                error = "file no longer exists";
                return null;
            }
            if (info.Length > MaxPluginDllBytes)
            {
                error = $"DLL too large ({info.Length} bytes)";
                return null;
            }
            byte[] bytes = File.ReadAllBytes(dll);
            sha256 = Convert.ToHexString(
                SHA256.HashData(bytes)).ToLowerInvariant();
            return bytes;
        }
        catch (Exception ex)
        {
            error = $"could not read DLL: {Describe(ex)}";
            return null;
        }
    }

    private void DiscoverFolder(string folder,
        List<Entry> found, List<PluginLoadContext> contexts)
    {
        string[] dlls;
        try
        {
            if (string.IsNullOrWhiteSpace(folder)
                || !Directory.Exists(folder))
                return;
            dlls = Directory.GetFiles(folder, "*.dll")
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            SafeLog("plugin-broken",
                $"scanning {folder} failed: {Describe(ex)}");
            return;
        }

        foreach (string dll in dlls)
        {
            string name = Path.GetFileNameWithoutExtension(dll);
            if (CoreAssemblies.Contains(name))
            {
                SafeLog("plugin-discover",
                    $"skipping core assembly {Path.GetFileName(dll)}");
                continue;
            }
            // Hash only. The assembly is loaded (constructors
            // run) solely when a persisted consent matches
            // this exact name+hash.
            byte[]? bytes = ReadDllBytes(dll, out string? hash,
                                         out string? error);
            if (bytes == null || hash == null)
            {
                found.Add(BrokenEntry(dll, hash,
                    error ?? "could not read DLL"));
                continue;
            }
            bool consented;
            lock (_gate)
                consented = PluginModuleLogic.IsConsented(
                    _consents, Path.GetFileName(dll), hash);
            if (!consented)
            {
                found.Add(new Entry
                {
                    Descriptor = new PluginModuleDescriptor(
                        Id: "external." + SanitizeIdPart(name)
                            + "-" + hash[..8],
                        Name: Path.GetFileName(dll),
                        Description:
                            "Plug-in DLL, not loaded. Tap to " +
                            "allow this exact file to run " +
                            "(check the name, path and SHA-256 " +
                            "first). It will run inside AnyInk " +
                            "with full trust.",
                        Category: "Plug-in modules",
                        IsBuiltIn: false,
                        Source: dll,
                        Features: Array.Empty<PluginFeature>(),
                        Sha256: hash,
                        NeedsConsent: true),
                    DllPath = dll,
                    Sha256 = hash,
                });
                SafeLog("plugin-discover",
                    $"{Path.GetFileName(dll)} awaiting consent " +
                    $"sha256={hash} (not loaded)");
                continue;
            }
            int before = found.Count;
            LoadDll(dll, bytes, hash, found, contexts);
            if (found.Count == before)
                SafeLog("plugin-discover",
                    $"{Path.GetFileName(dll)}: no feature module " +
                    "(dependency or unrelated DLL, ignored)");
        }
    }

    private static string SanitizeIdPart(string text)
    {
        var chars = new List<char>();
        foreach (char c in text.ToLowerInvariant())
        {
            if ((c is >= 'a' and <= 'z') || (c is >= '0' and <= '9'))
                chars.Add(c);
            else if (chars.Count > 0 && chars[^1] != '-')
                chars.Add('-');
        }
        while (chars.Count > 0 && chars[^1] == '-')
            chars.RemoveAt(chars.Count - 1);
        if (chars.Count == 0 || chars[0] < 'a' || chars[0] > 'z')
            chars.Insert(0, 'm');
        string part = new(chars.ToArray());
        return part.Length > 32 ? part[..32].TrimEnd('-') : part;
    }

    /// <summary>Load one consented DLL from its hashed bytes
    /// and construct its module(s). Plugin code runs here —
    /// callers hold no state lock.</summary>
    private void LoadDll(string dll, byte[] bytes, string hash,
        List<Entry> found, List<PluginLoadContext> contexts)
    {
        Assembly assembly;
        var context = new PluginLoadContext(dll);
        try
        {
            using var stream = new MemoryStream(bytes);
            assembly = context.LoadFromStream(stream);
        }
        catch (Exception ex)
        {
            SafeLog("plugin-broken",
                $"{dll}: could not load assembly: {Describe(ex)}");
            found.Add(BrokenEntry(dll, hash,
                $"could not load assembly: {Describe(ex)}"));
            try { context.Unload(); } catch { /* best effort */ }
            return;
        }
        contexts.Add(context);

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null)
                .Cast<Type>().ToArray();
            SafeLog("plugin-broken",
                $"{dll}: some types failed to load: {Describe(ex)}");
        }
        catch (Exception ex)
        {
            found.Add(BrokenEntry(dll, hash,
                $"could not inspect assembly: {Describe(ex)}"));
            return;
        }

        foreach (Type type in types)
        {
            bool isModule;
            try
            {
                isModule = type is { IsClass: true, IsAbstract: false }
                    && typeof(IAnyInkFeatureModule)
                        .IsAssignableFrom(type);
            }
            catch (Exception ex)
            {
                SafeLog("plugin-broken",
                    $"{dll}: inspecting {type.Name} failed: " +
                    Describe(ex));
                continue;
            }
            if (!isModule) continue;
            try
            {
                var instance = (IAnyInkFeatureModule)
                    Activator.CreateInstance(type)!;
                found.Add(new Entry
                {
                    Descriptor = DescribeModule(instance,
                        isBuiltIn: false, source: dll,
                        sha256: hash),
                    Instance = instance,
                    DllPath = dll,
                    Sha256 = hash,
                });
            }
            catch (Exception ex)
            {
                found.Add(BrokenEntry(dll, hash,
                    $"creating {type.FullName} failed: " +
                    Describe(ex)));
            }
        }
    }

    /// <summary>One collectible context per plug-in DLL.
    /// Host/framework assemblies resolve to the default
    /// context (returning null), which keeps contract type
    /// identity; the plug-in's own dependencies resolve
    /// beside it. Note: dependency DLLs beside a consented
    /// module load as part of that module — consent covers
    /// the module file; its folder is the user's to trust.</summary>
    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string pluginPath)
            : base($"AnyInk.Plugin:{Path.GetFileName(pluginPath)}",
                   isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name != null && CoreAssemblies.Contains(name.Name))
                return null; // host copy, shared identity
            string? path = _resolver.ResolveAssemblyToPath(name);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string name)
        {
            string? path = _resolver.ResolveUnmanagedDllToPath(name);
            return path != null
                ? LoadUnmanagedDllFromPath(path)
                : IntPtr.Zero;
        }
    }

    private sealed class HostContext : IPluginHostContext
    {
        private readonly PluginModuleHost _host;
        public HostContext(PluginModuleHost host) => _host = host;
        public void Log(string kind, string detail) =>
            _host.SafeLog(kind, detail);
        public bool IsFeatureEnabled(string moduleId) =>
            _host.IsEnabled(moduleId);
    }

    // ----- built-in modules -----
    // Descriptors over existing features. OnEnable/OnDisable
    // log and flip the host flag the shell queries; the
    // features themselves stay in their existing modules and
    // are gated by IsEnabled, not moved.

    private static IReadOnlyList<IAnyInkFeatureModule> BuiltInModules() =>
        new IAnyInkFeatureModule[]
        {
            new BuiltInModule(
                id: "anyink.eraser",
                name: "Eraser",
                description: "Partial eraser, whole-stroke eraser, " +
                             "clear all and clear whole annotation.",
                category: "Pen & Tools",
                features: new[]
                {
                    new PluginFeature("eraser.partial",
                        "Partial eraser", "toolbar.eraser", "eraser"),
                    new PluginFeature("eraser.whole-stroke",
                        "Whole-stroke eraser", "toolbar.eraser",
                        "eraser"),
                    new PluginFeature("eraser.clear-all",
                        "Clear all (this page)", "toolbar.eraser",
                        "eraser"),
                    new PluginFeature("eraser.clear-whole-annotation",
                        "Clear whole annotation", "toolbar.eraser",
                        "eraser"),
                }),
            new BuiltInModule(
                id: "anyink.export",
                name: "Export",
                description: "Export annotated pages as PDF or PNG, " +
                             "and save the .ink project file.",
                category: "Saving & Export",
                features: new[]
                {
                    new PluginFeature("export.pdf",
                        "Export PDF", "toolbar.export", "export"),
                    new PluginFeature("export.png",
                        "Export page PNG", "toolbar.export", "export"),
                    new PluginFeature("export.ink",
                        "Save .ink project", "toolbar.export",
                        "export"),
                }),
            new BuiltInModule(
                id: "anyink.pptx-animation",
                name: "PPTX animation",
                description: "Import PowerPoint slides with " +
                             "animations shown in their final state.",
                category: "Saving & Export",
                features: new[]
                {
                    new PluginFeature("pptx.import",
                        "Import PPTX", "toolbar.open", "pptx"),
                    new PluginFeature("pptx.animation-final-state",
                        "Animation final state", null, "pptx"),
                }),
        };

    private sealed class BuiltInModule : IAnyInkFeatureModule
    {
        private IPluginHostContext? _context;

        public BuiltInModule(string id, string name,
            string description, string category,
            IReadOnlyList<PluginFeature> features)
        {
            Id = id;
            Name = name;
            Description = description;
            Category = category;
            Features = features;
        }

        public string Id { get; }
        public string Name { get; }
        public string Description { get; }
        public string Category { get; }
        public IReadOnlyList<PluginFeature> Features { get; }

        public void OnEnable(IPluginHostContext context)
        {
            _context = context;
            context.Log("plugin-module", $"{Id} enabled");
        }

        public void OnDisable()
        {
            _context?.Log("plugin-module", $"{Id} disabled");
            _context = null;
        }
    }
}
