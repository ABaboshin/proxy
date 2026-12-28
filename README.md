# Proxy

This repository contains an SSH tunnel, a Windows sing-box routing session,
an experimental session-scoped kill switch, a Windows service, a Russian tray
application, MSI build scripts, and an Android application. It is not yet a
verified privacy tool.

The transport supports password and private-key authentication, requires an
OpenSSH-format SHA-256 host-key fingerprint, and forwards a local loopback port
to the sing-box relay on the server's loopback interface. Profiles may optionally
contain SSH passwords and private-key passphrases in plaintext.

`SingBoxRoutingSession` starts sing-box with its configuration on stdin and
supervises its process. Resolve the SSH address before arming
`WindowsKillSwitch.Arm(address, port, interfaceName)`, then connect with
`SshTunnel.ConnectToAddressAsync` using that same address. Supply the switch's
`LocalNetworkPrefixes` to `SingBoxConfiguration`, choose non-conflicting TUN
addresses and a currently unused interface name, and pass the armed switch to
`SingBoxRoutingSession.StartAsync`. The switch allows the TUN only after its
interface and addresses have been checked.

For a relay without IPv6 connectivity, enable `ipv4Only` in its profile or
select **Сайты: только IPv4** in the tray. Sing-box returns empty answers to
AAAA queries it handles and rejects IPv6 destinations entering the TUN, so
applications can fall back to IPv4. IPv6-only sites will not work. Profiles
default to dual stack; to enable IPv6 for a profile previously set to IPv4-only,
clear the checkbox or set `ipv4Only` to `false`. This does not disable IPv6 for the SSH server,
direct DNS server, or LAN routes excluded from the TUN; applications using their
own DNS or cached addresses may still attempt IPv6. The switch remains
experimental and is not a verified leak-prevention guarantee.

Monitor the SSH connection, routing session `Completion`, and kill switch
`Failure`. Unexpected SSH or routing failure must not disarm the switch.
To disconnect deliberately, dispose the routing session, dispose the SSH
tunnel, and finally dispose the switch. Any unexpected routing process exit,
including exit code zero, means routing is no longer active.

Conventional DNS queries handled by sing-box use the profile's `dnsServer`
directly over UDP, not the SSH relay. Queries and responses are unencrypted
and visible to the local network and DNS provider; filtering or interference
on that path can still break resolution. DNS-over-HTTPS and other encrypted DNS
traffic is not identified as conventional DNS and may still use the proxy.

Routing and filtering require 64-bit Windows 10 or 11, administrative privileges, sing-box 1.14.9,
`wintun.dll` alongside sing-box, and the built `Proxy.ConsoleSignal` helper.
The executables must be supplied from trusted locations that ordinary users
cannot modify when routing runs with elevated privileges.
The host must run without a shared console, as a Windows service normally
does; shutdown refuses to signal a console containing unrelated processes.
If graceful shutdown fails, the child is forcibly stopped and an error is
reported; Windows network cleanup may be required.

## Windows service

`Proxy.Service` runs under the Service Control Manager as LocalSystem. It
starts disconnected and owns at most one connection. Its `ProxyServiceClient`
API supports connect, disconnect, status, and bounded connection logs; the
tray uses this API.

Each connection reserves a fresh `Proxy Tunnel <unique ID>` interface name
before arming the kill switch; the same name is used throughout routing and
traffic monitoring. Reconnect does not wait for an old adapter's name to be
released. Connect/disconnect also queue background cleanup of unused adapters,
with ownership recorded under `HKLM\SOFTWARE\Proxy\TunnelInterfaces` across
service restarts. Cleanup checks the Wintun hardware ID and sing-box's
name-derived interface GUID, never removes the current reserved tunnel, and
does not uninstall the shared Wintun driver. An inactive legacy `Proxy Tunnel`
adapter with the matching identity is also eligible; an active legacy adapter
is left alone because older versions did not record ownership. Pending
removals and failures are retried on a later connect/disconnect, and failures
appear in connection logs and the Windows event log. Old Proxy adapters are
excluded from LAN bypass rules while removal is pending.

Connection logs include the profile label, running service version/PID, selected SSH IP and
authentication mode (not credentials), tunnel/DNS settings, elapsed stage times,
sing-box PID/readiness/exit codes, interface verification, background cleanup
decisions, and whether protection remains armed after a failure. Startup errors
are recorded before cleanup begins; readiness timeouts are distinguished from
caller cancellation, and nested/aggregate errors include safe system codes
without arbitrary exception messages. Treat copied logs as private: they
include server IPs and local network settings. Configuration JSON, relay UUIDs,
passwords, passphrases, and private-key contents are not added to diagnostics.

The connect request includes the SSH profile, relay UUID, TUN addresses, DNS
address, and either a password or private-key bytes and optional passphrase.
The client reads any key file itself; the privileged service does not accept a
key-file path. The service does not persist or intentionally log credentials. Key
buffers are cleared where possible, but managed strings and library-internal
copies cannot be guaranteed to be erased.

All locally signed-in interactive users share the machine-wide connection:
each can connect, disconnect, and read its logs. The local named pipe denies
network logons, limits messages, and only permits the service to create pipe
instances. The client checks that the pipe is owned by LocalSystem before
sending credentials. Administrators and LocalSystem are trusted; these checks
are not a defense against a compromised administrator or service.

The service resolves the SSH host before arming the kill switch, so that DNS
lookup may use the ordinary network. Once armed, a failed connection, lost SSH
connection, routing exit, or filtering error leaves the switch armed until an
explicit disconnect. A cleanup failure can prevent disarming; an unknown
firewall state is reported as `Faulted`. Connection transitions are serialized,
but status and logs can be requested while they run, and disconnect cancels an
in-progress connection attempt. If the service itself is stopped or unresponsive,
it cannot execute a disconnect request. An armed status means the service retains a filter session;
it does not establish that WFP is enforcing it correctly. If the control pipe
fails while a filter may be active, the service stays running and reports the
failure in the Windows event log; stopping the service is then required.
Stopping the service ends the dynamic filter session,
including on a crash, so traffic can then use the regular network.

## MSI and tray

The MSI targets 64-bit Windows 10 and 11. It includes the .NET runtime,
sing-box 1.14.9, Wintun 0.14.1, the service, tray application, and connection
configuration. The build downloads the two pinned official archives, verifies
their SHA-256 hashes, and includes their licenses. The installer configures the
service for automatic startup, launches the tray without elevation after an
interactive install or upgrade, and starts the tray at each user's Windows
sign-in. Silent installs do not launch the tray. It does **not** connect
automatically. The runtime is self-contained; no separate system-wide .NET
installation is needed.
The installer also includes the WiX Toolset Util custom action; its MS-RL
license and WiX 5.0.2 source archive are installed with the third-party notices.
If the post-install tray launch fails, Windows Installer reports an error after
the installation has already committed; start Proxy from the Start menu.

sing-box is GPL-3.0-or-later software. Anyone distributing the MSI must also
comply with the GPL's corresponding-source requirements; see the bundled
third-party notices. A link to upstream source alone may not be sufficient.

Edit the Git-ignored `packaging\connection.json` before building. The provided
empty configuration is valid and lets users create profiles in the tray.
For preconfigured profiles, add entries with these JSON property names:

```json
{
  "profiles": [{
    "name": "Пример",
    "host": "example.invalid",
    "port": 22,
    "username": "user",
    "hostKeyFingerprint": "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
    "relayPort": 18080,
    "relayUserId": "11111111-1111-1111-1111-111111111111",
    "authentication": "Password",
    "privateKeyPath": null,
    "password": "replace-with-ssh-password",
    "passphrase": null,
    "ipv4Address": "172.29.0.1/30",
    "ipv6Address": "fd00:1234::1/126",
    "dnsServer": "1.1.1.1",
    "ipv4Only": false
  }]
}
```

Replace every example with the real setting, including the verified SSH host
key fingerprint and a non-conflicting pair of TUN addresses. For key-based
authentication use `"PrivateKey"`; `privateKeyPath` can be `null` until the
user selects a key in the tray. Optionally set `password` for SSH password
authentication, or `passphrase` for an encrypted private key. Omit either
field or set it to `null` to enter that credential at connection time.
Private-key contents are not stored in the configuration. The tray's credential
fields are one-time overrides and are not saved; leaving them empty uses the
saved values. After each installation or upgrade, the bundled configuration
replaces **all** of each user's saved profiles and credentials when that user
next starts the tray. Changes made in the tray persist between installations.
Close all running tray instances before installing. The user's profile file is
`%APPDATA%\Proxy\profiles.json`. Editing the bundled configuration requires
rebuilding and reinstalling the MSI. The relay UUID in the selected profile
must match a user configured on the remote sing-box relay.

**The bundled VLESS UUID, SSH passwords, and key passphrases are credentials.**
When configured, they are stored in plaintext in the Git-ignored JSON, the MSI,
the installed configuration, and the per-user profile file. Anyone who can
read those files or extract the MSI can obtain them. Keep these files private;
do not commit or publish them. The tray does not save one-time overrides.

Build on Windows with the .NET 10 SDK:

```powershell
.\packaging\build.ps1
```

The output is `artifacts\Proxy.msi`. Building does not install or start it.
Before upgrading an installed version, disconnect and exit the tray. Stopping
the service during an upgrade ends the session-scoped kill switch.
Test installation, upgrade, removal, routing, and recovery **only in an
isolated Windows VM**. The installer and executables are not code-signed.
The installed service and all executable dependencies must remain in an
administrator-writable-only directory; the inactive-tunnel SSH firewall
exception matches the service executable image.

Double-click the tray icon to manage profiles, connect, disconnect, or copy
the connection log. Closing the window hides it; exiting the tray does not
disconnect the shared machine-wide connection. Notifications are in Russian;
Windows notification settings or focus assist can suppress them.
The rounded P tray icon is gray when disconnected, green when connected,
and red when protection or the service needs attention. It is based on
Tabler Icons; see the bundled third-party notices for its MIT license.
While a connection is active, the tray periodically keeps a recent log copy in
memory. If the service cannot be reached, copying the log uses that copy with
its timestamp and an explicit warning; it may be incomplete.
The copied log reserves space for service events even when sing-box is busy;
it includes the local SSH forwarding port and sanitized SSH error types.

## Android

The Android application supports Android 12 and later (API 31+, ARM64 and
x86-64), while retaining target SDK 34. It uses Android's VPN
permission for system-wide routing and shows Android's VPN key while the VPN
is active. The app provides Russian notifications, profile editing, a
connection log, and warnings for sustained low throughput relative to the
recent observed baseline. Warnings require sufficient previous traffic and
are not proof of intentional throttling.

The app connects to the same loopback VLESS relay through SSH, verifies the
configured SSH host-key fingerprint, and supports passwords and embedded
private-key contents. Bouncy Castle supplies JSch's Ed25519 and Curve25519
implementations on Android, which does not load the Java-version-specific
classes from JSch's multi-release JAR. Host-key verification remains mandatory.
SSH failures are described in Russian without copying raw exception messages
or credentials into the log. Conventional DNS is sent directly, unencrypted, to the
configured DNS server; it is not private from the local network or DNS
provider. Unexpected connection failure disconnects the VPN and permits
ordinary networking. There is no kill switch or always-on VPN support.

By default the build embeds `packaging\connection.json`. For Android key
authentication use `"authentication": "PrivateKey"` and the complete
private key as a JSON string in `"privateKey"`; a Windows `privateKeyPath`
cannot be used on Android. Optionally provide `"passphrase"`. Alternatively,
set `-PconnectionFile=C:\path\to\connection.json` when building. After an APK
update, the bundled configuration replaces all profiles edited on the device.
Profile names must be unique.

**The APK and app-private profile storage contain the configured credentials
in plaintext.** Anyone with the APK can extract them. Keep APKs and source
configuration private. On Android 13 and later, notification permission can
be denied, in which case alerts cannot be displayed. Android 12 does not
require this runtime permission; notification settings can still suppress alerts.

To build on Windows, install JDK 17, Android SDK platform 34 and build-tools
34.0.0, Android NDK r27c, Go 1.26, and the `gomobile` and `gobind` tools from
`github.com/sagernet/gomobile` version `v0.1.12`. Set `JAVA_HOME`,
`ANDROID_HOME` and `ANDROID_NDK_HOME`, and put the Go tools on `PATH`. Obtain
sing-box source at commit `45705f2fd5aaece9b64ee55802b5ec04e658c6a0`, then run:

```powershell
.\android\build-libbox.ps1 -SingBoxSource C:\path\to\sing-box
Set-Location .\android
.\gradlew.bat testDebugUnitTest assembleDebug
```

The generated debug APK is `android\app\build\outputs\apk\debug\app-debug.apk`.
It uses the Android debug signing key and is not suitable for stable
distribution. Use a securely held, user-controlled release signing key for
updates. The native library includes ARM64 and x86-64, not 32-bit devices.

The APK includes sing-box (GPL-3.0-or-later), JSch, Bouncy Castle, and their dependencies;
the build embeds the project, sing-box, JSch, and Bouncy Castle license texts. Distributors
must include any additional applicable dependency notices and comply with
corresponding-source requirements, including for the exact native build;
the debug build is not a complete distribution-compliance bundle.
On reconnect, the service waits up to 30 seconds for an existing tunnel
interface name to be released. It does not reuse or delete an occupied adapter.

The experimental kill switch uses a dynamic Windows Filtering Platform session
and attempts to block direct IPv4/IPv6 traffic, forwarded traffic, and direct
DNS on TCP/UDP port 53 except to the profile's configured DNS server on known
network interfaces while the tunnel is active. This exception is not restricted
to sing-box; any process can send DNS to that server. It is removed when routing
stops. The switch permits loopback, the verified TUN interface,
on-link LAN prefixes, link-local multicast and broadcast on those interfaces,
and TCP connections to the configured SSH address and port from any application
while the tunnel is active. Such connections bypass the proxy; applications
can also use SSH forwarding through this exception. While the tunnel is not
active, the SSH exception is limited to the service executable image. That
exception matches a path, not a particular process: use a dedicated, trusted
executable rather than a shared `dotnet.exe` host. Other DNS protocols
or ports to permitted LAN destinations are not blocked. LAN identification
also includes on-link prefixes of virtual adapters; these may reach remote
networks, not just a physical LAN.

Network-address changes trigger a LAN-policy refresh. There can be a delay
between a Windows network change and its notification; a refresh failure is
reported through `Failure`, and the switch attempts to remove LAN and TUN
permissions. If WFP itself rejects that update, stale permissions can remain.
LAN route exclusions are fixed when routing starts, so LAN access may require
reconnecting after a network change. Reconnection or DHCP may also be blocked
if an interface has no configured address. WFP arbitration with other
software and sing-box has not been validated.

Filters are removed when the owning process exits, including on crashes, so
this switch does **not** protect against service/process crashes or reboots.
Routing, firewall enforcement, leak prevention, network changes, and restoration
have not been tested end to end. Do not rely on this as a privacy tool until
it has been tested in an isolated Windows VM.

The latency probe connects through the relay to the SSH server's loopback
port; it requires SSH to listen there. It measures latency, not bandwidth,
and does not yet produce notifications. Its detector requires three slow
samples before indicating a slowdown and three normal samples to recover.

The service samples byte counters on the verified TUN interface every five
seconds and feeds the passive throughput detector. After a baseline of three
active samples of at least 128 KiB/s, it warns after 30 seconds below one
quarter of that baseline. It can only indicate a possible slowdown: changes
in application usage can look like throttling, and idle or nearly idle
connections cannot be assessed. If counters cannot be read, the tray warns
that monitoring is unavailable. Actual Wintun counter behavior and notification
delivery have not been verified end to end.

Install the .NET 10 SDK and run the non-network tests with
`dotnet test Proxy.sln`. The process lifecycle tests use a fake executable;
they do not start a tunnel or change network settings. Logs can contain
destination addresses and should be reviewed before sharing.
