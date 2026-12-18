using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace PeekLet.Audio;

// The waveform under the controls, measured from the file's own samples: the file is decoded once, in small blocks (it
// never sits in memory), and each bucket keeps the loudest and the average level of its slice of the song. It runs on
// its own low-priority thread and can be cancelled between blocks.
internal static class WaveformBuilder
{
    public const int Buckets = 360;
    private const int BlockFrames = 16384;

    // Recently built waveforms, so skipping back and forth through a folder costs nothing the second time.
    private static readonly ConcurrentDictionary<string, float[]> Cache = new();
    private static readonly ConcurrentQueue<string> CacheOrder = new();

    public static string KeyFor(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch { return path; }
    }

    public static bool TryGetCached(string key, out float[] waveform) => Cache.TryGetValue(key, out waveform!);

    // progress: called now and then with the bars so far (0..1 each, the rest still 0) and the fraction done.
    public static Task<float[]> BuildAsync(string path, string key, TimeSpan knownDuration, Action<float[], double> progress,
        CancellationToken cancellation)
    {
        var completion = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(Build(path, key, knownDuration, progress, cancellation)); }
            catch (OperationCanceledException) { completion.SetCanceled(cancellation); }
            catch (Exception exception) { completion.SetException(exception); }
        })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "PeekLet waveform" };
        thread.Start();
        return completion.Task;
    }

    private static float[] Build(string path, string key, TimeSpan knownDuration, Action<float[], double> progress,
        CancellationToken cancellation)
    {
        using var source = AudioSourceFactory.Open(path);
        var channels = source.Channels;
        var estimated = source.TotalFrames > 0 ? source.TotalFrames : (long)(knownDuration.TotalSeconds * source.SampleRate);
        if (estimated <= 0) estimated = source.SampleRate * 240L;
        var framesPerBucket = Math.Max(1.0, estimated / (double)Buckets);

        var peak = new float[Buckets];
        var energy = new double[Buckets];
        var counts = new int[Buckets];
        var block = new float[BlockFrames * channels];
        var shown = new float[Buckets];
        long frame = 0;
        var clock = Stopwatch.StartNew();
        var lastReport = 0L;
        var maximum = 0f;

        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var samples = source.Read(block, 0, block.Length);
            if (samples <= 0) break;
            var frames = samples / channels;
            for (var f = 0; f < frames; f++)
            {
                var level = 0f;
                for (var c = 0; c < channels; c++) level += Math.Abs(block[f * channels + c]);
                level /= channels;
                var bucket = (int)Math.Min(Buckets - 1, (frame + f) / framesPerBucket);
                if (level > peak[bucket]) peak[bucket] = level;
                energy[bucket] += level * level;
                counts[bucket]++;
            }
            frame += frames;

            if (clock.ElapsedMilliseconds - lastReport >= 90)
            {
                lastReport = clock.ElapsedMilliseconds;
                var done = Math.Min(1.0, frame / (double)estimated);
                var reached = Math.Min(Buckets, (int)(frame / framesPerBucket));
                maximum = Math.Max(maximum, Measure(peak, energy, counts, reached, shown));
                progress(Normalize(shown, reached, maximum), done);
            }
        }

        // The decoder knows the real length now: if the estimate was off, stretch the bars over the true length.
        if (frame > 0 && Math.Abs(frame - estimated) > estimated * 0.01)
        {
            var peakExact = new float[Buckets];
            var energyExact = new double[Buckets];
            var countsExact = new int[Buckets];
            for (var i = 0; i < Buckets; i++)
            {
                if (counts[i] == 0) continue;
                var target = (int)Math.Min(Buckets - 1, (i + 0.5) * framesPerBucket / frame * Buckets);
                peakExact[target] = Math.Max(peakExact[target], peak[i]);
                energyExact[target] += energy[i];
                countsExact[target] += counts[i];
            }
            (peak, energy, counts) = (peakExact, energyExact, countsExact);
            FillGaps(peak, energy, counts);
        }

        var result = new float[Buckets];
        var max = Measure(peak, energy, counts, Buckets, result);
        var final = Normalize(result, Buckets, max);
        Remember(key, final);
        progress(final, 1);
        return final;
    }

    // A bar is mostly the average level with the peak on top, so it follows what the ear hears rather than a lone click.
    private static float Measure(float[] peak, double[] energy, int[] counts, int upTo, float[] into)
    {
        var maximum = 0f;
        for (var i = 0; i < upTo; i++)
        {
            var rms = counts[i] > 0 ? (float)Math.Sqrt(energy[i] / counts[i]) : 0;
            into[i] = 0.35f * peak[i] + 0.65f * rms * 1.4f;
            maximum = Math.Max(maximum, into[i]);
        }
        return maximum;
    }

    // Scales so the loudest bar is full height; the square root lifts quiet passages enough to see.
    private static float[] Normalize(float[] values, int upTo, float maximum)
    {
        var result = new float[Buckets];
        if (maximum <= 1e-6f) return result;
        for (var i = 0; i < upTo; i++) result[i] = (float)Math.Clamp(Math.Pow(values[i] / maximum, 0.62), 0, 1);
        return result;
    }

    private static void FillGaps(float[] peak, double[] energy, int[] counts)
    {
        for (var i = 1; i < peak.Length; i++)
        {
            if (counts[i] != 0) continue;
            peak[i] = peak[i - 1];
            energy[i] = energy[i - 1];
            counts[i] = Math.Max(1, counts[i - 1]);
        }
    }

    private static void Remember(string key, float[] waveform)
    {
        Cache[key] = waveform;
        CacheOrder.Enqueue(key);
        while (CacheOrder.Count > 40 && CacheOrder.TryDequeue(out var old)) Cache.TryRemove(old, out _);
    }
}
