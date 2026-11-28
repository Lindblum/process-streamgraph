using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace ProcessStreamgraph
{
    /// <summary>
    /// Shell icons per executable path: small ones in an ImageList for the tree, large ones for tooltips.
    /// The shell takes a few milliseconds per program to hand over an icon, which for the few hundred
    /// processes of the first sample came to more than a second before the window could show, so small
    /// icons are fetched on background threads: a row shows the generic icon until its own arrives.
    /// </summary>
    internal sealed class IconCache : IDisposable
    {
        private const int Workers = 4;

        // These three are only touched on the UI thread.
        private readonly Dictionary<string, int> smallIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int generation;     // bumped when the size changes, so icons fetched at the old one are dropped
        private readonly Dictionary<int, Image> smallBitmaps = new Dictionary<int, Image>();   // by index, for drawing

        private readonly Dictionary<string, Image> large = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        private readonly Image defaultLarge;
        private readonly BlockingCollection<KeyValuePair<string, int>> work = new BlockingCollection<KeyValuePair<string, int>>();
        private readonly Timer arrivals = new Timer { Interval = 100 };     // gathers icons that arrive together into one update
        private SynchronizationContext ui;
        private bool started;
        private volatile bool disposed;

        public ImageList SmallImages { get; }

        /// <summary>Raised on the UI thread after small icons have arrived, so rows showing the generic one can ask again.</summary>
        public event Action SmallIconsLoaded;

        public IconCache()
        {
            SmallImages = new ImageList { ColorDepth = ColorDepth.Depth32Bit };
            using (Icon icon = LoadGeneric(NativeMethods.SHGFI_LARGEICON))
                defaultLarge = icon.ToBitmap();
            arrivals.Tick += (s, e) =>
            {
                arrivals.Stop();
                SmallIconsLoaded?.Invoke();
            };
        }

        /// <summary>Sets the pixel size of the small icons. Must be called before any are requested.</summary>
        public void SetSmallSize(int pixels)
        {
            SmallImages.ImageSize = new Size(pixels, pixels);
            foreach (Image image in smallBitmaps.Values) image.Dispose();
            smallBitmaps.Clear();
            smallIndex.Clear();
            requested.Clear();
            generation++;
        }

        /// <summary>
        /// The program's small icon in <see cref="SmallImages"/>; the generic one while its own is being
        /// fetched, after which <see cref="SmallIconsLoaded"/> is raised. Call on the UI thread.
        /// </summary>
        public int GetSmallIndex(string path)
        {
            string key = path ?? "";
            if (smallIndex.TryGetValue(key, out int index)) return index;
            if (key.Length == 0)
            {
                using (Icon icon = LoadGeneric(NativeMethods.SHGFI_SMALLICON))
                    index = Add(icon);
                smallIndex[key] = index;
                return index;
            }
            if (requested.Add(key))
            {
                StartWorkers();
                work.Add(new KeyValuePair<string, int>(key, generation));
            }
            return GetSmallIndex(null);
        }

        /// <summary>
        /// The program's small icon as an image to draw, kept so painting need not copy it out of the
        /// image list each time; the generic one while its own is being fetched. Call on the UI thread.
        /// </summary>
        public Image GetSmallImage(string path)
        {
            int index = GetSmallIndex(path);
            if (!smallBitmaps.TryGetValue(index, out Image image))
                smallBitmaps[index] = image = SmallImages.Images[index];
            return image;
        }

        private int Add(Icon icon)
        {
            SmallImages.Images.Add(icon);
            return SmallImages.Images.Count - 1;
        }

        private void StartWorkers()
        {
            if (started) return;
            started = true;
            // Created on the UI thread by now, unlike this object, which is made before the window is.
            ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Icons must be requested on the UI thread.");
            for (int i = 0; i < Workers; i++)
            {
                var thread = new Thread(Fetch) { IsBackground = true, Name = "Icons" };
                // The shell expects its callers to have COM set up, in a single-threaded apartment.
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
        }

        private void Fetch()
        {
            foreach (KeyValuePair<string, int> request in work.GetConsumingEnumerable())
            {
                if (disposed) return;
                Icon icon = Load(request.Key, NativeMethods.SHGFI_SMALLICON);
                try
                {
                    ui.Post(_ => Arrived(request.Key, request.Value, icon), null);
                }
                catch (InvalidOperationException)
                {
                    // The window has closed while this icon was being fetched.
                    icon?.Dispose();
                    return;
                }
            }
        }

        private void Arrived(string path, int requestGeneration, Icon icon)
        {
            using (icon)
            {
                if (disposed || requestGeneration != generation) return;
                requested.Remove(path);
                // A program whose icon cannot be had keeps the generic one, without asking again.
                smallIndex[path] = icon != null ? Add(icon) : GetSmallIndex(null);
            }
            if (!arrivals.Enabled) arrivals.Start();
        }

        // Generic executable icon, for processes with no resolvable image path.
        private static Icon LoadGeneric(uint sizeFlags) =>
            Load(".exe", sizeFlags | NativeMethods.SHGFI_USEFILEATTRIBUTES) ?? (Icon)SystemIcons.Application.Clone();

        public Image GetLarge(string path)
        {
            if (string.IsNullOrEmpty(path)) return defaultLarge;
            if (large.TryGetValue(path, out Image image)) return image;
            using (Icon icon = Load(path, NativeMethods.SHGFI_LARGEICON))
                image = icon != null ? icon.ToBitmap() : defaultLarge;
            large[path] = image;
            return image;
        }

        private static Icon Load(string path, uint sizeFlags)
        {
            var info = new NativeMethods.SHFILEINFO();
            IntPtr result = NativeMethods.SHGetFileInfo(path, NativeMethods.FILE_ATTRIBUTE_NORMAL, ref info,
                (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(), NativeMethods.SHGFI_ICON | sizeFlags);
            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
            try
            {
                // Clone so the managed icon owns its own handle and the shell's can be released.
                using (Icon shared = Icon.FromHandle(info.hIcon))
                    return (Icon)shared.Clone();
            }
            finally
            {
                NativeMethods.DestroyIcon(info.hIcon);
            }
        }

        public void Dispose()
        {
            disposed = true;
            work.CompleteAdding();
            arrivals.Dispose();
            foreach (Image image in smallBitmaps.Values) image.Dispose();
            SmallImages.Dispose();
            foreach (Image image in large.Values)
                if (image != defaultLarge) image.Dispose();
            defaultLarge.Dispose();
        }
    }
}
