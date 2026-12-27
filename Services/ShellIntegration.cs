using System.IO;
using System.Runtime.InteropServices;
using AhsAnnotate.Foundation;
using Microsoft.Win32;

namespace AhsAnnotate.Services;

/// <summary>
/// Windows shell integration for the portable exe: a real Desktop .lnk
/// shortcut and a per-user PDF "Open with" registration (HKCU only, the
/// default PDF app is never stolen). No extra NuGet dependency: the .lnk
/// is written through WScript.Shell COM late binding, the registry
/// through Microsoft.Win32 (inbox with WPF).
/// </summary>
public static class ShellIntegration
{
    public static string ExePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AnyInk.exe");

    public static string DesktopDir
    {
        get
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(dir)) return dir;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrEmpty(profile) ? AppContext.BaseDirectory
                                                 : Path.Combine(profile, "Desktop");
        }
    }

    public static string ShortcutPath => ShellLogic.ShortcutPath(DesktopDir);

    public static bool ShortcutExists => File.Exists(ShortcutPath);

    /// <summary>
    /// Creates (or repairs) the Desktop shortcut pointing at the current
    /// exe location — correct even when the exe lives in Downloads, and
    /// refreshed if the exe was moved since the shortcut was made.
    /// </summary>
    public static void CreateDesktopShortcut()
    {
        string exe = ExePath;
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell is not available.");
        object shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("WScript.Shell could not be created.");
        try
        {
            object link = Invoke(shell, "CreateShortcut", ShortcutPath)
                ?? throw new InvalidOperationException("Shortcut object could not be created.");
            try
            {
                Set(link, "TargetPath", exe);
                Set(link, "WorkingDirectory", ShellLogic.WorkingDirectory(exe));
                Set(link, "IconLocation", ShellLogic.ShortcutIconLocation(exe));
                Set(link, "Description", "AnyInk — Your page. Your zoom. Your ink.");
                Invoke(link, "Save");
            }
            finally { try { Marshal.FinalReleaseComObject(link); } catch { /* COM cleanup */ } }
        }
        finally { try { Marshal.FinalReleaseComObject(shell); } catch { /* COM cleanup */ } }
    }

    /// <summary>
    /// Registers AnyInk in the PDF "Open with" list for the current
    /// user (right-click a PDF → Open with → AnyInk). Rewriting the
    /// values also refreshes the path after the exe moves. The user's
    /// default PDF app is left exactly as it was.
    /// </summary>
    public static void RegisterPdfOpenWith()
    {
        string exe = ExePath;
        // One policy-locked key must not abort the remaining
        // registrations (same failure shape as the EdgeUI gesture
        // key): attempt every key, then report the failures once.
        var failures = new List<string>();
        void SetKey(string keyPath, string name, string value)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(keyPath)
                    ?? throw new InvalidOperationException(
                        "Registry key could not be created: " + keyPath);
                key.SetValue(name, value);
            }
            catch (Exception ex) when (
                ex is UnauthorizedAccessException
                    or System.Security.SecurityException)
            {
                failures.Add(keyPath + "\\" + name);
            }
        }
        string pdfIcon = ExtractIcon(ShellLogic.PdfIconFileName);
        string projectIcon = ExtractIcon(ShellLogic.ProjectIconFileName);
        SetKey(ShellLogic.ProgIdKey, "", ShellLogic.ProgIdDescription);
        SetKey(ShellLogic.ProgIdIconKey, "",
               pdfIcon.Length > 0 ? ShellLogic.IconFileValue(pdfIcon)
                                  : ShellLogic.DefaultIcon(exe));
        SetKey(ShellLogic.ProgIdCommandKey, "", ShellLogic.OpenCommand(exe));
        SetKey(ShellLogic.PdfOpenWithKey, ShellLogic.ProgId, "");
        // .ink projects open the same way (double-click / Open
        // with); legacy .AhsAn/.anyink/.ahsa files register under
        // the same ProgId.
        SetKey(ShellLogic.ProjectProgIdKey, "",
               ShellLogic.ProjectProgIdDescription);
        SetKey(ShellLogic.ProjectProgIdIconKey, "",
               projectIcon.Length > 0
                   ? ShellLogic.IconFileValue(projectIcon)
                   : ShellLogic.DefaultIcon(exe));
        SetKey(ShellLogic.ProjectProgIdCommandKey, "",
               ShellLogic.OpenCommand(exe));
        SetKey(ShellLogic.ProjectOpenWithKey, ShellLogic.ProjectProgId, "");
        SetKey(ShellLogic.LegacyProjectOpenWithKey,
               ShellLogic.ProjectProgId, "");
        SetKey(ShellLogic.OlderLegacyProjectOpenWithKey,
               ShellLogic.ProjectProgId, "");
        SetKey(ShellLogic.OldestLegacyProjectOpenWithKey,
               ShellLogic.ProjectProgId, "");

        // Default-apps capability registration. This is the missing
        // piece behind "PDF files don't show our icon": Explorer
        // shows the DEFAULT app's icon, and Windows only offers an
        // app as a default choice when it registers capabilities.
        // We register; the user chooses in Settings.
        SetKey(ShellLogic.CapabilitiesKey, "ApplicationName",
               ShellLogic.AppDisplayName);
        SetKey(ShellLogic.CapabilitiesKey, "ApplicationDescription",
               ShellLogic.AppDescription);
        SetKey(ShellLogic.CapabilitiesKey, "ApplicationIcon",
               ShellLogic.DefaultIcon(exe));
        SetKey(ShellLogic.CapabilitiesFileAssocKey, ".pdf",
               ShellLogic.ProgId);
        SetKey(ShellLogic.CapabilitiesFileAssocKey, ".ink",
               ShellLogic.ProjectProgId);
        SetKey(ShellLogic.CapabilitiesFileAssocKey, ".AhsAn",
               ShellLogic.ProjectProgId);
        SetKey(ShellLogic.CapabilitiesFileAssocKey, ".anyink",
               ShellLogic.ProjectProgId);
        SetKey(ShellLogic.CapabilitiesFileAssocKey, ".ahsa",
               ShellLogic.ProjectProgId);
        SetKey(ShellLogic.RegisteredApplicationsKey,
               ShellLogic.AppDisplayName, ShellLogic.CapabilitiesKey);

        // Tell Explorer the association list changed so "Open with"
        // picks it up without a sign-out.
        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        if (failures.Count > 0)
            throw new UnauthorizedAccessException(
                "Some registry keys are policy-locked and were " +
                "skipped: " + string.Join(", ", failures));
    }

    /// <summary>Opens Windows Settings at AnyInk's default-apps page
    /// (falls back to the general Default apps page).</summary>
    public static void OpenDefaultAppsSettings()
    {
        foreach (string uri in new[]
                 { ShellLogic.DefaultAppsUri, "ms-settings:defaultapps" })
        {
            try
            {
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(uri)
                    { UseShellExecute = true });
                return;
            }
            catch { /* try the next URI */ }
        }
        throw new InvalidOperationException(
            "Windows Settings could not be opened.");
    }

    /// <summary>Extracts a bundled file-type icon (WPF resource) to
    /// %AppData%/AnyInk/icons so Explorer can use it as DefaultIcon.
    /// Returns "" on failure (caller falls back to the exe icon).</summary>
    private static string ExtractIcon(string fileName)
    {
        try
        {
            string dest = ShellLogic.IconPath(
                AnnotationStore.AppDataDir, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            // Item 4: on a UHD panel the extracted file-type
            // icon carries the full 256px frame from the lazy
            // UHD pack; otherwise the default pack's icon
            // (frames to 128px). Same artwork; any failure
            // falls back to the default pack URI.
            string uriString =
                Models.ResourceModule.AssetUriString(fileName);
            try
            {
                if (AnyInkServices.TryResolve<
                        IUhdResourceService>(out var uhd)
                    && uhd != null)
                {
                    var profile = GraphicsInfo.Profile;
                    uhd.EnsureForPanel(profile.DisplayWidthPx,
                                       profile.DisplayHeightPx);
                    uriString = uhd.AssetUriString(
                        fileName, profile.DisplayWidthPx,
                        profile.DisplayHeightPx);
                }
            }
            catch { /* default pack icon below */ }
            var uri = new Uri(uriString, UriKind.Absolute);
            var info = System.Windows.Application.GetResourceStream(uri);
            if (info == null) return "";
            using var input = info.Stream;
            using var output = File.Create(dest);
            input.CopyTo(output);
            return dest;
        }
        catch { return ""; }
    }

    private static object? Invoke(object target, string method, params object[] args) =>
        target.GetType().InvokeMember(method,
            System.Reflection.BindingFlags.InvokeMethod, null, target, args);

    private static void Set(object target, string property, object value) =>
        target.GetType().InvokeMember(property,
            System.Reflection.BindingFlags.SetProperty, null, target, new[] { value });

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const int SHCNF_IDLIST = 0x0000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);
}
