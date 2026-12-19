using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ProcessStreamgraph
{
    internal enum LogFeature { Processes, SystemMemory, Connections, Packets }

    /// <summary>What is logged, where, how often, and how much is kept; saved between runs.</summary>
    internal sealed class LogSettings
    {
        public bool Enabled;
        public string Folder = DefaultFolder;
        public bool[] On = { true, true, false, false };
        public int[] Seconds = { 60, 60, 60, 0 };      // packets are written as they are captured
        public int MaxMegabytes = 1024;
        public int MaxDays = 30;

        private static string AppFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProcessStreamgraph");
        public static string DefaultFolder => Path.Combine(AppFolder, "Logs");
        private static string SettingsFile => Path.Combine(AppFolder, "Logging.json");

        public static LogSettings Load()
        {
            var settings = new LogSettings();
            try
            {
                if (!File.Exists(SettingsFile)) return settings;
                object root = Json.Parse(File.ReadAllText(SettingsFile));
                if (Json.Get(root, "enabled") is bool enabled) settings.Enabled = enabled;
                if (Json.Get(root, "folder") is string folder && folder.Length > 0) settings.Folder = folder;
                if (Json.Get(root, "maxMegabytes") is int megabytes) settings.MaxMegabytes = Math.Max(10, megabytes);
                if (Json.Get(root, "maxDays") is int days) settings.MaxDays = Math.Max(1, days);
                foreach (LogFeature feature in ActivityLog.Features)
                {
                    string key = feature.ToString();
                    if (Json.Get(root, "features", key, "on") is bool on) settings.On[(int)feature] = on;
                    if (Json.Get(root, "features", key, "seconds") is int seconds) settings.Seconds[(int)feature] = Math.Max(1, seconds);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return settings;
        }

        public void Save()
        {
            var features = new Dictionary<string, object>();
            foreach (LogFeature feature in ActivityLog.Features)
                features[feature.ToString()] = new Dictionary<string, object> { ["on"] = On[(int)feature], ["seconds"] = Seconds[(int)feature] };
            var root = new Dictionary<string, object>
            {
                ["enabled"] = Enabled,
                ["folder"] = Folder,
                ["maxMegabytes"] = MaxMegabytes,
                ["maxDays"] = MaxDays,
                ["features"] = features
            };
            try
            {
                Directory.CreateDirectory(AppFolder);
                File.WriteAllText(SettingsFile, Json.Write(root));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }

    /// <summary>What one feature's logs take on disk, and how fast they grew while they were being written.</summary>
    internal struct LogMeasurement
    {
        public long Bytes;
        public int Files;
        public double LoggedHours;      // the time the files cover, gaps between runs left out
        public double BytesPerHour => LoggedHours >= 10 / 60.0 ? Bytes / LoggedHours : double.NaN;
    }

    /// <summary>
    /// Writes snapshots of the processes, System &amp; shared memory and connections, and captured packets,
    /// to files in the log folder, one folder per feature and a file per run per day. Files are written on a
    /// background thread, so a slow disk never holds up the window; the oldest are deleted to keep within the
    /// size and age limits; and nothing is written while the drive is nearly full.
    /// </summary>
    internal sealed class ActivityLog : IDisposable
    {
        public static readonly LogFeature[] Features = { LogFeature.Processes, LogFeature.SystemMemory, LogFeature.Connections, LogFeature.Packets };
        public static readonly string[] Names = { "Process snapshots", "System & shared memory", "Connection snapshots", "Packets" };
        public static readonly string[] FolderNames = { "Processes", "System memory", "Connections", "Packets" };
        public static readonly string[] Descriptions =
        {
            "Every running process's CPU, memory, network and GPU use.",
            "The parts of System & shared memory, and the 30 biggest kernel pool tags. Loaded back into the System & Shared Memory chart.",
            "Each connection that moved data since the last snapshot: process, remote address and host, and bytes each way. Only written while running as administrator, which measuring traffic needs.",
            "Every packet captured in the Packets tab, as .pcap files Wireshark opens. Written only while a capture runs."
        };
        private const long MinFreeBytes = 1L << 30;     // stops writing below 1 GB free
        private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

        /// <summary>The program's log, for the views that feed it.</summary>
        public static ActivityLog Current { get; private set; }

        public LogSettings Settings { get; }
        private readonly DateTime started = DateTime.Now;
        private readonly DateTime[] lastWritten = new DateTime[Features.Length];
        private readonly Dictionary<ConnectionKey, (long Sent, long Received)> lastTotals = new Dictionary<ConnectionKey, (long, long)>();
        private readonly Queue<(DateTime Time, int Bytes)> recentPackets = new Queue<(DateTime, int)>();
        private readonly BlockingCollection<Action> queue = new BlockingCollection<Action>(20000);
        private readonly Thread writer;
        private readonly Dictionary<string, OpenFile> open = new Dictionary<string, OpenFile>();    // writer thread only
        private DateTime lastPrune, lastSpaceCheck;
        private bool lowSpace;
        private volatile string status = "";
        private LogMeasurement[] measured = new LogMeasurement[Features.Length];
        private int measuring;

        public ActivityLog()
        {
            Settings = LogSettings.Load();
            Current = this;
            writer = new Thread(WriteLoop) { IsBackground = true, Name = "Log writer", Priority = ThreadPriority.BelowNormal };
            writer.Start();
            Measure();
        }

        /// <summary>Why nothing is being written, or the last error; empty when all is well.</summary>
        public string Status => status;

        /// <summary>The logs on disk by feature, as last measured.</summary>
        public LogMeasurement[] Measured => measured;

        public event Action MeasuredChanged;

        /// <summary>Saves the settings and applies the limits to what is on disk.</summary>
        public void SettingsChanged()
        {
            Settings.Save();
            string folder = Settings.Folder;
            long cap = Settings.MaxMegabytes * 1024L * 1024L;
            int days = Settings.MaxDays;
            // A different folder, or logging turned off, starts new files next time.
            Enqueue(() =>
            {
                CloseAll();
                Prune(folder, cap, days);
            });
            Measure();
        }

        // ---- Writing, called on the UI thread after each sample ----

        public void Sample(ProcessMonitor monitor)
        {
            if (!Settings.Enabled) return;
            DateTime now = DateTime.Now;
            foreach (LogFeature feature in new[] { LogFeature.Processes, LogFeature.SystemMemory, LogFeature.Connections })
            {
                int f = (int)feature;
                if (!Settings.On[f] || (now - lastWritten[f]).TotalSeconds < Settings.Seconds[f] - 0.25) continue;
                bool first = lastWritten[f] == default;
                lastWritten[f] = now;
                switch (feature)
                {
                    case LogFeature.Processes:
                        Write(feature, "Processes", ProcessHeader, ProcessRows(monitor, now));
                        break;
                    case LogFeature.SystemMemory:
                        Write(feature, "Parts", PartsHeader, PartsRow(monitor.SystemBreakdown, now));
                        Write(feature, "Pool tags", TagsHeader, TagRows(monitor.SystemBreakdown, now));
                        break;
                    case LogFeature.Connections:
                        string rows = ConnectionRows(monitor, now, double.NaN);
                        // The first snapshot would count everything since the program started as one burst.
                        if (!first) Write(feature, "Connections", ConnectionHeader, rows);
                        break;
                }
            }
        }

        /// <summary>A packet captured in the Packets tab: counted for the estimate, and written when packets are logged.</summary>
        public void SeePacket(Packet packet)
        {
            DateTime now = DateTime.Now;
            recentPackets.Enqueue((now, packet.Data.Length + 16));
            while (recentPackets.Count > 0 && (now - recentPackets.Peek().Time).TotalSeconds > 60) recentPackets.Dequeue();
            if (!Settings.Enabled || !Settings.On[(int)LogFeature.Packets]) return;
            string folder = Settings.Folder;
            Enqueue(() =>
            {
                OpenFile file = FileFor(folder, LogFeature.Packets, "Packets", ".pcap", null);
                if (file == null) return;
                long micro = (packet.Time.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10;
                var record = new byte[16 + packet.Data.Length];
                BitConverter.GetBytes((uint)(micro / 1000000)).CopyTo(record, 0);
                BitConverter.GetBytes((uint)(micro % 1000000)).CopyTo(record, 4);
                BitConverter.GetBytes(packet.Data.Length).CopyTo(record, 8);
                BitConverter.GetBytes(packet.Data.Length).CopyTo(record, 12);
                packet.Data.CopyTo(record, 16);
                file.Write(record);
            });
        }

        private void Write(LogFeature feature, string kind, string header, string rows)
        {
            if (rows.Length == 0) return;
            string folder = Settings.Folder;
            byte[] bytes = Encoding.UTF8.GetBytes(rows);
            Enqueue(() => FileFor(folder, feature, kind, ".csv", header)?.Write(bytes));
        }

        private void Enqueue(Action action)
        {
            // A full queue means the disk can't keep up; dropping a snapshot is better than holding up the window.
            if (!queue.IsAddingCompleted && !queue.TryAdd(action)) status = "The disk is falling behind: some snapshots were skipped.";
        }

        // ---- Estimates ----

        /// <summary>
        /// How many bytes an hour a feature would add at its interval, from what a snapshot of the computer as it
        /// is now takes; for packets, from what the Packets tab captured in the last minute, or NaN with no capture.
        /// </summary>
        public double EstimateBytesPerHour(LogFeature feature, ProcessMonitor monitor, int seconds)
        {
            DateTime now = DateTime.Now;
            double perHour = 3600.0 / Math.Max(1, seconds);
            switch (feature)
            {
                case LogFeature.Processes:
                    return Encoding.UTF8.GetByteCount(ProcessRows(monitor, now)) * perHour;
                case LogFeature.SystemMemory:
                    return (Encoding.UTF8.GetByteCount(PartsRow(monitor.SystemBreakdown, now)) +
                            Encoding.UTF8.GetByteCount(TagRows(monitor.SystemBreakdown, now))) * perHour;
                case LogFeature.Connections:
                    return Encoding.UTF8.GetByteCount(ConnectionRows(monitor, now, seconds)) * perHour;
                default:
                    while (recentPackets.Count > 0 && (now - recentPackets.Peek().Time).TotalSeconds > 60) recentPackets.Dequeue();
                    if (recentPackets.Count == 0) return double.NaN;
                    double span = Math.Max(5, (now - recentPackets.Peek().Time).TotalSeconds);
                    return recentPackets.Sum(p => (double)p.Bytes) / span * 3600;
            }
        }

        // ---- Measuring what is on disk ----

        /// <summary>
        /// Reads the sizes of the log files in the background. A file's span is from when it was made to when it
        /// was last written, so the time between runs doesn't count: the rate is how fast logs grow while written.
        /// </summary>
        public void Measure()
        {
            if (Interlocked.Exchange(ref measuring, 1) == 1) return;
            string folder = Settings.Folder;
            Task.Run(() =>
            {
                var result = new LogMeasurement[Features.Length];
                try
                {
                    foreach (LogFeature feature in Features)
                    {
                        foreach (FileInfo file in LogFiles(folder, feature))
                        {
                            // The folder listing keeps a stale size for a file still being written.
                            file.Refresh();
                            result[(int)feature].Bytes += file.Length;
                            result[(int)feature].Files++;
                            result[(int)feature].LoggedHours += Math.Max(0, (file.LastWriteTimeUtc - file.CreationTimeUtc).TotalHours);
                        }
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                measured = result;
                Interlocked.Exchange(ref measuring, 0);
                MeasuredChanged?.Invoke();
            });
        }

        private static IEnumerable<FileInfo> LogFiles(string folder, LogFeature feature)
        {
            var directory = new DirectoryInfo(Path.Combine(folder, FolderNames[(int)feature]));
            if (!directory.Exists) return Enumerable.Empty<FileInfo>();
            return directory.EnumerateFiles("*.csv").Concat(directory.EnumerateFiles("*.pcap"));
        }

        /// <summary>Free space on the log folder's drive, or -1 when it can't be read.</summary>
        public long FreeSpace()
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Settings.Folder))).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException || e is NotSupportedException) { return -1; }
        }

        /// <summary>Deletes every log file, after closing those being written.</summary>
        public void DeleteAll()
        {
            string folder = Settings.Folder;
            Enqueue(() =>
            {
                CloseAll();
                foreach (LogFeature feature in Features)
                    foreach (FileInfo file in LogFiles(folder, feature).ToList())
                        try { file.Delete(); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                Measure();
            });
        }

        // ---- Reading back ----

        /// <summary>
        /// The System &amp; shared parts logged before this run, from <paramref name="since"/> on, oldest first.
        /// The first point of each run is marked, so that the chart leaves a gap before it.
        /// </summary>
        public List<TrendPoint> LoadSystemTrend(DateTime since)
        {
            var points = new List<TrendPoint>();
            var directory = new DirectoryInfo(Path.Combine(Settings.Folder, FolderNames[(int)LogFeature.SystemMemory]));
            if (!directory.Exists) return points;
            try
            {
                foreach (FileInfo file in directory.EnumerateFiles("Parts *.csv").Where(f => f.LastWriteTime >= since && f.CreationTime < started).OrderBy(f => f.Name))
                {
                    var run = new List<TrendPoint>();
                    using (var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                    {
                        string[] header = Csv.Split(reader.ReadLine() ?? "");
                        // Columns by name, so that files from other versions still read.
                        var columns = new int[SystemParts.Count];
                        for (int i = 0; i < columns.Length; i++) columns[i] = Array.IndexOf(header, SystemParts.Names[i] + " MB");
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            string[] cells = Csv.Split(line);
                            if (cells.Length == 0 || !DateTime.TryParseExact(cells[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) continue;
                            if (time < since || time >= started) continue;
                            var megabytes = new float[SystemParts.Count];
                            for (int i = 0; i < columns.Length; i++)
                                if (columns[i] > 0 && columns[i] < cells.Length)
                                    float.TryParse(cells[columns[i]], NumberStyles.Float, CultureInfo.InvariantCulture, out megabytes[i]);
                            run.Add(new TrendPoint { Time = time, Megabytes = megabytes });
                        }
                    }
                    if (run.Count == 0) continue;
                    bool continues = points.Count > 0 && ContinuesRun(points[points.Count - 1].Time, run[0].Time);
                    TrendPoint start = run[0];
                    start.StartsRun = !continues;
                    run[0] = start;
                    points.AddRange(run);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            points.Sort((a, b) => a.Time.CompareTo(b.Time));
            return points;
        }

        /// <summary>
        /// The process snapshots logged before this run, from <paramref name="since"/> on, oldest first, each with
        /// the System &amp; shared total logged nearest it and the connections' traffic logged in its interval, for
        /// the graphs. The first snapshot of each run is marked, so that the graphs leave a gap before it.
        /// </summary>
        public List<LoggedSample> LoadHistory(DateTime since)
        {
            var samples = new List<LoggedSample>();
            try
            {
                foreach (FileInfo file in EarlierFiles(LogFeature.Processes, "Processes *.csv", since))
                {
                    List<(DateTime Time, string[] Cells)> rows = ReadRows(file, since, out Func<string, int> column);
                    int pid = column("PID"), parent = column("Parent PID"), name = column("Process"), cpu = column("CPU %"),
                        memory = column("Memory MB"), network = column("Network KB/s"), gpu = column("GPU %"), video = column("Video memory MB");
                    if (pid < 0 || name < 0) continue;
                    var run = new List<LoggedSample>();
                    foreach ((DateTime time, string[] cells) in rows)
                    {
                        if (run.Count == 0 || run[run.Count - 1].Time != time) run.Add(new LoggedSample { Time = time });
                        if (!int.TryParse(Cell(cells, pid), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) continue;
                        int.TryParse(Cell(cells, parent), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parentId);
                        run[run.Count - 1].Processes.Add(new LoggedProcess
                        {
                            Pid = id, ParentPid = parentId, Name = Cell(cells, name),
                            Cpu = Float(cells, cpu), MemoryMB = Float(cells, memory), NetworkKBs = Float(cells, network),
                            Gpu = Float(cells, gpu), GpuMemoryMB = Float(cells, video)
                        });
                    }
                    if (run.Count == 0) continue;
                    run[0].StartsRun = samples.Count == 0 || !ContinuesRun(samples[samples.Count - 1].Time, run[0].Time);
                    samples.AddRange(run);
                }
                if (samples.Count == 0) return samples;
                samples.Sort((a, b) => a.Time.CompareTo(b.Time));
                var times = samples.Select(s => s.Time).ToList();

                // The System & shared total logged nearest each snapshot, for the memory graph's system band.
                foreach (FileInfo file in EarlierFiles(LogFeature.SystemMemory, "Parts *.csv", since))
                {
                    List<(DateTime Time, string[] Cells)> rows = ReadRows(file, since, out Func<string, int> column);
                    int total = column("System & shared MB");
                    if (total < 0) continue;
                    foreach ((DateTime time, string[] cells) in rows)
                    {
                        int nearest = Nearest(times, time);
                        if (nearest >= 0 && Math.Abs((samples[nearest].Time - time).TotalSeconds) <= 90)
                            samples[nearest].SystemMegabytes = Float(cells, total);
                    }
                }

                // Each connection snapshot holds the traffic since the one before, so it is shared out over the
                // process snapshots in between, by how much of that time each covers.
                foreach (FileInfo file in EarlierFiles(LogFeature.Connections, "Connections *.csv", since))
                {
                    List<(DateTime Time, string[] Cells)> rows = ReadRows(file, since, out Func<string, int> column);
                    int pid = column("PID"), name = column("Process"), protocol = column("Protocol"), address = column("Remote address"),
                        port = column("Remote port"), host = column("Host"), state = column("State"), sent = column("Sent bytes"), received = column("Received bytes");
                    if (pid < 0 || address < 0 || port < 0) continue;
                    DateTime previous = DateTime.MinValue, current = DateTime.MinValue;
                    foreach ((DateTime time, string[] cells) in rows)
                    {
                        if (time != current)
                        {
                            previous = current;
                            current = time;
                        }
                        if (!int.TryParse(Cell(cells, pid), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ||
                            !System.Net.IPAddress.TryParse(Cell(cells, address), out System.Net.IPAddress ip) ||
                            !ushort.TryParse(Cell(cells, port), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort portNumber)) continue;
                        long.TryParse(Cell(cells, sent), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sentBytes);
                        long.TryParse(Cell(cells, received), NumberStyles.Integer, CultureInfo.InvariantCulture, out long receivedBytes);
                        var remote = new Endpoint(IpAddr.From(ip), portNumber, Cell(cells, protocol) == "UDP");
                        foreach ((int index, double share) in Shares(samples, times, previous, time))
                        {
                            samples[index].Traffic.Add(new LoggedTraffic
                            {
                                Pid = id, Name = Cell(cells, name), Host = Cell(cells, host), State = Cell(cells, state), Remote = remote,
                                Sent = (long)Math.Round(sentBytes * share), Received = (long)Math.Round(receivedBytes * share)
                            });
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return samples;
        }

        /// <summary>
        /// Earlier runs' process snapshots from <paramref name="since"/> until <paramref name="until"/>, oldest first,
        /// read one at a time so that days of them need not be held at once, for the coarse tiers. Each has the
        /// System &amp; shared total logged nearest it and the connections' traffic logged since the snapshot before.
        /// </summary>
        public IEnumerable<LoggedSample> ReadHistory(DateTime since, DateTime until)
        {
            if (until > started) until = started;
            // The totals and the traffic are few beside the processes, so they are read first and matched up.
            var totals = new List<(DateTime Time, float Megabytes)>();
            var traffic = new List<(DateTime Time, LoggedTraffic Traffic)>();
            try
            {
                foreach (FileInfo file in EarlierFiles(LogFeature.SystemMemory, "Parts *.csv", since))
                {
                    List<(DateTime Time, string[] Cells)> rows = ReadRows(file, since, out Func<string, int> column);
                    int total = column("System & shared MB");
                    if (total >= 0)
                        foreach ((DateTime time, string[] cells) in rows)
                            if (time < until) totals.Add((time, Float(cells, total)));
                }
                foreach (FileInfo file in EarlierFiles(LogFeature.Connections, "Connections *.csv", since))
                {
                    List<(DateTime Time, string[] Cells)> rows = ReadRows(file, since, out Func<string, int> column);
                    int pid = column("PID"), name = column("Process"), protocol = column("Protocol"), address = column("Remote address"),
                        port = column("Remote port"), host = column("Host"), state = column("State"), sent = column("Sent bytes"), received = column("Received bytes");
                    if (pid < 0 || address < 0 || port < 0) continue;
                    foreach ((DateTime time, string[] cells) in rows)
                    {
                        if (time >= until ||
                            !int.TryParse(Cell(cells, pid), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ||
                            !System.Net.IPAddress.TryParse(Cell(cells, address), out System.Net.IPAddress ip) ||
                            !ushort.TryParse(Cell(cells, port), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort portNumber)) continue;
                        long.TryParse(Cell(cells, sent), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sentBytes);
                        long.TryParse(Cell(cells, received), NumberStyles.Integer, CultureInfo.InvariantCulture, out long receivedBytes);
                        traffic.Add((time, new LoggedTraffic
                        {
                            Pid = id, Name = string.Intern(Cell(cells, name)), Host = Cell(cells, host), State = Cell(cells, state),
                            Remote = new Endpoint(IpAddr.From(ip), portNumber, Cell(cells, protocol) == "UDP"),
                            Sent = sentBytes, Received = receivedBytes
                        }));
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            totals.Sort((a, b) => a.Time.CompareTo(b.Time));
            traffic.Sort((a, b) => a.Time.CompareTo(b.Time));
            List<DateTime> totalTimes = totals.Select(t => t.Time).ToList();

            DateTime previousEnd = DateTime.MinValue;
            int nextTraffic = 0;
            foreach (FileInfo file in EarlierFiles(LogFeature.Processes, "Processes *.csv", since))
            {
                StreamReader reader = Open(file);
                if (reader == null) continue;
                using (reader)
                {
                    string[] header = Csv.Split(NextLine(reader) ?? "");
                    int Column(string name) => Array.IndexOf(header, name);
                    int pid = Column("PID"), parent = Column("Parent PID"), name = Column("Process"), cpu = Column("CPU %"),
                        memory = Column("Memory MB"), network = Column("Network KB/s"), gpu = Column("GPU %"), video = Column("Video memory MB");
                    if (pid < 0 || name < 0) continue;
                    LoggedSample sample = null;
                    bool firstOfFile = true;
                    string line;
                    while (true)
                    {
                        line = NextLine(reader);
                        string[] cells = line == null ? null : Csv.Split(line);
                        DateTime time = default;
                        bool valid = cells != null && cells.Length > 0 &&
                            DateTime.TryParseExact(cells[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time) &&
                            time >= since && time < until;
                        if (line != null && !valid) continue;
                        // A snapshot is complete when the next one starts or the file ends.
                        if (sample != null && (line == null || time != sample.Time))
                        {
                            int nearest = Nearest(totalTimes, sample.Time);
                            if (nearest >= 0 && Math.Abs((totalTimes[nearest] - sample.Time).TotalSeconds) <= 90) sample.SystemMegabytes = totals[nearest].Megabytes;
                            // Traffic logged since the snapshot before goes with this one; any from before a run starts is dropped.
                            while (nextTraffic < traffic.Count && traffic[nextTraffic].Time <= sample.Time)
                            {
                                if (!sample.StartsRun || (sample.Time - traffic[nextTraffic].Time).TotalSeconds < 1) sample.Traffic.Add(traffic[nextTraffic].Traffic);
                                nextTraffic++;
                            }
                            previousEnd = sample.Time;
                            yield return sample;
                            sample = null;
                        }
                        if (line == null) break;
                        if (sample == null)
                        {
                            sample = new LoggedSample { Time = time };
                            if (firstOfFile) sample.StartsRun = previousEnd == DateTime.MinValue || !ContinuesRun(previousEnd, time);
                            firstOfFile = false;
                        }
                        if (!int.TryParse(Cell(cells, pid), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) continue;
                        int.TryParse(Cell(cells, parent), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parentId);
                        sample.Processes.Add(new LoggedProcess
                        {
                            Pid = id, ParentPid = parentId, Name = string.Intern(Cell(cells, name)),
                            Cpu = Float(cells, cpu), MemoryMB = Float(cells, memory), NetworkKBs = Float(cells, network),
                            Gpu = Float(cells, gpu), GpuMemoryMB = Float(cells, video)
                        });
                    }
                }
            }
        }

        private static StreamReader Open(FileInfo file)
        {
            try { return new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return null; }
        }

        // The next line, or null at the end or when the file can't be read further.
        private static string NextLine(StreamReader reader)
        {
            try { return reader.ReadLine(); }
            catch (IOException) { return null; }
        }

        /// <summary>
        /// Whether a log file starting at <paramref name="start"/> carries on the run whose file before it ended at
        /// <paramref name="previousEnd"/>. Each run starts its own files, and a running program starts new ones
        /// only at midnight, so a file continues the one before only when it starts a new day soon after it.
        /// </summary>
        private static bool ContinuesRun(DateTime previousEnd, DateTime start) =>
            start.Date > previousEnd.Date && start.TimeOfDay.TotalSeconds <= 3600 && (start - previousEnd).TotalSeconds <= 3600;
        // A feature's files written before this run that reach back to since, oldest first.
        private IEnumerable<FileInfo> EarlierFiles(LogFeature feature, string pattern, DateTime since)
        {
            try
            {
                var directory = new DirectoryInfo(Path.Combine(Settings.Folder, FolderNames[(int)feature]));
                if (!directory.Exists) return Enumerable.Empty<FileInfo>();
                return directory.EnumerateFiles(pattern).Where(f => f.LastWriteTime >= since && f.CreationTime < started).OrderBy(f => f.Name).ToList();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) { return Enumerable.Empty<FileInfo>(); }
        }

        // A log file's rows from since until this run began, with a lookup from column name to index (-1 when missing),
        // by name so that files from other versions still read.
        private List<(DateTime Time, string[] Cells)> ReadRows(FileInfo file, DateTime since, out Func<string, int> column)
        {
            var rows = new List<(DateTime, string[])>();
            using (var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                string[] header = Csv.Split(reader.ReadLine() ?? "");
                column = name => Array.IndexOf(header, name);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string[] cells = Csv.Split(line);
                    if (cells.Length == 0 || !DateTime.TryParseExact(cells[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) continue;
                    if (time >= since && time < started) rows.Add((time, cells));
                }
            }
            return rows;
        }

        private static string Cell(string[] cells, int index) => index >= 0 && index < cells.Length ? cells[index] : "";

        private static float Float(string[] cells, int index) =>
            float.TryParse(Cell(cells, index), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f;

        // The index of the time nearest the given one in a sorted list, or -1 when it is empty.
        private static int Nearest(List<DateTime> times, DateTime time)
        {
            if (times.Count == 0) return -1;
            int i = times.BinarySearch(time);
            if (i >= 0) return i;
            i = ~i;
            if (i == 0) return 0;
            if (i == times.Count) return times.Count - 1;
            return (time - times[i - 1]) <= (times[i] - time) ? i - 1 : i;
        }

        /// <summary>
        /// The snapshots that fall in (from, to] and the part of that time each covers, adding up to 1; when
        /// from is unknown or none fall there, all of it goes to the snapshot nearest to, if it is close.
        /// </summary>
        private static List<(int Index, double Share)> Shares(List<LoggedSample> samples, List<DateTime> times, DateTime from, DateTime to)
        {
            var shares = new List<(int, double)>();
            if (from != DateTime.MinValue)
            {
                double whole = (to - from).TotalSeconds;
                for (int i = 0; i < samples.Count && whole > 0; i++)
                {
                    if (samples[i].Time <= from || samples[i].Time > to) continue;
                    DateTime start = i > 0 && samples[i - 1].Time > from && !samples[i].StartsRun ? samples[i - 1].Time : from;
                    shares.Add((i, (samples[i].Time - start).TotalSeconds / whole));
                }
                double sum = shares.Sum(s => s.Item2);
                if (sum > 0) return shares.Select(s => (s.Item1, s.Item2 / sum)).ToList();
                shares.Clear();
            }
            int nearest = Nearest(times, to);
            if (nearest >= 0 && Math.Abs((samples[nearest].Time - to).TotalSeconds) <= 90) shares.Add((nearest, 1.0));
            return shares;
        }

        // ---- The rows ----

        private const string ProcessHeader = "Time,PID,Parent PID,Process,CPU %,Memory MB,Network KB/s,GPU %,Video memory MB\r\n";

        private static string ProcessRows(ProcessMonitor monitor, DateTime now)
        {
            var text = new StringBuilder();
            string time = now.ToString(TimeFormat, CultureInfo.InvariantCulture);
            foreach (ProcInfo p in monitor.Processes)
            {
                if (!p.Alive) continue;
                text.Append(time).Append(',').Append(p.Pid).Append(',').Append(p.ParentPid).Append(',').Append(Csv.Cell(p.Name)).Append(',')
                    .Append(Number(p.Cpu, "0.0")).Append(',').Append(Number(p.Memory / 1048576.0, "0.0")).Append(',')
                    .Append(Number(p.Network, "0.0")).Append(',').Append(Number(p.Gpu, "0.0")).Append(',')
                    .Append(Number(p.GpuMemory / 1048576.0, "0.0")).Append("\r\n");
            }
            return text.ToString();
        }

        private static string PartsHeader =>
            "Time," + string.Join(",", SystemParts.Names.Select(n => Csv.Cell(n + " MB"))) + ",System & shared MB\r\n";

        private static string PartsRow(SystemMemoryMonitor data, DateTime now)
        {
            if (data.Since == default) return "";
            var text = new StringBuilder(now.ToString(TimeFormat, CultureInfo.InvariantCulture));
            foreach (long part in data.Parts) text.Append(',').Append(Number(part / 1048576.0, "0.0"));
            return text.Append(',').Append(Number(data.Total / 1048576.0, "0.0")).Append("\r\n").ToString();
        }

        private const string TagsHeader = "Time,Tag,Non-paged KB,Paged KB,Allocations,Drivers\r\n";

        private static string TagRows(SystemMemoryMonitor data, DateTime now)
        {
            var text = new StringBuilder();
            string time = now.ToString(TimeFormat, CultureInfo.InvariantCulture);
            foreach (PoolTag tag in data.Tags.Values.OrderByDescending(t => t.Total).Take(30))
                text.Append(time).Append(',').Append(Csv.Cell(tag.Tag)).Append(',').Append(tag.NonPaged / 1024).Append(',').Append(tag.Paged / 1024)
                    .Append(',').Append(tag.Allocations).Append(',').Append(Csv.Cell(tag.Drivers ?? "")).Append("\r\n");
            return text.ToString();
        }

        private const string ConnectionHeader = "Time,PID,Process,Protocol,Remote address,Remote port,Host,State,Sent bytes,Received bytes\r\n";

        private readonly struct ConnectionKey : IEquatable<ConnectionKey>
        {
            public readonly int Pid;
            public readonly long Created;
            public readonly Endpoint Remote;
            public ConnectionKey(ProcInfo p, Endpoint remote) { Pid = p.Pid; Created = p.CreateTime; Remote = remote; }
            public bool Equals(ConnectionKey other) => Pid == other.Pid && Created == other.Created && Remote.Equals(other.Remote);
            public override bool Equals(object obj) => obj is ConnectionKey other && Equals(other);
            public override int GetHashCode() => Pid * 7919 ^ Created.GetHashCode() ^ Remote.GetHashCode();
        }

        /// <summary>
        /// For the log (<paramref name="estimateSeconds"/> NaN), the connections that moved data since the last
        /// snapshot, with how much; for an estimate, those active in the last that many seconds.
        /// </summary>
        private string ConnectionRows(ProcessMonitor monitor, DateTime now, double estimateSeconds)
        {
            bool estimate = !double.IsNaN(estimateSeconds);
            var text = new StringBuilder();
            string time = now.ToString(TimeFormat, CultureInfo.InvariantCulture);
            var seen = estimate ? null : new HashSet<ConnectionKey>();
            foreach (ProcInfo p in monitor.Processes)
            {
                if (p.Connections == null) continue;
                foreach (Connection c in p.Connections.Values)
                {
                    long sent = c.Sent, received = c.Received;
                    if (estimate)
                    {
                        if ((now - c.LastActive).TotalSeconds > estimateSeconds) continue;
                    }
                    else
                    {
                        var key = new ConnectionKey(p, c.Endpoint);
                        seen.Add(key);
                        if (lastTotals.TryGetValue(key, out var before))
                        {
                            sent -= before.Sent;
                            received -= before.Received;
                        }
                        lastTotals[key] = (c.Sent, c.Received);
                        if (sent == 0 && received == 0) continue;
                    }
                    string host = monitor.Network.NameFor(p.Pid, c.Endpoint.Address) ?? "";
                    text.Append(time).Append(',').Append(p.Pid).Append(',').Append(Csv.Cell(p.Name)).Append(',').Append(c.Endpoint.Udp ? "UDP" : "TCP")
                        .Append(',').Append(c.Endpoint.Address.ToIPAddress()).Append(',').Append(c.Endpoint.Port).Append(',').Append(Csv.Cell(host))
                        .Append(',').Append(Csv.Cell(c.State ?? "")).Append(',').Append(sent).Append(',').Append(received).Append("\r\n");
                }
            }
            if (!estimate)
                foreach (ConnectionKey gone in lastTotals.Keys.Where(k => !seen.Contains(k)).ToList()) lastTotals.Remove(gone);
            return text.ToString();
        }

        private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

        // ---- The writer thread ----

        private sealed class OpenFile
        {
            public string Path;
            public DateTime Day;
            public FileStream Stream;

            public void Write(byte[] bytes)
            {
                Stream.Write(bytes, 0, bytes.Length);
                Stream.Flush();
            }
        }

        private void WriteLoop()
        {
            foreach (Action action in queue.GetConsumingEnumerable())
            {
                try
                {
                    action();
                    if ((DateTime.Now - lastPrune).TotalMinutes >= 5)
                    {
                        Prune(Settings.Folder, Settings.MaxMegabytes * 1024L * 1024L, Settings.MaxDays);
                        Measure();
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
                {
                    status = "Couldn't write the logs: " + e.Message;
                    CloseAll();
                }
            }
            CloseAll();
        }

        /// <summary>The file for this run and today, made (with its header) when there is none yet; null while the drive is nearly full.</summary>
        private OpenFile FileFor(string folder, LogFeature feature, string kind, string extension, string header)
        {
            DateTime now = DateTime.Now;
            if ((now - lastSpaceCheck).TotalSeconds >= 30)
            {
                lastSpaceCheck = now;
                long free = FreeSpace();
                lowSpace = free >= 0 && free < MinFreeBytes;
                status = lowSpace ? "Paused: less than 1 GB is free on the log folder's drive." : status.StartsWith("Paused") ? "" : status;
            }
            if (lowSpace) return null;

            string key = feature + "|" + kind;
            if (open.TryGetValue(key, out OpenFile file) && file.Day == now.Date && file.Path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return file;
            if (file != null)
            {
                file.Stream.Dispose();
                open.Remove(key);
            }
            string directory = Path.Combine(folder, FolderNames[(int)feature]);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, kind + " " + now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture) + extension);
            file = new OpenFile
            {
                Path = path,
                Day = now.Date,
                Stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)
            };
            if (file.Stream.Length == 0)
            {
                if (header != null) file.Write(Encoding.UTF8.GetBytes(header));
                else file.Write(PcapHeader());
            }
            open[key] = file;
            if (status.StartsWith("Couldn't")) status = "";
            return file;
        }

        private static byte[] PcapHeader()
        {
            var header = new byte[24];
            BitConverter.GetBytes(0xa1b2c3d4u).CopyTo(header, 0);   // pcap's magic number, in this computer's byte order
            BitConverter.GetBytes((ushort)2).CopyTo(header, 4);
            BitConverter.GetBytes((ushort)4).CopyTo(header, 6);
            BitConverter.GetBytes(65535).CopyTo(header, 16);        // the most bytes kept of a packet
            BitConverter.GetBytes(101).CopyTo(header, 20);          // LINKTYPE_RAW: each packet starts at its IP header
            return header;
        }

        private void CloseAll()
        {
            foreach (OpenFile file in open.Values) file.Stream.Dispose();
            open.Clear();
        }

        /// <summary>Deletes logs older than the age limit, then the oldest until the rest fit the size limit; never one being written.</summary>
        private void Prune(string folder, long cap, int days)
        {
            lastPrune = DateTime.Now;
            var openPaths = new HashSet<string>(open.Values.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var files = Features.SelectMany(f => LogFiles(folder, f)).Where(f => !openPaths.Contains(f.FullName)).OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = files.Sum(f => f.Length) + open.Values.Sum(f => f.Stream.Length);
            DateTime oldest = DateTime.UtcNow.AddDays(-days);
            foreach (FileInfo file in files)
            {
                if (file.LastWriteTimeUtc >= oldest && total <= cap) break;
                try
                {
                    long length = file.Length;
                    file.Delete();
                    total -= length;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
        }

        public void Dispose()
        {
            queue.CompleteAdding();
            writer.Join(3000);
            if (Current == this) Current = null;
        }
    }

    /// <summary>Comma-separated values, as spreadsheets read them.</summary>
    internal static class Csv
    {
        public static string Cell(string value) =>
            value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

        public static string[] Split(string line)
        {
            var cells = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else cell.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { cells.Add(cell.ToString()); cell.Clear(); }
                else cell.Append(c);
            }
            cells.Add(cell.ToString());
            return cells.ToArray();
        }
    }
}
