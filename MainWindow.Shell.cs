using System.IO;
using System.Windows;
using System.Windows.Threading;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Desktop shortcut + PDF "Open with" integration. The portable exe has
/// no installer, so on first run we offer once to create a Desktop
/// shortcut; the top-bar Shortcut button can create/repair it anytime
/// (also refreshes the path if the exe was moved).
/// </summary>
public partial class MainWindow
{
    private void InitShellIntegration()
    {
        // Offer once, shortly after startup, never blocking first paint
        // or a file the user double-clicked to open.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_closing || !IsLoaded) return;
            try { OfferShortcutOnce(); }
            catch (Exception ex) { ErrorLog.Append(ex, "OfferShortcutOnce"); }
        };
        Loaded += (_, _) => { if (!_closing) timer.Start(); };
        // Register Open-with silently, but AFTER first paint and
        // only when the exe path changed (audit M4: registry writes +
        // icon extraction on the UI thread every launch was startup
        // weight). Marker file remembers the registered path.
        Loaded += (_, _) => _ = Task.Run(() =>
        {
            try
            {
                string marker = Path.Combine(AnnotationStore.AppDataDir,
                    "shell-registered.txt");
                string exe = Environment.ProcessPath ?? "";
                if (File.Exists(marker) &&
                    File.ReadAllText(marker).Trim() == exe) return;
                ShellIntegration.RegisterPdfOpenWith();
                Directory.CreateDirectory(AnnotationStore.AppDataDir);
                File.WriteAllText(marker, exe);
            }
            catch (Exception ex) { ErrorLog.Append(ex, "RegisterPdfOpenWith"); }
        });
    }

    private void OfferShortcutOnce()
    {
        if (_closing) return;
        string flag = ShellLogic.OfferFlagPath(AnnotationStore.AppDataDir);
        if (!ShellLogic.ShouldOfferShortcut(File.Exists(flag), ShellIntegration.ShortcutExists))
            return;

        // Record the offer whatever the answer: ask once, never nag.
        try
        {
            Directory.CreateDirectory(AnnotationStore.AppDataDir);
            File.WriteAllText(flag, DateTime.UtcNow.ToString("O"));
        }
        catch { /* best effort */ }

        var answer = MessageBox.Show(this,
            "Desktop-এ AnyInk-এর shortcut তৈরি করবেন?\n" +
            "তাহলে PDF-তে right-click → Open with → AnyInk-ও পাবেন।\n\n" +
            "Create a Desktop shortcut for AnyInk?\n" +
            "This also adds AnyInk to the PDF \"Open with\" menu.",
            "AnyInk", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            CreateShortcutAndRegister(showResult: true);
    }

    private void SetPdfDefault_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ShellIntegration.RegisterPdfOpenWith();
            ShellIntegration.OpenDefaultAppsSettings();
            MessageBox.Show(this,
                "Windows Settings খুলেছে।\n" +
                "AnyInk সিলেক্ট করে .pdf-এর জন্য AnyInk বেছে নিন, " +
                "তাহলেই সব PDF ফাইলে AnyInk-এর PDF আইকন দেখাবে।\n\n" +
                "Windows Settings is open. Choose AnyInk for .pdf " +
                "and every PDF file will show the AnyInk PDF icon.",
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "SetPdfDefault");
            MessageBox.Show(this,
                "Settings খোলা যায়নি। Windows Settings → Apps → " +
                "Default apps → AnyInk থেকে .pdf সিলেক্ট করুন।\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Shortcut_Click(object sender, RoutedEventArgs e) =>
        CreateShortcutAndRegister(showResult: true);

    private void CreateShortcutAndRegister(bool showResult)
    {
        try
        {
            ShellIntegration.CreateDesktopShortcut();
            ShellIntegration.RegisterPdfOpenWith();
            if (showResult)
                MessageBox.Show(this,
                    "Desktop shortcut তৈরি হয়েছে।\n" +
                    "এখন PDF-তে right-click → Open with → AnyInk দিয়েও খুলতে পারবেন।\n\n" +
                    "Desktop shortcut created. You can also open PDFs via " +
                    "right-click → Open with → AnyInk.",
                    "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "CreateShortcutAndRegister");
            MessageBox.Show(this,
                "Shortcut তৈরি করা যায়নি।\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
