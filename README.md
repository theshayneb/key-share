# KeyShare

A small Windows 11 app that lets one keyboard and mouse control two PCs. Start
sharing on one PC, type its share code on the other, and move the mouse off the
edge of the screen to switch between them.

## Get the app

Download it from the [latest release](../../releases/latest):

- **KeyShare.exe**: about 100 KB. Needs the
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
  If it isn't installed, Windows offers to install it the first time you run the app.
- **KeyShare-standalone.exe**: about 45 MB. Runs without installing anything.

### Updates

From version 1.1.0 on, KeyShare updates itself. A little after it starts (and once a day), it checks
GitHub for a newer release; if there is one, a note pops up by the clock. Click the note, or **Update to …**
in the tray menu, and KeyShare swaps in the new version and restarts. **Check for updates** in the tray menu
checks right away. If you use lock-screen typing, its helper then shows **Update it**: click it once (Windows asks for permission).

Every push also builds the app on GitHub Actions ([**Build KeyShare**](../../actions/workflows/build.yml), under
**Artifacts**). A new `<Version>` in `KeyShare.csproj` pushed to `main` is published as a release.

Or build it yourself with the .NET 10 SDK:

```bash
dotnet publish KeyShare.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
```

Copy `KeyShare.exe` to both PCs. There is no installer. Settings are kept in
`%APPDATA%\KeyShare`.

## KeyShare Lite

A separate, stripped-down app in `lite/` that only shares the keyboard and mouse:
share code, encryption, PCs in a row on any side, screen-edge and switch-key switching,
and reconnecting by itself. No clipboard, monitor input switching, window moving,
rotation, taskbar fixes, lock-screen typing, keep-awake or updater.

Download `KeyShareLite.exe` (or `KeyShareLite-standalone.exe`) from the `lite-v…` release
on the [Releases page](../../releases). It has its own settings (`%APPDATA%\KeyShareLite`),
ports (47842/47843) and protocol, so it can't talk to the full KeyShare. Use the same app on
every PC, and exit the full KeyShare first (both would grab the same keyboard and mouse).

## Use it

1. **On the PC with the keyboard and mouse:** choose *Share this PC's keyboard
   and mouse*, choose which side of your screen the other PC is on, and click
   **Start sharing**. A share code such as `K7QM-3XPD` appears. It stays the same
   until you click **New code**.
2. **On the other PC:** choose *Control this PC from the other one*, type the
   code, and click **Connect**. It finds the host on your network by itself.
   If it can't (some networks block broadcasts), type the host's IP address in
   **Host address**.
3. When Windows Firewall asks, allow KeyShare on **private networks**.

**More than one other PC:** any number of PCs can join with the same code, and
they all stay connected. Under **Other PCs**, the sharing PC lists each one with
its side and its place in the row. For two PCs on the left, set one to "next
to this screen" and the other to "2nd in the row": moving off this screen's
left edge goes to the first, and off the first one's left edge goes on to the
second. The clipboard is shared between all of them.

Then:

- Move the mouse off the edge you picked to control the other PC. Move it back
  off the opposite edge to return.
- **The switch key** (Ctrl+Alt+F12 unless you change it) switches PCs from
  anywhere. To pick your own, click **Change…** next to **Switch key** on the
  sharing PC and press a key or combination, or click a middle or side mouse
  button. Scroll Lock, Pause or a side mouse button work well in games. After
  switching with the key, a yellow ring briefly shows where the pointer is.
- **Full-screen games** lock the pointer in the middle of the screen, so it
  never reaches an edge. Use the switch key to leave and come back. A game on
  the PC being controlled gets real mouse movement, so you can play it with the
  shared mouse. If a game runs as administrator and the switch key does
  nothing, run KeyShare as administrator too.
- The edge doesn't switch while a mouse button is held, so dragging a window to
  snap it still works.
- The other PC's own keyboard and mouse keep working.
- **Taskbar icons after a KVM switch:** Windows 11 sometimes loses the taskbar
  icons when monitors come and go. When the monitors change, KeyShare waits
  3 seconds, then switches "Show badges on taskbar apps" off and back on, the
  same trick as doing it by hand in Taskbar settings, which makes the icons
  reappear. The setting ends where it started. If that doesn't bring them back
  on your PC, choose **restarting the taskbar** under the checkbox instead: it
  restarts Windows Explorer (the screen blinks for a moment), which always
  redraws the taskbar. The tray menu has both, as **Refresh taskbar icons** and
  **Restart taskbar**. Turn this off with **Bring back
  missing taskbar icons…**, or run it by hand from the tray menu with **Refresh
  taskbar icons**.
- **Monitor input switching:** KeyShare can switch a monitor's input over the
  video cable (DDC/CI, which most monitors support; it may need turning on in
  the monitor's own menu). Open **Monitors…** to pick the monitor, the input for
  this PC and for each joined PC, and an optional **input key**. When the mouse
  moves to a PC with an input set, the monitor switches to it, and back when
  the mouse comes home. If the sharing PC can't reach the monitor while it
  shows another PC, it asks the joined PCs to switch it over their own cable,
  so keep KeyShare running on those too.
  **While the monitor shows another PC** (Monitors window): choose "move this
  PC's windows and main display to another screen" and pick the screen. When the
  monitor switches away, your windows on it move to that screen and it becomes
  the main display (taskbar, tray and Start menu come along); when it switches
  back, the monitor is main again and every window goes back where it was.
  Starting KeyShare.exe while it's running opens its window, in case the tray
  is out of sight.
- **Rotating screens:** in the window's **Rotate** row, pick a display and its
  rotation (landscape, portrait, or either one flipped); it changes straight
  away. The tray menu's **Rotate screen** does the same. In **Monitors…** you can also
  pick a **rotate key** (none by default) that turns the screen under the mouse
  between landscape and portrait. Set it on each PC: while you control another
  PC, the key goes there and turns that PC's screen.
- **Clipboard:** copy on either PC and paste on the other. Text, formatted text
  (RTF, for Word and Outlook) and images are shared, up to 32 MB. Files are not.
  Turn it off with **Share clipboard**. Passwords copied from password managers
  that mark them as private (most do) are never sent.
- **Screen timeouts:** while you use either PC, the other one doesn't turn its
  screen off, go to sleep or lock. So you can work on one for an hour and the
  other is still unlocked when you switch to it. Walk away from both, and both
  time out and lock as they normally would. Turn this off with **Keep both PCs
  awake while I'm using either one**. (A work PC with a strict IT lock policy
  may still lock on its own schedule.)
- **Unlocking the other PC:** on the PC being controlled, tick **Let the other
  PC type on this PC's lock screen** and say yes to the admin prompt. You can
  then wake it and type your PIN or password with the shared keyboard. See
  [Lock-screen typing](#lock-screen-typing) below. After sleep or a lock,
  KeyShare reconnects within a few seconds.
- Tick **Start with Windows** on both PCs and they reconnect by themselves after
  a restart. If the link drops, the joining PC keeps retrying, and the host takes
  the mouse back right away so you are never stuck.
- Closing (X) or minimizing the window keeps KeyShare running in the tray. To
  quit, right-click the tray icon and choose **Exit**.

## How it works and what it doesn't do

- The host uses low-level keyboard and mouse hooks. While the other PC has
  control, local input is held back and sent over TCP port 47832. Discovery uses
  UDP port 47833. The joining PC replays the input with `SendInput`.
- Traffic is encrypted. Each connection makes a fresh key (ECDH P-256 plus the
  share code, AES-256-GCM), so someone listening on the network can't read your
  keystrokes, and a PC without the code can't connect. The host allows about one
  wrong code per second. The code has 40 bits, which is plenty for a home or
  office network, but don't expose the port to the internet.
- Both PCs need the same version of KeyShare. A mismatch shows an error instead
  of connecting.
- Keys are sent as physical scan codes, so each PC uses its own keyboard layout.
  If you switch PCs while holding a key, its release still goes to the PC that
  saw it pressed, so keys don't get stuck.
- Windows doesn't let normal apps control windows that run as administrator,
  such as Task Manager or UAC prompts. To control those, run KeyShare as
  administrator on the PC being controlled. **Ctrl+Alt+Del** can't be sent.
- There's no file sharing.
- Problems are logged to `%APPDATA%\KeyShare\log.txt`.

## Lock-screen typing

Windows doesn't let normal apps type on the lock screen; only the built-in
SYSTEM account can. So this option installs a small Windows service named
**KeyShare unlock helper**:

- It copies `KeyShare.exe` to `C:\Program Files\KeyShare`, where only
  administrators can change it, and runs it as a service. It does nothing but
  keep a helper running in your session.
- While your PC is locked, KeyShare passes the keys it receives to that helper,
  which types them on the lock screen. The rest of the time the helper ignores
  input completely, so it can't be used to approve admin (UAC) prompts or
  control admin windows.
- Only your own Windows account can talk to the helper, and not over the
  network.
- It works when the PC is **locked** (KeyShare is still running). It doesn't
  work on the sign-in screen right after a restart or sign-out, because KeyShare
  isn't running yet. Sign in with that PC's own keyboard there.
- Under the box, KeyShare says whether lock-screen typing is ready. **After
  updating KeyShare,** it says the helper is out of date: click **Update it**
  (one admin prompt) so the service gets the new version too.
- Untick the box to remove the service and its files.

## If it keeps disconnecting

First, both PCs must run the same KeyShare version (KeyShare warns you if they
don't). Older versions gave up on the connection much sooner.

Every disconnect is logged on both PCs with its cause: open the log from the
tray menu (**Open log**) and look for lines starting "Disconnected from". The
common causes:

- **"the other PC closed it: …"**: the other PC ended it on purpose and says
  why (it woke from sleep, KeyShare was stopped, and so on).
- **"the connection was reset" / "aborted the connection"**: something between
  the PCs cut it, very often a work VPN or firewall re-applying its rules even
  though the VPN itself stays connected. Look for a "local network access",
  "LAN access" or split-tunnel setting, or ask IT to allow TCP port 47832 on
  the local network.
- **"nothing heard for 45 s"**: the other PC went to sleep or lost the network.
- **"the network stopped delivering (TCP timeout)"**: Windows gave up retrying.
  Since 1.3.1 it keeps retrying for a minute, so this only appears after a real
  outage of that length (Wi-Fi dropping, a VPN reconnecting).
- **"the network changed; switched to a new connection"**: the connection got
  stuck while a fresh one worked straight away, typically when a VPN turns on
  or off. Since 1.3.2 a PC that joined checks this after 3 seconds stuck and
  switches over, instead of waiting for the old connection to time out.

**Open log** shows the newest entries at the top (it writes
`log (newest first).txt` next to `log.txt`, which stays oldest first).

KeyShare rides out short network gaps without dropping the connection. Only
45 seconds of silence counts as a disconnect, and when it does reconnect it
goes straight back to the last address that worked. If the log
(`%APPDATA%\KeyShare\log.txt`) still shows lines like "Network to …: worst
delay … ms" or "stalled", the network itself is slow to deliver, which is
almost always Wi-Fi power saving on a laptop:

- Plug in a network cable if you can. Wired is far steadier than Wi-Fi.
- Turn off power saving for the Wi-Fi adapter: open Device Manager, then
  Network adapters, then your Wi-Fi adapter, then Properties, then Power
  Management, and untick "Allow the computer to turn off this device to save
  power". On the Advanced tab, set any "Power Saving Mode" or "MIMO Power
  Save" option to off or maximum performance.
- In Settings, then System, then Power, set Power mode to "Best performance"
  while plugged in.
- A VPN on either PC can add delay. If yours has a "local network access" or
  split-tunnel setting, turn it on.

## Mouse movement on Wi-Fi (1.8.0+)

Wi-Fi loses the odd packet. Over a normal connection, everything behind a lost packet
waits until it's resent, which froze the pointer for a second or more and then made it jump.
So mouse movement also goes over a second, UDP channel that never waits for a lost packet:
each update carries the total movement so far, so a lost one is simply covered by the next.
Keys and clicks still go over the normal connection, in order, and are never lost; a click
that arrives late is played where it was made. If UDP is blocked by a firewall, everything
works as before. The log says "Fast mouse path … is working" when it's in use.
Both PCs need 1.8.0 or later.

## If the mouse freezes

KeyShare's keyboard and mouse hook runs on its own high-priority thread, and the
clipboard, logging and network all run elsewhere, so none of them can hold up
the mouse. If the network to the other PC gets stuck (Wi-Fi power saving, a VPN
reconnecting), KeyShare notices within about 2.5 seconds and brings the mouse
back to the sharing PC instead of leaving it frozen, then reconnects by itself.

If a freeze still happens, the log (`%APPDATA%\KeyShare\log.txt`) on the
sharing PC says what was stuck and for how long ("… was stuck for 28.4 s", or
"Link to … stalled"). Send those lines along with a bug report.
