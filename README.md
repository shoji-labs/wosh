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

## Contributing

mosh is GPL. wosh is MIT and contains none of its code; do not read or copy
mosh's source when working here.

Changes go through pull requests titled with
[Conventional Commits](https://www.conventionalcommits.org): release-please
makes the version and the changelog from them. Merging its release pull
request publishes the release.
