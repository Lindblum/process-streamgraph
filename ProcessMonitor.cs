using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ProcessStreamgraph
{
    internal enum Metric { Cpu, Memory, Network, Gpu, GpuMemory }

    /// <summary>Whether a process has a window and, if so, whether it is answering its messages.</summary>
    internal enum WindowState { None, Running, NotResponding }

    internal sealed class ProcInfo
    {
        public int Pid;
        public int ParentPid;
        public string Name;              // the program's file name, such as "brave.exe"
        public string DisplayName;       // the name Task Manager uses, such as "Brave Browser"
        public string Path;
        public string CommandLine;       // null when it could not be read
        public string Arguments = "";    // the command line without the program name
        public long CreateTime;          // FILETIME (UTC); 0 when unknown
        public Color Color;
        public bool Alive = true;
        public bool Logged;              // read back from an earlier run's logs, not seen running in this one
        public long FirstSample;
        public long LastSample;
        public double Cpu;               // latest sample, percent of all processors
        public long Memory;              // latest sample, private working set in bytes
        public double Network;           // latest sample, KB/s sent plus received
        public double Gpu;               // latest sample, percent of the busiest GPU engine
        public long GpuMemory;           // latest sample, dedicated video memory in bytes
        public WindowState WindowState;
        public SafetyReport Report;      // shared by every process running the same program file
        public string Role;              // its part in its program, from the command line; null when unknown
        public ServiceInfo[] Services;   // Windows services it hosts; null when none
        public string WindowTitle;       // title of its frontmost window; null when it has none
        public string WorkingFolder;     // for shells, script hosts and command-line tools; null otherwise
        public string Site;              // for browser page renderers, the site they show, guessed; null when unclear
        public string PageTitle;         // for browser page renderers, the title of the page they show, guessed; null when unclear
        public string Details = "";      // the six above, as the Details column shows them
        public Dictionary<Endpoint, Connection> Connections;   // traffic by remote endpoint; null before any
        public TreeNode Node;

        internal long LastCpuTime;
        // Each sample of the last few minutes, by slot; null before the process has any, and once it is
        // out of them, while the coarse tiers may still hold it.
        internal float[] CpuHistory;
        internal float[] MemHistory;      // MB
        internal float[] NetHistory;      // KB/s
        internal float[] GpuHistory;      // percent
        internal float[] GpuMemHistory;   // MB

        internal void EnsureHistory()
        {
            if (CpuHistory != null) return;
            CpuHistory = new float[ProcessMonitor.HistoryLength];
            MemHistory = new float[ProcessMonitor.HistoryLength];
            NetHistory = new float[ProcessMonitor.HistoryLength];
            GpuHistory = new float[ProcessMonitor.HistoryLength];
            GpuMemHistory = new float[ProcessMonitor.HistoryLength];
        }

        internal void ReleaseHistory() => CpuHistory = MemHistory = NetHistory = GpuHistory = GpuMemHistory = null;

        public Safety Safety => Report?.Overall ?? Safety.Unrated;

        public DateTime? StartTime => CreateTime > 0 ? DateTime.FromFileTimeUtc(CreateTime).ToLocalTime() : (DateTime?)null;

        // Enough for any ordinary program; past this the endpoints longest idle make way, so that one
        // talking to thousands of peers cannot use up memory.
        private const int MaxConnections = 4000;

        /// <summary>Adds traffic with one remote endpoint.</summary>
        internal void AddTraffic(Endpoint remote, long sent, long received, DateTime now, long sample)
        {
            if (Connections == null) Connections = new Dictionary<Endpoint, Connection>();
            if (!Connections.TryGetValue(remote, out Connection connection))
            {
                if (Connections.Count >= MaxConnections)
                {
                    Connection idlest = null;
                    foreach (Connection c in Connections.Values)
                        if (idlest == null || c.LastActive < idlest.LastActive) idlest = c;
                    Connections.Remove(idlest.Endpoint);
                }
                Connections[remote] = connection = new Connection { Endpoint = remote };
            }
            connection.Sent += sent;
            connection.Received += received;
            connection.LastActive = now;
            connection.Record(sample, sent, received, sample - ProcessMonitor.HistoryLength + 1);
        }

        /// <summary>Adds traffic an earlier run logged, to the totals only: its samples are in the coarse tiers.</summary>
        internal void AddLoggedTraffic(Endpoint remote, long sent, long received, DateTime time, string state)
        {
            if (Connections == null) Connections = new Dictionary<Endpoint, Connection>();
            if (!Connections.TryGetValue(remote, out Connection connection))
                Connections[remote] = connection = new Connection { Endpoint = remote };
            connection.Sent += sent;
            connection.Received += received;
            if (time > connection.LastActive) connection.LastActive = time;
            if (!string.IsNullOrEmpty(state)) connection.State = state;
        }

        /// <summary>Rebuilds Details, and a service host's display name, after what they are made from changes.</summary>
        public void RefreshDetails()
        {
            DisplayName = AppNames.DisplayNameOf(this);
            var parts = new List<string>(3);
            if (Services != null && Services.Length > 0)
            {
                // A service host is best known by its services; its command line only names their group.
                parts.Add(Services.Length == 1 ? Services[0].DisplayName
                    : Services.Length + " services: " + string.Join(", ", Array.ConvertAll(Services, s => s.DisplayName)));
            }
            else if (Role != null)
            {
                parts.Add(Role);
            }
            if (Site != null) parts.Add(Site);
            if (PageTitle != null) parts.Add("“" + PageTitle + "”");
            if (WorkingFolder != null) parts.Add("in " + ShortFolder(WorkingFolder));
            if (!string.IsNullOrEmpty(WindowTitle)) parts.Add("\u201C" + WindowTitle + "\u201D");
            Details = string.Join("  \u00B7  ", parts);
        }

        // The last two folders of a path, which is usually what tells projects apart: "Projects\\app".
        private static string ShortFolder(string path)
        {
            string trimmed = path.TrimEnd('\\');
            if (string.Equals(trimmed, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase))
                return "home folder";
            string[] parts = trimmed.Split('\\');
            return parts.Length <= 2 ? trimmed + (parts.Length == 1 ? "\\" : "") : parts[parts.Length - 2] + "\\" + parts[parts.Length - 1];
        }

        /// <summary>
        /// CPU or GPU percent, memory or video memory in MB, or network KB/s at the given sample; 0
        /// outside the process lifetime.
        /// </summary>
        public float Value(Metric metric, long sample)
        {
            if (sample < FirstSample || sample > LastSample || CpuHistory == null) return 0f;
            int slot = (int)(sample % ProcessMonitor.HistoryLength);
            switch (metric)
            {
                case Metric.Cpu: return CpuHistory[slot];
                case Metric.Memory: return MemHistory[slot];
                case Metric.Gpu: return GpuHistory[slot];
                case Metric.GpuMemory: return GpuMemHistory[slot];
                default: return NetHistory[slot];
            }
        }
    }

    /// <summary>One moment from an earlier run's logs: every process, the System &amp; shared total, and the traffic since the one before.</summary>
    internal sealed class LoggedSample
    {
        public DateTime Time;
        public bool StartsRun;                  // the first of a run, after a gap when the program wasn't running
        public readonly List<LoggedProcess> Processes = new List<LoggedProcess>();
        public readonly List<LoggedTraffic> Traffic = new List<LoggedTraffic>();
        public float SystemMegabytes = float.NaN;
    }

    internal struct LoggedProcess
    {
        public int Pid, ParentPid;
        public string Name;
        public float Cpu, MemoryMB, NetworkKBs, Gpu, GpuMemoryMB;
    }

    internal struct LoggedTraffic
    {
        public int Pid;
        public string Name, Host, State;
        public Endpoint Remote;
        public long Sent, Received;
    }

    /// <summary>
    /// Samples every process on the system with a single NtQuerySystemInformation call and keeps
    /// a rolling history of CPU, memory and network usage per process.
    /// </summary>
    internal sealed class ProcessMonitor : IDisposable
    {
        // The history is a fixed number of samples: enough for the full time span at the shortest
        // refresh interval, plus a few seconds for the graphs, which trail the newest sample slightly
        // so they can pan smoothly; more than enough at longer intervals.
        public const double MinIntervalSeconds = 0.5;
        public const int HistorySeconds = 300;
        public const int HistoryLength = (int)((HistorySeconds + 5) / MinIntervalSeconds) + 1;

        private readonly Dictionary<int, ProcInfo> live = new Dictionary<int, ProcInfo>();
        private readonly List<ProcInfo> all = new List<ProcInfo>();
        private readonly DateTime[] sampleTimes = new DateTime[HistoryLength];
        private readonly double[] sampleSeconds = new double[HistoryLength];
        private readonly int processorCount = Environment.ProcessorCount;
        private readonly NetworkMonitor network = new NetworkMonitor();
        private readonly GpuMonitor gpu = new GpuMonitor();
        private readonly Dictionary<int, double> gpuUsage = new Dictionary<int, double>();
        private readonly Dictionary<int, long> gpuMemory = new Dictionary<int, long>();
        private IntPtr buffer;
        private int bufferSize = 1 << 20;
        private long lastTimestamp;
        private long lastInterruptTime;
        private long lastSampleFileTime;

        /// <summary>Index of the most recent sample; -1 before the first one.</summary>
        public long SampleIndex { get; private set; } = -1;

        public int SampleCount => (int)Math.Min(SampleIndex + 1, HistoryLength);

        /// <summary>Running processes plus exited ones that still have history in the window.</summary>
        public IReadOnlyList<ProcInfo> Processes => all;

        public List<ProcInfo> Added { get; } = new List<ProcInfo>();
        public List<ProcInfo> Removed { get; } = new List<ProcInfo>();
        public int LiveCount => live.Count;
        public int ProcessorCount => processorCount;

        /// <summary>False when per-process network traffic cannot be measured; those values are then all zero.</summary>
        public bool NetworkAvailable => network.Available;

        /// <summary>The trace, for naming the addresses processes talk to.</summary>
        public NetworkMonitor Network => network;

        /// <summary>True when network traffic is unavailable only because the process lacks the rights.</summary>
        public bool NetworkAccessDenied => network.AccessDenied;

        /// <summary>The GPU counters, for whether they are available and which engine is busiest.</summary>
        public GpuMonitor Gpu => gpu;

        /// <summary>Physical memory in bytes.</summary>
        public long TotalPhysicalMemory { get; } = NativeMethods.GetTotalPhysicalMemory();

        /// <summary>
        /// Memory in use that no process holds privately: kernel pools, shared libraries and mapped
        /// files, page tables and driver allocations. Together with the processes' private working sets
        /// it makes up Task Manager's "In use". Not one of <see cref="Processes"/>; only memory is set.
        /// </summary>
        public ProcInfo SystemMemory { get; } = new ProcInfo
        {
            Pid = -1, Name = "System & shared", DisplayName = "System & shared",
            Details = "Kernel, shared libraries and files, page tables, drivers"
        };

        /// <summary>System &amp; shared split into its parts, and the kernel's pool use by tag.</summary>
        public SystemMemoryMonitor SystemBreakdown { get; } = new SystemMemoryMonitor();

        /// <summary>
        /// Processor time spent on hardware interrupts and deferred procedure calls, which no process is
        /// charged for. Not one of <see cref="Processes"/>; only CPU is set.
        /// </summary>
        public ProcInfo Interrupts { get; } = new ProcInfo
        {
            Pid = -2, Name = "Interrupts & DPCs", DisplayName = "Interrupts & DPCs",
            Details = "Hardware and drivers, charged to no process"
        };

        /// <summary>The band for what the metric's processes leave out, or null when it has none.</summary>
        public ProcInfo SystemLayer(Metric metric) =>
            metric == Metric.Memory ? SystemMemory : metric == Metric.Cpu ? Interrupts : null;

        public ProcessMonitor()
        {
            buffer = Marshal.AllocHGlobal(bufferSize);
            SystemMemory.EnsureHistory();
            Interrupts.EnsureHistory();
            Fine = new FineHistory(this);
        }

        /// <summary>Every sample of the last five minutes.</summary>
        public FineHistory Fine { get; }

        /// <summary>
        /// Averages of the samples over 5 seconds for the last hour or so, and over a minute for the last two
        /// days, for longer time spans.
        /// </summary>
        public HistoryTier[] Tiers { get; } = { new HistoryTier(5, 760), new HistoryTier(60, 2 * 1440 + 30) };

        public const int TierSpanSeconds0 = 3600;   // the longest time span the 5-second tier serves

        /// <summary>The samples to draw a time span from (0 for everything): the finest that reaches back far enough.</summary>
        public ISampleSource SourceFor(int spanSeconds) =>
            spanSeconds > 0 && spanSeconds <= HistorySeconds ? Fine
            : spanSeconds > 0 && spanSeconds <= TierSpanSeconds0 ? (ISampleSource)Tiers[0]
            : Tiers[1];

        private bool liveStartsRun;     // the next sample follows history from the logs, after a gap

        // Adds the sample in the given slot to the coarse tiers: every process present in it, the two
        // system bands, and the traffic by endpoint.
        private void Fold(int slot, IEnumerable<ProcInfo> present, bool startsRun,
                          IEnumerable<KeyValuePair<ProcInfo, KeyValuePair<Endpoint, (long Sent, long Received)>>> moved)
        {
            foreach (HistoryTier tier in Tiers)
            {
                tier.BeginSample(sampleTimes[slot], sampleSeconds[slot], startsRun);
                foreach (ProcInfo p in present)
                    tier.AddValues(p, p.CpuHistory[slot], p.MemHistory[slot], p.NetHistory[slot], p.GpuHistory[slot], p.GpuMemHistory[slot]);
                tier.AddValues(SystemMemory, 0, SystemMemory.MemHistory[slot], 0, 0, 0);
                tier.AddValues(Interrupts, Interrupts.CpuHistory[slot], 0, 0, 0, 0);
                if (moved != null)
                    foreach (var entry in moved) tier.AddTraffic(entry.Key, entry.Value.Key, entry.Value.Value.Sent, entry.Value.Value.Received);
            }
        }

        public DateTime SampleTime(long sample) => sampleTimes[(int)(sample % HistoryLength)];

        /// <summary>
        /// When a sample was taken, in seconds on a steady clock. Samples are not evenly spaced: the
        /// refresh interval can change, and timers drift.
        /// </summary>
        public double SampleSeconds(long sample) => sampleSeconds[(int)(sample % HistoryLength)];

        public ProcInfo FindLive(int pid) => live.TryGetValue(pid, out ProcInfo p) ? p : null;

        public void Sample()
        {
            long timestamp = Stopwatch.GetTimestamp();
            double elapsed100ns = lastTimestamp == 0 ? 0 : (timestamp - lastTimestamp) * 1e7 / Stopwatch.Frequency;
            double cpuCapacity = elapsed100ns * processorCount;
            lastTimestamp = timestamp;

            int status;
            while ((status = NativeMethods.NtQuerySystemInformation(NativeMethods.SystemProcessInformation,
                       buffer, bufferSize, out int needed)) == NativeMethods.STATUS_INFO_LENGTH_MISMATCH)
            {
                bufferSize = Math.Max(needed, bufferSize) + (1 << 16);
                buffer = Marshal.ReAllocHGlobal(buffer, (IntPtr)bufferSize);
            }
            if (status < 0)
                throw new InvalidOperationException("NtQuerySystemInformation failed: 0x" + status.ToString("X8"));

            Dictionary<int, long> traffic = network.Drain();
            Dictionary<NetworkMonitor.Flow, NetworkMonitor.FlowBytes> flows = network.DrainFlows();
            gpu.Sample(gpuUsage, gpuMemory);
            double seconds = elapsed100ns / 1e7;

            SampleIndex++;
            int slot = (int)(SampleIndex % HistoryLength);
            sampleTimes[slot] = DateTime.Now;
            sampleSeconds[slot] = (double)timestamp / Stopwatch.Frequency;
            Added.Clear();
            Removed.Clear();

            long privateTotal = 0;
            IntPtr entry = buffer;
            while (true)
            {
                var spi = Marshal.PtrToStructure<NativeMethods.SYSTEM_PROCESS_INFORMATION>(entry);
                int pid = (int)spi.UniqueProcessId.ToInt64();
                long cpuTime = spi.UserTime + spi.KernelTime;

                if (!live.TryGetValue(pid, out ProcInfo p) || p.CreateTime != spi.CreateTime)
                {
                    if (p != null)
                    {
                        // The PID was reused between two samples.
                        p.Alive = false;
                        Removed.Add(p);
                    }
                    p = CreateProcess(pid, ref spi);
                    // A process born since the previous sample spent all of its CPU time in this interval.
                    p.LastCpuTime = SampleIndex > 0 && spi.CreateTime > lastSampleFileTime ? 0 : cpuTime;
                    live[pid] = p;
                    all.Add(p);
                    Added.Add(p);
                }

                double cpu = cpuCapacity > 0 ? (cpuTime - p.LastCpuTime) * 100.0 / cpuCapacity : 0;
                p.Cpu = Math.Max(0, Math.Min(100, cpu));
                p.LastCpuTime = cpuTime;
                p.Memory = spi.WorkingSetPrivateSize;
                p.LastSample = SampleIndex;
                // The idle process "uses" whatever nobody else does, so it stays out of the CPU graph.
                p.CpuHistory[slot] = pid == 0 ? 0f : (float)p.Cpu;
                p.MemHistory[slot] = p.Memory / 1048576f;
                privateTotal += p.Memory;
                traffic.TryGetValue(pid, out long bytes);
                p.Network = seconds > 0 ? bytes / 1024.0 / seconds : 0;
                p.NetHistory[slot] = (float)p.Network;
                gpuUsage.TryGetValue(pid, out p.Gpu);
                p.GpuHistory[slot] = (float)p.Gpu;
                gpuMemory.TryGetValue(pid, out p.GpuMemory);
                p.GpuMemHistory[slot] = p.GpuMemory / 1048576f;

                if (spi.NextEntryOffset == 0) break;
                entry = IntPtr.Add(entry, (int)spi.NextEntryOffset);
            }

            SystemMemory.Memory = Math.Max(0, NativeMethods.GetMemoryInUse() - privateTotal);
            SystemMemory.MemHistory[slot] = SystemMemory.Memory / 1048576f;
            SystemMemory.LastSample = SampleIndex;
            SystemBreakdown.Sample(SampleIndex, SystemMemory.Memory);

            long interruptTime = NativeMethods.GetInterruptAndDpcTime(processorCount);
            double interrupts = cpuCapacity > 0 && lastInterruptTime > 0 ? (interruptTime - lastInterruptTime) * 100.0 / cpuCapacity : 0;
            lastInterruptTime = interruptTime;
            Interrupts.Cpu = Math.Max(0, Math.Min(100, interrupts));
            Interrupts.CpuHistory[slot] = (float)Interrupts.Cpu;
            Interrupts.LastSample = SampleIndex;

            // Traffic by endpoint goes to the processes as they now stand, new ones included.
            var moved = new List<KeyValuePair<ProcInfo, KeyValuePair<Endpoint, (long, long)>>>();
            if (flows.Count > 0)
            {
                DateTime now = DateTime.Now;
                foreach (KeyValuePair<NetworkMonitor.Flow, NetworkMonitor.FlowBytes> flow in flows)
                    if (live.TryGetValue(flow.Key.Pid, out ProcInfo owner))
                    {
                        owner.AddTraffic(flow.Key.Remote, flow.Value.Sent, flow.Value.Received, now, SampleIndex);
                        moved.Add(new KeyValuePair<ProcInfo, KeyValuePair<Endpoint, (long, long)>>(owner,
                            new KeyValuePair<Endpoint, (long, long)>(flow.Key.Remote, (flow.Value.Sent, flow.Value.Received))));
                    }
            }
            Fold(slot, live.Values, liveStartsRun, moved);
            liveStartsRun = false;

            foreach (ProcInfo p in all)
            {
                if (p.Alive && p.LastSample != SampleIndex)
                {
                    p.Alive = false;
                    live.Remove(p.Pid);
                    Removed.Add(p);
                }
            }
            long oldest = SampleIndex - HistoryLength + 1;
            all.RemoveAll(p =>
            {
                if (p.Alive || p.LastSample >= oldest) return false;
                p.ReleaseHistory();     // the coarse tiers keep what they need of it
                return true;
            });
            lastSampleFileTime = DateTime.UtcNow.ToFileTimeUtc();
            if (namelessLogged) LendPaths();
        }

        /// <summary>
        /// Puts snapshots logged by earlier runs into the history ahead of this run's samples, so the graphs
        /// show them. Only before the first sample, and only what falls within the history's length. Each run
        /// is closed off with an empty sample on either side, so the time the program wasn't running stays a
        /// gap instead of being bridged.
        /// </summary>
        public void AddHistory(List<LoggedSample> samples)
        {
            if (SampleIndex >= 0 || samples == null || samples.Count == 0) return;
            DateTime now = DateTime.Now;
            double nowSeconds = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            List<LoggedSample> recent = samples.FindAll(s => s.Time < now && (now - s.Time).TotalSeconds <= HistorySeconds + 5);
            if (recent.Count == 0) return;
            // Room for the empty samples around each run and for this run's samples, which push the oldest out anyway.
            int room = HistoryLength / 2;
            if (recent.Count > room) recent.RemoveRange(0, recent.Count - room);
            recent[0].StartsRun = true;

            int Push(DateTime time)
            {
                SampleIndex++;
                int slot = (int)(SampleIndex % HistoryLength);
                sampleTimes[slot] = time;
                sampleSeconds[slot] = nowSeconds - (now - time).TotalSeconds;
                SystemMemory.MemHistory[slot] = 0;
                Interrupts.CpuHistory[slot] = 0;
                return slot;
            }

            var run = new Dictionary<KeyValuePair<int, string>, ProcInfo>();
            ProcInfo Find(int pid, string name, int parentPid)
            {
                var key = new KeyValuePair<int, string>(pid, name ?? "");
                if (!run.TryGetValue(key, out ProcInfo p))
                {
                    p = new ProcInfo
                    {
                        Pid = pid, ParentPid = parentPid, Name = name ?? "<unknown>", Alive = false, Logged = true,
                        Color = ColorFor(name ?? "", pid), FirstSample = SampleIndex
                    };
                    p.EnsureHistory();
                    p.RefreshDetails();
                    run[key] = p;
                    all.Add(p);
                }
                return p;
            }

            for (int i = 0; i < recent.Count; i++)
            {
                LoggedSample sample = recent[i];
                double spacing = i > 0 && !sample.StartsRun ? (sample.Time - recent[i - 1].Time).TotalSeconds
                    : i + 1 < recent.Count && !recent[i + 1].StartsRun ? (recent[i + 1].Time - sample.Time).TotalSeconds : 5;
                if (sample.StartsRun)
                {
                    run.Clear();
                    double gap = i > 0 ? (sample.Time - recent[i - 1].Time).TotalSeconds : double.PositiveInfinity;
                    Push(sample.Time.AddSeconds(-Math.Min(spacing, gap / 3)));
                }
                int slot = Push(sample.Time);
                var present = new List<ProcInfo>(sample.Processes.Count);
                var moved = new List<KeyValuePair<ProcInfo, KeyValuePair<Endpoint, (long, long)>>>();
                foreach (LoggedProcess logged in sample.Processes)
                {
                    ProcInfo p = Find(logged.Pid, logged.Name, logged.ParentPid);
                    present.Add(p);
                    p.LastSample = SampleIndex;
                    p.Cpu = logged.Cpu;
                    p.Memory = (long)(logged.MemoryMB * 1048576.0);
                    p.Network = logged.NetworkKBs;
                    p.Gpu = logged.Gpu;
                    p.GpuMemory = (long)(logged.GpuMemoryMB * 1048576.0);
                    p.CpuHistory[slot] = p.Pid == 0 ? 0f : logged.Cpu;
                    p.MemHistory[slot] = logged.MemoryMB;
                    p.NetHistory[slot] = logged.NetworkKBs;
                    p.GpuHistory[slot] = logged.Gpu;
                    p.GpuMemHistory[slot] = logged.GpuMemoryMB;
                }
                if (!float.IsNaN(sample.SystemMegabytes)) SystemMemory.MemHistory[slot] = sample.SystemMegabytes;
                foreach (LoggedTraffic traffic in sample.Traffic)
                {
                    ProcInfo p = Find(traffic.Pid, traffic.Name, 0);
                    if (p.LastSample < p.FirstSample) p.LastSample = SampleIndex;
                    p.AddTraffic(traffic.Remote, traffic.Sent, traffic.Received, sample.Time, SampleIndex);
                    if (!string.IsNullOrEmpty(traffic.State)) p.Connections[traffic.Remote].State = traffic.State;
                    network.RememberName(traffic.Remote.Address, traffic.Host);
                    moved.Add(new KeyValuePair<ProcInfo, KeyValuePair<Endpoint, (long, long)>>(p,
                        new KeyValuePair<Endpoint, (long, long)>(traffic.Remote, (traffic.Sent, traffic.Received))));
                }
                Fold(slot, present, sample.StartsRun, moved);
                bool ends = i + 1 == recent.Count || recent[i + 1].StartsRun;
                if (ends)
                {
                    double gap = i + 1 < recent.Count ? (recent[i + 1].Time - sample.Time).TotalSeconds : (now - sample.Time).TotalSeconds;
                    Push(sample.Time.AddSeconds(Math.Min(spacing, gap / 3)));
                }
            }
            // And one just before this run's first sample, so its processes rise from nothing there.
            DateTime last = sampleTimes[(int)(SampleIndex % HistoryLength)];
            Push(now.AddSeconds(-0.5) > last ? now.AddSeconds(-0.5) : last.AddMilliseconds(10));
            SystemMemory.LastSample = SampleIndex;
            Interrupts.LastSample = SampleIndex;
            namelessLogged = true;
            liveStartsRun = true;
        }

        /// <summary>When the oldest sample in the coarse tiers was taken, or now when there is none yet.</summary>
        public DateTime TiersStart => Tiers[1].Start ?? DateTime.Now;

        /// <summary>
        /// Builds coarse tiers from earlier runs' snapshots, older than any the tiers hold, to be put in front
        /// of them with <see cref="PrependHistory"/>, from snapshots before <paramref name="until"/>. Runs on any thread: it touches nothing the monitor uses
        /// but the address names, which are locked. The snapshots are taken one at a time, so that days of them
        /// need not be held at once.
        /// </summary>
        public HistoryTier[] BuildTiers(IEnumerable<LoggedSample> samples, DateTime until)
        {
            var built = new HistoryTier[Tiers.Length];
            for (int t = 0; t < built.Length; t++) built[t] = new HistoryTier(Tiers[t].BucketSeconds, int.MaxValue);
            DateTime now = DateTime.Now;
            double nowSeconds = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            // The 5-second tier holds about an hour; there is no point filling it with more.
            DateTime fineFrom = until.AddSeconds(-TierSpanSeconds0 - 600);
            var run = new Dictionary<KeyValuePair<int, string>, ProcInfo>();
            ProcInfo Find(int pid, string name, int parentPid)
            {
                var key = new KeyValuePair<int, string>(pid, name ?? "");
                if (!run.TryGetValue(key, out ProcInfo p))
                {
                    p = new ProcInfo
                    {
                        Pid = pid, ParentPid = parentPid, Name = name ?? "<unknown>", Alive = false, Logged = true,
                        Color = ColorFor(name ?? "", pid), FirstSample = 0, LastSample = -1
                    };
                    p.RefreshDetails();
                    run[key] = p;
                }
                return p;
            }
            foreach (LoggedSample sample in samples)
            {
                if (sample.StartsRun) run.Clear();
                double steady = nowSeconds - (now - sample.Time).TotalSeconds;
                for (int t = 0; t < built.Length; t++)
                {
                    if (t == 0 && sample.Time < fineFrom) continue;
                    HistoryTier tier = built[t];
                    tier.BeginSample(sample.Time, steady, sample.StartsRun);
                    foreach (LoggedProcess logged in sample.Processes)
                        tier.AddValues(Find(logged.Pid, logged.Name, logged.ParentPid), logged.Pid == 0 ? 0 : logged.Cpu,
                                       logged.MemoryMB, logged.NetworkKBs, logged.Gpu, logged.GpuMemoryMB);
                    if (!float.IsNaN(sample.SystemMegabytes)) tier.AddValues(SystemMemory, 0, sample.SystemMegabytes, 0, 0, 0);
                    foreach (LoggedTraffic traffic in sample.Traffic)
                        tier.AddTraffic(Find(traffic.Pid, traffic.Name, 0), traffic.Remote, traffic.Sent, traffic.Received);
                }
                foreach (LoggedTraffic traffic in sample.Traffic)
                {
                    Find(traffic.Pid, traffic.Name, 0).AddLoggedTraffic(traffic.Remote, traffic.Sent, traffic.Received, sample.Time, traffic.State);
                    network.RememberName(traffic.Remote.Address, traffic.Host);
                }
            }
            foreach (HistoryTier tier in built) tier.Close();
            return built;
        }

        /// <summary>Puts tiers from <see cref="BuildTiers"/> in front of the monitor's own.</summary>
        public void PrependHistory(HistoryTier[] older)
        {
            for (int t = 0; t < Tiers.Length && t < older.Length; t++) Tiers[t].Prepend(older[t]);
            LendPaths();
        }

        // Set while processes from the logs still lack the file path a running process of the same name can lend them.
        private bool namelessLogged;

        /// <summary>
        /// Gives processes read from the logs, which name only the file, the path of a running process of the
        /// same name, for their icon and display name.
        /// </summary>
        private void LendPaths()
        {
            namelessLogged = false;
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcInfo p in live.Values)
                if (p.Path != null && !paths.ContainsKey(p.Name)) paths[p.Name] = p.Path;
            foreach (ProcInfo p in all.Concat(Tiers[1].Processes))
            {
                if (!p.Logged || p.Path != null || !paths.TryGetValue(p.Name, out string path)) continue;
                p.Path = path;
                p.RefreshDetails();
            }
        }

        private ProcInfo CreateProcess(int pid, ref NativeMethods.SYSTEM_PROCESS_INFORMATION spi)
        {
            string name = spi.ImageName.Buffer != IntPtr.Zero
                ? Marshal.PtrToStringUni(spi.ImageName.Buffer, spi.ImageName.Length / 2)
                : null;
            if (string.IsNullOrEmpty(name))
                name = pid == 0 ? "System Idle Process" : pid == 4 ? "System" : "<unknown>";

            string path = NativeMethods.GetImagePath(pid);
            string commandLine = pid == 0 || pid == 4 ? null : NativeMethods.GetCommandLine(pid);
            var parentPid = (int)spi.InheritedFromUniqueProcessId.ToInt64();
            live.TryGetValue(parentPid, out ProcInfo parent);
            string role = ProcessRoles.RoleOf(name, commandLine, (int)spi.SessionId, parent);
            if (ProcessRoles.IsChromiumHelper(commandLine) && parent != null && parent.Role == null && string.Equals(parent.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                // Its helpers are what show a program's first process to be the one in charge.
                parent.Role = "Main process";
                parent.RefreshDetails();
            }
            var process = new ProcInfo
            {
                Pid = pid,
                ParentPid = parentPid,
                Name = name,
                Path = path,
                CommandLine = commandLine,
                Arguments = ArgumentsOf(commandLine, path),
                CreateTime = spi.CreateTime,
                Color = ColorFor(name, pid),
                FirstSample = SampleIndex,
                Role = role
            };
            process.EnsureHistory();
            process.RefreshDetails();
            return process;
        }

        // Drops the program name that a command line starts with.
        private static string ArgumentsOf(string commandLine, string path)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return "";
            string text = commandLine.TrimStart();
            int end;
            if (text[0] == '"')
            {
                end = text.IndexOf('"', 1);
                end = end < 0 ? text.Length : end + 1;
            }
            else if (path != null && text.StartsWith(path, StringComparison.OrdinalIgnoreCase))
            {
                end = path.Length;      // an unquoted path, which may contain spaces
            }
            else
            {
                end = text.IndexOfAny(new[] { ' ', '\t' });
                if (end < 0) end = text.Length;
            }
            return text.Substring(end).Trim();
        }

        // Hue follows the image name, so every instance of a program sits in one colour family;
        // lightness varies with the PID so neighbouring instances can still be told apart.
        internal static Color ColorFor(string name, int pid)
        {
            uint hash = 2166136261;
            foreach (char c in name)
                hash = unchecked((hash ^ (uint)char.ToLowerInvariant(c)) * 16777619u);
            double hue = hash % 360;
            double lightness = 0.46 + (pid / 4 % 5) * 0.04;
            return FromHsl(hue, 0.58, lightness);
        }

        private static Color FromHsl(double h, double s, double l)
        {
            double c = (1 - Math.Abs(2 * l - 1)) * s;
            double hp = h / 60.0;
            double x = c * (1 - Math.Abs(hp % 2 - 1));
            double r = 0, g = 0, b = 0;
            switch ((int)hp)
            {
                case 0: r = c; g = x; break;
                case 1: r = x; g = c; break;
                case 2: g = c; b = x; break;
                case 3: g = x; b = c; break;
                case 4: r = x; b = c; break;
                default: r = c; b = x; break;
            }
            double m = l - c / 2;
            return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
        }

        public void Dispose()
        {
            network.Dispose();
            SystemBreakdown.Dispose();
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
            }
        }
    }
}
