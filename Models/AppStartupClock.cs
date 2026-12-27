namespace AhsAnnotate.Models;

/// <summary>Process startup clock shared by the App shell
/// (AnyInk.exe) and MainWindow (AnyInk.MainUi.dll) for phase
/// timings; lives in AnyInk.Platform.dll below both.</summary>
public static class AppStartupClock
{
    private static readonly System.Diagnostics.Stopwatch Sw =
        System.Diagnostics.Stopwatch.StartNew();
    public static double ElapsedMs => Sw.Elapsed.TotalMilliseconds;
}
