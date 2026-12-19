# Viora

Personal lightweight web browser for Windows: C# WinForms + Microsoft WebView2 (Chromium engine).
Goals: low RAM, fast startup, privacy, dark Chrome-like look. UI text is in Spanish.

## Layout

- `Program.cs`: the whole app (one file, ~2,100 lines). Main classes:
  `Program` (entry, single instance, self-test), `Browser` (window, tabs, toolbar, menus, settings and history pages),
  `TabStrip`, `Suggestions` (address bar), `Search` (search engine), `Blocker` (hosts blocklist), `Store` (JSON files),
  `History`, `DefaultBrowser` (Windows registration), `Theme`.
- `bloqueo.txt`: hosts-format blocklist (StevenBlack, ~92k domains), copied next to the exe. `bloqueo-popups.txt`: HaGeZi pop-up ads list
  (~71k domains, GPL-3.0, ad networks of streaming/piracy sites). `bloqueo-extra.txt`: ad
  domains both lack, found while testing (Cuevana player ads); add new ones there, not to `bloqueo.txt` (replaced on update).
- `viora.ico`: app icon. `NavegadorLigero.csproj`: builds `Viora.exe`.

## Build and check

```
dotnet build -c Release -o build-test
build-test\Viora.exe --selftest        # exit code 0 = all checks pass
```

Installed copy (what the user runs), only when Viora is closed (the exe is locked while it runs):

```
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o publish
```

Add a check to `SelfTest()` in `Program.cs` for new logic (parsers, URL handling, suggestions).

Test copy beside the user's Viora: set env `VIORA_TEST_DIR=<empty folder>` and run `build-test\Viora.exe <url>`. It uses
that folder as profile, skips the single-instance mutex/pipe and default-browser registration, and opens DevTools
port 9333 for CDP scripts (`Runtime.evaluate`, `Input.dispatchMouseEvent`, `Page.captureScreenshot`). Close it
with `CloseMainWindow`. Publishing still needs the user's Viora closed. A test copy starts minimized and never takes
the focus (the user may be in a full-screen game): drive it with CDP (`Runtime.evaluate` with `userGesture: true` for
clicks), answer its message boxes with `PostMessage(WM_COMMAND, IDYES)` after checking the window's process id.

## Rules

- Do not rename the internal name `NavegadorLigero`: it is the data folder (`%LOCALAPPDATA%\NavegadorLigero`,
  holds logins, session, history, bookmarks, extensions), the single-instance mutex/pipe and the Windows
  default-browser registry keys. Renaming loses the user's data and default-browser choice.
- Chromium honours only one `--disable-features=` argument: add features to the existing list in `Engine()`.
- Keep the engine flags that fix the frozen-video bug (occlusion, background video, overlays, accelerated decode).
- WebView2 events run on the UI thread: keep `WebResourceRequested` filters narrow (documents, scripts, pings).
- Menus and popups must stay inside the current monitor (`FitInside`).
- Never commit or print personal data from `%LOCALAPPDATA%\NavegadorLigero`.
- The repo is public (github.com/LittleMoonlight3/Viora): commit with the GitHub noreply identity set in this
  repo's git config, never a personal e-mail.

## Working with the user

- The user writes in Spanish: answer in Spanish. Code, comments and commits stay in English/Spanish as they are.
- The user runs `publish\Viora.exe` all day. Before publishing, ask them to close Viora (the exe is locked) and wait
  for "ya". Never kill their Viora; close only instances you started (by process id), with `CloseMainWindow`.
- Never click or type into a window blindly: check the window handle is really Viora's main window first.
- Measure before claiming a speed or memory change (startup trace pattern below), and say what was not tested.

## Features (all in Program.cs)

- Frameless dark window, tabs in the title bar, maximize keeps the taskbar visible, remembers monitor/position/state.
- Tabs: drag to reorder, drag out to a new window, drag onto another window to merge (live, no reload),
  drop marker while dragging, close last tab shows the new-tab page. Restored tabs start their engine only when
  first selected. Idle tabs unload after 5 min (3 min when the engine uses > 1 GB); never the current tab nor one the user hears
  (`Listening`: sound now or in the last 3 min, so playlist gaps count; muted tabs do not), which is also not trimmed.
  The open tab is remembered across restarts (`pestana-activa.txt`). A speaker on audible tabs mutes/unmutes.
  Middle click / Ctrl+click on a link opens a background tab: an injected script (top frame only) posts
  `{bgTab: url}` because WebView2's NewWindowRequested does not say how the window was requested; any page can
  send it, so only http(s) and one per 300 ms.
- Address bar: suggestions from history (sites, past searches, match by page title, e.g. "gm" -> Gmail), inline
  completion, X / Shift+Del removes a suggestion. Per-visit parsing cached (`Suggestions.Of`): ~28 ms per key with
  20k visits (was ~275 ms).
- Bookmarks bar: add/edit/delete (dialog prefilled from the current page), drag to reorder, shared by all windows.
- Menu (⋯): new tab, new window, incognito window (in-memory profile, no history/session/icons on disk), history
  (Ctrl+H), downloads (Ctrl+J), settings page (clear browsing data, search engine DuckDuckGo/Google/Bing stored in
  `buscador.txt`, default-browser button).
- Right-click on selected text: "Buscar ... en <engine>".
- Volume boost per tab 0-600 % (Web Audio gain), button in the toolbar.
- Per-site zoom remembered in `zoom.json` (not in incognito); applied when a tab moves to another host.
- Per-site blocker exceptions: menu ⋯ "Bloquear anuncios en este sitio" (hosts in `excepciones.txt`); Pie Adblock
  keeps its own rules.
- Ad blocking beyond the hosts list:
  YouTube script (top frame of youtube.com): deletes `adPlacements`/`adSlots`/`playerAds`/`adBreakHeartbeatParams`
  from `JSON.parse`, `Response.json` and `ytInitialPlayerResponse`; an ad that still plays (`#movie_player.ad-showing`)
  jumps to its end and skip is clicked; CSS hides feed/side ad boxes. Off if `www.youtube.com` is a blocker exception.
  Popups (`Blocker.AdPopup`): dropped when the target is blocklisted or a frame opens another site (base domain;
  about:blank and blob: frames count as other site); a frame opening its own site passes (Google sign-in, PayPal).
  Every frame: CSS hides `div[style*="2147483647"]:has(> iframe:not([src]))` (fake notification cards of video hosts)
  plus per-site selectors in the script's `sites` map (Bing: sponsored results and shopping carousel). Sites with
  scripts/CSS are listed in `Blocker.ScriptedSites`: keep it in step.
  Address bar: green check + count (`Tab.Blocked`: blocked requests and popups since the page started) left of the zoom
  pill, tooltip explains; also shown on `ScriptedSites`; hidden on exception sites.
  Pie Adblock: tested without it (test profile has no extensions) on YouTube, Bing, Cuevana, Cinecalidad, GitHub: no ads
  left after the Bing rules. Facebook untested (needs login). It costs ~130 MB.
  Tested 18 Dec 2026 on cuevana-8.plus (casino pre-roll, popups, cards gone; episode plays) and YouTube (no ads, no
  anti-adblock message, comments/search/home fine). Testing method: temporary `--remote-debugging-port` + CDP
  (`Runtime.evaluate`, `Input.dispatchMouseEvent`, `Page.captureScreenshot`); now built in, see `VIORA_TEST_DIR`.
  Twitch: `twitch-vaft.js` (TwitchAdSolutions vaft, MIT, commit in its header) is registered only while a tab is on
  twitch.tv (~480 KB). Tested 19 Dec 2026, logged out: pre-roll removed after ~50 s of black screen; a later mid-roll
  with the streamer in a corner got through (upstream issues #370, #339). Update by replacing the file.
  Prime Video / Disney+: not done. uBlock Origin has no rules for their in-stream ads (Disney+ stitches them into
  the video); engine offers Widevine and PlayReady. Untested: needs an account on an ad tier.
  Also clicked on cinecalidad.am (no popups, no visible ads).
- Downloads: no engine flyout (`e.Handled`); Viora's notice (`ShowDownload`, a `Toast` that never takes focus) at the
  top right of the page area from the start: name and %, then "Descargado" + "Mostrar en carpeta" (closes 8 s later);
  several stack. A tab a page or another app (`OpenFromOutside`: Discord file links) opened for the download leaves the
  strip (`Tab.FromPage`, and no `ContentLoading` or the download began within 1 min of opening, e.g. Drive/Mediafire pages);
  its hidden view lives until the download ends (disposing it at once left the file stuck at 100 % as a .tmp).
  Tested 19 Dec 2026 with Discord's installer from a target=_blank link (exe: the risk dialog comes first).
- Zoom indicator: "125 %" pill at the right end of the address bar while a tab is zoomed; a click resets to 100 %
  (setting `ZoomFactor` from code raises no `ZoomFactorChanged`, so the pill is hidden by hand).
- YouTube is asked for H.264 instead of VP9/AV1 (script overriding `MediaSource.isTypeSupported`/`canPlayType`):
  with software decoding this cut the page process from 68-77 % to 37-47 % of one core on a 60 fps video. Limit:
  1080p on YouTube.
- Chrome Web Store extensions: CRX downloaded and loaded with `AddBrowserExtensionAsync`, only from the store page and
  after a confirmation. No extension toolbar UI in WebView2: "Abrir panel" opens the popup page in a tab.
- Privacy/security: hosts blocklist on documents/scripts/pings, tracking prevention Balanced (Strict broke Gmail's
  icons), HTTPS-first with http fallback for sites without https, SmartScreen, confirmation before downloading
  programs/scripts, web notifications always denied, no password autosave.
- Default browser: HKCU registration on every start (ProgIDs `NavegadorLigeroURL/HTML`), single instance via mutex
  + named pipe that forwards links to the running window. Start Menu shortcut "Viora".
- Atomic writes (`Store.WriteAtomic`) for session, bookmarks, history and window placement.

## Decisions (and why)

- Video froze on one frame while sound/time kept going: fixed by disabling native occlusion, background video
  optimizations, media suspend, DirectComposition video overlays and hardware video decode, plus a script that
  makes pages believe they are always visible. Costs some CPU; do not revert without testing YouTube across
  monitor moves and fullscreen.
- The WinForms WebView2 control does not call ProcessCmdKey: shortcuts are handled in each view's KeyDown.
- `Repaint()` calls `NotifyParentWindowPositionChanged` through the private `_coreWebView2Controller` field on
  monitor/state change; hiding/showing the view to repaint froze video, so it is not done.
- Memory threshold is a fixed 1 GB (RAM/8 never triggered on a 32 GB PC).
- Popup windows from pages become tabs, as the page's real popup (`NewWindow` set under a deferral, so `window.opener`
  and `postMessage` work; `WindowCloseRequested` closes the tab). Without it Google sign-in on X stayed grey and opened X twice.
  Tested 19 Dec 2026 with a window.open test page (opener message received, window.close closed the tab); the real X +
  Google flow was not clicked through (test copy is minimized and has no account).

## Measuring startup

Temporary trace: write elapsed ms to a file named by env var `VIORA_TRACE` at main, window shown, engine ready,
first view ready, first navigation, content loading, first navigation completed. Build old and new commits in
`git worktree`s, launch each 3 times alternating, close with `CloseMainWindow`, compare. Remove the trace after.
Last result (session YouTube + Facebook): window ~220 ms, engine ~230 ms, first content ~850-950 ms, YouTube
fully loaded ~2.1-2.2 s (the last second is YouTube itself).

## Measuring CPU and RAM

Sum `TotalProcessorTime` deltas and `PrivateMemorySize64` over Viora and all its child processes, labelled by
`--type=` in the command line (renderer = page, `--extension-process` = extension, gpu-process, utility...).
For A/B tests launch each build with the same URL (opening by URL loads only that page), back up
`%LOCALAPPDATA%\NavegadorLigero\sesion.json` first and restore it after. Last idle-ish reading: Viora UI ~46 MB,
engine ~83 MB, GPU ~220 MB, Pie Adblock ~125 MB, YouTube page ~400 MB.

## Open questions

- The user says the Bing search engine "does not work". Searches do reach Bing and the result page loads; ask
  what exactly fails (typing in the bar, clicking a result, layout) before changing code.
- The user agreed to remove the Volume Master extension (does nothing in WebView2): they remove it themselves from
  the extensions menu.

## Not verified on screen yet

Middle-click background tabs, tab mute, remembered tab, per-site zoom, blocker exceptions, download notice,
incognito window, settings page, search-engine switch, HTTPS-first fallback, download warning, extension install
confirmation, external links with several windows, bookmarks with two windows, crash reload, frozen-video fix
with software decoding, live tab move/merge, memory-pressure unloading, Pie Adblock effectiveness (Viora's own YouTube/popup blocking was tested without it, in incognito).

## Ideas not done (from a code review; reasons)

- Pages always "visible" and software video decode: kept, they fix the frozen video (see Decisions).
- Protect half-filled forms from idle unloading: no cheap detection; Chrome discards tabs the same way.
- Split Program.cs into folders, native new-tab page, Ctrl+Shift+T, pinned/muted tabs, download manager,
  per-site blocker exceptions: possible later, only on request.
