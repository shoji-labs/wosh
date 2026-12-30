# wosh

mosh for Windows: a mosh-compatible server (`mosh-server.exe`) that keeps a
terminal session connected while the client sleeps or changes networks.

It works with standard mosh clients. The shell runs in a pseudo console, and
its screen is drawn by [ShojiTty](https://github.com/shoji-labs/ShojiTty).
This is an early version. It runs on Windows; the Linux and macOS builds are
only checked by CI.

## Set up a server

1. Turn on Windows' OpenSSH server: mosh clients log in and start
   `mosh-server` through it.
2. Put `mosh-server.exe` from the
   [releases](https://github.com/shoji-labs/wosh/releases) in a folder on
   your PATH.
3. Run `mosh-server setup` as administrator. It allows inbound UDP 60000-61000
   to `mosh-server.exe` on private networks, and says what else is missing.
   Without it Windows can block the server without asking, and the client hangs.
4. Some phone clients start the server through `sh`. For those, put Git for
   Windows' `bin` folder on PATH too.

Then connect with a mosh client as usual. Setting `WOSH_LOG` to a file name
makes the server write a log there.

## Performance

wosh and mosh 1.4.0's own server, on one Mac (Apple M5 Max, macOS 27.2) with the
same mosh client and a 120x40 screen. Medians of three runs; lower is better.

| | mosh | wosh |
|---|---:|---:|
| A typed letter appears | 12.1 ms | **4.3 ms** |
| The same, 100 ms round trip | 127 ms | **118 ms** |
| The same, 10% of packets lost too: slowest 5% | **364 ms** | 413 ms |
| 200,000 lines of output, until the last is shown | 404 ms | **135 ms** |
| Bytes sent for a typed letter | 161 | **133** |
| Bytes sent for a line that scrolls in | 242 | **178** |
| Bytes sent when the whole screen changes | 901 | **767** |
| Server CPU for a typed letter | **0.38 ms** | 0.64 ms |
| Server CPU for 200,000 lines | 333 ms | **84 ms** |
| Server memory | 7.0 MB | **4.0 MB** |

The client's own guess of what a key will show was off, so these are the
server's times. mosh does not run on Windows, so wosh's macOS build was compared.
On Windows 11, over a local network, a typed letter in `cmd` appears in 5 ms.

Only what changed on the screen is sent, and sending it allocates no memory.

## Contributing

mosh is GPL. wosh is MIT and contains none of its code; do not read or copy
mosh's source when working here.

Changes go through pull requests titled with
[Conventional Commits](https://www.conventionalcommits.org): release-please
makes the version and the changelog from them. Merging its release pull
request publishes the release.
