using AhsAnnotate.Services;

namespace AhsAnnotate.Foundation;

/// <summary>Gesture-block adapter (AnyInk.WindowsInput.dll):
/// forwards to WindowsTouchGestures unchanged. Registered by
/// the shell at startup — WindowsInput already loads then
/// (stale-journal restore), so this adds no new startup load,
/// and Platform never references WindowsInput.</summary>
public sealed class GestureBlockService : IGestureBlockService
{
    public void Acquire(string reason) =>
        WindowsTouchGestures.Acquire(reason);
    public void Release(string reason) =>
        WindowsTouchGestures.Release(reason);
    public void ReleaseAll(string reason) =>
        WindowsTouchGestures.ReleaseAll(reason);
    public void RestoreStaleJournal() =>
        WindowsTouchGestures.RestoreStaleJournal();
    public bool Apply(IntPtr hwnd, string reason) =>
        WindowsTouchGestures.Apply(hwnd, reason);
    public bool ApplyEarly(IntPtr hwnd) =>
        WindowsTouchGestures.ApplyEarly(hwnd);
    public bool Restore(IntPtr hwnd, string reason) =>
        WindowsTouchGestures.Restore(hwnd, reason);
    public bool RestoreOnFullscreenExit(IntPtr hwnd) =>
        WindowsTouchGestures.RestoreOnFullscreenExit(hwnd);
    public bool SetPermanentGestureBlock(bool off) =>
        WindowsTouchGestures.SetPermanentGestureBlock(off);
}

public static class FoundationWindowsInputDefaults
{
    public static void Register(IServiceRegistry registry) =>
        registry.Register<IGestureBlockService>(
            () => new GestureBlockService());
}
