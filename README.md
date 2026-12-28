# LARP Launcher

A small Windows launcher with auto-update for **[LARP](https://git.larpcity.xyz/larpcity/larp), the Community Enhanced Fork by gamingwithhomie**. Releases are downloaded from the project's own site, git.larpcity.xyz, with a [read-only mirror on GTA HUB](https://git.gtahub.st/github/gamingwithhomie--larp) as a fallback (see [Source & credits](#source--credits)). LARP ships new releases several times a day. This launcher keeps your install up to date and starts the game in one click. It never touches your saves or your settings, and clears the shader cache only when a release makes it unusable. The interface is in English or French and follows your Windows language.

![single window: version, Play Series X / Series S, update log](docs/screenshot.png)

## Why

Updating LARP means "extract the zip over your existing folder". But every release zip has a top `Larp/` folder, with `INSTALL-UPDATE.txt` next to it. If you extract it *into* your `Larp` folder, you get `Larp\Larp\...`. Nothing is replaced, and you keep playing the old version without knowing it. The launcher finds the folder inside the zip that holds `bin\larp.exe` and maps it onto your install, whatever the zip layout is.

## What it does

When it opens (it can be turned off), the launcher:

1. reads the installed version from `BUILD.txt` (NVIDIA or AMD build);
2. asks git.larpcity.xyz for the latest LARP release, and the GTA HUB mirror if that site does not answer or lists no release;
3. downloads **`-UPDATE.zip`** (~17 MB) when you are on the release just before it, and **`-FULL.zip`** (~130 MB) when you skipped versions, as the release notes recommend;
4. checks the download size and the **SHA-256** published by LARP (in the release notes, or in the `sha256.txt` attached to the release), and stops if they do not match;
5. zips your saves and settings (see [Save backups](#save-backups));
6. extracts to a staging folder, backs up every file it is about to replace, then copies everything over: `larp.exe`, `shader-replace`, scripts, and with FULL also DLSS/FSR/D3D12. You don't need to know what changed between versions.

**Never touched:** `data\` (saves), `logs\`, `options.ini`, `controls.ini`, `game-dir.txt`. `cache\` is only cleaned as described in [Shader cache cleanup](#shader-cache-cleanup).

### Save backups

Updates never write to `data\`, but a new LARP version could damage a save when it loads it. So before each update, the launcher zips `data\`, `options.ini`, `controls.ini` and `game-dir.txt` to `CNF-Larp\.larp-launcher\saves\<date>_<version>.zip`. The zip is named after the version you played on. It keeps the last 10 (`saves_to_keep`). To get a save back, close the game and extract the zip into your `Larp` folder.

### Patched `larp.exe`

Some tools rewrite `bin\larp.exe`, for example binary patchers or translations. An update puts LARP's own `larp.exe` back, and their change is gone. The launcher remembers the SHA-256 of the `larp.exe` it installed. If the file changed since, it asks before updating. If you update anyway, it keeps a copy of your modified exe in `CNF-Larp\.larp-launcher\larp-modified.exe`, and you apply your patch again afterwards. The command line updates without asking, and only logs a note.

### Crash help and the NVIDIA shader heap

On NVIDIA cards, LARP needs the driver's shader heap above its default of 512 MiB. Otherwise the game dies with **"device removed" (`0x887A0005`, exit code `-2005270523`)**. LARP's own fix is to run `larp.exe nv-profile --mb 2048` once, from an Administrator PowerShell. It writes a "Larp (shader heap)" profile into the driver.

When it opens, the launcher reads the heap with `larp.exe nv-profile` (read-only, no rights needed). If the heap is below 1024 MiB, it offers to run that command for you. Windows then asks for Administrator rights once. The setting stays in the driver across LARP updates. A clean driver install can remove it, and the launcher then asks again. Turn the check off with `nvidia_heap_check = 0`, or run it from the command line with `--fix-nv-heap`.

The launcher also reads the end of `logs\play.log` once after each game session. If the last run stopped on an error, it says so in its log. For a "device removed" crash, it gives the known causes:
- the heap above;
- a hand-made NVIDIA Profile Inspector profile that names `larp.exe` (delete it);
- an unstable driver or overclock;
- full video memory (try Series S).

For a bug report, it suggests `LARP_D3D12_DRED = 1`. For any other fatal error, it shows LARP's last error line and points to `play.log`.

### Launcher updates

When it opens, the launcher looks for a newer version of itself on its GitHub releases, or on GTA HUB if GitHub does not answer. If there is one, a link appears under the versions. Clicking it downloads the new `LarpLauncher.exe` and checks it against the SHA-256 in its release notes. Then the launcher replaces itself and restarts. If the hash is wrong or missing, nothing is replaced. Pre-releases are never offered. Turn the check off with `self_update = 0`, or update from the command line with `--self-update`.

The hash comes from the same release page as the file. It catches a damaged download, not a tampered page.

`bin\shader-replace\` is the one folder it replaces as a whole, because every zip ships it complete. Shader overrides from an older version cannot stay behind.

If a copy fails halfway, the launcher puts the previous files back. **Revert update** restores the version you had before the last update.

### Shader cache cleanup

LARP keeps its shader cache in `cache\`. Two of its four folders depend on the LARP version: `shaders` (shader translations) and `pipelines` (compiled D3D12 pipelines), together several GB. Each release note states how an update affects them: **Shader Cache Impact: FULL / PARTIAL / NONE**.

After an update, if **any** release between your old version and the new one says **FULL**, the old cache can no longer be used. The launcher then deletes `cache\shaders` and `cache\pipelines` (turn this off with `auto_clear_cache = 0`). With PARTIAL or NONE, the cache is kept, because LARP reuses most of it.

`cache\dstorage` (decompressed game data) and `cache\images` (translated game modules) do not depend on the LARP version and are never cleared. The **Clear shader cache** button does the same cleanup by hand.

**Graphics driver updates.** Compiled pipelines also depend on the graphics driver. LARP keeps them in one folder per driver version, `cache\pipelines\blobs-…-<driver>-plain`. After a driver update (NVIDIA app, AMD Adrenalin, Windows Update), the game recompiles every pipeline into a new folder, even if LARP itself did not change. The old folder (several GB) is never read again. The launcher deletes it when it opens, once the game has run on the new driver. Until then it keeps the old folder and only notes in the log that the next launch will recompile. With `auto_clear_cache = 0` it deletes nothing.

### Faster shader compiling

LARP compiles shaders with a number of workers it picks from your RAM: **4 up to 16 GB**, 6 up to 24 GB, 12 up to 32 GB. On a 16 GB PC with a 12-thread CPU, only 4 workers run, so about a third of the CPU does the first compile. A Windows Defender exclusion does not change that.

The **Shader compiling** drop-down (`compile_threads` in `launcher.ini`) sets `LARP_PRELOAD_THREADS` to lift this cap. Each worker adds about 0.5 GB of RAM while compiling, so raise it only if you have free memory.

Since LARP v1.4, 2 of these workers are kept for what the game is waiting for: with `LARP_PRELOAD_THREADS=6`, only 4 shaders of the queue compile at once. The launcher asks for 2 more than the number you choose, so 6 really means 6. `auto` stays LARP's own choice (2 at once on a 16 GB PC).

`bin\launch.ps1` deletes every `LARP_*` variable it inherits, and each update replaces it. So the launcher writes its switches as a marked block right after that line, and rewrites the block at each launch and after each update. Any other `LARP_*` key in `launcher.ini` (for example `LARP_HDR = 1`) is passed to the game the same way. Starting `series-x.cmd` by hand keeps them too.

### No LARP yet?

The launcher installs it from scratch:

- it picks the NVIDIA or AMD build from your graphics card;
- you choose the install folder, or point it at an existing install;
- you pick `game_scarlett_master.exe` in a file dialog (this writes `game-dir.txt`, like `configure.cmd`).

You still need your own copy of the game. Neither LARP nor this launcher contains game files.

## Install

1. Download `LarpLauncher.exe` from the [Releases](../../releases) page.
2. Put it in a folder of its own, for example `%LOCALAPPDATA%\CNF-Larp\LarpLauncher\`. Not inside the `Larp` folder.
3. Run it. It needs no install and no .NET download: it uses the .NET Framework 4.8 that comes with Windows 10/11.

## Buttons

| Button | What it does |
| --- | --- |
| Play · Series X / Series S | runs `series-x.cmd` / `series-s.cmd` from your install |
| Check for updates | checks for a new release and installs it |
| Reinstall (FULL) | downloads the full zip again and installs it over your files (your settings and saves are kept) |
| Revert update | restores the files from before the last update |
| Notes | opens the release notes of the latest version |
| Game folder… | picks `game_scarlett_master.exe` |
| Open LARP folder | opens the install folder in Explorer |
| Clear shader cache | deletes `cache\shaders` and `cache\pipelines` after asking (the next launch recompiles them) |

The interface is in French when Windows is in French, and in English otherwise. Set `language` in `launcher.ini` to force one.

## Settings: `launcher.ini`

The launcher creates `launcher.ini` next to the exe the first time it runs.

| Key | Default | Meaning |
| --- | --- | --- |
| `install_dir` | `%LOCALAPPDATA%\CNF-Larp\Larp` | the LARP folder (the one holding `bin\larp.exe`) |
| `api_url` | LARP's own releases API (`git.larpcity.xyz`, `larpcity/larp`) | the releases API to read first: GitHub, or any Forgejo/Gitea `/api/v1/repos/<owner>/<repo>/releases` URL |
| `fallback_api_url` | GTA HUB mirror releases API | used when `api_url` fails or lists no release; empty = no fallback |
| `flavor` | `auto` | `auto` (read from `BUILD.txt` or the graphics card), `nvidia` or `amd` |
| `include_prerelease` | `0` | `1` to also take pre-releases (`-rc.N`, `-amd`, `-arc`). Test builds (`-testN`, a single `larp.exe` for one earlier rc) are never taken |
| `auto_update` | `1` | check and install updates when the launcher opens |
| `close_on_play` | `1` | close the launcher once the game starts |
| `require_hash` | `0` | `1` to refuse a zip whose SHA-256 is missing from the release notes |
| `auto_clear_cache` | `1` | delete shader cache LARP can no longer use: after an update marked "Shader Cache Impact: FULL", and the pipelines of a graphics driver that is no longer installed |
| `language` | `auto` | `auto` (follows Windows), `en` or `fr` |
| `compile_threads` | `auto` | shader compile workers (`LARP_PRELOAD_THREADS`): `auto` = LARP's RAM-capped choice, or `1`-`32` |
| `self_update` | `1` | look for a newer launcher when it opens and offer to install it |
| `saves_to_keep` | `10` | save backups kept in `.larp-launcher\saves` (`0` = none) |
| `nvidia_heap_check` | `1` | check NVIDIA's shader heap when the launcher opens and offer to raise it to 2048 MiB |
| `LARP_*` | (none) | any other LARP switch, passed to the game (e.g. `LARP_HDR = 1`) |

## Command line

```
LarpLauncher.exe --check            print installed / latest version (exit code 10 = update available)
LarpLauncher.exe --update [--full]  install the latest release without the window
LarpLauncher.exe --restore          restore the backup of the last update
LarpLauncher.exe --clear-cache      delete cache\shaders and cache\pipelines
LarpLauncher.exe --apply-env        write the launcher.ini switches into bin\launch.ps1
LarpLauncher.exe --self-update      install a newer LarpLauncher.exe, if there is one
LarpLauncher.exe --fix-nv-heap      raise NVIDIA's shader heap to 2048 MiB if it is below 1024 (asks for Administrator)
                 --install-dir DIR  use another install folder for this run
```

Each run is also logged to `launcher.log`, next to the exe.

## Files it creates

Next to the install folder, in `CNF-Larp\.larp-launcher\`:

- `backup\`: the files replaced by the last update (used by **Revert update**);
- `saves\`: zips of `data\` and your ini files, one per update (see [Save backups](#save-backups));
- `installed.txt`: the last version installed, its zip and SHA-256;
- `larp-exe.sha256`: the SHA-256 of the `larp.exe` it installed, and `larp-modified.exe` when an update replaced a modified one;
- `staging\` and the downloaded zip: only during an update.

**Revert update** restores the program files only. If the update cleared the shader cache, the old version recompiles it.

## Build from source

A single C# file, built with the compiler that ships with Windows. No Visual Studio or SDK is needed.

```
build.cmd
```

This produces `LarpLauncher.exe` (C# 5, .NET Framework 4.x, WinForms).

## Source & credits

All the work on LARP itself belongs to its authors. This launcher only installs and updates it.

- **LARP (Community Enhanced Fork)** by **gamingwithhomie**: https://github.com/gamingwithhomie/larp. It is a modified version of [VIctory](https://github.com/Marvisak/VIctory) by Marvisak, licensed GPL-3.0-or-later. This launcher targets this fork because it was the first one with working keyboard and mouse controls.
- **Where the launcher downloads from:** LARP's own releases, https://git.larpcity.xyz/larpcity/larp. The project moved there in December 2026, and its old GitHub repository no longer answers (HTTP 451). If the site does not answer, the launcher falls back on the read-only GTA HUB mirror, https://git.gtahub.st/github/gamingwithhomie--larp. That mirror copied the GitHub repository and stopped at v1.3.1-rc.3. When a source only has releases older than your install, the launcher says so instead of "up to date". A `launcher.ini` that still has the old GitHub address is moved to the new one at the next start. The window shows which source it used. Set the sources with `api_url` and `fallback_api_url` in `launcher.ini`.
- **What it downloads:** only the official release zips (`-UPDATE.zip` / `-FULL.zip`), checked against the SHA-256 published in each release's notes.
- Report LARP bugs and support the developers on the LARP project, not here. This repository is only for the launcher.

## Disclaimer

This is an unofficial community tool. It is not affiliated with the LARP developers. It only downloads the official LARP release zips, from git.larpcity.xyz or the GTA HUB mirror, and checks them against the SHA-256 listed in the release notes. It does not download, ship or modify any game files.

## License

MIT. See [LICENSE](LICENSE). LARP itself is GPL-3.0-or-later and is not included here.
