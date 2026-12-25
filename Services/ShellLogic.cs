using System.IO;

namespace AhsAnnotate.Services;

/// <summary>
/// Pure shell-integration logic (no Windows APIs, headless-testable):
/// shortcut naming, the one-time offer rule, and the exact registry
/// values used for the per-user PDF "Open with" registration.
/// </summary>
public static class ShellLogic
{
    public const string ShortcutName = "AnyInk.lnk";
    public const string ProgId = "AnyInk.PDF";
    public const string ProgIdDescription = "PDF document (AnyInk)";
    public const string OfferFlagFileName = "shortcut-offered.txt";

    // HKCU-relative registry paths. Current user only; the default PDF
    // app is never touched — AnyInk only joins "Open with".
    public const string ProgIdKey = @"Software\Classes\" + ProgId;
    public const string ProgIdIconKey = ProgIdKey + @"\DefaultIcon";
    public const string ProgIdCommandKey = ProgIdKey + @"\shell\open\command";
    public const string PdfOpenWithKey = @"Software\Classes\.pdf\OpenWithProgids";

    // .ink project "Open with" (same per-user pattern as PDF; the
    // default app, if any, is never stolen). Legacy .AhsAn,
    // .anyink and .ahsa projects register under the same ProgId
    // so old files still open.
    public const string ProjectProgId = "AnyInk.Project";
    public const string ProjectProgIdDescription =
        "AnyInk project (editable annotations)";
    public const string ProjectProgIdKey =
        @"Software\Classes\" + ProjectProgId;
    public const string ProjectProgIdIconKey = ProjectProgIdKey + @"\DefaultIcon";
    public const string ProjectProgIdCommandKey =
        ProjectProgIdKey + @"\shell\open\command";
    public const string ProjectOpenWithKey =
        @"Software\Classes\.ink\OpenWithProgids";
    public const string LegacyProjectOpenWithKey =
        @"Software\Classes\.AhsAn\OpenWithProgids";
    public const string OlderLegacyProjectOpenWithKey =
        @"Software\Classes\.anyink\OpenWithProgids";
    public const string OldestLegacyProjectOpenWithKey =
        @"Software\Classes\.ahsa\OpenWithProgids";

    // File-type icons shipped in the exe and extracted beside the
    // app data on registration: PDF files show the exact Emerald ribbon mark
    // with a clean white "PDF" pill, projects the same mark with
    // an "INK" pill — recognisable at a glance, no AI feel.
    // Versioned name: Explorer caches icons by path, so a new file
    // name forces the refreshed design to show instead of a stale one.
    public const string PdfIconFileName = "pdf-v3.ico";

    // Default-apps capability registration: without this Windows
    // never lists AnyInk in Settings > Default apps, and PDF files
    // keep showing the CURRENT default app's icon (OpenWithProgids
    // alone never changes a file's icon). The user still chooses.
    public const string CapabilitiesKey = @"Software\AnyInk\Capabilities";
    public const string CapabilitiesFileAssocKey =
        CapabilitiesKey + @"\FileAssociations";
    public const string RegisteredApplicationsKey =
        @"Software\RegisteredApplications";
    public const string AppDisplayName = "AnyInk";
    public const string AppDescription =
        "Annotate PDFs your way. Your page. Your zoom. Your ink.";
    public const string DefaultAppsUri =
        "ms-settings:defaultapps?registeredAppUser=AnyInk";
    public const string ProjectIconFileName = "project-v2.ico";

    public static string IconPath(string appDataDir, string fileName) =>
        Path.Combine(appDataDir, "icons", fileName);

    /// <summary>DefaultIcon value for a standalone .ico file.</summary>
    public static string IconFileValue(string iconPath) =>
        $"\"{iconPath}\",0";

    public static string ShortcutPath(string desktopDir) =>
        Path.Combine(desktopDir, ShortcutName);

    public static string OfferFlagPath(string appDataDir) =>
        Path.Combine(appDataDir, OfferFlagFileName);

    /// <summary>Offer the desktop shortcut once: only when we have never
    /// offered before and no shortcut exists yet.</summary>
    public static bool ShouldOfferShortcut(bool offerFlagExists, bool shortcutExists) =>
        !offerFlagExists && !shortcutExists;

    /// <summary>shell\open\command value: quoted exe + quoted %1 so paths
    /// with spaces (Downloads, user folders) open correctly.</summary>
    public static string OpenCommand(string exePath) => $"\"{exePath}\" \"%1\"";

    /// <summary>DefaultIcon value: the exe's own embedded icon.</summary>
    public static string DefaultIcon(string exePath) => $"\"{exePath}\",0";

    /// <summary>IconLocation for the .lnk, same embedded icon.</summary>
    public static string ShortcutIconLocation(string exePath) => exePath + ",0";

    public static string WorkingDirectory(string exePath)
    {
        int cut = exePath.LastIndexOfAny(new[] { '\\', '/' });
        if (cut < 0) return "";
        // Drive root: C:\AnyInk.exe -> C:\ (not drive-relative C:)
        return cut == 2 && exePath[1] == ':' ? exePath[..3] : exePath[..cut];
    }
}
