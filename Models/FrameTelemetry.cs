namespace AhsAnnotate.Models;

/// <summary>Lightweight local frame-time telemetry (no network, no
/// disk): a fixed ring buffer of recent frame intervals so tuning
/// can be measured p50/p95 on the actual board instead of guessed.
/// Recording is O(1) and allocation-free; percentiles sort a copy
/// only when About is opened.</summary>
public sealed class FrameTelemetry
{
    private readonly double[] _samples;
    private int _count;
    private int _next;
    public FrameTelemetry(int capacity = 600) =>
        _samples = new double[Math.Max(16, capacity)];
    public int Count => _count;
    public void Record(double frameMs)
    {
        if (!double.IsFinite(frameMs) || frameMs <= 0 || frameMs > 1000) return;
        _samples[_next] = frameMs;
        _next = (_next + 1) % _samples.Length;
        if (_count < _samples.Length) _count++;
    }
    public double Percentile(double p)
    {
        if (_count == 0) return 0;
        var copy = new double[_count];
        Array.Copy(_samples, copy, _count);
        Array.Sort(copy);
        int i = (int)Math.Ceiling(Math.Clamp(p, 0, 100) / 100.0 * _count) - 1;
        return copy[Math.Clamp(i, 0, _count - 1)];
    }
    public string Describe() => _count < 30
        ? "Frame: measuring..."
        : $"Frame p50 {Percentile(50):0.0} ms · p95 {Percentile(95):0.0} ms ({_count} frames)";
}
