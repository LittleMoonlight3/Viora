# Viora

Personal lightweight web browser for Windows: C# WinForms + Microsoft WebView2 (Chromium engine).
Goals: low RAM, fast startup, privacy, dark Chrome-like look. UI text is in Spanish.

## Layout

- `Program.cs`: the whole app (one file, ~2,100 lines). Main classes:
  `Program` (entry, single instance, self-test), `Browser` (window, tabs, toolbar, menus, settings and history pages),
  `TabStrip`, `Suggestions` (address bar), `Search` (search engine), `Blocker` (hosts blocklist), `Store` (JSON files),
  `History`, `DefaultBrowser` (Windows registration), `Theme`.
- `bloqueo.txt`: hosts-format blocklist (~92k domains), copied next to the exe.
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

## Rules

- Do not rename the internal name `NavegadorLigero`: it is the data folder (`%LOCALAPPDATA%\NavegadorLigero`,
  holds logins, session, history, bookmarks, extensions), the single-instance mutex/pipe and the Windows
  default-browser registry keys. Renaming loses the user's data and default-browser choice.
- Chromium honours only one `--disable-features=` argument: add features to the existing list in `Engine()`.
- Keep the engine flags that fix the frozen-video bug (occlusion, background video, overlays, accelerated decode).
- WebView2 events run on the UI thread: keep `WebResourceRequested` filters narrow (documents, scripts, pings).
- Menus and popups must stay inside the current monitor (`FitInside`).
- Never commit or print personal data from `%LOCALAPPDATA%\NavegadorLigero`.
