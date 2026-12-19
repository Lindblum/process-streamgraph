# Process Streamgraph

A Windows process monitor that draws CPU, memory, GPU and network use as stacked streamgraphs, one band per process, next to a process tree.

![Process Streamgraph](docs/screenshot.png)
![Process Streamgraph](docs/screenshot2.png)

## Features

- **Streamgraphs** for CPU, memory, GPU, GPU memory and network, over a time span from 10 seconds to a day, or all there is. Spans up to 5 minutes show every sample; up to an hour, 5-second averages; longer ones, 1-minute averages, kept for two days. Hover over a band for details; click it to select the process; right-click it for the process menu.
- **Task Manager–consistent totals.** A striped band shows what no process is charged for (interrupts and DPCs for CPU, kernel and shared memory for memory), so the totals match Task Manager.
- **System & shared memory breakdown.** Hovering over the memory graph's striped band lists its parts: non-paged and paged pool, file cache, driver code, memory locked by drivers, the page database, modified pages, and shared files and the rest. Clicking it opens a window that charts the parts over the session and shows how much each has changed and per hour, beside the kernel's pool use by tag, with the driver that uses each tag, so a driver leaking memory can be found. Changes can be counted from any moment, and everything copies as text for a spreadsheet. None of it needs administrator rights.
- **Logging** (the **Logging…** button in the header) writes snapshots of the processes, of System & shared memory with the biggest kernel pool tags, of the connections that moved data, and of packets captured in the Packets tab, to CSV and .pcap files in a folder you choose. For each choice it estimates how fast the logs would grow, from what a snapshot of the computer takes now, and measures how fast they did grow, from the sizes of the files already written. The oldest files are deleted to keep within a size and age limit, and writing pauses when the drive has less than 1 GB free. When the program starts, the graphs read back earlier runs' snapshots, each run with a gap where the program wasn't running: the main graphs and the Connections graph up to two days, the System & Shared Memory chart up to three days. Connection snapshots are only written while running as administrator.
- **Process tree** with details for each process: services hosted, window titles, working folders, and the role of browser helper processes.
- **Safety ratings** for programs and the network hosts they talk to, from configurable online sources.
- **Connections tab** shows the remote hosts every process exchanges data with, or those of one process chosen from a dropdown, with each address's location and owner, the contact email in the domain's DNS (SOA) record, the port, a guess at what the connection is for (the service or API behind the host name), and a streamgraph of the data rates by host.
- **Packets tab** captures the packets of one chosen connection while capturing is switched on (choose it there, or with Show Packets in the Connections tab), in a table beside the selected packet's decoded headers (IP, TCP or UDP, and TLS, HTTP, DNS and QUIC above them) and its contents as text and hex. The table can show both directions or only sent or received packets, and gives the path of plain HTTP requests. Captures save as .pcap files for Wireshark. Encrypted traffic shows only its unencrypted parts, such as the site name in the TLS handshake. It uses Windows' own raw-socket capture, so there is no driver to install; if only sent packets appear, allow the program through Windows Firewall.
- **Devices tab** lists the devices Device Manager shows, grouped by type or by connection, with their status, driver, model (for known game controllers, named from their vendor and product IDs), Bluetooth address, and when each was last connected, last disconnected and first installed. Clicking a column's title turns the tree into a table sorted by that column, so sorting by Connected puts the most recently connected devices first. It can include hidden and disconnected devices, filter by name or ID, and open Windows' own Properties for a device. It updates when devices are plugged in or removed.
- **File in Use** finds the processes holding a file or folder open when Windows won't delete it.
- Light and dark themes, a time span slider, resizable and collapsible graphs.

## Requirements

- Windows 10 or 11 with .NET Framework 4.7.2 or later.
- Per-process network traffic needs administrator rights. Without them, the Connections tab lists open TCP connections only.
- Capturing packets needs administrator rights too.

## Building

```
dotnet build -c Release
```

The program is written to `bin/Release/net472/ProcessStreamgraph.exe`.
