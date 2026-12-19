using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ProcessStreamgraph
{
    /// <summary>
    /// The parts of the memory in use that no process holds privately, bottom to top as the chart
    /// stacks them. Other is what is left once the rest are taken away.
    /// </summary>
    internal enum SystemPart { NonPagedPool, PagedPool, FileCache, Drivers, Locked, PageDatabase, Modified, Other }

    internal static class SystemParts
    {
        public const int Count = 8;

        public static readonly string[] Names =
        {
            "Non-paged pool",
            "Paged pool",
            "File cache",
            "Driver and kernel code",
            "Locked by drivers",
            "Page database and tables",
            "Modified, not yet written",
            "Shared files and the rest"
        };

        public static readonly string[] Descriptions =
        {
            "Kernel and driver memory that never leaves RAM. Steady growth is the usual sign of a driver leak: the pool tags below show which.",
            "Kernel and driver memory that can be paged out, such as the registry and file system records. Only the part in RAM counts.",
            "Parts of files Windows keeps in RAM for the file system.",
            "The kernel's and drivers' own program code in RAM.",
            "Pages drivers took straight from RAM, such as graphics, network and storage buffers.",
            "Windows' records of every page of RAM, and the system's page tables. Mostly fixed by the amount of RAM.",
            "Changed pages waiting to be saved to the page file or their files. They become free once written.",
            "Program files and DLLs shared between processes, files mapped into memory, processes' page tables, and anything else " +
            "Windows does not count on its own. Not measured directly: it is what is left of System & shared."
        };
    }

    /// <summary>One kernel pool tag: the four letters drivers label their pool allocations with.</summary>
    internal sealed class PoolTag
    {
        public uint Key;                 // the tag as the kernel stores it
        public string Tag;
        public long NonPaged, Paged;     // bytes in use now
        public long Allocations;         // allocations not yet freed, in both pools
        public long StartNonPaged, StartPaged, StartAllocations;   // the same when changes are counted from
        public string Drivers;           // drivers that use the tag, as found by DriverTags; null until looked for, "" when none was found

        public long Total => NonPaged + Paged;
        public long Change => NonPaged + Paged - StartNonPaged - StartPaged;
    }

    /// <summary>The parts at one moment, for the session chart.</summary>
    internal struct TrendPoint
    {
        public DateTime Time;
        public float[] Megabytes;        // by SystemPart
        public bool StartsRun;           // the first point of a run of the program: the chart leaves a gap before it
    }

    /// <summary>
    /// Splits System &amp; shared into its parts, and follows the kernel's pool use by tag, so that what
    /// grows can be told apart. Everything here is readable without administrator rights.
    /// </summary>
    internal sealed class SystemMemoryMonitor : IDisposable
    {
        private const int SystemPerformanceInformation = 2;
        private const int SystemPoolTagInformation = 22;
        private const int PerformanceInfoSize = 376;       // the structure as of Windows 10 21H1
        private const int NewFieldsEnd = 376;              // MDL, page database, page table and contiguous counts end here

        /// <summary>Seconds between the points of the session chart.</summary>
        public const int TrendSeconds = 10;
        private const int MaxTrendPoints = 7 * 24 * 3600 / TrendSeconds;

        private readonly float[][] history = new float[SystemParts.Count][];   // MB, by sample slot
        private readonly long pageSize = Environment.SystemPageSize;
        private IntPtr performance = Marshal.AllocHGlobal(PerformanceInfoSize);
        private IntPtr tagBuffer;
        private int tagBufferSize = 1 << 18;
        private PerformanceCounter modifiedCounter;   // made in the background: the first one takes a moment
        private int modifiedRequested;
        private bool modifiedStarted;
        private DateTime lastTrend;
        private readonly DateTime[] sampleTimes = new DateTime[ProcessMonitor.HistoryLength];
        private long firstSample = -1, latestSample = -1;

        /// <summary>Bytes in each part at the latest sample.</summary>
        public long[] Parts { get; } = new long[SystemParts.Count];

        /// <summary>Bytes in each part when changes are counted from.</summary>
        public long[] StartParts { get; } = new long[SystemParts.Count];

        /// <summary>When changes are counted from: the first sample, or the last reset.</summary>
        public DateTime Since { get; private set; }

        /// <summary>System &amp; shared at the latest sample, in bytes.</summary>
        public long Total { get; private set; }

        public long StartTotal { get; private set; }

        /// <summary>False when the kernel would not give its pool use by tag.</summary>
        public bool PoolTagsAvailable { get; private set; } = true;

        /// <summary>Every tag seen this session, by its key.</summary>
        public Dictionary<uint, PoolTag> Tags { get; } = new Dictionary<uint, PoolTag>();

        /// <summary>The parts every <see cref="TrendSeconds"/> seconds since the program started, oldest first.</summary>
        public List<TrendPoint> Trend { get; } = new List<TrendPoint>();

        public SystemMemoryMonitor()
        {
            for (int i = 0; i < history.Length; i++) history[i] = new float[ProcessMonitor.HistoryLength];
            tagBuffer = Marshal.AllocHGlobal(tagBufferSize);
        }

        /// <summary>A part in MB at a sample still in the history.</summary>
        public float Value(SystemPart part, long sample) => history[(int)part][(int)(sample % ProcessMonitor.HistoryLength)];

        /// <param name="total">System &amp; shared in bytes, which the parts add up to.</param>
        public void Sample(long sampleIndex, long total)
        {
            bool first = Since == default;
            Total = total;
            ReadParts(total);
            int slot = (int)(sampleIndex % ProcessMonitor.HistoryLength);
            for (int i = 0; i < SystemParts.Count; i++) history[i][slot] = Parts[i] / 1048576f;
            if (PoolTagsAvailable) ReadTags(first);

            DateTime now = DateTime.Now;
            sampleTimes[slot] = now;
            if (firstSample < 0) firstSample = sampleIndex;
            latestSample = sampleIndex;
            if (first)
            {
                Since = now;
                StartTotal = total;
                Array.Copy(Parts, StartParts, Parts.Length);
            }
            long modified = Parts[(int)SystemPart.Modified];
            if (!modifiedStarted && modified > 0)
            {
                // The modified count arrives a moment after the first sample, which counted it in Other.
                modifiedStarted = true;
                StartParts[(int)SystemPart.Modified] = modified;
                StartParts[(int)SystemPart.Other] = Math.Max(0, StartParts[(int)SystemPart.Other] - modified);
            }
            if (first || (now - lastTrend).TotalSeconds >= TrendSeconds)
            {
                lastTrend = now;
                var megabytes = new float[SystemParts.Count];
                for (int i = 0; i < megabytes.Length; i++) megabytes[i] = Parts[i] / 1048576f;
                if (Trend.Count == MaxTrendPoints)
                {
                    if (LoggedPoints > 0) LoggedPoints--;
                    Trend.RemoveAt(0);
                }
                Trend.Add(new TrendPoint { Time = now, Megabytes = megabytes, StartsRun = first });
            }
        }

        /// <summary>
        /// The parts at every sample from <paramref name="since"/> on, and the one before, as far back as the
        /// last few minutes go, for time spans too short for <see cref="Trend"/>'s points.
        /// </summary>
        public List<TrendPoint> Recent(DateTime since)
        {
            var points = new List<TrendPoint>();
            long oldest = Math.Max(firstSample, latestSample - ProcessMonitor.HistoryLength + 1);
            for (long sample = latestSample; sample >= oldest && oldest >= 0; sample--)
            {
                int slot = (int)(sample % ProcessMonitor.HistoryLength);
                var megabytes = new float[SystemParts.Count];
                for (int i = 0; i < megabytes.Length; i++) megabytes[i] = history[i][slot];
                points.Add(new TrendPoint { Time = sampleTimes[slot], Megabytes = megabytes });
                if (sampleTimes[slot] < since) break;
            }
            points.Reverse();
            return points;
        }

        /// <summary>Points logged in earlier runs, placed before this run's.</summary>
        public void AddHistory(List<TrendPoint> points)
        {
            DateTime firstLive = Trend.Count > 0 ? Trend[0].Time : DateTime.MaxValue;
            var older = points.Where(p => p.Time < firstLive).ToList();
            if (older.Count > MaxTrendPoints - Trend.Count) older.RemoveRange(0, older.Count - (MaxTrendPoints - Trend.Count));
            Trend.InsertRange(0, older);
            LoggedPoints += older.Count;
        }

        /// <summary>How many of <see cref="Trend"/>'s points were read from the logs of earlier runs.</summary>
        public int LoggedPoints { get; private set; }

        /// <summary>Counts changes from now on.</summary>
        public void ResetChanges()
        {
            Since = DateTime.Now;
            StartTotal = Total;
            Array.Copy(Parts, StartParts, Parts.Length);
            foreach (PoolTag tag in Tags.Values)
            {
                tag.StartNonPaged = tag.NonPaged;
                tag.StartPaged = tag.Paged;
                tag.StartAllocations = tag.Allocations;
            }
        }

        private void ReadParts(long total)
        {
            Array.Clear(Parts, 0, Parts.Length);
            if (NativeMethods.NtQuerySystemInformation(SystemPerformanceInformation, performance, PerformanceInfoSize, out int returned) >= 0)
            {
                // Page counts, at the offsets of SYSTEM_PERFORMANCE_INFORMATION.
                long Pages(int offset) => (uint)Marshal.ReadInt32(performance, offset) * pageSize;
                long LongPages(int offset) => returned >= offset + 8 ? Marshal.ReadInt64(performance, offset) * pageSize : 0;
                Parts[(int)SystemPart.NonPagedPool] = Pages(116);
                Parts[(int)SystemPart.PagedPool] = Pages(168);
                Parts[(int)SystemPart.FileCache] = Pages(164);
                Parts[(int)SystemPart.Drivers] = Pages(172) + Pages(140);
                // Older versions of Windows end the structure before these.
                if (returned >= NewFieldsEnd)
                {
                    Parts[(int)SystemPart.Locked] = LongPages(344) + LongPages(368);
                    Parts[(int)SystemPart.PageDatabase] = LongPages(352) + LongPages(360);
                }
            }
            Parts[(int)SystemPart.Modified] = ReadModified();
            long known = 0;
            for (int i = 0; i < (int)SystemPart.Other; i++) known += Parts[i];
            Parts[(int)SystemPart.Other] = Math.Max(0, total - known);
        }

        // The modified page list has no cheap native source, so it comes from the performance counter,
        // which is made in the background the first time; until then it counts as part of Other.
        private long ReadModified()
        {
            if (Interlocked.Exchange(ref modifiedRequested, 1) == 0)
            {
                Task.Run(() =>
                {
                    try
                    {
                        var counter = new PerformanceCounter("Memory", "Modified Page List Bytes", true);
                        counter.NextSample();
                        modifiedCounter = counter;
                    }
                    catch (Exception e) when (e is InvalidOperationException || e is UnauthorizedAccessException || e is System.ComponentModel.Win32Exception)
                    {
                    }
                });
            }
            PerformanceCounter modified = modifiedCounter;
            if (modified == null) return 0;
            try
            {
                return modified.NextSample().RawValue;
            }
            catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
            {
                return 0;
            }
        }

        private void ReadTags(bool first)
        {
            int status;
            while ((status = NativeMethods.NtQuerySystemInformation(SystemPoolTagInformation, tagBuffer, tagBufferSize, out int needed))
                   == NativeMethods.STATUS_INFO_LENGTH_MISMATCH)
            {
                tagBufferSize = Math.Max(needed, tagBufferSize) + (1 << 14);
                tagBuffer = Marshal.ReAllocHGlobal(tagBuffer, (IntPtr)tagBufferSize);
            }
            if (status < 0)
            {
                PoolTagsAvailable = false;
                return;
            }

            // SYSTEM_POOLTAG_INFORMATION: a count, then SYSTEM_POOLTAG entries aligned for a pointer.
            bool wide = IntPtr.Size == 8;
            int count = Marshal.ReadInt32(tagBuffer);
            int entrySize = wide ? 40 : 28;
            IntPtr entries = IntPtr.Add(tagBuffer, wide ? 8 : 4);
            foreach (PoolTag tag in Tags.Values)
            {
                // A tag missing from this sample has nothing left.
                tag.NonPaged = tag.Paged = tag.Allocations = 0;
            }
            for (int i = 0; i < count; i++)
            {
                IntPtr e = IntPtr.Add(entries, i * entrySize);
                uint key = (uint)Marshal.ReadInt32(e);
                long pagedAllocs = (uint)Marshal.ReadInt32(e, 4), pagedFrees = (uint)Marshal.ReadInt32(e, 8);
                long paged = wide ? Marshal.ReadInt64(e, 16) : (uint)Marshal.ReadInt32(e, 12);
                long nonPagedAllocs = (uint)Marshal.ReadInt32(e, wide ? 24 : 16), nonPagedFrees = (uint)Marshal.ReadInt32(e, wide ? 28 : 20);
                long nonPaged = wide ? Marshal.ReadInt64(e, 32) : (uint)Marshal.ReadInt32(e, 24);
                if (!Tags.TryGetValue(key, out PoolTag tag))
                {
                    if (paged == 0 && nonPaged == 0) continue;     // never worth a row until it holds something
                    Tags[key] = tag = new PoolTag { Key = key, Tag = TagText(key) };
                }
                tag.NonPaged = nonPaged;
                tag.Paged = paged;
                // The counts wrap at 32 bits; what is outstanding is the difference all the same.
                tag.Allocations = (uint)(pagedAllocs - pagedFrees) + (long)(uint)(nonPagedAllocs - nonPagedFrees);
                if (first)
                {
                    // Present from the start, so its starting size is what it has now; later tags start from nothing.
                    tag.StartNonPaged = nonPaged;
                    tag.StartPaged = paged;
                    tag.StartAllocations = tag.Allocations;
                }
            }
        }

        // The four characters in memory order, with unprintable ones shown as dots.
        private static string TagText(uint key)
        {
            var chars = new char[4];
            for (int i = 0; i < 4; i++)
            {
                int c = (int)(key >> (8 * i)) & 0xFF;
                chars[i] = c >= 0x20 && c < 0x7F ? (char)c : '.';
            }
            return new string(chars);
        }

        public void Dispose()
        {
            modifiedCounter?.Dispose();
            if (performance != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(performance);
                performance = IntPtr.Zero;
            }
            if (tagBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(tagBuffer);
                tagBuffer = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Finds which loaded drivers use pool tags, the way Microsoft's own advice for tracking a pool leak
    /// does: by looking for the tag's four letters in the driver files. A driver passes its tag to the
    /// allocator as a number written into its code, so the letters appear in the file. A match is a strong
    /// hint rather than proof: the same letters can turn up in other data by chance.
    /// </summary>
    internal static class DriverTags
    {
        private const int SystemModuleInformation = 11;

        // Every printable four-letter constant the drivers' code loads, with the drivers that load it,
        // gathered by the first search so that tags seen later need no second pass over the files.
        private static Dictionary<uint, List<string>> constants;

        /// <summary>
        /// Looks for the tags in every loaded driver, off the UI thread, and sets each one's Drivers. The
        /// first call reads the drivers, which takes a few seconds on an SSD and longer on a busy hard disk;
        /// later ones only look up what that found. Not to be called again before the last call finishes.
        /// </summary>
        public static Task FindAsync(List<PoolTag> tags) => Task.Run(() =>
        {
            if (constants != null)
            {
                foreach (PoolTag tag in tags)
                    tag.Drivers = constants.TryGetValue(tag.Key, out List<string> found) ? Join(found) : "";
                return;
            }
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            var all = new Dictionary<uint, List<string>>();
            var wanted = new HashSet<uint>();
            var quick = new bool[65536];    // the low two letters of every wanted tag, to pass over most positions at once
            foreach (PoolTag tag in tags)
            {
                wanted.Add(tag.Key);
                quick[tag.Key & 0xFFFF] = true;
            }
            var strong = new Dictionary<uint, List<string>>();
            var weak = new Dictionary<uint, List<string>>();
            foreach (string path in LoadedDrivers())
            {
                string name = DriverName(path);
                var foundStrong = new HashSet<uint>();
                var foundWeak = new HashSet<uint>();
                var loaded = new HashSet<uint>();
                try
                {
                    Scan(path, wanted, quick, foundStrong, foundWeak, loaded);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (uint key in foundStrong) Add(strong, key, name);
                foreach (uint key in foundWeak)
                    if (!foundStrong.Contains(key)) Add(weak, key, name);
                foreach (uint key in loaded) Add(all, key, name);
            }
            foreach (PoolTag tag in tags)
            {
                // Found where code loads it as a number, if anywhere; else wherever it turned up.
                if (!strong.TryGetValue(tag.Key, out List<string> drivers)) weak.TryGetValue(tag.Key, out drivers);
                tag.Drivers = drivers == null ? "" : Join(drivers);
            }
            constants = all;
        });

        private static string Join(List<string> drivers) =>
            drivers.Count <= 3 ? string.Join(", ", drivers) : string.Join(", ", drivers.GetRange(0, 3)) + $" and {drivers.Count - 3} more";

        private static void Add(Dictionary<uint, List<string>> found, uint key, string name)
        {
            if (!found.TryGetValue(key, out List<string> list)) found[key] = list = new List<string>();
            list.Add(name);
        }

        /// <summary>
        /// Reads a file looking for the tags. A tag right after a mov-immediate opcode (B8 to BF) is strong:
        /// that is how code hands a constant to the allocator. One not inside a longer word is weak. Every
        /// printable four-letter constant loaded that way also goes into <paramref name="loaded"/>.
        /// </summary>
        private static void Scan(string path, HashSet<uint> wanted, bool[] quick, HashSet<uint> foundStrong, HashSet<uint> foundWeak, HashSet<uint> loaded)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
            {
                var buffer = new byte[1 << 20];
                uint window = 0;        // the last four bytes, read as the kernel reads a tag
                int before = 0;         // the byte before them
                long seen = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        before = (int)(window & 0xFF);
                        window = (window >> 8) | ((uint)buffer[i] << 24);
                        if (++seen < 5) continue;
                        if (before >= 0xB8 && before <= 0xBF && IsPrintable(window)) loaded.Add(window);
                        if (!quick[window & 0xFFFF] || !wanted.Contains(window)) continue;
                        if (before >= 0xB8 && before <= 0xBF) foundStrong.Add(window);
                        else if (!IsWordChar(before)) foundWeak.Add(window);
                    }
                }
            }
        }

        private static bool IsPrintable(uint value)
        {
            for (int i = 0; i < 4; i++)
            {
                uint c = (value >> (8 * i)) & 0xFF;
                if (c < 0x20 || c > 0x7E) return false;
            }
            return true;
        }

        private static bool IsWordChar(int c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

        // "igdkmd64.sys (Intel Graphics Kernel Mode Driver)", or just the file name without a description.
        private static string DriverName(string path)
        {
            string file = Path.GetFileName(path);
            try
            {
                string description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                return string.IsNullOrEmpty(description) ? file : $"{file} ({description})";
            }
            catch (FileNotFoundException)
            {
                return file;
            }
        }

        /// <summary>The files of the kernel and every loaded driver.</summary>
        private static List<string> LoadedDrivers()
        {
            var paths = new List<string>();
            int size = 1 << 18;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int status;
                while ((status = NativeMethods.NtQuerySystemInformation(SystemModuleInformation, buffer, size, out int needed))
                       == NativeMethods.STATUS_INFO_LENGTH_MISMATCH)
                {
                    size = Math.Max(needed, size * 2);
                    buffer = Marshal.ReAllocHGlobal(buffer, (IntPtr)size);
                }
                if (status < 0) return paths;
                // RTL_PROCESS_MODULES: a count, then RTL_PROCESS_MODULE_INFORMATION entries with the
                // path as 256 ANSI characters at their end.
                int count = Marshal.ReadInt32(buffer);
                bool wide = IntPtr.Size == 8;
                int entrySize = wide ? 296 : 284, pathOffset = wide ? 40 : 28;
                IntPtr entries = IntPtr.Add(buffer, wide ? 8 : 4);
                string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                for (int i = 0; i < count; i++)
                {
                    string name = Marshal.PtrToStringAnsi(IntPtr.Add(entries, i * entrySize + pathOffset));
                    string path = FilePath(name, windows);
                    if (path != null && File.Exists(path) && !paths.Contains(path)) paths.Add(path);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return paths;
        }

        // Kernel paths come as \SystemRoot\..., \??\C:\..., or \Windows\... .
        private static string FilePath(string name, string windows)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (name.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(windows, name.Substring(12));
            if (name.StartsWith(@"\??\", StringComparison.Ordinal)) return name.Substring(4);
            if (name.StartsWith(@"\Windows\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(windows, name.Substring(9));
            return name.Length > 2 && name[1] == ':' ? name : null;
        }
    }
}
