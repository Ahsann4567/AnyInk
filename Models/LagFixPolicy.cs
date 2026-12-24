namespace AhsAnnotate.Models;

/// <summary>
/// Isolated policy for the outside-review lag findings, verified
/// against current code (own implementation):
/// 1. Input logging: file I/O was already background, but the
///    caller formatted a long string on the input thread. The
///    hot path now only snapshots values; formatting is lazy.
/// 2. Toolbar press: main tools already applied on Preview
///    press with twin dedupe; XAML ClickMode=Press is added so
///    the button's own Click also fires on press, guarded by
///    the same dedupe so nothing double-toggles.
/// 3. Gesture config: Apply at OnSourceInitialized (early),
///    fullscreen exit must not restore the early block.
/// 4. Supersample polish blocks during inertia/wheel too.
/// Pure logic, LogicTests-covered.
/// </summary>
public static class LagFixPolicy
{
    public const int WheelSupersampleBlockMs = 450;

    public static bool WheelRecentlyActive(
        double msSinceWheel) =>
        msSinceWheel >= 0 && msSinceWheel < WheelSupersampleBlockMs;

    public static bool CanUpgradeSupersample(
        bool dragActive, bool eraseActive, bool inertiaActive,
        bool wheelActive, int pendingCount) =>
        !dragActive && !eraseActive && !inertiaActive
        && !wheelActive && pendingCount > 0;

    /// <summary>Fullscreen exit restores the gesture block only
    /// when fullscreen itself applied it. An early
    /// (OnSourceInitialized) block stays until app close.</summary>
    public static bool ShouldRestoreOnFullscreenExit(
        bool earlyApplied) => !earlyApplied;

    /// <summary>Input log queue decision: bounded, drop when
    /// backlogged, never block the hand.</summary>
    public static bool InputLogShouldQueue(
        int queued, int cap) => queued < cap;
}
