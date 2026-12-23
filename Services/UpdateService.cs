using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AhsAnnotate.Services;

/// <summary>A parsed version tag such as v0.2.2 or v1.0.0-beta.1.</summary>
public sealed record AppVersion(int Major, int Minor, int Patch, string? Prerelease = null)
    : IComparable<AppVersion>
{
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public int CompareTo(AppVersion? other)
    {
        if (other == null) return 1;
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        // A stable release is newer than a prerelease of the same core version.
        if (!IsPrerelease && other.IsPrerelease) return 1;
        if (IsPrerelease && !other.IsPrerelease) return -1;
        return string.Compare(Prerelease, other.Prerelease, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() =>
        IsPrerelease ? $"{Major}.{Minor}.{Patch}-{Prerelease}" : $"{Major}.{Minor}.{Patch}";

    /// <summary>Parses "v0.2.2", "0.2.2", "v1.0" or "v1.0.0-beta.1". Null if malformed.</summary>
    public static AppVersion? Parse(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        string s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        string? prerelease = null;
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = s[(dash + 1)..];
            s = s[..dash];
            if (prerelease.Length == 0) return null;
        }
        int plus = s.IndexOf('+'); // build metadata, ignored
        if (plus >= 0) s = s[..plus];
        string[] parts = s.Split('.');
        if (parts.Length is < 1 or > 3) return null;
        var nums = new int[3];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0) return null;
        return new AppVersion(nums[0], nums[1], nums[2], prerelease);
    }
}

/// <summary>A newer release found on GitHub, with its exe asset.
/// <paramref name="Sha256Digest"/> is the asset's SHA-256 (lower-case
/// hex) from the GitHub API "digest" field when GitHub provides one;
/// null on the redirect fallback / older assets, where size + MZ
/// header remain the checks (and the absence is logged).</summary>
public sealed record UpdateInfo(AppVersion Version, string DownloadUrl, long AssetSize,
                                string ReleasePageUrl, string? Sha256Digest = null);

public enum UpdateCheckStatus
{
    UpdateAvailable,
    UpToDate,
    /// <summary>Newer version exists but has no usable AnyInk.exe asset.</summary>
    NoAsset,
    /// <summary>Network/parse failure; automatic checks stay silent.</summary>
    Failed
}

/// <summary>Why a check failed. Kept distinct so the UI never blames
/// "no internet" for a GitHub rate limit, a block, or a timeout — the
/// exact confusion seen on the PC (online, smartboard fine) in v0.6.9.</summary>
public enum UpdateFailureKind
{
    None,
    /// <summary>GitHub API unauthenticated limit (60/hour per IP) hit.</summary>
    RateLimited,
    /// <summary>403/401/451 without rate-limit headers: proxy, firewall
    /// or antivirus likely blocking the app or api.github.com.</summary>
    Blocked,
    Timeout,
    /// <summary>DNS/connect/TLS failure: genuinely unreachable.</summary>
    Network,
    ServerError,
    BadResponse
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateInfo? Info = null,
                                       AppVersion? LatestVersion = null, string? ReleasePageUrl = null,
                                       UpdateFailureKind Failure = UpdateFailureKind.None,
                                       string? FailureDetail = null);

/// <summary>
/// In-app updating from GitHub Releases (Ahsann4567/AnyInk). The check
/// is silent-failing and never blocks startup or annotating. Downloads go to
/// %AppData%/AnyInk/updates/ and are verified (SHA-256 digest from the
/// GitHub API when present, else size + MZ header) over an exact-host
/// allowlist with manually checked redirects. The downloaded exe itself
/// then runs once as the swap helper ("--apply-update", see
/// <see cref="TryRunApplyUpdateHelper"/>) — no PowerShell and no
/// execution-policy bypass. Pure parsing/comparison logic is kept
/// WPF-free so it can be unit-tested.
/// </summary>
public static class UpdateService
{
    public const string LatestReleaseApiUrl =
        "https://api.github.com/repos/Ahsann4567/AnyInk/releases/latest";
    public const string ReleasesPageUrl =
        "https://github.com/Ahsann4567/AnyInk/releases";
    /// <summary>Non-API fallback: github.com redirects this to
    /// /releases/tag/vX.Y.Z. The web host is not subject to the API's
    /// 60/hour unauthenticated rate limit, so the check still works
    /// when api.github.com is limited or blocked on one machine.</summary>
    public const string LatestReleasePageUrl =
        "https://github.com/Ahsann4567/AnyInk/releases/latest";
    public const string AssetName = "AnyInk.exe";
    /// <summary>Portable asset name (user request 2026-12-22). This
    /// build prefers it; releases keep AnyInk.exe too until every
    /// installed updater understands the portable name.</summary>
    public const string PortableAssetName = "AnyInk-Portable.exe";
    /// <summary>Pre-rename asset name. Installed AhsAnnotate builds
    /// match ONLY this exact name, so every AnyInk release must also
    /// upload a copy of the exe as AhsAnnotate.exe or old installs
    /// will never see the update. This build accepts either.</summary>
    public const string LegacyAssetName = "AhsAnnotate.exe";
    /// <summary>32-bit (win-x86) portable asset. A 32-bit install
    /// must only ever update to the x86 build, and a 64-bit
    /// install never to x86 (Note supported both; so does AnyInk).</summary>
    public const string PortableX86AssetName = "AnyInk-Portable-x86.exe";
    public static bool IsX86Process =>
        RuntimeInformation.ProcessArchitecture == Architecture.X86;
    /// <summary>Asset names this process may update to, best first.</summary>
    public static string[] AssetNamesFor(bool x86) => x86
        ? new[] { PortableX86AssetName }
        : new[] { PortableAssetName, AssetName, LegacyAssetName };

    public static string AppDataDir => AnnotationStore.AppDataDir;

    public static string UpdatesDir => Path.Combine(AppDataDir, "updates");

    public static AppVersion CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? new AppVersion(0, 0, 0)
                             : new AppVersion(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    // ----- Pure logic (unit-tested) -----

    /// <summary>Exact hosts a release download may touch, including
    /// every redirect hop: github.com serves the asset address and
    /// redirects to GitHub's release-asset storage. No wildcard
    /// subdomains — raw/camo/etc. githubusercontent hosts never
    /// serve release assets and are not trusted here.</summary>
    private static readonly HashSet<string> TrustedDownloadHosts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github-releases.githubusercontent.com"
        };

    /// <summary>Only HTTPS (default port) downloads from the exact
    /// GitHub release hosts above are trusted.</summary>
    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
               TrustedDownloadHosts.Contains(uri.Host);
    }

    /// <summary>Normalises a GitHub asset digest ("sha256:&lt;64 hex&gt;",
    /// bare hex also accepted) to lower-case hex. Null when absent
    /// or malformed — callers treat a present-but-malformed digest
    /// as unverifiable and fail closed.</summary>
    public static string? TryNormalizeSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        string s = digest.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            s = s["sha256:".Length..].Trim();
        if (s.Length != 64) return null;
        foreach (char c in s)
            if (!Uri.IsHexDigit(c)) return null;
        return s.ToLowerInvariant();
    }

    /// <summary>SHA-256 of a file as lower-case hex.</summary>
    public static string ComputeSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>True only when the file's SHA-256 equals the expected
    /// digest (constant-time compare). Malformed expected digest or
    /// an unreadable file is a mismatch, never a pass.</summary>
    public static bool Sha256MatchesFile(string path, string? expectedDigest)
    {
        string? expected = TryNormalizeSha256Digest(expectedDigest);
        if (expected == null) return false;
        try
        {
            byte[] actual = Convert.FromHexString(ComputeSha256Hex(path));
            return CryptographicOperations.FixedTimeEquals(
                actual, Convert.FromHexString(expected));
        }
        catch { return false; }
    }

    /// <summary>
    /// Parses a GitHub "latest release" JSON payload. Only stable releases
    /// newer than <paramref name="current"/> count as an update; a newer
    /// release without a trusted AnyInk.exe asset reports NoAsset.
    /// </summary>
    public static UpdateCheckResult ParseRelease(string? json, AppVersion? current, bool? x86 = null)
    {
        if (string.IsNullOrWhiteSpace(json) || current == null)
            return new(UpdateCheckStatus.Failed, Failure: UpdateFailureKind.BadResponse);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(UpdateCheckStatus.Failed, Failure: UpdateFailureKind.BadResponse);

            string? tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            var latest = AppVersion.Parse(tag);
            if (latest == null) return new(UpdateCheckStatus.Failed, Failure: UpdateFailureKind.BadResponse);

            string? page = root.TryGetProperty("html_url", out var h) ? h.GetString() : null;
            if (!IsTrustedDownloadUrl(page)) page = ReleasesPageUrl;

            // Stable channel only: prereleases are never offered in-app.
            if (latest.IsPrerelease || latest.CompareTo(current) <= 0)
                return new(UpdateCheckStatus.UpToDate, LatestVersion: latest, ReleasePageUrl: page);

            if (root.TryGetProperty("assets", out var assets) &&
                assets.ValueKind == JsonValueKind.Array)
            {
                // Architecture-matched assets only, best name first:
                // x86 process -> x86 portable; x64 -> portable,
                // AnyInk.exe, legacy copy. Never cross architectures.
                var wanted = AssetNamesFor(x86 ?? IsX86Process);
                var ordered = assets.EnumerateArray()
                    .OrderBy(a =>
                    {
                        string? n = a.TryGetProperty("name", out var nv)
                            ? nv.GetString() : null;
                        int i = Array.FindIndex(wanted, w =>
                            string.Equals(n, w,
                                StringComparison.OrdinalIgnoreCase));
                        return i < 0 ? int.MaxValue : i;
                    });
                foreach (var asset in ordered)
                {
                    string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (!wanted.Any(w => string.Equals(name, w,
                            StringComparison.OrdinalIgnoreCase))) continue;
                    string? url = asset.TryGetProperty("browser_download_url", out var u)
                        ? u.GetString() : null;
                    long size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz)
                        ? sz : 0;
                    // GitHub API asset digest ("sha256:..."). Absent
                    // (older assets) keeps the size/MZ checks; present
                    // but malformed is unverifiable, so that asset is
                    // not offered at all (fail closed).
                    string? rawDigest = asset.TryGetProperty("digest", out var d) &&
                                        d.ValueKind == JsonValueKind.String
                        ? d.GetString() : null;
                    string? digest = TryNormalizeSha256Digest(rawDigest);
                    if (!string.IsNullOrWhiteSpace(rawDigest) && digest == null)
                        continue;
                    if (url != null && size > 0 && IsTrustedDownloadUrl(url))
                        return new(UpdateCheckStatus.UpdateAvailable,
                                   new UpdateInfo(latest, url, size, page!, digest),
                                   latest, page);
                }
            }
            return new(UpdateCheckStatus.NoAsset, LatestVersion: latest, ReleasePageUrl: page);
        }
        catch
        {
            return new(UpdateCheckStatus.Failed, Failure: UpdateFailureKind.BadResponse);
        }
    }

    /// <summary>
    /// Banner shows for a newer version unless the user already dismissed
    /// that exact version (or a newer one); a still-newer release nags again.
    /// </summary>
    public static bool ShouldShowBanner(UpdateInfo? info, AppVersion? current, AppVersion? dismissed) =>
        info?.Version != null && current != null &&
        info.Version.CompareTo(current) > 0 &&
        (dismissed == null || info.Version.CompareTo(dismissed) > 0);

    /// <summary>Classifies an HTTP status from GitHub. 403/429 with
    /// X-RateLimit-Remaining: 0 or Retry-After is the API rate limit;
    /// a bare 403 is a block (proxy/firewall/antivirus), not "no internet".</summary>
    public static UpdateFailureKind ClassifyHttpStatus(
        int statusCode, string? rateLimitRemaining, string? retryAfter)
    {
        bool limited = string.Equals(rateLimitRemaining?.Trim(), "0", StringComparison.Ordinal)
                       || !string.IsNullOrWhiteSpace(retryAfter);
        return statusCode switch
        {
            403 or 429 when limited => UpdateFailureKind.RateLimited,
            429 => UpdateFailureKind.RateLimited,
            401 or 403 or 451 => UpdateFailureKind.Blocked,
            >= 500 => UpdateFailureKind.ServerError,
            _ => UpdateFailureKind.BadResponse
        };
    }

    /// <summary>Extracts the version from a /releases/latest redirect
    /// target (.../releases/tag/v0.7.0). Null if not that shape or not
    /// on github.com.</summary>
    public static AppVersion? ParseTagFromRedirect(string? location)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return null;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return null;
        string[] seg = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int i = Array.IndexOf(seg, "tag");
        if (i < 0 || i + 1 >= seg.Length) return null;
        return AppVersion.Parse(Uri.UnescapeDataString(seg[i + 1]));
    }

    /// <summary>Builds a result from just a version tag (redirect
    /// fallback, no API payload). The download URL is the standard
    /// release-asset address; size is unknown (0) and verified by MZ
    /// header + content length at download time instead.</summary>
    public static UpdateCheckResult ResultFromTag(AppVersion? latest, AppVersion? current, bool? x86 = null)
    {
        if (latest == null || current == null)
            return new(UpdateCheckStatus.Failed, Failure: UpdateFailureKind.BadResponse);
        string page = $"{ReleasesPageUrl}/tag/v{latest}";
        if (latest.IsPrerelease || latest.CompareTo(current) <= 0)
            return new(UpdateCheckStatus.UpToDate, LatestVersion: latest, ReleasePageUrl: page);
        string asset = AssetNamesFor(x86 ?? IsX86Process)[0];
        string url = $"{ReleasesPageUrl}/download/v{latest}/{asset}";
        return new(UpdateCheckStatus.UpdateAvailable,
                   new UpdateInfo(latest, url, 0, page), latest, page);
    }

    /// <summary>User-facing reason for a failed check (manual check only;
    /// automatic checks stay silent). Never says "no internet" unless
    /// the network itself was unreachable.</summary>
    public static string FailureMessage(UpdateFailureKind kind) => kind switch
    {
        UpdateFailureKind.RateLimited =>
            "GitHub is rate-limiting update checks from this network right now. " +
            "Please try again in a while. কিছুক্ষণ পরে আবার চেষ্টা করুন।",
        UpdateFailureKind.Blocked =>
            "The update check was blocked (firewall, antivirus or proxy?). " +
            "Update check বাধা পেয়েছে।",
        UpdateFailureKind.Timeout =>
            "The update check timed out. Please try again. আবার চেষ্টা করুন।",
        UpdateFailureKind.ServerError =>
            "GitHub returned an error. Please try again later. পরে আবার চেষ্টা করুন।",
        UpdateFailureKind.Network =>
            "Could not reach GitHub — check the internet connection. " +
            "Internet connection দেখুন।",
        _ => "Could not check for updates. Update check করা যায়নি।"
    };

    // Dismissed-version persistence (%AppData%/AnyInk/update-state.json).

    private sealed class UpdateState { public string? DismissedVersion { get; set; } }

    public static AppVersion? LoadDismissedVersion(string? appDataDir)
    {
        if (string.IsNullOrEmpty(appDataDir)) return null;
        try
        {
            string file = Path.Combine(appDataDir, "update-state.json");
            if (!File.Exists(file)) return null;
            var state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(file));
            return AppVersion.Parse(state?.DismissedVersion);
        }
        catch { return null; }
    }

    public static void SaveDismissedVersion(string? appDataDir, AppVersion? version)
    {
        if (string.IsNullOrEmpty(appDataDir) || version == null) return;
        try
        {
            Directory.CreateDirectory(appDataDir);
            string file = Path.Combine(appDataDir, "update-state.json");
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(
                new UpdateState { DismissedVersion = version.ToString() }));
            File.Move(tmp, file, overwrite: true);
        }
        catch { /* best-effort: worst case the banner shows again */ }
    }

    /// <summary>Basic sanity check: a real Windows exe starts with "MZ".</summary>
    public static bool IsMzFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch { return false; }
    }

    public static string DownloadedExePath(string updatesDir, AppVersion version) =>
        Path.Combine(updatesDir, $"AnyInk-{version}.exe");

    // ----- Self-update helper (no PowerShell) -----

    /// <summary>First argument of the swap-helper invocation. The
    /// downloaded exe is launched with this flag; App.OnStartup must
    /// hand its args to <see cref="TryRunApplyUpdateHelper"/> before
    /// creating any window, so the helper never opens the UI.</summary>
    public const string ApplyUpdateArg = "--apply-update";

    /// <summary>Parsed, shape-validated helper invocation:
    /// --apply-update &lt;pid&gt; &lt;targetExe&gt; &lt;downloadedExe&gt;
    /// &lt;sha256|-&gt; [relaunchFile].</summary>
    public sealed record ApplyUpdateRequest(
        int ProcessId, string TargetExe, string DownloadedExe,
        string? Sha256Digest, string? RelaunchArgument);

    /// <summary>Arguments for launching the downloaded exe as the
    /// swap helper (pass via ProcessStartInfo.ArgumentList, so paths
    /// with spaces need no quoting).</summary>
    public static string[] BuildApplyUpdateArguments(
        int processId, string targetExe, string downloadedExe,
        string? sha256Digest, string? relaunchArgument)
    {
        var args = new List<string>
        {
            ApplyUpdateArg, processId.ToString(), targetExe, downloadedExe,
            TryNormalizeSha256Digest(sha256Digest) ?? "-"
        };
        if (!string.IsNullOrEmpty(relaunchArgument)) args.Add(relaunchArgument);
        return args.ToArray();
    }

    /// <summary>Validates helper argument shape. The downloaded file
    /// must carry our download naming (AnyInk-&lt;version&gt;.exe), both
    /// paths must be .exe files and different from each other, and a
    /// supplied digest must be well-formed — anything else is refused
    /// before any file is touched.</summary>
    public static bool TryParseApplyUpdateArgs(
        string[]? args, out ApplyUpdateRequest? request)
    {
        request = null;
        if (args == null || args.Length is < 5 or > 6) return false;
        if (!string.Equals(args[0], ApplyUpdateArg, StringComparison.Ordinal))
            return false;
        if (!int.TryParse(args[1], out int pid) || pid <= 0) return false;
        string target, downloaded;
        try
        {
            target = Path.GetFullPath(args[2]);
            downloaded = Path.GetFullPath(args[3]);
        }
        catch { return false; }
        if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !downloaded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        string downloadedName = Path.GetFileName(downloaded);
        if (!downloadedName.StartsWith("AnyInk-", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(target, downloaded, StringComparison.OrdinalIgnoreCase))
            return false;
        string? digest = null;
        if (!string.IsNullOrWhiteSpace(args[4]) && args[4].Trim() != "-")
        {
            digest = TryNormalizeSha256Digest(args[4]);
            if (digest == null) return false;
        }
        request = new ApplyUpdateRequest(pid, target, downloaded, digest,
                                         args.Length == 6 ? args[5] : null);
        return true;
    }

    /// <summary>
    /// Entry check for App.OnStartup: returns false for a normal
    /// launch (caller continues starting the app); for an
    /// "--apply-update" invocation it runs the whole swap and
    /// returns true (caller shuts down without opening a window).
    /// Never throws. The helper waits for the old process to exit,
    /// swaps the exe keeping a .old backup until the copy verifies
    /// (size + MZ + SHA-256 of the copy), restores the backup on
    /// failure, then relaunches the target — the old version if the
    /// swap failed after the old process had already exited, so the
    /// user is never left with no app. A validation failure before
    /// the wait does not relaunch: the old app is still running and
    /// shows its own fallback message.
    /// </summary>
    public static bool TryRunApplyUpdateHelper(string[]? args)
    {
        if (args == null || args.Length == 0 ||
            !string.Equals(args[0], ApplyUpdateArg, StringComparison.Ordinal))
            return false;
        try
        {
            RunApplyUpdateHelper(args);
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ApplyUpdateHelper");
        }
        return true;
    }

    private static void RunApplyUpdateHelper(string[] args)
    {
        if (!TryParseApplyUpdateArgs(args, out var req) || req == null)
        {
            ErrorLog.AppendInfo("Apply-update helper refused malformed arguments.",
                                "ApplyUpdateHelper");
            return;
        }
        // Validate the downloaded exe before waiting: a bad file
        // fails fast while the old app can still show its fallback.
        if (!File.Exists(req.DownloadedExe) || !IsMzFile(req.DownloadedExe) ||
            (req.Sha256Digest != null &&
             !Sha256MatchesFile(req.DownloadedExe, req.Sha256Digest)))
        {
            LogUpdate(req, "downloaded exe failed verification, kept old exe");
            return;
        }
        string sourceHash = ComputeSha256Hex(req.DownloadedExe);
        long sourceLength = new FileInfo(req.DownloadedExe).Length;

        WaitForOldProcess(req.ProcessId);

        bool done = false;
        string backup = req.TargetExe + ".old";
        for (int i = 0; i < 30 && !done; i++)
        {
            try
            {
                // Stale backup from an earlier crash, with a live
                // target beside it: the target wins.
                if (File.Exists(backup) && File.Exists(req.TargetExe))
                    File.Delete(backup);
                if (File.Exists(req.TargetExe))
                    File.Move(req.TargetExe, backup);
                File.Copy(req.DownloadedExe, req.TargetExe);
                if (!File.Exists(req.TargetExe) ||
                    new FileInfo(req.TargetExe).Length != sourceLength ||
                    !IsMzFile(req.TargetExe) ||
                    !Sha256MatchesFile(req.TargetExe, sourceHash))
                    throw new InvalidDataException("copied exe did not verify");
                done = true;
            }
            catch
            {
                // Restore the old exe if the copy is missing/bad;
                // a verified target is never deleted here because
                // reaching catch means verification did not pass.
                try
                {
                    if (File.Exists(req.TargetExe) &&
                        !Sha256MatchesFile(req.TargetExe, sourceHash))
                        File.Delete(req.TargetExe);
                    if (!File.Exists(req.TargetExe) && File.Exists(backup))
                        File.Move(backup, req.TargetExe);
                }
                catch { /* retry loop / final restore below */ }
                if (i < 29) Thread.Sleep(500);
            }
        }
        if (done)
        {
            try { File.Delete(backup); } catch { /* stale .old is harmless */ }
            // The helper is running from the downloaded exe, so
            // Windows will not let it delete itself; the relaunched
            // app cleans it up on startup (CleanupStaleDownloads).
            try { File.Delete(req.DownloadedExe); } catch { /* expected */ }
            LogUpdate(req, $"updated {req.TargetExe}");
        }
        else
        {
            try
            {
                if (!File.Exists(req.TargetExe) && File.Exists(backup))
                    File.Move(backup, req.TargetExe);
            }
            catch { /* nothing more we can do */ }
            LogUpdate(req, "update failed, kept old exe");
        }
        Relaunch(req);
    }

    private static void WaitForOldProcess(int processId)
    {
        if (processId == Environment.ProcessId) return;
        try
        {
            using var old = Process.GetProcessById(processId);
            old.WaitForExit(120_000);
        }
        catch
        {
            // Already exited (or pid gone): proceed to the swap,
            // whose retry loop rides out a still-locked target.
        }
    }

    private static void Relaunch(ApplyUpdateRequest req)
    {
        try
        {
            if (!File.Exists(req.TargetExe)) return;
            var start = new ProcessStartInfo
            {
                FileName = req.TargetExe,
                WorkingDirectory = Path.GetDirectoryName(req.TargetExe) ?? "",
                UseShellExecute = false
            };
            // Only reopen a document the app itself could have had
            // open; anything else is dropped, never passed through.
            if (!string.IsNullOrEmpty(req.RelaunchArgument) &&
                File.Exists(req.RelaunchArgument) &&
                IsRelaunchableFile(req.RelaunchArgument))
                start.ArgumentList.Add(req.RelaunchArgument);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ApplyUpdateHelper:Relaunch");
        }
    }

    private static bool IsRelaunchableFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ".pdf" || ProjectFile.IsProjectPath(path) ||
               ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp";
    }

    private static void LogUpdate(ApplyUpdateRequest req, string message)
    {
        try
        {
            string? dir = Path.GetDirectoryName(req.DownloadedExe);
            if (!string.IsNullOrEmpty(dir))
                File.AppendAllText(Path.Combine(dir, "update.log"),
                    $"{DateTime.Now:yyyy-MM-ddTHH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* logging must never block the swap */ }
        ErrorLog.AppendInfo(message, "ApplyUpdateHelper");
    }

    /// <summary>Removes leftovers from the updates folder on startup:
    /// partial downloads, the old PowerShell helper script, and
    /// downloaded exes at or below the running version (already
    /// applied — the helper cannot delete the file it ran from).
    /// A downloaded newer version awaiting restart is kept.
    /// Returns how many files were removed; never throws.</summary>
    public static int CleanupStaleDownloads(string updatesDir, AppVersion current)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(updatesDir)) return 0;
            foreach (string file in Directory.EnumerateFiles(updatesDir))
            {
                string name = Path.GetFileName(file);
                bool stale =
                    name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("apply-update.ps1", StringComparison.OrdinalIgnoreCase) ||
                    IsAppliedDownload(name, current);
                if (!stale) continue;
                try { File.Delete(file); removed++; }
                catch { /* locked leftover; next startup retries */ }
            }
        }
        catch { /* cleanup must never block startup */ }
        return removed;
    }

    private static bool IsAppliedDownload(string fileName, AppVersion current)
    {
        const string prefix = "AnyInk-";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        var version = AppVersion.Parse(fileName[prefix.Length..^4]);
        return version != null && version.CompareTo(current) <= 0;
    }

    // ----- Network -----

    private static HttpClient CreateClient(bool allowRedirect = true)
    {
        // Explicit handler: system proxy (school/office networks),
        // TLS 1.2+ only (GitHub requires it; older defaults on some
        // machines negotiate down and get refused), bounded connect.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowRedirect,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseProxy = true,
            Proxy = HttpClient.DefaultProxy,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"AnyInk/{CurrentVersion} (+https://github.com/Ahsann4567/AnyInk)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static string? Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : null;

    private static UpdateCheckResult Fail(UpdateFailureKind kind, string detail) =>
        new(UpdateCheckStatus.Failed, Failure: kind, FailureDetail: detail);

    /// <summary>One API attempt. Returns null on a transient failure
    /// worth retrying/falling back from, with the reason in
    /// <paramref name="failure"/>.</summary>
    private static async Task<UpdateCheckResult?> TryApiAsync(
        CancellationToken ct, Action<UpdateCheckResult> setFailure)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            // No auto-redirect: api.github.com must answer directly;
            // a redirect (e.g. renamed repo) falls through to the
            // github.com redirect check instead of being followed
            // to an unchecked host.
            using var client = CreateClient(allowRedirect: false);
            using var response = await client.GetAsync(LatestReleaseApiUrl, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var kind = ClassifyHttpStatus((int)response.StatusCode,
                    Header(response, "X-RateLimit-Remaining"),
                    Header(response, "Retry-After"));
                setFailure(Fail(kind, $"api.github.com HTTP {(int)response.StatusCode}"));
                return null;
            }
            string json = await response.Content.ReadAsStringAsync(timeout.Token);
            var result = ParseRelease(json, CurrentVersion);
            if (result.Status == UpdateCheckStatus.Failed)
            {
                setFailure(Fail(UpdateFailureKind.BadResponse, "unparseable API payload"));
                return null;
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            setFailure(Fail(UpdateFailureKind.Timeout, "api.github.com timed out"));
            return null;
        }
        catch (HttpRequestException ex)
        {
            setFailure(Fail(UpdateFailureKind.Network, ex.Message));
            return null;
        }
    }

    /// <summary>Redirect fallback via github.com (not rate-limited like
    /// the API). HEAD first; some proxies refuse HEAD, so GET on failure
    /// of the HEAD request itself.</summary>
    private static async Task<UpdateCheckResult?> TryRedirectAsync(
        CancellationToken ct, Action<UpdateCheckResult> setFailure)
    {
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Get })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var client = CreateClient(allowRedirect: false);
                using var request = new HttpRequestMessage(method, LatestReleasePageUrl);
                using var response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                int code = (int)response.StatusCode;
                if (code is >= 300 and < 400)
                {
                    var version = ParseTagFromRedirect(
                        response.Headers.Location?.ToString());
                    if (version != null) return ResultFromTag(version, CurrentVersion);
                    setFailure(Fail(UpdateFailureKind.BadResponse,
                        "redirect without a version tag"));
                    return null;
                }
                if (method == HttpMethod.Head && code is 403 or 405) continue;
                setFailure(Fail(ClassifyHttpStatus(code,
                        Header(response, "X-RateLimit-Remaining"),
                        Header(response, "Retry-After")),
                    $"github.com HTTP {code}"));
                return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                setFailure(Fail(UpdateFailureKind.Timeout, "github.com timed out"));
                return null;
            }
            catch (HttpRequestException ex)
            {
                if (method == HttpMethod.Head) continue;
                setFailure(Fail(UpdateFailureKind.Network, ex.Message));
                return null;
            }
        }
        return null;
    }

    /// <summary>Checks GitHub for a newer release. Never throws.
    /// API first (rich asset data), one retry on transient failure,
    /// then the github.com redirect fallback — so a rate-limited or
    /// blocked api.github.com on one machine no longer reads as
    /// "no internet" while the browser works fine.</summary>
    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        UpdateCheckResult? failure = null;
        void SetFailure(UpdateCheckResult f) => failure = f;
        try
        {
            var result = await TryApiAsync(ct, SetFailure);
            if (result != null) return result;
            // Rate limit / block will not heal in a second; transient
            // network/timeout/server errors get one quick retry.
            if (failure?.Failure is UpdateFailureKind.Network
                or UpdateFailureKind.Timeout or UpdateFailureKind.ServerError)
            {
                await Task.Delay(800, ct);
                result = await TryApiAsync(ct, SetFailure);
                if (result != null) return result;
            }
            result = await TryRedirectAsync(ct, SetFailure);
            if (result != null) return result;
        }
        catch (OperationCanceledException)
        {
            return Fail(UpdateFailureKind.Timeout, "check cancelled");
        }
        catch (Exception ex)
        {
            failure ??= Fail(UpdateFailureKind.Network, ex.Message);
        }
        var final = failure ?? Fail(UpdateFailureKind.BadResponse, "unknown");
        ErrorLog.AppendInfo(
            $"Update check failed: {final.Failure} ({final.FailureDetail})",
            "UpdateCheck");
        return final;
    }

    /// <summary>Hard cap on a downloaded exe (the real one is
    /// ~70 MB): a compromised or mistaken asset cannot fill the disk.</summary>
    public const long MaxDownloadBytes = 1024L * 1024 * 1024;

    /// <summary>Single-flight: concurrent download requests queue
    /// here instead of racing on the same .part file; a queued
    /// request then reuses the finished download.</summary>
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    /// <summary>
    /// Downloads the update exe into the updates folder with progress
    /// (0–100). Reuses an already-downloaded complete file. Every
    /// redirect hop must stay on the trusted-host allowlist.
    /// Verifies exact size (when known), MZ header and — when the
    /// GitHub API supplied one — the SHA-256 digest, failing closed
    /// on any mismatch; without a digest the size/MZ checks stand
    /// and the absence is logged. The .part file is removed on
    /// cancel/failure. Throws on failure/cancel.
    /// </summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, string updatesDir,
                                                   IProgress<int>? progress, CancellationToken ct)
    {
        if (info == null) throw new InvalidDataException("No update information.");
        if (!IsTrustedDownloadUrl(info.DownloadUrl))
            throw new InvalidDataException("Update download address is not trusted.");
        if (info.AssetSize > MaxDownloadBytes)
            throw new InvalidDataException("Update download is unexpectedly large.");
        await DownloadGate.WaitAsync(ct);
        try
        {
            return await DownloadCoreAsync(info, updatesDir, progress, ct);
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static async Task<string> DownloadCoreAsync(
        UpdateInfo info, string updatesDir, IProgress<int>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(updatesDir);
        string finalPath = DownloadedExePath(updatesDir, info.Version);
        if (File.Exists(finalPath) && info.AssetSize > 0 &&
            new FileInfo(finalPath).Length == info.AssetSize && IsMzFile(finalPath))
        {
            if (info.Sha256Digest == null)
            {
                LogMissingDigest(info);
                progress?.Report(100);
                return finalPath;
            }
            if (Sha256MatchesFile(finalPath, info.Sha256Digest))
            {
                progress?.Report(100);
                return finalPath;
            }
            // Cached file does not match the release digest: never
            // install it; drop it and download a fresh copy, which
            // must then pass the same check below.
            ErrorLog.AppendInfo(
                $"Cached update v{info.Version} failed SHA-256 verification; re-downloading.",
                "UpdateDownload");
            TryDelete(finalPath);
        }

        string partPath = finalPath + ".part";
        bool moved = false;
        try
        {
            using var client = CreateClient(allowRedirect: false);
            using var response = await GetFollowingTrustedRedirectsAsync(
                client, info.DownloadUrl, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content == null)
                throw new InvalidDataException("Update download returned no content.");

            long limit = info.AssetSize > 0 ? info.AssetSize : MaxDownloadBytes;
            long total = info.AssetSize > 0
                ? info.AssetSize
                : response.Content.Headers.ContentLength ?? 0;
            long done = 0;
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(
                             partPath, FileMode.Create, FileAccess.Write,
                             FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    done += read;
                    if (done > limit)
                        throw new InvalidDataException(
                            "Downloaded file was larger than the release. Please try again.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    if (total > 0)
                        progress?.Report((int)Math.Min(100, done * 100 / total));
                }
            }

            // AssetSize 0 = redirect fallback (size unknown): accept
            // on MZ header + a plausible size instead of exact match.
            long downloaded = new FileInfo(partPath).Length;
            if ((info.AssetSize > 0 && downloaded != info.AssetSize) ||
                downloaded < 1024 * 1024 || !IsMzFile(partPath))
                throw new InvalidDataException(
                    "Downloaded file did not match the release (size or format). Please try again.");
            if (info.Sha256Digest != null)
            {
                if (!Sha256MatchesFile(partPath, info.Sha256Digest))
                    throw new InvalidDataException(
                        "Downloaded file failed its SHA-256 integrity check " +
                        "and was discarded. Please try again.");
            }
            else
            {
                LogMissingDigest(info);
            }
            File.Move(partPath, finalPath, overwrite: true);
            moved = true;
            progress?.Report(100);
            return finalPath;
        }
        finally
        {
            // Cancel/failure/mismatch never leaves a .part behind.
            if (!moved) TryDelete(partPath);
        }
    }

    private static void LogMissingDigest(UpdateInfo info) =>
        ErrorLog.AppendInfo(
            $"Update v{info.Version} has no SHA-256 digest from GitHub; " +
            "verified by size and MZ header only.",
            "UpdateDownload");

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* startup cleanup retries stale leftovers */ }
    }

    /// <summary>GET with manually followed redirects (max 5): each
    /// hop's target must be on the trusted-host allowlist, so a
    /// redirect can never send the download to a foreign host.
    /// The caller owns the returned response.</summary>
    private static async Task<HttpResponseMessage> GetFollowingTrustedRedirectsAsync(
        HttpClient client, string url, CancellationToken ct)
    {
        string current = url;
        for (int hop = 0; ; hop++)
        {
            var response = await client.GetAsync(
                current, HttpCompletionOption.ResponseHeadersRead, ct);
            int code = (int)response.StatusCode;
            if (code is not (301 or 302 or 303 or 307 or 308))
                return response;
            Uri? location = response.Headers.Location;
            response.Dispose();
            if (location == null || hop >= 5)
                throw new InvalidDataException(
                    "Update download redirected too many times.");
            var next = new Uri(new Uri(current), location);
            if (!IsTrustedDownloadUrl(next.ToString()))
                throw new InvalidDataException(
                    "Update download redirected to an untrusted address.");
            current = next.ToString();
        }
    }
}
