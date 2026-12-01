using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ProcessStreamgraph
{
    /// <summary>
    /// The contact mailbox in each domain's SOA record (start of authority): the address its zone's
    /// administrator gave, written in DNS as "hostmaster.example.com" for hostmaster@example.com.
    /// Asked of Windows' own resolver, which the programs already asked about these names, so no one
    /// new learns of them. A name with no SOA of its own belongs to the zone above it, so the labels
    /// are taken off one at a time, stopping short of the top-level domain, whose contact is the
    /// registry's. Asked once a name, a few at a time, in the background; used from the UI thread.
    /// </summary>
    internal static class SoaContacts
    {
        private static readonly Dictionary<string, string> known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);    // "" for none
        private static readonly Queue<string> queue = new Queue<string>();
        private static int workers;

        /// <summary>The SOA mailbox for a domain, "" when it has none, or null while it is being looked up.</summary>
        public static string Get(string domain)
        {
            domain = domain.TrimEnd('.');
            lock (known)
            {
                if (known.TryGetValue(domain, out string mailbox)) return mailbox;
                known[domain] = null;
                queue.Enqueue(domain);
                if (workers < 3)
                {
                    workers++;
                    ThreadPool.QueueUserWorkItem(_ => Work());
                }
                return null;
            }
        }

        private static void Work()
        {
            while (true)
            {
                string domain;
                lock (known)
                {
                    if (queue.Count == 0)
                    {
                        workers--;
                        return;
                    }
                    domain = queue.Dequeue();
                }
                string mailbox = Find(domain);
                lock (known) known[domain] = mailbox;
            }
        }

        // The mailbox of the zone the domain is in, walking up from the name itself.
        private static string Find(string domain)
        {
            string[] labels = domain.Split('.');
            for (int i = 0; i < labels.Length - 1; i++)
            {
                string name = string.Join(".", labels, i, labels.Length - i);
                // A zone above already looked up, for another of its names, answers for this one too.
                lock (known)
                    if (i > 0 && known.TryGetValue(name, out string cached) && cached != null) return cached;
                if (Query(name, out string mailbox, out string zone))
                {
                    // An SOA from the authority section names the zone; it counts only if the name is in it,
                    // not in the zone an alias (CNAME) led to, such as a CDN's.
                    if (IsWithin(domain, zone) && zone.IndexOf('.') > 0) return Mailbox(mailbox);
                }
            }
            return "";
        }

        private static bool IsWithin(string name, string zone) =>
            string.Equals(name, zone, StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase);

        /// <summary>"hostmaster.example.com" as hostmaster@example.com; a dot escaped as "\." belongs to the user part.</summary>
        public static string Mailbox(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            name = name.TrimEnd('.');
            var user = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '\\' && i + 1 < name.Length)
                {
                    user.Append(name[++i]);
                    continue;
                }
                if (c == '.')
                {
                    string host = name.Substring(i + 1);
                    return host == "" ? user.ToString() : user + "@" + host;
                }
                user.Append(c);
            }
            return user.ToString();
        }

        // ---- Windows' resolver ----

        private const ushort DNS_TYPE_SOA = 6;
        private const uint DNS_QUERY_STANDARD = 0;
        private const int DnsFreeRecordList = 1;

        [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, EntryPoint = "DnsQuery_W")]
        private static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra, out IntPtr results, IntPtr reserved);

        [DllImport("dnsapi.dll")]
        private static extern void DnsRecordListFree(IntPtr records, int freeType);

        /// <summary>
        /// The first SOA record in the answer for a name, from the answer or the authority section:
        /// its owner (the zone) and its administrator's mailbox, as a name.
        /// </summary>
        private static bool Query(string name, out string mailbox, out string zone)
        {
            mailbox = zone = null;
            IntPtr results = IntPtr.Zero;
            try
            {
                DnsQuery(name, DNS_TYPE_SOA, DNS_QUERY_STANDARD, IntPtr.Zero, out results, IntPtr.Zero);
                // DNS_RECORDW: pNext, pName, wType, wDataLength, Flags, dwTtl, dwReserved, then the data,
                // which for an SOA starts with pNamePrimaryServer, pNameAdministrator.
                int dataOffset = 2 * IntPtr.Size + 16;
                for (IntPtr record = results; record != IntPtr.Zero; record = Marshal.ReadIntPtr(record))
                {
                    if ((ushort)Marshal.ReadInt16(record, 2 * IntPtr.Size) != DNS_TYPE_SOA) continue;
                    zone = Marshal.PtrToStringUni(Marshal.ReadIntPtr(record, IntPtr.Size))?.TrimEnd('.');
                    mailbox = Marshal.PtrToStringUni(Marshal.ReadIntPtr(record, dataOffset + IntPtr.Size));
                    return zone != null && mailbox != null;
                }
                return false;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                return false;
            }
            finally
            {
                if (results != IntPtr.Zero) DnsRecordListFree(results, DnsFreeRecordList);
            }
        }
    }
}
