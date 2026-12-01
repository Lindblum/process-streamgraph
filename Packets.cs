using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ProcessStreamgraph
{
    /// <summary>One captured IP packet, and what the Packets tab shows of it.</summary>
    internal sealed class Packet
    {
        public int Number;              // from 1, in the order captured
        public DateTime Time;           // local time
        public bool Sent;               // from this computer to the remote end
        public byte[] Data;             // the IP packet, from its header on
        public PacketLayout Layout;
        public string Protocol = "", Info = "";
        public long RelativeSeq = -1, RelativeAck = -1;     // TCP, counted from the first packet seen each way
        public string Path = "";        // the HTTP request's path, for a request and for the response to it
    }

    /// <summary>Where the parts of an IP packet are, and its headers' main fields.</summary>
    internal sealed class PacketLayout
    {
        public int Version;             // 4 or 6
        public int IpHeaderLength;      // including IPv6 extension headers
        public int End;                 // the end of the IP packet in the data
        public int SourceOffset, DestinationOffset, AddressLength;
        public int Transport;           // 6 for TCP, 17 for UDP, or another protocol number
        public int TransportOffset;
        public int SourcePort, DestinationPort;
        public int PayloadOffset, PayloadLength;
        public bool Fragment;           // a later IPv4 fragment, with no transport header of its own
        // IPv4 / IPv6
        public int Ttl, Identification, TrafficClass;
        public bool DontFragment, MoreFragments;
        public int FragmentOffset;
        public uint FlowLabel;
        // TCP
        public uint Seq, Ack;
        public int TcpFlags, Window, TcpHeaderLength;
        // UDP
        public int UdpLength;

        public IPAddress Source(byte[] data) => Address(data, SourceOffset);
        public IPAddress Destination(byte[] data) => Address(data, DestinationOffset);

        private IPAddress Address(byte[] data, int offset)
        {
            var bytes = new byte[AddressLength];
            Array.Copy(data, offset, bytes, 0, AddressLength);
            return new IPAddress(bytes);
        }

        public const int FIN = 0x01, SYN = 0x02, RST = 0x04, PSH = 0x08, ACK = 0x10, URG = 0x20, ECE = 0x40, CWR = 0x80;

        /// <summary>Reads an IP packet's headers, or returns null for anything too short or not IP.</summary>
        public static PacketLayout Read(byte[] data, int length)
        {
            if (length < 1) return null;
            var p = new PacketLayout { Version = data[0] >> 4 };
            int next;
            if (p.Version == 4)
            {
                if (length < 20) return null;
                p.IpHeaderLength = (data[0] & 0x0F) * 4;
                if (p.IpHeaderLength < 20 || p.IpHeaderLength > length) return null;
                int total = data[2] << 8 | data[3];
                // Sent packets can say 0 here when the network card splits them up itself.
                p.End = total >= p.IpHeaderLength && total <= length ? total : length;
                p.Identification = data[4] << 8 | data[5];
                int flags = data[6] << 8 | data[7];
                p.DontFragment = (flags & 0x4000) != 0;
                p.MoreFragments = (flags & 0x2000) != 0;
                p.FragmentOffset = (flags & 0x1FFF) * 8;
                p.Fragment = p.FragmentOffset != 0;
                p.Ttl = data[8];
                p.TrafficClass = data[1];
                p.Transport = data[9];
                p.SourceOffset = 12;
                p.DestinationOffset = 16;
                p.AddressLength = 4;
                next = p.IpHeaderLength;
            }
            else if (p.Version == 6)
            {
                if (length < 40) return null;
                p.TrafficClass = (data[0] & 0x0F) << 4 | data[1] >> 4;
                p.FlowLabel = (uint)((data[1] & 0x0F) << 16 | data[2] << 8 | data[3]);
                int payload = data[4] << 8 | data[5];
                p.End = payload > 0 && 40 + payload <= length ? 40 + payload : length;
                p.Ttl = data[7];
                p.SourceOffset = 8;
                p.DestinationOffset = 24;
                p.AddressLength = 16;
                int header = data[6];
                next = 40;
                // Extension headers come before the transport's: hop-by-hop, routing, destination options, fragment, authentication.
                while ((header == 0 || header == 43 || header == 60 || header == 44 || header == 51) && next + 8 <= p.End)
                {
                    int nextHeader = data[next];
                    int size = header == 44 ? 8 : header == 51 ? (data[next + 1] + 2) * 4 : (data[next + 1] + 1) * 8;
                    if (header == 44)
                    {
                        int offset = data[next + 2] << 8 | data[next + 3];
                        p.FragmentOffset = offset & 0xFFF8;
                        p.MoreFragments = (offset & 1) != 0;
                        p.Fragment = p.FragmentOffset != 0;
                    }
                    header = nextHeader;
                    next += size;
                }
                p.Transport = header;
                p.IpHeaderLength = Math.Min(next, p.End);
            }
            else return null;

            p.TransportOffset = next;
            p.PayloadOffset = next;
            p.PayloadLength = Math.Max(0, p.End - next);
            if (p.Fragment) return p;
            if (p.Transport == 6 && next + 20 <= p.End)
            {
                p.SourcePort = data[next] << 8 | data[next + 1];
                p.DestinationPort = data[next + 2] << 8 | data[next + 3];
                p.Seq = ReadUInt32(data, next + 4);
                p.Ack = ReadUInt32(data, next + 8);
                p.TcpHeaderLength = (data[next + 12] >> 4) * 4;
                p.TcpFlags = data[next + 13];
                p.Window = data[next + 14] << 8 | data[next + 15];
                int start = next + Math.Max(20, p.TcpHeaderLength);
                p.PayloadOffset = Math.Min(start, p.End);
                p.PayloadLength = p.End - p.PayloadOffset;
            }
            else if (p.Transport == 17 && next + 8 <= p.End)
            {
                p.SourcePort = data[next] << 8 | data[next + 1];
                p.DestinationPort = data[next + 2] << 8 | data[next + 3];
                p.UdpLength = data[next + 4] << 8 | data[next + 5];
                p.PayloadOffset = next + 8;
                int end = p.UdpLength >= 8 ? Math.Min(p.End, next + p.UdpLength) : p.End;
                p.PayloadLength = Math.Max(0, end - p.PayloadOffset);
            }
            return p;
        }

        internal static uint ReadUInt32(byte[] data, int at) =>
            (uint)(data[at] << 24 | data[at + 1] << 16 | data[at + 2] << 8 | data[at + 3]);
    }

    /// <summary>
    /// Captures the packets of one connection, by its remote address, port and protocol, with a raw
    /// socket that receives every IP packet on the network interface the connection goes through
    /// (SIO_RCVALL). Windows has offered this since Windows 2000, with no driver to install; it needs
    /// administrator rights. Packets are read on a background thread and picked up with
    /// <see cref="TryTake"/>.
    /// </summary>
    internal sealed class PacketCapture : IDisposable
    {
        public readonly Endpoint Target;
        private readonly byte[] remote;
        private readonly int transport;
        private readonly Socket socket;
        private readonly Thread thread;
        private readonly ConcurrentQueue<Packet> captured = new ConcurrentQueue<Packet>();
        private volatile bool stopping;

        /// <summary>Why the capture stopped by itself, or null while it runs.</summary>
        public string Failure { get; private set; }

        /// <summary>The address of this computer's interface the capture listens on.</summary>
        public readonly IPAddress Interface;

        private PacketCapture(Endpoint target, Socket socket, IPAddress local)
        {
            Target = target;
            remote = target.Address.ToIPAddress().GetAddressBytes();
            transport = target.Udp ? 17 : 6;
            this.socket = socket;
            Interface = local;
            thread = new Thread(Read) { IsBackground = true, Name = "Packet capture" };
            thread.Start();
        }

        /// <summary>Starts capturing a connection's packets; returns null and a reason when that cannot be done.</summary>
        public static PacketCapture Start(Endpoint target, out string error)
        {
            error = null;
            IPAddress address = target.Address.ToIPAddress();
            Socket socket = null;
            try
            {
                IPAddress local = LocalAddressFor(address);
                socket = new Socket(address.AddressFamily, SocketType.Raw, ProtocolType.IP);
                socket.Bind(new IPEndPoint(local, 0));
                if (address.AddressFamily == AddressFamily.InterNetwork)
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.HeaderIncluded, true);
                socket.ReceiveBufferSize = 8 * 1024 * 1024;
                socket.IOControl(IOControlCode.ReceiveAll, BitConverter.GetBytes(1), new byte[4]);
                return new PacketCapture(target, socket, local);
            }
            catch (SocketException e)
            {
                socket?.Close();
                error = e.SocketErrorCode == SocketError.AccessDenied
                    ? "Windows refused: capturing packets needs Process Streamgraph to run as administrator."
                    : "Could not start capturing: " + e.Message;
                return null;
            }
        }

        /// <summary>
        /// This computer's address on the interface that leads to the remote address: what a socket
        /// connected to it would send from. Connecting a UDP socket only picks the route; nothing is sent.
        /// </summary>
        private static IPAddress LocalAddressFor(IPAddress remote)
        {
            if (IPAddress.IsLoopback(remote)) return remote;
            using (var probe = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
            {
                probe.Connect(new IPEndPoint(remote, 9));
                return ((IPEndPoint)probe.LocalEndPoint).Address;
            }
        }

        public bool TryTake(out Packet packet) => captured.TryDequeue(out packet);

        private void Read()
        {
            var buffer = new byte[65536];
            while (!stopping)
            {
                int length;
                try
                {
                    length = socket.Receive(buffer);
                }
                catch (Exception e) when (e is SocketException || e is ObjectDisposedException)
                {
                    if (!stopping) Failure = "Capturing stopped: " + e.Message;
                    return;
                }
                DateTime time = DateTime.Now;
                PacketLayout layout = PacketLayout.Read(buffer, length);
                if (layout == null || layout.Transport != transport || layout.Fragment || layout.AddressLength != remote.Length) continue;
                bool fromRemote = SameAddress(buffer, layout.SourceOffset) && layout.SourcePort == Target.Port;
                bool toRemote = SameAddress(buffer, layout.DestinationOffset) && layout.DestinationPort == Target.Port;
                if (!fromRemote && !toRemote) continue;
                var data = new byte[layout.End];
                Array.Copy(buffer, data, layout.End);
                var packet = new Packet { Time = time, Sent = toRemote, Data = data, Layout = layout };
                PacketDecoder.Summarize(packet);
                captured.Enqueue(packet);
            }
        }

        private bool SameAddress(byte[] data, int offset)
        {
            for (int i = 0; i < remote.Length; i++)
                if (data[offset + i] != remote[i]) return false;
            return true;
        }

        public void Dispose()
        {
            stopping = true;
            try
            {
                socket.Close();
            }
            catch (SocketException)
            {
            }
        }

        /// <summary>
        /// Writes packets as a pcap file, which Wireshark and other packet tools open. The packets are
        /// IP packets without the Ethernet frame around them (link type RAW).
        /// </summary>
        public static void SavePcap(string path, IEnumerable<Packet> packets)
        {
            using (var file = new BinaryWriter(File.Create(path)))
            {
                file.Write(0xa1b2c3d4u);    // pcap's magic number, written in this computer's byte order
                file.Write((ushort)2);
                file.Write((ushort)4);
                file.Write(0);              // time zone: times are UTC
                file.Write(0);
                file.Write(65535);          // the most bytes kept of a packet
                file.Write(101);            // LINKTYPE_RAW: each packet starts at its IP header
                var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                foreach (Packet packet in packets)
                {
                    TimeSpan since = packet.Time.ToUniversalTime() - epoch;
                    long micro = since.Ticks / 10;
                    file.Write((uint)(micro / 1000000));
                    file.Write((uint)(micro % 1000000));
                    file.Write(packet.Data.Length);
                    file.Write(packet.Data.Length);
                    file.Write(packet.Data);
                }
            }
        }
    }

    /// <summary>
    /// Makes sense of a packet: a one-line summary for the table, and its headers field by field for
    /// the details. Reads TCP and UDP, and above them TLS records, plain HTTP, DNS and QUIC's headers.
    /// Packets are taken one at a time, not put back together into a stream, so a message split over
    /// several packets is read only as far as its first.
    /// </summary>
    internal static class PacketDecoder
    {
        /// <summary>A line of the details: a heading at depth 0, or a field below one.</summary>
        internal struct Line
        {
            public int Depth;
            public string Name, Value;
        }

        private static readonly HashSet<int> TlsPorts = new HashSet<int> { 443, 465, 563, 636, 853, 989, 990, 993, 995, 5061, 8443 };

        public static void Summarize(Packet packet)
        {
            PacketLayout p = packet.Layout;
            if (p.Transport == 6)
            {
                packet.Protocol = "TCP";
                string flags = "[" + TcpFlagNames(p.TcpFlags) + "]";
                if (p.PayloadLength == 0)
                {
                    packet.Info = flags;
                    return;
                }
                string app = Application(packet, out string protocol);
                if (app != null)
                {
                    packet.Protocol = protocol;
                    packet.Info = app;
                }
                else packet.Info = flags + "  " + Bytes(p.PayloadLength) + " of data";
            }
            else if (p.Transport == 17)
            {
                packet.Protocol = "UDP";
                string app = Application(packet, out string protocol);
                if (app != null)
                {
                    packet.Protocol = protocol;
                    packet.Info = app;
                }
                else packet.Info = Bytes(p.PayloadLength) + " of data";
            }
            else packet.Info = "Protocol " + p.Transport;
        }

        private static string Application(Packet packet, out string protocol)
        {
            PacketLayout p = packet.Layout;
            byte[] d = packet.Data;
            protocol = null;
            int port = packet.Sent ? p.DestinationPort : p.SourcePort;
            if (port == 53 || p.SourcePort == 53 || p.DestinationPort == 53)
            {
                int start = p.PayloadOffset + (p.Transport == 6 ? 2 : 0);      // DNS over TCP starts with the message's length
                string dns = DnsSummary(d, start, p.End);
                if (dns != null)
                {
                    protocol = "DNS";
                    return dns;
                }
            }
            if (p.Transport == 17)
            {
                if (port == 443 && p.PayloadLength > 0)
                {
                    protocol = "QUIC";
                    return QuicSummary(d, p.PayloadOffset, p.End);
                }
                return null;
            }
            List<TlsRecord> records = TlsRecords(d, p.PayloadOffset, p.End);
            if (records.Count > 0)
            {
                protocol = "TLS";
                var parts = new List<string>();
                foreach (TlsRecord r in records)
                {
                    string part = r.Describe();
                    if (parts.Count == 0 || parts[parts.Count - 1] != part) parts.Add(part);
                }
                return string.Join(", ", parts);
            }
            string http = HttpFirstLine(d, p.PayloadOffset, p.End);
            if (http != null)
            {
                protocol = "HTTP";
                return http;
            }
            if (TlsPorts.Contains(port))
            {
                protocol = "TLS";
                return "Continued encrypted data, " + Bytes(p.PayloadLength);
            }
            return null;
        }

        /// <summary>The method and path of a plain HTTP request, or null when the packet does not start one.</summary>
        public static bool HttpRequest(Packet packet, out string method, out string path)
        {
            method = path = null;
            PacketLayout p = packet.Layout;
            string line = p.Transport == 6 ? HttpFirstLine(packet.Data, p.PayloadOffset, p.End) : null;
            if (line == null || line.StartsWith("HTTP/", StringComparison.Ordinal)) return false;
            string[] parts = line.Split(' ');
            if (parts.Length < 2) return false;
            method = parts[0];
            path = parts[1];
            return true;
        }

        /// <summary>Whether the packet starts a plain HTTP response.</summary>
        public static bool HttpResponse(Packet packet)
        {
            PacketLayout p = packet.Layout;
            string line = p.Transport == 6 ? HttpFirstLine(packet.Data, p.PayloadOffset, p.End) : null;
            return line != null && line.StartsWith("HTTP/", StringComparison.Ordinal);
        }

        public static string TcpFlagNames(int flags)
        {
            var names = new List<string>();
            if ((flags & PacketLayout.SYN) != 0) names.Add("SYN");
            if ((flags & PacketLayout.FIN) != 0) names.Add("FIN");
            if ((flags & PacketLayout.RST) != 0) names.Add("RST");
            if ((flags & PacketLayout.PSH) != 0) names.Add("PSH");
            if ((flags & PacketLayout.ACK) != 0) names.Add("ACK");
            if ((flags & PacketLayout.URG) != 0) names.Add("URG");
            if ((flags & PacketLayout.ECE) != 0) names.Add("ECE");
            if ((flags & PacketLayout.CWR) != 0) names.Add("CWR");
            return string.Join(", ", names);
        }

        public static string Bytes(int count) => count.ToString("N0", CultureInfo.CurrentCulture) + (count == 1 ? " byte" : " bytes");

        // ---- Details ----

        public static List<Line> Details(Packet packet)
        {
            PacketLayout p = packet.Layout;
            byte[] d = packet.Data;
            var lines = new List<Line>();
            void Head(string title) => lines.Add(new Line { Depth = 0, Name = title });
            void Field(string name, string value, int depth = 1) => lines.Add(new Line { Depth = depth, Name = name, Value = value });

            Head("Packet " + packet.Number);
            Field("Time", packet.Time.ToString("HH:mm:ss.ffffff", CultureInfo.CurrentCulture));
            Field("Direction", packet.Sent ? "Sent, from this computer" : "Received, from the remote host");
            Field("Size", Bytes(d.Length) + " (IP packet)");

            if (p.Version == 4)
            {
                Head("Internet Protocol version 4");
                Field("Source", p.Source(d).ToString());
                Field("Destination", p.Destination(d).ToString());
                Field("Header length", Bytes(p.IpHeaderLength));
                Field("Total length", (d[2] << 8 | d[3]).ToString(CultureInfo.CurrentCulture) + ((d[2] << 8 | d[3]) == 0 ? " (left for the network card to fill in)" : ""));
                Field("Identification", "0x" + p.Identification.ToString("x4", CultureInfo.InvariantCulture));
                var flags = new List<string>();
                if (p.DontFragment) flags.Add("Don't fragment");
                if (p.MoreFragments) flags.Add("More fragments");
                Field("Flags", flags.Count == 0 ? "None" : string.Join(", ", flags));
                if (p.FragmentOffset != 0) Field("Fragment offset", p.FragmentOffset.ToString(CultureInfo.CurrentCulture));
                Field("Differentiated services", "0x" + p.TrafficClass.ToString("x2", CultureInfo.InvariantCulture));
                Field("Time to live", p.Ttl.ToString(CultureInfo.CurrentCulture));
                Field("Protocol", ProtocolName(p.Transport));
            }
            else
            {
                Head("Internet Protocol version 6");
                Field("Source", p.Source(d).ToString());
                Field("Destination", p.Destination(d).ToString());
                Field("Payload length", (d[4] << 8 | d[5]).ToString(CultureInfo.CurrentCulture));
                Field("Traffic class", "0x" + p.TrafficClass.ToString("x2", CultureInfo.InvariantCulture));
                Field("Flow label", "0x" + p.FlowLabel.ToString("x5", CultureInfo.InvariantCulture));
                Field("Hop limit", p.Ttl.ToString(CultureInfo.CurrentCulture));
                if (p.IpHeaderLength > 40) Field("Extension headers", Bytes(p.IpHeaderLength - 40));
                Field("Next header", ProtocolName(p.Transport));
            }

            if (p.Transport == 6)
            {
                Head("Transmission Control Protocol");
                Field("Source port", PortText(p.SourcePort, false));
                Field("Destination port", PortText(p.DestinationPort, false));
                Field("Sequence number", (packet.RelativeSeq >= 0 ? packet.RelativeSeq.ToString(CultureInfo.CurrentCulture) + " (relative)   " : "") + "raw " + p.Seq);
                if ((p.TcpFlags & PacketLayout.ACK) != 0)
                    Field("Acknowledgment", (packet.RelativeAck >= 0 ? packet.RelativeAck.ToString(CultureInfo.CurrentCulture) + " (relative)   " : "") + "raw " + p.Ack);
                Field("Header length", Bytes(p.TcpHeaderLength));
                Field("Flags", TcpFlagNames(p.TcpFlags) + "  (0x" + p.TcpFlags.ToString("x2", CultureInfo.InvariantCulture) + ")");
                Field("Window", p.Window.ToString(CultureInfo.CurrentCulture) + " (before scaling)");
                if (p.TcpHeaderLength > 20) TcpOptions(d, p.TransportOffset + 20, p.TransportOffset + p.TcpHeaderLength, lines);
                Field("Data", Bytes(p.PayloadLength));
            }
            else if (p.Transport == 17)
            {
                Head("User Datagram Protocol");
                Field("Source port", PortText(p.SourcePort, true));
                Field("Destination port", PortText(p.DestinationPort, true));
                Field("Length", p.UdpLength.ToString(CultureInfo.CurrentCulture));
                Field("Data", Bytes(p.PayloadLength));
            }

            if (p.PayloadLength > 0) ApplicationDetails(packet, lines);
            return lines;
        }

        private static string ProtocolName(int number)
        {
            switch (number)
            {
                case 6: return "TCP (6)";
                case 17: return "UDP (17)";
                case 1: return "ICMP (1)";
                case 58: return "ICMPv6 (58)";
                default: return number.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string PortText(int port, bool udp)
        {
            string name = ConnectionInfo.PortName((ushort)port, udp);
            return port.ToString(CultureInfo.InvariantCulture) + (name != null ? "  (" + name + ")" : "");
        }

        private static void TcpOptions(byte[] d, int at, int end, List<Line> lines)
        {
            var names = new List<string>();
            while (at < end)
            {
                int kind = d[at];
                if (kind == 0) break;
                if (kind == 1)
                {
                    at++;
                    continue;
                }
                if (at + 1 >= end) break;
                int length = d[at + 1];
                if (length < 2 || at + length > end) break;
                switch (kind)
                {
                    case 2 when length == 4: names.Add("MSS " + (d[at + 2] << 8 | d[at + 3])); break;
                    case 3 when length == 3: names.Add("Window scale ×" + (1 << Math.Min(14, (int)d[at + 2]))); break;
                    case 4: names.Add("SACK permitted"); break;
                    case 5: names.Add("SACK"); break;
                    case 8: names.Add("Timestamps"); break;
                    default: names.Add("Option " + kind); break;
                }
                at += length;
            }
            if (names.Count > 0) lines.Add(new Line { Depth = 1, Name = "Options", Value = string.Join(", ", names) });
        }

        private static void ApplicationDetails(Packet packet, List<Line> lines)
        {
            PacketLayout p = packet.Layout;
            byte[] d = packet.Data;
            switch (packet.Protocol)
            {
                case "TLS":
                    List<TlsRecord> records = TlsRecords(d, p.PayloadOffset, p.End);
                    lines.Add(new Line { Name = "Transport Layer Security" });
                    if (records.Count == 0)
                        lines.Add(new Line { Depth = 1, Name = "Data", Value = "The rest of a record begun in an earlier packet: encrypted" });
                    int n = 0;
                    foreach (TlsRecord r in records)
                    {
                        n++;
                        lines.Add(new Line { Depth = 1, Name = "Record " + n, Value = r.Title + ", " + Bytes(r.Length) + (r.Truncated ? " (continues in later packets)" : "") });
                        if (r.Version != 0) lines.Add(new Line { Depth = 2, Name = "Version", Value = TlsVersion(r.Version) });
                        foreach (Line field in r.Fields) lines.Add(field);
                    }
                    break;
                case "HTTP":
                    lines.Add(new Line { Name = "Hypertext Transfer Protocol" });
                    List<string> headers = HttpHeaders(d, p.PayloadOffset, p.End);
                    for (int i = 0; i < headers.Count; i++)
                    {
                        // The request or status line, then "Name: value" headers.
                        int colon = i == 0 ? -1 : headers[i].IndexOf(':');
                        if (colon > 0)
                            lines.Add(new Line { Depth = 1, Name = headers[i].Substring(0, colon), Value = headers[i].Substring(colon + 1).Trim() });
                        else lines.Add(new Line { Depth = 1, Name = headers[i] });
                    }
                    break;
                case "DNS":
                    lines.Add(new Line { Name = "Domain Name System" });
                    DnsDetails(d, p.PayloadOffset + (p.Transport == 6 ? 2 : 0), p.End, lines);
                    break;
                case "QUIC":
                    lines.Add(new Line { Name = "QUIC" });
                    QuicDetails(d, p.PayloadOffset, p.End, lines);
                    break;
            }
        }

        // ---- TLS ----

        private sealed class TlsRecord
        {
            public int Type, Version, Length, Handshake = -1;
            public bool Truncated;
            public string ServerName;
            public readonly List<Line> Fields = new List<Line>();

            public string Title
            {
                get
                {
                    switch (Type)
                    {
                        case 20: return "Change Cipher Spec";
                        case 21: return "Alert";
                        case 22: return "Handshake" + (Handshake >= 0 ? ": " + HandshakeName(Handshake) : "");
                        case 23: return "Application Data (encrypted)";
                        case 24: return "Heartbeat";
                        default: return "Record type " + Type;
                    }
                }
            }

            public string Describe() =>
                Type == 22 && Handshake >= 0 ? HandshakeName(Handshake) + (ServerName != null ? " for " + ServerName : "")
                : Type == 22 ? "Handshake (encrypted)"
                : Type == 23 ? "Application Data"
                : Title;
        }

        private static string HandshakeName(int type)
        {
            switch (type)
            {
                case 0: return "Hello Request";
                case 1: return "Client Hello";
                case 2: return "Server Hello";
                case 4: return "New Session Ticket";
                case 8: return "Encrypted Extensions";
                case 11: return "Certificate";
                case 12: return "Server Key Exchange";
                case 13: return "Certificate Request";
                case 14: return "Server Hello Done";
                case 15: return "Certificate Verify";
                case 16: return "Client Key Exchange";
                case 20: return "Finished";
                default: return "Handshake type " + type;
            }
        }

        private static string TlsVersion(int version)
        {
            switch (version)
            {
                case 0x0300: return "SSL 3.0";
                case 0x0301: return "TLS 1.0";
                case 0x0302: return "TLS 1.1";
                case 0x0303: return "TLS 1.2";
                case 0x0304: return "TLS 1.3";
                default: return "0x" + version.ToString("x4", CultureInfo.InvariantCulture);
            }
        }

        /// <summary>The TLS records a TCP payload starts with; none when it does not start with one.</summary>
        private static List<TlsRecord> TlsRecords(byte[] d, int at, int end)
        {
            var records = new List<TlsRecord>();
            while (at + 5 <= end)
            {
                int type = d[at], version = d[at + 1] << 8 | d[at + 2], length = d[at + 3] << 8 | d[at + 4];
                if (type < 20 || type > 24 || d[at + 1] != 3 || d[at + 2] > 4 || length == 0 || length > 18432) break;
                var record = new TlsRecord { Type = type, Version = version, Length = length, Truncated = at + 5 + length > end };
                int body = at + 5, bodyEnd = Math.Min(end, body + length);
                if (type == 22 && bodyEnd - body >= 4)
                {
                    // In TLS 1.3 the handshake after the Server Hello is encrypted; a plausible type and length tell it apart.
                    int hsType = d[body], hsLength = d[body + 1] << 16 | d[body + 2] << 8 | d[body + 3];
                    if (hsLength <= length - 4 && (hsType <= 2 || hsType == 4 || hsType == 8 || (hsType >= 11 && hsType <= 16) || hsType == 20))
                    {
                        record.Handshake = hsType;
                        if (hsType == 1 || hsType == 2) Hello(d, body + 4, Math.Min(bodyEnd, body + 4 + hsLength), hsType == 1, record);
                    }
                }
                else if (type == 21 && bodyEnd - body == 2)
                {
                    record.Fields.Add(new Line { Depth = 2, Name = "Level", Value = d[body] == 2 ? "Fatal" : d[body] == 1 ? "Warning" : d[body].ToString(CultureInfo.InvariantCulture) });
                    record.Fields.Add(new Line { Depth = 2, Name = "Description", Value = AlertName(d[body + 1]) });
                }
                else if (type == 21)
                    record.Fields.Add(new Line { Depth = 2, Name = "Contents", Value = "Encrypted" });
                records.Add(record);
                at = body + length;
            }
            return records;
        }

        private static string AlertName(int code)
        {
            switch (code)
            {
                case 0: return "Close notify";
                case 10: return "Unexpected message";
                case 20: return "Bad record MAC";
                case 40: return "Handshake failure";
                case 42: return "Bad certificate";
                case 43: return "Unsupported certificate";
                case 44: return "Certificate revoked";
                case 45: return "Certificate expired";
                case 46: return "Certificate unknown";
                case 47: return "Illegal parameter";
                case 48: return "Unknown CA";
                case 50: return "Decode error";
                case 51: return "Decrypt error";
                case 70: return "Protocol version";
                case 80: return "Internal error";
                case 90: return "User canceled";
                case 112: return "Unrecognized name";
                case 120: return "No application protocol";
                default: return code.ToString(CultureInfo.InvariantCulture);
            }
        }

        // A Client or Server Hello: its version, cipher suites and the extensions worth knowing.
        private static void Hello(byte[] d, int at, int end, bool client, TlsRecord record)
        {
            void Field(string name, string value) => record.Fields.Add(new Line { Depth = 2, Name = name, Value = value });
            if (at + 35 > end) return;
            int legacy = d[at] << 8 | d[at + 1];
            at += 2 + 32;   // version and random
            int session = d[at];
            at += 1 + session;
            if (client)
            {
                if (at + 2 > end) return;
                int suites = d[at] << 8 | d[at + 1];
                Field("Cipher suites", (suites / 2).ToString(CultureInfo.CurrentCulture) + " offered");
                at += 2 + suites;
                if (at + 1 > end) return;
                at += 1 + d[at];    // compression methods
            }
            else
            {
                if (at + 3 > end) return;
                Field("Cipher suite", "0x" + (d[at] << 8 | d[at + 1]).ToString("x4", CultureInfo.InvariantCulture));
                at += 3;
            }
            int chosen = legacy;
            if (at + 2 <= end)
            {
                int extEnd = Math.Min(end, at + 2 + (d[at] << 8 | d[at + 1]));
                at += 2;
                while (at + 4 <= extEnd)
                {
                    int type = d[at] << 8 | d[at + 1], length = d[at + 2] << 8 | d[at + 3];
                    int data = at + 4, dataEnd = Math.Min(extEnd, data + length);
                    if (type == 0 && dataEnd - data >= 5)
                    {
                        // server_name: a list holding one host name.
                        int nameLength = d[data + 3] << 8 | d[data + 4];
                        if (data + 5 + nameLength <= dataEnd)
                        {
                            record.ServerName = Encoding.ASCII.GetString(d, data + 5, nameLength);
                            Field("Server name", record.ServerName);
                        }
                    }
                    else if (type == 16 && dataEnd - data >= 2)
                    {
                        var protocols = new List<string>();
                        for (int i = data + 2; i < dataEnd;)
                        {
                            int l = d[i];
                            if (i + 1 + l > dataEnd) break;
                            protocols.Add(Encoding.ASCII.GetString(d, i + 1, l));
                            i += 1 + l;
                        }
                        Field(client ? "Protocols offered (ALPN)" : "Protocol chosen (ALPN)", string.Join(", ", protocols));
                    }
                    else if (type == 43)
                    {
                        if (!client && dataEnd - data >= 2) chosen = d[data] << 8 | d[data + 1];
                        else if (client && dataEnd - data >= 1)
                        {
                            var versions = new List<string>();
                            for (int i = data + 1; i + 1 < dataEnd; i += 2)
                            {
                                int v = d[i] << 8 | d[i + 1];
                                if ((v & 0x0F0F) != 0x0A0A) versions.Add(TlsVersion(v));     // leaving out GREASE values
                            }
                            Field("Versions offered", string.Join(", ", versions));
                        }
                    }
                    at = data + length;
                }
            }
            if (!client) Field("Version chosen", TlsVersion(chosen));
        }

        // ---- HTTP ----

        private static readonly string[] Methods = { "GET ", "POST ", "PUT ", "HEAD ", "DELETE ", "OPTIONS ", "PATCH ", "CONNECT ", "TRACE ", "HTTP/1." };

        private static string HttpFirstLine(byte[] d, int at, int end)
        {
            foreach (string method in Methods)
            {
                if (end - at < method.Length) continue;
                bool match = true;
                for (int i = 0; i < method.Length && match; i++) match = d[at + i] == method[i];
                if (!match) continue;
                int stop = at;
                while (stop < end && stop - at < 200 && d[stop] != '\r' && d[stop] != '\n') stop++;
                return Encoding.ASCII.GetString(d, at, stop - at);
            }
            return null;
        }

        private static List<string> HttpHeaders(byte[] d, int at, int end)
        {
            string text = Encoding.ASCII.GetString(d, at, Math.Min(end - at, 16384));
            int stop = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (stop >= 0) text = text.Substring(0, stop);
            return new List<string>(text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries));
        }

        // ---- DNS ----

        private static string DnsType(int type)
        {
            switch (type)
            {
                case 1: return "A";
                case 2: return "NS";
                case 5: return "CNAME";
                case 6: return "SOA";
                case 12: return "PTR";
                case 15: return "MX";
                case 16: return "TXT";
                case 28: return "AAAA";
                case 33: return "SRV";
                case 64: return "SVCB";
                case 65: return "HTTPS";
                default: return "type " + type;
            }
        }

        private static string DnsCode(int code)
        {
            switch (code)
            {
                case 0: return "No error";
                case 1: return "Format error";
                case 2: return "Server failure";
                case 3: return "No such name";
                case 5: return "Refused";
                default: return "Code " + code;
            }
        }

        private static string DnsSummary(byte[] d, int at, int end)
        {
            if (at + 12 > end) return null;
            int flags = d[at + 2] << 8 | d[at + 3], questions = d[at + 4] << 8 | d[at + 5], answers = d[at + 6] << 8 | d[at + 7];
            if (questions != 1) return null;
            int pos = at + 12;
            string name = DnsName(d, at, ref pos, end);
            if (name == null || pos + 4 > end) return null;
            string type = DnsType(d[pos] << 8 | d[pos + 1]);
            bool response = (flags & 0x8000) != 0;
            int code = flags & 0x0F;
            return response
                ? $"Answer: {type} {name}  ·  " + (code != 0 ? DnsCode(code) : answers + (answers == 1 ? " record" : " records"))
                : $"Question: {type} {name}";
        }

        private static void DnsDetails(byte[] d, int at, int end, List<Line> lines)
        {
            if (at + 12 > end) return;
            int flags = d[at + 2] << 8 | d[at + 3];
            int questions = d[at + 4] << 8 | d[at + 5], answers = d[at + 6] << 8 | d[at + 7];
            lines.Add(new Line { Depth = 1, Name = "ID", Value = "0x" + (d[at] << 8 | d[at + 1]).ToString("x4", CultureInfo.InvariantCulture) });
            lines.Add(new Line { Depth = 1, Name = "Kind", Value = (flags & 0x8000) != 0 ? "Response: " + DnsCode(flags & 0x0F) : "Query" });
            int pos = at + 12;
            for (int i = 0; i < questions; i++)
            {
                string name = DnsName(d, at, ref pos, end);
                if (name == null || pos + 4 > end) return;
                lines.Add(new Line { Depth = 1, Name = "Question", Value = DnsType(d[pos] << 8 | d[pos + 1]) + " " + name });
                pos += 4;
            }
            for (int i = 0; i < answers; i++)
            {
                string name = DnsName(d, at, ref pos, end);
                if (name == null || pos + 10 > end) return;
                int type = d[pos] << 8 | d[pos + 1];
                uint ttl = PacketLayout.ReadUInt32(d, pos + 4);
                int length = d[pos + 8] << 8 | d[pos + 9];
                int data = pos + 10;
                if (data + length > end) return;
                string value;
                if (type == 1 && length == 4) value = new IPAddress(new[] { d[data], d[data + 1], d[data + 2], d[data + 3] }).ToString();
                else if (type == 28 && length == 16)
                {
                    var bytes = new byte[16];
                    Array.Copy(d, data, bytes, 0, 16);
                    value = new IPAddress(bytes).ToString();
                }
                else if (type == 5 || type == 2 || type == 12)
                {
                    int p = data;
                    value = DnsName(d, at, ref p, end) ?? "";
                }
                else value = Bytes(length);
                lines.Add(new Line { Depth = 1, Name = "Answer", Value = $"{name}  {DnsType(type)}  {value}  (for {ttl} s)" });
                pos = data + length;
            }
        }

        // A name, following compression pointers; null when it cannot be read.
        private static string DnsName(byte[] d, int message, ref int pos, int end)
        {
            var labels = new List<string>();
            int at = pos, jumps = 0;
            bool jumped = false;
            while (at < end)
            {
                int length = d[at];
                if (length == 0)
                {
                    if (!jumped) pos = at + 1;
                    return labels.Count == 0 ? "." : string.Join(".", labels);
                }
                if ((length & 0xC0) == 0xC0)
                {
                    if (at + 1 >= end || ++jumps > 20) return null;
                    if (!jumped) pos = at + 2;
                    jumped = true;
                    at = message + ((length & 0x3F) << 8 | d[at + 1]);
                    continue;
                }
                if (at + 1 + length > end) return null;
                labels.Add(Encoding.ASCII.GetString(d, at + 1, length));
                at += 1 + length;
            }
            return null;
        }

        // ---- QUIC ----

        private static string QuicType(int first, uint version)
        {
            int type = (first >> 4) & 3;
            if (version == 0x6b3343cf) type = (type + 3) % 4;     // QUIC version 2 numbers the types differently
            switch (type)
            {
                case 0: return "Initial";
                case 1: return "0-RTT";
                case 2: return "Handshake";
                default: return "Retry";
            }
        }

        private static string QuicSummary(byte[] d, int at, int end)
        {
            int first = d[at];
            if ((first & 0x80) == 0) return "Encrypted data (short header), " + Bytes(end - at);
            if (at + 5 > end) return "Long header, cut short";
            uint version = PacketLayout.ReadUInt32(d, at + 1);
            if (version == 0) return "Version Negotiation";
            return QuicType(first, version) + " (long header), " + Bytes(end - at);
        }

        private static void QuicDetails(byte[] d, int at, int end, List<Line> lines)
        {
            int first = d[at];
            if ((first & 0x80) == 0)
            {
                lines.Add(new Line { Depth = 1, Name = "Header", Value = "Short: the connection is established, and everything after the connection ID is encrypted" });
                return;
            }
            if (at + 6 > end) return;
            uint version = PacketLayout.ReadUInt32(d, at + 1);
            lines.Add(new Line { Depth = 1, Name = "Header", Value = "Long" });
            lines.Add(new Line { Depth = 1, Name = "Version", Value = version == 1 ? "1" : version == 0x6b3343cf ? "2" : "0x" + version.ToString("x8", CultureInfo.InvariantCulture) });
            if (version != 0) lines.Add(new Line { Depth = 1, Name = "Packet type", Value = QuicType(first, version) });
            int pos = at + 5;
            foreach (string name in new[] { "Destination connection ID", "Source connection ID" })
            {
                if (pos >= end) return;
                int length = d[pos];
                if (pos + 1 + length > end) return;
                lines.Add(new Line { Depth = 1, Name = name, Value = length == 0 ? "(empty)" : BitConverter.ToString(d, pos + 1, length).Replace("-", "").ToLowerInvariant() });
                pos += 1 + length;
            }
            if (version != 0 && QuicType(first, version) == "Initial")
                lines.Add(new Line { Depth = 1, Name = "Contents", Value = "Encrypted with keys anyone can work out from the destination connection ID; holds the TLS Client or Server Hello" });
        }

        // ---- Contents ----

        /// <summary>Bytes as hexadecimal, 16 a line, with their offset and the printable ones as text.</summary>
        public static string HexDump(byte[] d, int at, int length)
        {
            var text = new StringBuilder(length * 4 + 64);
            for (int line = 0; line < length; line += 16)
            {
                text.Append(line.ToString("x4", CultureInfo.InvariantCulture)).Append("   ");
                for (int i = 0; i < 16; i++)
                {
                    if (i == 8) text.Append(' ');
                    text.Append(line + i < length ? d[at + line + i].ToString("x2", CultureInfo.InvariantCulture) + " " : "   ");
                }
                text.Append("  ");
                for (int i = 0; i < 16 && line + i < length; i++)
                {
                    byte b = d[at + line + i];
                    text.Append(b >= 0x20 && b < 0x7f ? (char)b : '·');
                }
                text.Append("\r\n");
            }
            return text.ToString();
        }

        /// <summary>The bytes as text when they mostly are text, as in plain HTTP; otherwise null.</summary>
        public static string AsText(byte[] d, int at, int length)
        {
            if (length == 0) return null;
            int printable = 0;
            for (int i = 0; i < length; i++)
            {
                byte b = d[at + i];
                if ((b >= 0x20 && b < 0x7f) || b == '\r' || b == '\n' || b == '\t') printable++;
            }
            if (printable < length * 0.9) return null;
            var text = new StringBuilder(length);
            for (int i = 0; i < length; i++)
            {
                byte b = d[at + i];
                text.Append(b == '\n' ? "\r\n" : b == '\r' ? "" : b == '\t' || (b >= 0x20 && b < 0x7f) ? ((char)b).ToString() : "·");
            }
            return text.ToString();
        }
    }
}
