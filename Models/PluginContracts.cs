namespace AhsAnnotate.Foundation;

/// <summary>
/// Plug-in feature-module contract (2026-12-27). A feature module
/// is a unit the user can see in Settings, switch on/off, and —
/// for external modules — add or remove by dropping a DLL into a
/// modules folder, without any core code change.
///
/// This file is pure (no WPF, no file I/O) and compiles into
/// AnyInk.Core.dll, the one assembly an external module DLL may
/// reference. The host (Services/PluginModuleHost.cs, in
/// AnyInk.Platform) discovers, loads, validates and enables
/// modules; Settings/toolbar code only reads the host's
/// descriptors and feature flags.
///
/// Honest scope: registration is descriptor-level. A module
/// declares its features, the toolbar slot each feature wants
/// and the Settings tag it belongs under; the shell decides how
/// a slot is rendered and gates the real feature on
/// PluginModuleHost.IsEnabled(moduleId). OnEnable/OnDisable are
/// lifecycle notifications (log, allocate/release module state),
/// not a sandbox: an external module runs in-process with full
/// trust, exactly like the app's own DLLs.
/// </summary>
public interface IAnyInkFeatureModule
{
    /// <summary>Stable unique id, dotted lowercase segments,
    /// e.g. "anyink.eraser" or "acme.laser-pointer". Persisted
    /// in the disabled-id set, so it must never change between
    /// versions. See PluginModuleLogic.IsValidId.</summary>
    string Id { get; }

    /// <summary>Display name for Settings, e.g. "Eraser".</summary>
    string Name { get; }

    /// <summary>One-line description for Settings.</summary>
    string Description { get; }

    /// <summary>Settings grouping, e.g. "Pen &amp; Tools" or
    /// "Saving &amp; Export". Free text; modules sharing a
    /// category are listed together.</summary>
    string Category { get; }

    /// <summary>Features this module provides. May be empty for
    /// a background-only module, never null.</summary>
    IReadOnlyList<PluginFeature> Features { get; }

    /// <summary>Called when the module becomes active (at
    /// discovery if enabled, or when the user switches it on).
    /// Throwing here marks the module broken and disabled; it
    /// never crashes the host.</summary>
    void OnEnable(IPluginHostContext context);

    /// <summary>Called when the module is switched off or the
    /// host re-discovers/disposes. Throwing is logged and
    /// swallowed.</summary>
    void OnDisable();
}

/// <summary>One feature a module registers.
/// <paramref name="ToolbarSlot"/> names the toolbar area the
/// feature belongs in (e.g. "toolbar.eraser"), or null for a
/// feature with no toolbar presence.
/// <paramref name="SettingsTag"/> names the Settings section the
/// feature's own options live under, or null.</summary>
public sealed record PluginFeature(
    string Id,
    string Name,
    string? ToolbarSlot,
    string? SettingsTag);

/// <summary>What the host hands a module on enable: logging and
/// a way to ask whether another module is currently enabled
/// (feature interdependence without direct references).</summary>
public interface IPluginHostContext
{
    void Log(string kind, string detail);
    bool IsFeatureEnabled(string moduleId);
}

/// <summary>Plain-data snapshot of a module, safe to hand to UI
/// code and to keep after the module's assembly unloads (only
/// strings and PluginFeature records from AnyInk.Core).
/// <paramref name="Error"/> non-null means the module is broken:
/// it is listed in Settings with the reason, always disabled,
/// and contributes no features.</summary>
public sealed record PluginModuleDescriptor(
    string Id,
    string Name,
    string Description,
    string Category,
    bool IsBuiltIn,
    string Source,
    IReadOnlyList<PluginFeature> Features,
    string? Error = null,
    string? Sha256 = null,
    bool NeedsConsent = false)
{
    public bool IsBroken => Error != null;
}

/// <summary>A descriptor plus its resolved enabled state.</summary>
public sealed record PluginModuleState(
    PluginModuleDescriptor Descriptor,
    bool Enabled)
{
    public string Id => Descriptor.Id;
    public bool IsBroken => Descriptor.IsBroken;
}

/// <summary>
/// Pure module logic: id/descriptor validation, merging built-in
/// and discovered modules, resolving enabled state from the
/// persisted disabled-id set, and broken-module entries. No I/O,
/// no reflection — the host feeds it descriptors, tests feed it
/// literals.
/// </summary>
public static class PluginModuleLogic
{
    /// <summary>Category broken modules are listed under.</summary>
    public const string BrokenCategory = "Unavailable";

    /// <summary>Module/feature id rule: 3–64 chars, dot-separated
    /// segments, each segment starts with a lowercase letter and
    /// then lowercase letters/digits/single hyphens (no trailing
    /// hyphen). "anyink.eraser", "acme.laser-pointer" pass;
    /// "Eraser", "anyink..eraser", "-x", "a b" do not.</summary>
    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 3 || id.Length > 64)
            return false;
        foreach (string segment in id.Split('.'))
        {
            if (segment.Length == 0) return false;
            if (segment[0] < 'a' || segment[0] > 'z') return false;
            if (segment[^1] == '-') return false;
            for (int i = 1; i < segment.Length; i++)
            {
                char c = segment[i];
                bool ok = (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') || c == '-';
                if (!ok) return false;
                if (c == '-' && segment[i - 1] == '-') return false;
            }
        }
        return true;
    }

    /// <summary>Validation errors for a descriptor (empty list =
    /// valid). Broken descriptors are not re-validated: their
    /// Error already says what went wrong.</summary>
    public static IReadOnlyList<string> Validate(
        PluginModuleDescriptor? descriptor)
    {
        var errors = new List<string>();
        if (descriptor == null)
        {
            errors.Add("module descriptor is null");
            return errors;
        }
        if (descriptor.IsBroken) return errors;
        if (!IsValidId(descriptor.Id))
            errors.Add($"invalid module id '{descriptor.Id}'");
        if (string.IsNullOrWhiteSpace(descriptor.Name))
            errors.Add("module name is empty");
        if (string.IsNullOrWhiteSpace(descriptor.Category))
            errors.Add("module category is empty");
        if (descriptor.Features == null)
        {
            errors.Add("module feature list is null");
            return errors;
        }
        var featureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PluginFeature? feature in descriptor.Features)
        {
            if (feature == null)
            {
                errors.Add("module contains a null feature");
                continue;
            }
            if (!IsValidId(feature.Id))
                errors.Add($"invalid feature id '{feature.Id}'");
            else if (!featureIds.Add(feature.Id))
                errors.Add($"duplicate feature id '{feature.Id}'");
            if (string.IsNullOrWhiteSpace(feature.Name))
                errors.Add($"feature '{feature.Id}' has an empty name");
        }
        return errors;
    }

    /// <summary>Canonical disabled-id set: trimmed, lowercased,
    /// valid ids only, de-duplicated, sorted. What the host
    /// persists through its save callback.</summary>
    public static IReadOnlyList<string> NormalizeDisabledIds(
        IEnumerable<string>? ids)
    {
        if (ids == null) return Array.Empty<string>();
        return ids
            .Select(id => id?.Trim().ToLowerInvariant())
            .Where(id => IsValidId(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Enabled state (audit fix 2026-12-27): built-in
    /// modules are enabled unless the persisted disabled set
    /// names them. External modules are DISABLED by default and
    /// stay disabled until the user gives explicit per-module
    /// consent in Settings for that exact DLL (name + SHA-256);
    /// consent alone is not enough either — a consented module
    /// the user later switched off stays off. Dropping a DLL
    /// into the modules folder therefore never runs code.</summary>
    public static bool IsEnabled(string moduleId,
        IEnumerable<string>? disabledIds,
        bool isBuiltIn = true, bool consented = false) =>
        (isBuiltIn || consented)
        && !NormalizeDisabledIds(disabledIds)
            .Contains(moduleId, StringComparer.Ordinal);

    /// <summary>Consent record for one external DLL:
    /// "filename.dll|sha256hex" (both lowercased). Binding
    /// consent to the hash means replacing/updating the DLL
    /// silently revokes it — the new file needs fresh consent
    /// in Settings, where name, path and hash are shown.</summary>
    public static string? ConsentKey(string? fileName,
                                     string? sha256Hex)
    {
        string name = (fileName ?? "").Trim().ToLowerInvariant();
        string hash = (sha256Hex ?? "").Trim().ToLowerInvariant();
        if (!name.EndsWith(".dll", StringComparison.Ordinal)
            || name.Contains('|') || name.Contains('/')
            || name.Contains('\\')
            || hash.Length != 64
            || hash.Any(c => !(c is >= '0' and <= '9'
                               or >= 'a' and <= 'f')))
            return null;
        return name + "|" + hash;
    }

    /// <summary>Canonical consent set: valid keys only,
    /// de-duplicated, sorted. What the host persists.</summary>
    public static IReadOnlyList<string> NormalizeConsents(
        IEnumerable<string>? consents)
    {
        if (consents == null) return Array.Empty<string>();
        return consents
            .Select(c =>
            {
                if (c == null) return null;
                int bar = c.IndexOf('|');
                return bar < 0 ? null
                    : ConsentKey(c[..bar], c[(bar + 1)..]);
            })
            .Where(c => c != null)
            .Select(c => c!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>True only when this exact file (name + hash)
    /// has a persisted consent record.</summary>
    public static bool IsConsented(
        IEnumerable<string>? consents,
        string? fileName, string? sha256Hex)
    {
        string? key = ConsentKey(fileName, sha256Hex);
        return key != null
            && NormalizeConsents(consents)
                .Contains(key, StringComparer.Ordinal);
    }

    /// <summary>
    /// Merge built-in and discovered descriptors into display
    /// states. Built-ins keep their registration order and win
    /// id collisions; discovered modules follow sorted by id.
    /// A duplicate id or an invalid descriptor is rejected as a
    /// broken entry (listed with the reason, always disabled)
    /// instead of silently replacing or crashing anything.
    /// Broken entries pass through disabled.
    /// </summary>
    public static IReadOnlyList<PluginModuleState> Merge(
        IEnumerable<PluginModuleDescriptor> builtIn,
        IEnumerable<PluginModuleDescriptor> discovered,
        IEnumerable<string>? disabledIds)
    {
        var disabled = new HashSet<string>(
            NormalizeDisabledIds(disabledIds), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var states = new List<PluginModuleState>();

        void Add(PluginModuleDescriptor descriptor)
        {
            if (descriptor.IsBroken)
            {
                // Broken entries keep their (possibly synthetic)
                // id reserved so a second broken copy of the same
                // DLL is still reported, not merged away.
                seen.Add(descriptor.Id);
                states.Add(new PluginModuleState(descriptor, false));
                return;
            }
            IReadOnlyList<string> errors = Validate(descriptor);
            if (errors.Count > 0)
            {
                states.Add(new PluginModuleState(
                    descriptor with
                    {
                        Error = string.Join("; ", errors),
                        Features = Array.Empty<PluginFeature>(),
                    },
                    false));
                seen.Add(descriptor.Id);
                return;
            }
            if (!seen.Add(descriptor.Id))
            {
                states.Add(new PluginModuleState(
                    descriptor with
                    {
                        Error = $"duplicate module id " +
                                $"'{descriptor.Id}' — the first " +
                                "module with this id wins",
                        Features = Array.Empty<PluginFeature>(),
                    },
                    false));
                return;
            }
            // External modules awaiting consent are never
            // enabled (their DLL was not even loaded).
            states.Add(new PluginModuleState(
                descriptor,
                !descriptor.NeedsConsent
                && !disabled.Contains(descriptor.Id)));
        }

        foreach (PluginModuleDescriptor d in builtIn) Add(d);
        foreach (PluginModuleDescriptor d in discovered
                     .OrderBy(d => d.Id, StringComparer.Ordinal))
            Add(d);
        return states;
    }

    /// <summary>Features contributed by enabled, non-broken
    /// modules, in module order, first registration of a feature
    /// id winning (a duplicate never reaches the toolbar twice).</summary>
    public static IReadOnlyList<PluginFeature> EnabledFeatures(
        IEnumerable<PluginModuleState> states)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var features = new List<PluginFeature>();
        foreach (PluginModuleState state in states)
        {
            if (!state.Enabled || state.IsBroken) continue;
            foreach (PluginFeature feature in state.Descriptor.Features)
                if (seen.Add(feature.Id))
                    features.Add(feature);
        }
        return features;
    }

    /// <summary>Broken-entry descriptor for a DLL/type that could
    /// not load. The id is derived deterministically from the
    /// source file name so Settings shows a stable row; the
    /// module is never enabled and has no features.</summary>
    public static PluginModuleDescriptor Broken(
        string source, string error, string? suggestedId = null)
    {
        string fileName = source;
        int slash = Math.Max(source.LastIndexOf('/'),
                             source.LastIndexOf('\\'));
        if (slash >= 0) fileName = source[(slash + 1)..];
        if (fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^4];

        string id = IsValidId(suggestedId)
            ? suggestedId!
            : "broken." + SanitizeSegment(fileName);
        return new PluginModuleDescriptor(
            Id: id,
            Name: fileName.Length > 0 ? fileName : "Unknown module",
            Description: "This module could not be loaded.",
            Category: BrokenCategory,
            IsBuiltIn: false,
            Source: source,
            Features: Array.Empty<PluginFeature>(),
            Error: string.IsNullOrWhiteSpace(error)
                ? "unknown load error" : error.Trim());
    }

    private static string SanitizeSegment(string text)
    {
        var chars = new List<char>();
        foreach (char c in text.ToLowerInvariant())
        {
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                chars.Add(c);
            else if (chars.Count > 0 && chars[^1] != '-')
                chars.Add('-');
        }
        while (chars.Count > 0 && chars[^1] == '-')
            chars.RemoveAt(chars.Count - 1);
        // Segment must start with a letter.
        if (chars.Count == 0 || chars[0] < 'a' || chars[0] > 'z')
            chars.Insert(0, 'm');
        string segment = new(chars.ToArray());
        return segment.Length > 40 ? segment[..40].TrimEnd('-') : segment;
    }
}
