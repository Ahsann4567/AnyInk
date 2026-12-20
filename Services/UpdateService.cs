using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Reflection;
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

/// <summary>A newer release found on GitHub, with its exe asset.</summary>
public sealed record UpdateInfo(AppVersion Version, string DownloadUrl, long AssetSize, string ReleasePageUrl);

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
/// %AppData%/AnyInk/updates/; a small PowerShell helper then swaps the
/// portable exe after this process exits and relaunches it.
/// Pure parsing/comparison logic is kept WPF-free so it can be unit-tested.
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
    /// <summary>Pre-rename asset name. Installed AhsAnnotate builds
    /// match ONLY this exact name, so every AnyInk release must also
    /// upload a copy of the exe as AhsAnnotate.exe or old installs
    /// will never see the update. This build accepts either.</summary>
    public const string LegacyAssetName = "AhsAnnotate.exe";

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

    /// <summary>Only HTTPS downloads from GitHub's own hosts are trusted.</summary>
    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a GitHub "latest release" JSON payload. Only stable releases
    /// newer than <paramref name="current"/> count as an update; a newer
    /// release without a trusted AnyInk.exe asset reports NoAsset.
    /// </summary>
    public static UpdateCheckResult ParseRelease(string? json, AppVersion? current)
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
                // Prefer AnyInk.exe; fall back to the legacy copy.
                var ordered = assets.EnumerateArray()
                    .OrderByDescending(a =>
                        a.TryGetProperty("name", out var n) &&
                        string.Equals(n.GetString(), AssetName,
                                      StringComparison.OrdinalIgnoreCase));
                foreach (var asset in ordered)
                {
                    string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (!string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, LegacyAssetName, StringComparison.OrdinalIgnoreCase)) continue;
                    string? url = asset.TryGetProperty("browser_download_url", out var u)
                        ? u.GetString() : null;
                    long size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz)
                        ? sz : 0;
                    if (url != null && size > 0 && IsTrustedDownloadUrl(url))
                        return new(UpdateCheckStatus.UpdateAvailable,
                                   new UpdateInfo(latest, url, size, page!), latest, page);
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
    public static UpdateCheckResult ResultFromTag(AppVersion? latest, AppVersion? current)
    {
        if (latest == null || current == null)
            return new(UpdateCheckStatus.Failed, Failure: UpdateFailureKind.BadResponse);
        string page = $"{ReleasesPageUrl}/tag/v{latest}";
        if (latest.IsPrerelease || latest.CompareTo(current) <= 0)
            return new(UpdateCheckStatus.UpToDate, LatestVersion: latest, ReleasePageUrl: page);
        string url = $"{ReleasesPageUrl}/download/v{latest}/{AssetName}";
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

    /// <summary>
    /// PowerShell helper that waits for this process to exit, swaps the exe
    /// (keeping a .old backup until the copy succeeds, restoring it on
    /// failure), then relaunches. Runs detached and hidden.
    /// </summary>
    public static string BuildHelperScript(int processId, string? targetExe,
                                           string? downloadedExe, string? relaunchArgument)
    {
        targetExe ??= "";
        downloadedExe ??= "";
        static string Q(string s) => "'" + (s ?? "").Replace("'", "''") + "'";
        string arg = string.IsNullOrEmpty(relaunchArgument) ? "" : $" -ArgumentList {Q("\"" + relaunchArgument + "\"")}";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $target = {{Q(targetExe)}}
            $source = {{Q(downloadedExe)}}
            $backup = $target + '.old'
            $log = Join-Path (Split-Path $source) 'update.log'
            try { Wait-Process -Id {{processId}} -Timeout 120 -ErrorAction SilentlyContinue } catch {}
            $done = $false
            for ($i = 0; $i -lt 30 -and -not $done; $i++) {
                try {
                    if ((Test-Path $backup) -and (Test-Path $target)) { Remove-Item $backup -Force }
                    if (Test-Path $target) { Move-Item $target $backup -Force }
                    Copy-Item $source $target -Force
                    if (-not (Test-Path $target)) { throw 'copy missing' }
                    if ((Get-Item $target).Length -ne (Get-Item $source).Length) { throw 'copy size mismatch' }
                    $done = $true
                } catch {
                    if (-not (Test-Path $target) -and (Test-Path $backup)) {
                        Move-Item $backup $target -Force
                    }
                    Start-Sleep -Milliseconds 500
                }
            }
            if ($done) {
                Remove-Item $backup -Force
                Remove-Item $source -Force
                "$(Get-Date -Format s) updated $target" | Out-File $log -Append
            } else {
                "$(Get-Date -Format s) update failed, kept old exe" | Out-File $log -Append
            }
            Start-Process $target{{arg}}
            """;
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
            using var client = CreateClient();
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

    /// <summary>
    /// Downloads the update exe into the updates folder with progress
    /// (0–100). Reuses an already-downloaded complete file. Verifies size
    /// and MZ header before accepting. Throws on failure/cancel.
    /// </summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, string updatesDir,
                                                   IProgress<int>? progress, CancellationToken ct)
    {
        if (info == null) throw new InvalidDataException("No update information.");
        if (!IsTrustedDownloadUrl(info.DownloadUrl))
            throw new InvalidDataException("Update download address is not trusted.");
        Directory.CreateDirectory(updatesDir);
        string finalPath = DownloadedExePath(updatesDir, info.Version);
        if (File.Exists(finalPath) && info.AssetSize > 0 &&
            new FileInfo(finalPath).Length == info.AssetSize && IsMzFile(finalPath))
        {
            progress?.Report(100);
            return finalPath;
        }

        string partPath = finalPath + ".part";
        using var client = CreateClient();
        using var response = await client.GetAsync(info.DownloadUrl,
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        long total = response.Content?.Headers?.ContentLength ?? info.AssetSize;
        long done = 0;
        if (response.Content == null)
            throw new InvalidDataException("Update download returned no content.");
        await using (var input = await response.Content.ReadAsStreamAsync(ct))
        await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write,
                                                 FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress?.Report((int)Math.Min(100, done * 100 / total));
            }
        }

        // AssetSize 0 = redirect fallback (size unknown): accept on
        // MZ header + a plausible size instead of exact match.
        long downloaded = new FileInfo(partPath).Length;
        if ((info.AssetSize > 0 && downloaded != info.AssetSize) ||
            downloaded < 1024 * 1024 || !IsMzFile(partPath))
        {
            try { File.Delete(partPath); } catch { /* ignore */ }
            throw new InvalidDataException(
                "Downloaded file did not match the release (size or format). Please try again.");
        }
        File.Move(partPath, finalPath, overwrite: true);
        progress?.Report(100);
        return finalPath;
    }
}
