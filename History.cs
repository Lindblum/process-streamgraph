using System;
using System.Collections.Generic;
using System.Linq;

namespace ProcessStreamgraph
{
    /// <summary>
    /// Samples for the graphs to draw: the monitor's own, of the last five minutes, or a coarser tier of
    /// averages that reaches back hours or days. Samples are numbered from <see cref="First"/> to
    /// <see cref="Latest"/>; each has its moment on the monitor's steady clock and on the wall clock.
    /// </summary>
    internal interface ISampleSource
    {
        long First { get; }
        long Latest { get; }
        double Seconds(long sample);
        DateTime Time(long sample);

        /// <summary>The seconds a sample stands for, which turns the bytes counted in it into a rate.</summary>
        double Duration(long sample);

        float Value(ProcInfo process, Metric metric, long sample);

        /// <summary>Whether the process has data at or after the sample, which saves summing those that don't.</summary>
        bool HasDataFrom(ProcInfo process, long sample);

        IEnumerable<ProcInfo> Processes { get; }

        /// <summary>Changes whenever the data does, so that a graph need only be redrawn then.</summary>
        long Version { get; }

        /// <summary>Seconds per sample of a tier; 0 for the monitor's own samples.</summary>
        double BucketSeconds { get; }
    }

    /// <summary>The monitor's own samples: every one of the last five minutes.</summary>
    internal sealed class FineHistory : ISampleSource
    {
        private readonly ProcessMonitor monitor;

        public FineHistory(ProcessMonitor monitor) { this.monitor = monitor; }

        public long First => monitor.SampleIndex - monitor.SampleCount + 1;
        public long Latest => monitor.SampleIndex;
        public double Seconds(long sample) => monitor.SampleSeconds(sample);
        public DateTime Time(long sample) => monitor.SampleTime(sample);
        public double Duration(long sample) => sample > First ? Math.Max(0.05, Seconds(sample) - Seconds(sample - 1)) : 1;
        public float Value(ProcInfo process, Metric metric, long sample) => process.Value(metric, sample);
        public bool HasDataFrom(ProcInfo process, long sample) => process.LastSample >= sample;
        public IEnumerable<ProcInfo> Processes => monitor.Processes;
        public long Version => monitor.SampleIndex;
        public double BucketSeconds => 0;
    }

    /// <summary>
    /// A coarse history: one sample per bucket of <see cref="BucketSeconds"/> on the wall clock, holding each
    /// process's average over the samples taken in it, and the bytes each connection moved. A bucket joins the
    /// history once a sample falls in the next one, so the newest can be up to a bucket old. Where no samples
    /// were taken for a while, as between runs, an empty sample on either side keeps the gap empty.
    /// </summary>
    internal sealed class HistoryTier : ISampleSource
    {
        private const int MetricCount = 5;

        private sealed class Series
        {
            public long First;
            public readonly List<float>[] Values = { new List<float>(), new List<float>(), new List<float>(), new List<float>(), new List<float>() };
            public long End => First + Values[0].Count;     // one past the last
        }

        private readonly long bucketTicks;
        private readonly int capacity;
        private readonly List<double> seconds = new List<double>();
        private readonly List<DateTime> times = new List<DateTime>();
        private long first;
        private long version;
        private readonly Dictionary<ProcInfo, Series> series = new Dictionary<ProcInfo, Series>();
        private readonly Dictionary<ProcInfo, Dictionary<Endpoint, List<Moved>>> traffic = new Dictionary<ProcInfo, Dictionary<Endpoint, List<Moved>>>();

        // The bucket being filled.
        private long openKey = long.MinValue;
        private int openCount;
        private bool openStartsRun;
        private DateTime openTime;
        private double openSeconds;
        private readonly Dictionary<ProcInfo, float[]> openValues = new Dictionary<ProcInfo, float[]>();
        private readonly Dictionary<ProcInfo, Dictionary<Endpoint, (long Sent, long Received)>> openTraffic =
            new Dictionary<ProcInfo, Dictionary<Endpoint, (long, long)>>();

        public HistoryTier(double bucketSeconds, int capacity)
        {
            BucketSeconds = bucketSeconds;
            bucketTicks = TimeSpan.FromSeconds(bucketSeconds).Ticks;
            this.capacity = capacity;
        }

        public double BucketSeconds { get; }
        public long First => first;
        public long Latest => first + seconds.Count - 1;
        public int Count => seconds.Count;
        public long Version => version;
        public double Seconds(long sample) => seconds[(int)(sample - first)];
        public DateTime Time(long sample) => times[(int)(sample - first)];
        public double Duration(long sample) => BucketSeconds;
        public IEnumerable<ProcInfo> Processes => series.Keys;

        /// <summary>When the oldest sample was taken, or the newest bucket's if none has closed yet; null when empty.</summary>
        public DateTime? Start => times.Count > 0 ? times[0] : openCount > 0 ? openTime : (DateTime?)null;

        public float Value(ProcInfo process, Metric metric, long sample)
        {
            if (!series.TryGetValue(process, out Series s) || sample < s.First || sample >= s.End) return 0f;
            return s.Values[(int)metric][(int)(sample - s.First)];
        }

        public bool HasDataFrom(ProcInfo process, long sample) => series.TryGetValue(process, out Series s) && s.End > sample;

        /// <summary>The bytes a process moved with each endpoint, by sample; null when none.</summary>
        public Dictionary<Endpoint, List<Moved>> TrafficOf(ProcInfo process) =>
            traffic.TryGetValue(process, out Dictionary<Endpoint, List<Moved>> byEndpoint) ? byEndpoint : null;

        // ---- Filling ----

        /// <summary>
        /// Starts taking in a sample taken at the given moment; its values follow with <see cref="AddValues"/>
        /// and <see cref="AddTraffic"/>. One that starts a run is never averaged with what came before.
        /// </summary>
        public void BeginSample(DateTime time, double steadySeconds, bool startsRun)
        {
            long key = time.Ticks / bucketTicks;
            if (key != openKey || startsRun)
            {
                Close();
                openKey = key;
                openStartsRun = startsRun;
            }
            openCount++;
            openTime = time;
            openSeconds = steadySeconds;
        }

        public void AddValues(ProcInfo process, float cpu, float memoryMB, float networkKBs, float gpu, float gpuMemoryMB)
        {
            if (!openValues.TryGetValue(process, out float[] sums)) openValues[process] = sums = new float[MetricCount];
            sums[(int)Metric.Cpu] += cpu;
            sums[(int)Metric.Memory] += memoryMB;
            sums[(int)Metric.Network] += networkKBs;
            sums[(int)Metric.Gpu] += gpu;
            sums[(int)Metric.GpuMemory] += gpuMemoryMB;
        }

        public void AddTraffic(ProcInfo process, Endpoint remote, long sent, long received)
        {
            if (!openTraffic.TryGetValue(process, out var byEndpoint)) openTraffic[process] = byEndpoint = new Dictionary<Endpoint, (long, long)>();
            byEndpoint.TryGetValue(remote, out var bytes);
            byEndpoint[remote] = (bytes.Sent + sent, bytes.Received + received);
        }

        /// <summary>Adds the bucket being filled to the history, after empty samples if there was a gap before it.</summary>
        public void Close()
        {
            if (openCount == 0) return;
            if (seconds.Count > 0)
            {
                double last = seconds[seconds.Count - 1];
                double gap = openSeconds - last;
                if (openStartsRun || gap > 2.5 * BucketSeconds)
                {
                    double edge = Math.Min(BucketSeconds, gap / 3);
                    Append(last + edge, times[times.Count - 1].AddSeconds(edge));
                    Append(openSeconds - edge, openTime.AddSeconds(-edge));
                }
            }
            long index = Append(openSeconds, openTime);
            foreach (KeyValuePair<ProcInfo, float[]> entry in openValues)
            {
                if (!series.TryGetValue(entry.Key, out Series s)) series[entry.Key] = s = new Series { First = index };
                while (s.End < index)
                    for (int m = 0; m < MetricCount; m++) s.Values[m].Add(0f);
                for (int m = 0; m < MetricCount; m++) s.Values[m].Add(entry.Value[m] / openCount);
            }
            foreach (var entry in openTraffic)
            {
                if (!traffic.TryGetValue(entry.Key, out var byEndpoint)) traffic[entry.Key] = byEndpoint = new Dictionary<Endpoint, List<Moved>>();
                foreach (var moved in entry.Value)
                {
                    if (!byEndpoint.TryGetValue(moved.Key, out List<Moved> list)) byEndpoint[moved.Key] = list = new List<Moved>();
                    list.Add(new Moved(index, moved.Value.Sent, moved.Value.Received));
                }
            }
            openValues.Clear();
            openTraffic.Clear();
            openCount = 0;
            openStartsRun = false;
            Trim();
            version++;
        }

        private long Append(double steadySeconds, DateTime time)
        {
            seconds.Add(steadySeconds);
            times.Add(time);
            return Latest;
        }

        // Drops the oldest samples once there are well over capacity, a batch at a time.
        private void Trim()
        {
            if (seconds.Count <= capacity + (long)capacity / 8) return;
            int drop = seconds.Count - capacity;
            seconds.RemoveRange(0, drop);
            times.RemoveRange(0, drop);
            first += drop;
            foreach (ProcInfo p in series.Keys.ToList())
            {
                Series s = series[p];
                if (s.End <= first) series.Remove(p);
                else if (s.First < first)
                {
                    int cut = (int)(first - s.First);
                    foreach (List<float> values in s.Values) values.RemoveRange(0, cut);
                    s.First = first;
                }
            }
            foreach (ProcInfo p in traffic.Keys.ToList())
            {
                Dictionary<Endpoint, List<Moved>> byEndpoint = traffic[p];
                foreach (Endpoint e in byEndpoint.Keys.ToList())
                {
                    List<Moved> list = byEndpoint[e];
                    list.RemoveAll(m => m.Sample < first);
                    if (list.Count == 0) byEndpoint.Remove(e);
                }
                if (byEndpoint.Count == 0) traffic.Remove(p);
            }
        }

        /// <summary>
        /// Puts a tier built from older data, such as earlier runs' logs, in front of this one. What it holds
        /// from the time this one starts on is left out. The newest samples stay when the two together
        /// are over capacity.
        /// </summary>
        public void Prepend(HistoryTier older)
        {
            older.Close();
            if (seconds.Count > 0)
            {
                // Keep only what is older than this tier's first sample.
                int keep = older.seconds.Count;
                while (keep > 0 && older.times[keep - 1] >= times[0]) keep--;
                older.CutAfter(keep);
            }
            int count = older.seconds.Count;
            if (count == 0) return;
            bool gap = seconds.Count > 0;
            double edgeOld = 0, edgeNew = 0;
            if (gap)
            {
                double span = seconds[0] - older.seconds[count - 1];
                // A gap is left between the two unless they meet as one run would.
                gap = span > 2.5 * BucketSeconds;
                if (gap) edgeOld = edgeNew = Math.Min(BucketSeconds, span / 3);
            }
            var newSeconds = new List<double>(older.seconds);
            var newTimes = new List<DateTime>(older.times);
            if (gap)
            {
                newSeconds.Add(older.seconds[count - 1] + edgeOld);
                newTimes.Add(older.times[count - 1].AddSeconds(edgeOld));
                newSeconds.Add(seconds[0] - edgeNew);
                newTimes.Add(times[0].AddSeconds(-edgeNew));
            }
            long newFirst = first - newSeconds.Count;
            long offset = newFirst - older.first;
            seconds.InsertRange(0, newSeconds);
            times.InsertRange(0, newTimes);
            first = newFirst;
            foreach (KeyValuePair<ProcInfo, Series> entry in older.series)
            {
                Series s = entry.Value;
                s.First += offset;
                if (series.TryGetValue(entry.Key, out Series existing))
                {
                    // The same process in both, as the System & shared band is: one series, padded between.
                    while (s.End < existing.First)
                        for (int m = 0; m < MetricCount; m++) s.Values[m].Add(0f);
                    for (int m = 0; m < MetricCount; m++) s.Values[m].AddRange(existing.Values[m]);
                }
                series[entry.Key] = s;
            }
            foreach (var entry in older.traffic)
            {
                foreach (var byEndpoint in entry.Value)
                    for (int i = 0; i < byEndpoint.Value.Count; i++)
                    {
                        Moved m = byEndpoint.Value[i];
                        byEndpoint.Value[i] = new Moved(m.Sample + offset, m.Sent, m.Received);
                    }
                if (traffic.TryGetValue(entry.Key, out var existing))
                {
                    foreach (var byEndpoint in existing)
                    {
                        if (entry.Value.TryGetValue(byEndpoint.Key, out List<Moved> list)) list.AddRange(byEndpoint.Value);
                        else entry.Value[byEndpoint.Key] = byEndpoint.Value;
                    }
                }
                traffic[entry.Key] = entry.Value;
            }
            // Over capacity, the oldest go: drop from the front as Trim would, but all the way down.
            if (seconds.Count > capacity)
            {
                int drop = seconds.Count - capacity;
                seconds.RemoveRange(0, drop);
                times.RemoveRange(0, drop);
                first += drop;
                foreach (ProcInfo p in series.Keys.ToList())
                {
                    Series s = series[p];
                    if (s.End <= first) series.Remove(p);
                    else if (s.First < first)
                    {
                        int cut = (int)(first - s.First);
                        foreach (List<float> values in s.Values) values.RemoveRange(0, cut);
                        s.First = first;
                    }
                }
                foreach (var byEndpoint in traffic.Values)
                    foreach (List<Moved> list in byEndpoint.Values) list.RemoveAll(m => m.Sample < first);
            }
            version++;
        }

        // Keeps only the first count samples, for Prepend.
        private void CutAfter(int count)
        {
            if (count >= seconds.Count) return;
            seconds.RemoveRange(count, seconds.Count - count);
            times.RemoveRange(count, times.Count - count);
            long end = first + count;
            foreach (ProcInfo p in series.Keys.ToList())
            {
                Series s = series[p];
                if (s.First >= end) series.Remove(p);
                else if (s.End > end)
                    foreach (List<float> values in s.Values) values.RemoveRange((int)(end - s.First), (int)(s.End - end));
            }
            foreach (var byEndpoint in traffic.Values)
                foreach (List<Moved> list in byEndpoint.Values) list.RemoveAll(m => m.Sample >= end);
        }
    }

    /// <summary>The time spans the graphs offer, and how they are written.</summary>
    internal static class TimeSpanChoices
    {
        /// <summary>In seconds; 0 is everything there is.</summary>
        public static readonly int[] All =
        {
            10, 20, 30, 60, 120, 180, 240, 300, 600, 1200, 1800, 3600,
            2 * 3600, 3 * 3600, 4 * 3600, 5 * 3600, 6 * 3600, 12 * 3600, 86400, 0
        };

        public static string Text(int seconds) =>
            seconds == 0 ? "All"
            : seconds < 60 ? seconds + " s"
            : seconds < 3600 ? seconds / 60 + " min"
            : seconds < 86400 ? seconds / 3600 + " h"
            : seconds / 86400 + (seconds < 2 * 86400 ? " day" : " days");

        /// <summary>
        /// The step between labelled gridlines on a time axis of the given length, such that there are at
        /// most eight, at a round number of seconds, minutes, hours or days.
        /// </summary>
        public static int Step(double span)
        {
            int[] steps = { 1, 2, 5, 10, 15, 20, 30, 60, 120, 300, 600, 900, 1200, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800, 604800 };
            foreach (int step in steps)
                if (span / step <= 8) return step;
            return steps[steps.Length - 1];
        }

        /// <summary>A gridline's label, the given seconds before now, in the unit its step is counted in.</summary>
        public static string Label(int secondsAgo, int step) =>
            step < 60 ? $"−{secondsAgo} s"
            : step < 3600 ? $"−{secondsAgo / 60} min"
            : step < 86400 ? $"−{secondsAgo / 3600} h"
            : $"−{secondsAgo / 86400} d";
    }
}
