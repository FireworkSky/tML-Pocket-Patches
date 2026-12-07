using System.Diagnostics;

namespace MobileLauncher.Patches.Rendering;

/// <summary>Measures completed swaps, including frames skipped by the simulation.</summary>
internal static class FrameStatistics
{
    private const string SampleKey = "MobileLauncher.FrameStatistics";
    private static readonly double[] frameTimes = new double[1024];
    private static readonly double sampleSeconds = Math.Clamp(BuiltinPatchSettings.Integer("mobile-fullscreen", "sampleMs", 1000), 250, 2000) / 1000d;
    private static long started;
    private static long previousPresent;
    private static int frames;
    private static int sampleCount;
    private static (double Fps, double MeanMs, double LowFps, double P95Ms, double WorstMs) sample;

    internal static void Publish() => AppContext.SetData(SampleKey,
        (Func<(double, double, double, double, double)>)(() => sample));

    internal static void Unpublish()
    {
        AppContext.SetData(SampleKey, null);
        started = previousPresent = frames = sampleCount = 0;
        sample = default;
    }

    internal static void AfterPresent(Action<int> reportFrameRate)
    {
        long now = Stopwatch.GetTimestamp();
        if (previousPresent == 0 || now - previousPresent >= Stopwatch.Frequency * 2)
        {
            // Start a fresh window after startup or a suspended render loop.
            started = previousPresent = now;
            frames = sampleCount = 0;
            sample = default;
            return;
        }
        frameTimes[sampleCount++ % frameTimes.Length] = Stopwatch.GetElapsedTime(previousPresent, now).TotalMilliseconds;
        previousPresent = now;
        frames++;
        double elapsed = Stopwatch.GetElapsedTime(started, now).TotalSeconds;
        if (elapsed < sampleSeconds) return;

        int count = Math.Min(sampleCount, frameTimes.Length);
        Array.Sort(frameTimes, 0, count);
        int slowFrames = (count + 99) / 100;
        double slowTotal = 0;
        for (int i = count - slowFrames; i < count; i++) slowTotal += frameTimes[i];
        sample = (frames / elapsed, elapsed * 1000 / frames,
            slowTotal > 0 ? 1000 * slowFrames / slowTotal : 0,
            frameTimes[(int)Math.Ceiling(count * .95) - 1], frameTimes[count - 1]);
        started = now;
        frames = sampleCount = 0;
        reportFrameRate((int)Math.Round(sample.Fps));
    }
}
