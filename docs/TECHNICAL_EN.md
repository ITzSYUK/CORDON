# Technical documentation

[English version](TECHNICAL_EN.md) | [Русская версия](TECHNICAL_RU.md) | [User guide](USER_GUIDE_EN.md) | [Руководство](USER_GUIDE_RU.md)

This document describes the current architecture of CORDON: how profiles are stored, how the winning file is selected, how USVFS launches games, where profile data is kept, and which checks protect original game and mod folders.

The detailed USVFS research history and early prototypes are available in [USVFS_RESEARCH_EN.md](USVFS_RESEARCH_EN.md).

## 1. Scope and compatibility

The launcher works with local game and mod folders. Its main use case is a base game plus an ordered list of folders whose contents must be layered over that game.

Support is based on file structure rather than a hard-coded game title. The file model understands common X-Ray elements:

- `gamedata`;
- `fsgame.ltx`;
- `bin` and `bin_x64`;
- `gamedata.db*` archives, including archives stored in `db` and `patches`;
- `appdata`, `userdata`, and `_appdata_`.

In practice this covers Shadow of Chernobyl, Clear Sky, Call of Pripyat, Anomaly, OGSR, iX-Ray, and many derived projects. Compatibility with every custom launcher or modified engine cannot be guaranteed.

The launcher can install mods from ZIP, 7Z, RAR, and FOMOD archives, or from unpacked FOMOD folders, into separate managed storage. In an existing profile, adding or dropping a folder containing FOMOD opens the same installer as an archive; only selected files are copied, and the source folder is preserved. Plain folders are connected directly. Declarative FOMOD XML installers use a separate wizard in classic UI and an embedded page in PDA UI, with option images, dependency checks, and conditional file installation. File dependencies use the profile's existing layer plan; files in disabled mods are inactive. It does not execute EXE installers or C# FOMOD scripts, satisfy Bethesda game/manager version dependencies, or repair incompatible game content.

## 2. Core concepts

### Profile

Each profile is stored as a separate launch recipe. It contains:

- profile ID and name;
- profile type;
- base game path;
- the mod list, order, and enabled state;
- selected launch mode;
- relative EXE path and, for a manual choice, its pinned source folder;
- command-line arguments and relative working directory;
- workspace path;
- playtime, last launch time, Discord setting, and Anomaly renderer setting.

Calculated values such as the current running state and formatted dates are not written to JSON.

### “Game with mods” (standard profile)

A “Game with mods” profile creates this layer order:

```text
base game -> mod 1 -> mod 2 -> ... -> profile writable data
```

A mod lower in the UI has higher priority. When several enabled layers contain the same relative path, the last layer wins.

### “Standalone build” (standalone profile)

A “Standalone build” profile starts an already assembled game or mod from its own folder without additional mods. It does not create a layer plan, `current`, or a separate mod overlay. Save and log locations are controlled by that build through `fsgame.ltx` and its usual data directories.

## 3. Launch pipeline

Both launch modes use the same high-level sequence:

1. Game and mod folders, EXE, working directory, and launch-mode availability are validated.
2. A managed workspace is assigned to the ID of a standard profile.
3. One shared layer plan is created and the winning file for every overlapping path is resolved.
4. Workspace or USVFS prepares the final launch parameters.
5. The game starts with the selected EXE, arguments, and working directory.
6. The launcher tracks process exit, playtime, and Discord Rich Presence.
7. After exit, it looks for a new game log and crash dump.

Preparation produces a small instruction set: which mode to use, which absolute EXE to start, which arguments to pass, and which working directory to assign. For USVFS it also keeps a temporary virtual-file-system session alive.

This split keeps the Status window, preflight checks, and actual launch from independently choosing different executables or interpreting mod order differently.

## 4. Shared layer model

### File layer plan

Before validation or launch, the launcher builds one overlay plan for a standard profile. It contains:

- the base game at order `0`;
- enabled mods in user-defined order;
- `userdata` as the final profile-data layer.

The launcher uses this plan to answer four main questions:

- which file at a relative path the game will finally see;
- which layers provide that file;
- which EXE files are available and where they come from;
- which earlier files are overridden by a mod.

Workspace and USVFS use this plan to resolve mod priority.

### Final overlay snapshot

After analysis, the launcher keeps a compact snapshot of the important results:

- layers and their order;
- selected EXE and its source;
- important files such as `fsgame.ltx`, `user.ltx`, and `localization.ltx`;
- writable files;
- the `userdata\overwrite` root;
- overlap information when requested.

This in-memory snapshot describes the planned overlay. The Workspace build manifest records the last physical build of `current`.

## 5. Executable resolution

Automatic selection examines candidates from the base game and every enabled mod. If the same relative path exists in several layers, the candidate from the highest-priority layer wins.

A manual selection stores two values:

- the EXE path inside the virtual game tree;
- the pinned folder from which that exact EXE must be taken.

This allows a user to intentionally select an executable from a lower layer even when a higher-priority mod contains an EXE with the same name. Returning to automatic selection clears the pinned source.

For Anomaly under USVFS there are two supported paths:

- automatic mode starts the Anomaly Launcher found in the base-game root through a small 32-bit helper, and the game process it creates inherits USVFS;
- a manually selected renderer starts the chosen `AnomalyDX*.exe` directly, including AVX variants.

If a mod provides the selected renderer at the same relative path, the file from the highest-priority layer is selected.

Automatic mode always prefers the base-game Anomaly Launcher over engine executables from mods. The standard `AnomalyLauncher.exe` name is recognized directly; after a rename, EXE metadata (`OriginalFilename`, `InternalName`, description) is used, or `AnomalyLauncher.cfg` when there is a single root EXE. Ambiguous cases are not guessed and require manual selection.

Automatic EXE selection applies mod file exclusions through the same `FileLayerPlan` rules as the final overlay. A manually pinned source remains an explicit choice of that EXE and takes precedence over its exclusion. Workspace movement validates the entire target path for USVFS compatibility before copying data or saving settings.

## 6. Workspace

New standard profiles use USVFS by default. Select Workspace in profile settings or during MO2 import. Profiles from 1.5.5 whose JSON omits the backend field use Workspace.

By default, CORDON creates `<EXE directory>\Data\CordonModLauncher\Workspaces\profile-<ID>`. A saved workspace path takes precedence. Use a short ASCII path for X-Ray builds that fail to start from a path containing Cyrillic characters or long parent directories.

```text
<workspace>\
  .stalker-launcher-workspace
  build-manifest.json
  current\
  userdata\
  diagnostics\
```

### Building current

Before building, the launcher snapshots the base game and mods. It then creates a signature from source paths, file state, directory structure (including empty directories), mod order, selected EXE, and relevant profile options. `build-manifest.json` also stores the detailed inputs of that signature, so a mismatch can name the exact changed file, EXE, EXE source, layer set, or layer order in the log.

When the signature matches `build-manifest.json`, the selected EXE and all expected source files and directories must still exist in `current` before it is reused. Excluded mod files are checked through the shared layer plan. Missing entries trigger a rebuild that preserves profile writable files and user data. Cached file contents are not compared with their sources, so independent profile configuration edits remain valid. Older cache formats are rebuilt automatically on the next launch.

When sources have changed, the workspace is rebuilt:

1. known writable files are collected from the old `current`;
2. the old `current` contents are removed through guarded deletion;
3. the base game is materialized;
4. enabled mods are applied in order;
5. profile `fsgame.ltx`, `user.ltx`, and writable files are prepared;
6. a manually pinned EXE source is enforced when required;
7. a new `build-manifest.json` is written.

### File strategy

The launcher chooses how to materialize each file:

- hard link when the source and workspace are on the same NTFS volume;
- symbolic link when a cross-volume link is needed;
- local file for configuration that must change independently;
- an independent local copy where linking would be unsafe for the source.

There is no silent fallback that copies the whole game. If a safe link cannot be created, preparation stops with an actionable error.

A hard link shares physical data with its source, so writing through it would also change the source. Files that may be modified are therefore never left as ordinary writable hard links. Attributes and local copies protect the original folders.

Explorer counts hard-linked files toward the visible logical size. The Status window estimates additional disk usage from local files and displays it alongside logical size.

## 7. USVFS: stable virtual mode

USVFS mode uses the official [ModOrganizer2/usvfs](https://github.com/ModOrganizer2/usvfs) runtime. Instead of creating `current`, it presents one merged virtual tree to the launched game.

New standard profiles default to USVFS. The backend is selected in profile settings or during MO2 import. Standalone builds use a separate direct-launch backend.

The shared layer plan is converted into this mapping order:

```text
base game -> mods in order -> known writable files -> profile overwrite
```

`userdata\overwrite` is mapped last, monitors changes, and has the highest priority.

### x64 and x86

x64 means a 64-bit game, while x86 means a 32-bit game.

x64 games are started through the official `usvfs_x64.dll` library. x86 games use a separate helper, `StalkerModLauncher.UsvfsX86Host.exe`, which loads `usvfs_x86.dll` in a 32-bit process.

The x86 host remains alive while injected child processes are active and publishes their PIDs to the managed readiness monitor. The managed x64 path likewise waits for the USVFS process list to remain empty after the initial EXE exits. This is required for launcher applications that exit immediately after starting the actual engine.

Only one USVFS session may run at a time because the official runtime uses shared process state and a shared namespace.

USVFS captures the profile's launch settings and mod source list on the calling thread, then prepares profile data, shader caches, bootstrap files, mappings and the runtime session on a worker thread. Progress returns through the caller's `IProgress<string>`. The worker does not modify the live WPF profile. If preparation is canceled while a session is being created, the newly created session is disposed before cancellation is returned to the caller.

### Virtual-root strategy

The launcher chooses a virtual-root strategy according to the launch layout:

- the physical base-game root is used when its own EXE starts and mods do not provide loader-time files;
- the selected EXE from an active mod layer is launched at its path inside the physical game root, including an explicitly pinned EXE excluded from the ordinary overlay. A helper already connected to USVFS opens that path. If the working directory only exists in the overlay, a second mapping of the game tree supplies a physical working directory inside the profile. Relative paths see the same layers, and EXE and DLL paths still resolve to the game root;
- the physical Anomaly root is preferred when an `AnomalyDX*.exe` is selected directly;
- Anomaly automatic mode uses an isolated launcher bootstrap so the base-game Anomaly Launcher can start physically prepared final engine files;
- a physical X-Ray 1.6 root is used when `$arch_dir_*` entries are present so archives in `patches` and similar directories remain visible;
- an isolated bootstrap root is used for compatibility, for example when the working directory exists only in a mod layer.

The physical game directory is never mapped over itself. Doing so can hide real `gamedata.db*` archives from the engine.

USVFS determines the working directory from the current `fsgame.ltx` selection and launch arguments. `WorkingDirectoryRelative` stores the last directory computed by Workspace or Standalone.

When Windows requires elevation to start the target EXE, the x86 host retries the same USVFS session through the Windows UAC prompt. The helper reports process creation errors separately from the target's exit code.

### usvfs-bootstrap

The bootstrap is created inside the profile's ASCII workspace:

```text
<workspace>\.usvfs-bootstrap
```

The directory is created only for launch layouts where Windows and the engine must see physical files before full virtual lookup is available:

- selected EXE;
- loader-time DLL files from its directory;
- profile `fsgame.ltx`;
- the smallest required set of neighboring files.

For a virtual EXE launch, CORDON checks executable directories from the active mappings, including nested directories. When an EXE’s physical neighbors differ from the effective DLLs and manifests, CORDON stages independent copies of the images and their loader files. Staging follows the final mapping order, including the profile `overwrite`. USVFS exposes virtual paths for the staged EXEs and DLLs and keeps writable and overwrite mappings at their usual priority. This route requires an x86 host that supports VFS3. SWM supplies `luacap.dll` while the base game supplies its dependency `lua.JIT.1.1.4.dll`.

For Anomaly automatic mode, the bootstrap contains final top-level `bin` files. The physical `bin` level is not mapped over again; nested folders and remaining data stay virtual. `AnomalyLauncher.cfg`, `commandline.txt` and `launcherconfig.toml` have independent physical bootstrap copies and persistent profile storage under `userdata\writable-game-files`. A hash baseline records the initial contents. Changed physical copies are collected after session completion and before preparation or movement, even when timestamps are unchanged. Independent conflicting stored versions are archived under `diagnostics`. Unchanged bootstrap copies cannot overwrite virtual writes. Direct Anomaly engine launches also read the profile command line.

This directory is a service cache, not a full game copy. It is not created when an unmodified physical base-game EXE can be launched directly. The cache is regenerated instead of being preserved during a workspace move and is removed with the workspace when the profile is deleted.

USVFS runtime files distributed beside the launcher are:

```text
usvfs_x64.dll
usvfs_proxy_x64.exe
usvfs_x86.dll
usvfs_proxy_x86.exe
StalkerModLauncher.UsvfsX86Host.exe
```

## 8. Profile data isolation

Standard profiles have a **User data** setting: profile-local data (default), or a shared configured directory. Shared mode resolves `$app_data_root$` and referenced aliases from the base game's `fsgame.ltx` by default; a manually selected configuration or an automatically resolved `-fsltx` source takes precedence. Missing, unknown, cyclic, and unsafe paths block launch. Only the prepared configuration is rewritten. Standalone profiles keep their direct-launch behavior.

Workspace and USVFS write the resolved absolute path into the prepared configuration. A manually selected file keeps its original name and relative path. If its name differs from `fsgame.ltx`, the working layer also gets a sibling `fsgame.ltx` with identical content. `$fs_root$` resolves from the game root. In USVFS, new files in the virtual game tree go to `userdata\overwrite`. Inside that tree a more specific write target sends files under the selected data directory, or the Anomaly `appdata` junction, to the selected profile or shared directory. The engine accesses data directories outside the virtual tree directly. Save, log and screenshot discovery follows the selected directory. Deleting a profile keeps shared data.

The `-fsltx` launch argument selects its relative `.ltx` path through normal layer priority. A manual source controls the contents; when `-fsltx` names another path, a prepared copy of that manual file is also written there. Readiness checks and profile-data discovery use the same source as the actual launch.

Switching does not copy or overwrite game data. The separate **Copy missing data** action copies from the other location to the selected one, skips existing entries, rejects directory links, and excludes service stores. Canceling profile settings does not undo an explicitly requested copy. The following isolation/seeding rules apply to profile-local mode only.

Persistent data for a standard profile is kept in:

```text
<workspace>\userdata
```

The launcher takes the selected file-system configuration, preserves its name, relative path, and encoding, including Windows-1251, and changes `$app_data_root$` to the profile's absolute `userdata` path. If the file has a nonstandard name, a compatible `fsgame.ltx` copy with the same rewritten contents is created beside it. Other path rules and mod-specific lines remain intact. Data previously misrouted into the corresponding `userdata\overwrite` subtree is copied once without replacing existing files; after a successful migration, `.stalker-launcher-manual-data-migrated` is written to the source directory. The source copy is retained but is not imported again on later launches, so files deleted by the user do not reappear. Managed workspaces always use the ASCII name `profile-<ID>`, so iXray and other engines with limited Unicode support receive a normal path without an extra junction or second data directory.

For a non-standalone profile, launch is blocked when the selected file-system configuration is missing or does not contain `$app_data_root$`. USVFS validates the selected data routing rather than silently falling back to a different directory.

The same validation runs when profile settings are explicitly saved. A missing, inaccessible, or invalid source prevents the changes from being saved; the settings window remains open and shows the reason.

Common contents include:

```text
userdata\savedgames
userdata\logs
userdata\screenshots
userdata\user.ltx
userdata\shaders_cache
userdata\writable-game-files
userdata\overwrite
```

### user.ltx

On first preparation, the source is selected from the highest-priority layer down to the base game. If the profile copy has already been changed and no longer matches a source file, it is treated as user-owned and preserved.

If the profile copy still equals the previous lower-layer source, a new `user.ltx` from a higher-priority patch may safely replace it.

For AnomalyLauncher profiles, `current\appdata` in Workspace and `appdata` in the USVFS bootstrap are NTFS junctions to the selected `GameDataRoot`. Atomic replacement and deletion/recreation of `user.ltx` therefore use one active file. Cleanup detaches the junction before deleting `current` or bootstrap files. USVFS does not recursively map the selected data directory.

For AnomalyLauncher, the selected file-system configuration must be outside `appdata`. An overlapping configuration is rejected before preparation so redirecting shared data cannot overwrite the original configuration.

### Shader cache

Prepared shader caches are merged by layer priority only for missing profile entries. Existing files are preserved, including files recompiled by the engine. Delete the profile shader cache explicitly to seed it again; source cache updates do not overwrite existing entries.

### Writable files inside the game tree

Known mutable game-tree paths, including `gamedata\configs\localization.ltx` and `gamedata\configs\axr_options.ltx`, are seeded from the final source layer into independent files under `userdata\writable-game-files`. Only writable paths active in the current manifest are mapped into the virtual game tree; stored files from disabled class support do not remain active. Missing virtual parents are mapped explicitly, including when a sparse mod layer hides an existing physical directory.

Legacy known-file copies under `userdata\overwrite` are consolidated into the writable store before mappings are created. Workspace captures replacements and deletions of protected files before rebuilding or moving `current`. USVFS captures edits from a recorded Workspace baseline. Before clearing bootstrap, it also saves new regular files to `userdata\overwrite` and puts conflicting versions in `diagnostics`.

In USVFS and Workspace, MISERY class switching is supported when all three `gamedata\class_diversity\assaulter`, `recon`, and `sniper` trees contain effective, non-excluded game-data files. Preparation adds missing `$game_class_assaulter$`, `$game_class_recon$`, and `$game_class_sniper$` aliases to the generated file-system configuration and its compatibility copies, preserving existing definitions and the selected `$app_data_root$`. Source configurations are unchanged. The target-path union across all three classes becomes profile-writable: initial contents come from the final active game/mod layer, not class templates, and existing profile selections survive subsequent preparation. USVFS exposes the parent of a missing target in the profile overwrite. Workspace creates the parent in `current` and puts writable targets there as independent copies. It captures changed and newly created class files into the profile store before the next launch, cache cleanup or move. Existing MISERY workspaces rebuild once to replace the old links. Class state remains profile-local even with shared user data. MISERY's normal exit/restart after selecting a class is retained.

### Standalone profiles

For a standalone profile, the launcher inspects `fsgame.ltx` and common locations such as `appdata`, `userdata`, `_appdata_`, `bin\_appdata_`, and `bin_x64\_appdata_`. It does not rewrite data routing for that build.

## 9. File safety and workspace lifecycle

Deleting a profile never deletes source game or mod folders.

A managed workspace is protected at two levels:

- `.stalker-launcher-workspace-root` identifies an allowed Workspaces root;
- `.stalker-launcher-workspace` binds a profile folder to its profile ID.

Before recursive cleanup, move, or deletion, the launcher verifies:

- the target is inside an allowed root;
- the marker file exists;
- the short ID matches the profile;
- source and destination do not form an unsafe nested path.

The operation is blocked when validation fails. A missing marker may be restored only when an automatically generated folder unambiguously matches the profile ID.

The workspace path becomes bound to the profile ID after its first assignment. Renaming the profile does not create a new workspace. A copied profile receives a new ID and its own folder.

A saved `WorkspacePath` is authoritative, including paths on another drive. Preparation never substitutes a different folder or renames the assigned directory. If the saved directory is missing or inaccessible, launch and workspace movement stop with its original path in the error. New and duplicated profiles leave this field empty until their workspace is prepared. Automatic discovery and legacy-name migration apply only when no workspace path is assigned.

Outside the current managed roots, a workspace with both markers remains supported. Missing markers may be restored during preparation only when the folder name matches the profile ID (including legacy ID suffixes), its parent is `Workspace` or `Workspaces` under `StalkerModLauncher` or `CordonModLauncher`, and it has an existing `userdata` directory. This recovery rejects reparse points in the data directory and its ancestors. Unverified folders are rejected without creating markers. Deletion validates the workspace before clearing its bootstrap, and does not adopt unmarked legacy folders by itself.

Deleting a standard profile removes only its validated managed workspace. Deleting a standalone profile removes its settings entry but leaves the standalone build folder untouched.


Maintenance and deletion are blocked while the profile is running or being prepared. Movement captures bootstrap settings before copying `userdata` and `diagnostics`, switching the path and deleting the old directory. Overlap with source game/mod/MO2 overwrite directories and links inside copied data are rejected.

## 10. Settings and recovery

For USVFS, the prospective workspace/bootstrap path is checked for ASCII characters before creating workspace directories or markers, assigning the profile path or renaming a discovered legacy folder. The backend repeats this check before preparing game data, including calls that bypass the workspace manager.

Exception for completely empty assigned workspaces: if the directory exists, matches the profile ID, contains no files or subdirectories (including hidden entries), has no directory links in its path and does not overlap a game/mod source, preparation selects `Data\CordonModLauncher\Workspaces\profile-<ID>` instead. The old empty directory is left untouched. Any content or an unavailable directory disables this exception. The profile manager assigns the new path, which is persisted through normal settings saving.

### Standalone local storage

Open **Data migration wizard** in launcher settings. Classic uses a separate window; both PDA themes embed the wizard as a page. The same wizard is available on first launch. **Transfer profile information** imports profiles from both AppData stores and the old local `Data\StalkerModLauncher` folder, keeping existing game, mod and workspace paths. Matching IDs are kept once, with existing destination profiles taking priority, followed by CordonModLauncher and StalkerModLauncher in AppData, then the old local store. Games, mods, workspaces, saves and game settings are not copied. Do not delete the old folders containing this data: imported profiles will continue to use them. You can repeat the import later in launcher settings.

Only the self-contained Standalone package is released. New launcher settings, profile JSON, backups, recovery files, logs, Cache, Temp, Mods and Workspaces use `<EXE directory>\Data\CordonModLauncher`, regardless of whether the executable is named `CORDON.exe` or `CORDON-Standalone.exe`. The old `portable.flag` is not a storage switch. Startup creates the settings root, Cache and Temp and probes write access; profiles, Mods and Workspaces are created when needed. There is no fallback to AppData on write failure. USVFS requires an ASCII-only workspace/bootstrap path, including all parent directories.

The visible wizard offers only profile-information import and decline. It reads `%APPDATA%\CordonModLauncher`, `%APPDATA%\StalkerModLauncher` and the old local `Data\StalkerModLauncher`. It preserves the destination's general preferences, existing profiles and all source files. A damaged or missing source index may use its healthy `settings.backup.json`; a locked file, newer unsupported schema, pending save journal or unavailable profile blocks import. All discovered stores are read before profiles are merged, so one invalid source can block the operation even when its IDs already exist at the destination.

The wizard does not copy Mods, Workspaces, saves or game settings. Paths inside the executable directory are stored relatively; external paths stay absolute. Moving only the new settings folder does not make a profile independent of old game-data locations. A workspace may be moved separately through Status; this does not relocate mod folders. The example profile under `docs/example-settings` deliberately uses an external absolute workspace path, which remains valid after metadata import.


If both source indexes are missing or damaged, import recovers IDs from profile JSON files and their backups using the same recovery reader as normal loading. Import disables source restoration: it does not create indexes, rewrite profiles or preserve damaged files inside the source store. Unreadable, invalid or mismatched profiles still block import without changing the destination. Without an index, original profile order is unavailable.

Settings files:

```text
<EXE directory>\Data\CordonModLauncher\settings.json
<EXE directory>\Data\CordonModLauncher\settings.backup.json
<EXE directory>\Data\CordonModLauncher\profiles\profile-<ID>.json
<EXE directory>\Data\CordonModLauncher\profiles\profile-<ID>.backup.json
```

`settings.json` contains general launcher settings and `ProfileIds`, the profile IDs in display order. Each separate JSON stores the complete `ModProfile`: name, description, Workspace or USVFS, standalone mode, launch arguments and sources, paths, statistics, groups, and mods with priorities and exclusions. Transient UI properties are omitted. File names use a safe representation of the existing ID; renaming a profile does not rename its file. In memory, callers still use `AppSettings.Profiles`.

The settings schema version is `10`. Legacy JSON with embedded `Profiles` migrates automatically on load. The original is copied to `settings.legacy.json` before writing the new format; subsequent saves never replace this copy. While loading, the launcher:

- upgrades the schema version;
- creates missing collections;
- repairs empty or duplicate IDs;
- normalizes mod order;
- resets the temporary running-state marker;
- migrates supported legacy fields.

Multi-file saves use a recovery journal:

1. a complete settings and profile snapshot, including the IDs of profiles being deleted, is written to `settings.pending.json` through a temporary file;
2. changed profile JSON files are replaced through `.tmp`, retaining their previous versions as backups;
3. `settings.json`, including the ordered IDs and its own backup, is updated last;
4. when deleting profiles, the backup index is brought up to date before deleting only those profiles' JSON files and backups;
5. the journal is removed after saving and file deletion complete.

After interruption, the launcher finishes the journaled save before loading settings. Replay skips files already written and does not rotate their backups again. A damaged journal blocks writes and remains available for recovery. This recovers interrupted processes; it is not a filesystem-wide transaction.

If a primary settings or profile JSON is damaged, it is first copied with a timestamp to `Data\CordonModLauncher\recovery` and replaced with a readable backup only after the copy succeeds. Recovering one profile does not roll back other profiles or general settings. If both copies of a profile are missing or damaged, its ID and display position remain, and an unavailable entry shows the error. Its name is read from the migration archive when possible, without restoring outdated settings. Startup shows one message listing unavailable profiles; the About window's settings read no longer aborts startup. Healthy profiles and general preferences can still be saved. Unavailable profiles cannot be launched, edited, duplicated, or exported; saving skips their JSON files. The journal carries `UnavailableProfileIds` so replay cannot replace lost data with empty profiles. Manually restored JSON files are picked up after restarting. Importing settings with unavailable profiles fails without changing the destination.

If both general settings files are lost, profiles are recovered from their own files and general preferences revert to defaults; the original display order cannot be recovered. Damaged general JSON files are preserved in `recovery` and the user is notified. A temporarily locked or unreadable file is not treated as damaged: the launcher leaves it unchanged and blocks further writes until a successful reload. The complete failure reason is written to the launcher log.

Deleting a profile removes its ID from both indexes and deletes its primary JSON and `.backup.json`. Unrelated files and orphan JSON files left by the previous implementation are not deleted. If a file is locked, the operation reports an error; the journal remains and finishes deletion on the next successful load. `settings.legacy.json` remains an unchanged migration archive; only an unavailable profile's name is read automatically from it. JSON operations do not touch game or mod source directories; workspace cleanup is performed separately by the existing manager and is outside the settings transaction. When deleting an unavailable profile, its unknown workspace is preserved.

A damaged ID list is treated as damaged settings, not an empty profile list. Files with a newer unsupported schema block loading and writing without falling back to an older backup. Journals are validated before application: every profile must have an explicit ID, and deleted IDs cannot overlap active IDs.

An empty object `{}` is not a configuration: the backup index or recovery from individual files is used instead. Startup language detection checks the JSON root and `SchemaVersion` types before reading values, so invalid types cannot abort startup before recovery. Playtime must be finite, non-negative, and within the `TimeSpan` range. Portable paths are validated before choosing a file: an invalid profile path allows fallback to that profile's backup, while an invalid general path uses the settings backup. When both indexes are lost, an unreadable profile does not prevent healthy profiles from loading; its original remains in place and is copied to `recovery`. If its ID cannot be recovered, it is not added to the new index automatically. Resolved file-name uniqueness and snapshot data are checked before creating the journal, and journal replay validates them before any writes.

Settings reads and writes are performed one at a time, so two operations cannot edit the file concurrently. A second launcher instance is also blocked.

An explicit save from the profile settings UI propagates persistence failures back to the window. The window remains open, shows the error, and restores the in-memory profile values instead of presenting unsaved changes as successful.

External game and mod paths are absolute; paths inside the launcher directory are stored relative to it. Moving an external source requires selecting its new path. The separate Status-window workspace move operation first copies `userdata` and `diagnostics`, changes the in-memory path only after copying succeeds, and then removes only the explicitly remembered old path without a general profile-folder search. The path is changed on the UI thread because WPF observes the profile. MoveAsync requires a persistence callback and awaits successful journaled saving of the new path before cleanup. Both interfaces persist the path through SettingsStore.UpdateAsync. If saving fails, the in-memory path is restored and both directories are preserved; the destination remains available even if a partial journal already references it. If final cleanup fails, the launcher keeps the new workspace active, shows both paths, logs the exception, and offers to retry only the old-folder cleanup. Keep a backup until the new path has been saved and verified after restarting.

## 11. Validation, status, and diagnostics

Preflight validates:

- base game and enabled mod folders;
- final EXE and its architecture, either 32-bit or 64-bit;
- working directory and arguments;
- the complete x64/x86 USVFS bundle, PE architecture of every file, and matching versions of the upstream runtime components;
- readiness of `fsgame.ltx` and profile data;
- workspace safety markers;
- common loader-time DLL files near the selected engine.

Errors block launch. Warnings describe unusual layouts that may still be valid.

The Status window uses the same layer model and shows layer count and profile-data readiness. In Workspace mode, Status also shows the cache size and file counts and offers clearing and rebuilding of `current`.

The **fsgame.ltx source** check reports whether the file was found automatically, resolved through `-fsltx`, or selected manually, together with the final path. A missing automatic source is a warning; an inaccessible or invalid selected file is an error.

Application logs are stored at:

```text
<EXE directory>\Data\CordonModLauncher\launcher.log
<EXE directory>\Data\CordonModLauncher\launcher.old.log
```

The current log rotates at 1 MB, replacing `launcher.old.log` with the previous log.

Game logs and dumps are searched in the profile's selected local or shared data directory, or the common data folders of a standalone build. Standalone launcher application logs are stored in its local `Data\CordonModLauncher`. Diagnostics use the launch timestamp so an old crash dump is not reported as the result of the current session.

After process creation the launcher watches actual readiness for up to 30 seconds: a main window, normal process memory growth, or a fresh game log. When none of these signals appears, the profile remains running, but the user receives a warning and may terminate the related processes or keep waiting.

The internal USVFS message queue is drained continuously outside the game logs into the bounded `<workspace>\diagnostics\usvfs.log` file, rotating to `usvfs.old.log`. This prevents queue saturation from blocking the engine and prevents third-party addons from mistaking the service file for an X-Ray log. The final 30 lines are included in the Status-window report. Legacy `userdata\logs\usvfs*.log` files are moved automatically on the next launch.

The x64 collector increases its wait after empty reads through 25, 50, 75 and 100 ms. Any message resets the wait to zero, so active batches are drained without intervening sleeps; shutdown interrupts the wait and performs a final drain. The x86 host keeps its existing process polling intervals, but writes the PID file only when the normalized set changes. The first empty set is also published. Failed queries preserve the published file; failed writes invalidate the cached set, allowing the next poll to retry even if the PID set reverts.

On 18 October 2026, Release fixtures were measured before and after these changes, with three runs per variant. Over three idle seconds, x64 native log calls decreased from 118 to 32. Median time to flush 20,000 short queued messages after that idle period decreased from 118.19 ms to 74.49 ms. These log measurements use an in-memory native-API substitute, without queue capacity limits. For 5,000 unchanged x86 process-list checks after an initial publication, measured file write operations decreased from 5,000 to zero and median elapsed time from 1,451.05 ms to 0.34 ms; process enumeration was stubbed with the fixed set `{123, 456}`. These fixtures measure collector and publication overhead, not game loading, FPS or native queue overflow under a real game's workload. New messages after silence may wait up to the 100 ms polling interval, plus scheduling and processing time.

## 12. Mod management

Scanning searches recursively for mod roots, but stops treating nested folders as separate mods after a valid root is found. It recognizes unpacked files and X-Ray archives, including `db` and `patches` directories.

Archive installation is transactional through a temporary directory. The launcher validates entry paths, prevents extraction outside the destination, and finds one X-Ray content root for plain archives. The temporary directory is renamed only after extraction and any FOMOD materialization succeed. New profiles default to the shared managed `<EXE directory>\Data\CordonModLauncher\Mods` directory; a profile can retain a custom install path. `GetLegacyProfileModInstallPath` identifies an older layout, not the new default. Source mods are never stored in the workspace because it is a rebuildable overlay result. Like MO2's Anomaly checker, loose `.db*` files are moved into `db\mods`.

### FOMOD installation

`FomodDetector` locates `fomod/ModuleConfig.xml` at the package root or inside wrappers. `FomodParser` reads declarative XML with DTDs/external entities disabled, an 8 MiB document limit, and bounded dependency nesting. `FomodInstallerViewModel` drives the shared classic/PDA wizard; `FomodSelector` validates selection cardinality, evaluates flags and file states, and resolves required, selected, forced, and conditional file entries.

All five group rules are supported: `SelectExactlyOne`, `SelectAtMostOne`, `SelectAtLeastOne`, `SelectAny`, and `SelectAll`. File dependencies query the existing `FileLayerPlan`; a matching file in a disabled mod is inactive. Version dependencies specific to Bethesda games/managers are unsatisfied, and C# installer scripts are never executed. Packages with only required components can finish without opening the wizard.

`FomodMaterializer` copies resolved entries into independent staging and preserves the declared destination root. Higher `priority` entries overwrite lower ones; equal priorities use the original XML file order independently of alphabetical display order. Unsafe paths, directory links and missing payloads are rejected. Source archives/folders and existing installed packages remain unchanged; failure or cancellation removes only the new staging directory. Image previews retain aspect ratio, decode to at most 480 pixels on either side without upscaling, and do not keep source files open.

Folder installation is available through Add mod folder and folder drag-and-drop in an existing profile. Plain folders still connect directly. Profile creation and scanning expect already prepared mod folders and do not run FOMOD.

### Ordering, MO2 and conflicts

Grouped movement preserves the relative order of selected mods. The UI supports drag and drop plus move-to-start and move-to-end commands.

The MO2 transfer wizard accepts a Mod Organizer 2 root, an MO2 profile directory, or `modlist.txt`. The last successfully selected source is saved and loaded when the wizard is opened again; MO2 installations are not scanned automatically. It reads `ModOrganizer.ini`, supports standard and relative paths, and discovers `profiles`, `mods`, the base game, and `overwrite` without writing to any source directory.

The preview matches `modlist.txt` entries to physical directories, can show only missing and ambiguous matches, and lets the user select an individual folder for a missing mod. After all ambiguities are resolved, it transfers enabled state and converts MO2 order to the launcher's lower-is-higher priority rule. MO2 separators are persisted in `ModEntry.GroupName` and do not participate in the layer plan. A non-empty `overwrite` directory can be connected through `ModProfile.Mo2OverwritePath` as a separate layer after regular mods; it is hidden from the user-facing mod list and can be disconnected in profile settings. The user can select Workspace or USVFS, with USVFS selected by default. The executable is selected only through the existing detection over actual layers; MO2 launch arguments are not copied automatically.

Profile creation is transactional with respect to settings: the profile is first added in memory and then explicitly saved through the atomic settings store. On failure it is removed, the previous selection is restored, and the wizard remains open. Saves and `user.ltx` are not copied in the current version.

The additional **Apply only modlist.txt** command preserves the previous behavior: it matches entries only to mods already present in a profile and changes their state and order.

Conflict analysis indexes `relative path -> providing mods` and classifies every enabled mod as conflict-free, overwriting earlier mods, overwritten by later mods, mixed, or fully redundant. The detail view shows winning, losing, and unique files; the final tree shows the effective provider of every path.

An individual conflicting file can be excluded only in the current profile without changing its source directory. USVFS maps the previous effective provider back onto that path after directory mappings. Unique files cannot be excluded because a normal USVFS mapping cannot hide them correctly.

## 13. AP-PRO modification browser

The browser reads the public Shadow of Chernobyl, Clear Sky, and Call of Pripyat categories. It does not download or install modifications.

Network behavior is deliberately conservative:

- honest `User-Agent: StalkerModLauncher/<version>` with a repository link;
- sequential page loading with a short delay;
- no more than four simultaneous cover-image downloads;
- one retry after `429 Too Many Requests`, honoring `Retry-After` up to 30 seconds;
- cancellation of an old category load when the user switches categories;
- an in-memory cache lasting about 10 minutes;
- lazy image decoding.
- a 4 MiB limit for catalog HTML and an 8 MiB limit for each cover image, enforced while streaming even when the server omits `Content-Length`.

Search filters loaded titles and continues to include later pages. The empty-result message appears only after the category load has finished.

Catalog pages are parsed as an HTML5 DOM rather than with regular expressions. The browser remains dependent on AP-PRO availability and on the semantic classes and attributes used by the site.

## 14. Additional features

- Screenshot discovery finds PNG, JPG, and BMP files in profile and standalone data locations.
- Clipboard copying releases the full-size image after transfer instead of keeping it in memory unnecessarily.
- Discord Rich Presence publishes profile and launch state only when the user enables the option.
- Update checking runs manually or automatically on startup, with optional system notifications. Settings download the main Standalone package, verify its archive checksum and contents, then close, replace and restart the launcher after confirmation. The archive is saved beside the executable; staging, updater and rollback directories use `Data\CordonModLauncher\Temp`. Installation is blocked during game sessions and build/mod-install operations; existing Data and game/profile sources are preserved.
- Launcher language can follow the system or be selected explicitly as Russian or English.
- UI sounds reuse embedded OGG decoders instead of creating a new decoder on every click.
- Child-window navigation is kept outside the main window so its code can focus on display and user actions.

## 15. Project structure

```text
src/StalkerModLauncher/
  Models/          persisted data and final launch parameters
  ViewModels/      WPF state and commands
  Views/           windows and reusable controls
  Themes/          palette and styles
  Services/        launch, workspace, USVFS, diagnostics, AP-PRO
  Infrastructure/  MVVM base types and commands

native/
  StalkerModLauncher.UsvfsX86Host/

research/
  usvfs-poc/
  usvfs-managed-poc/

tests/StalkerModLauncher.Tests/
```

At startup, shared services register Workspace and direct standalone launch, plus USVFS when its runtime is available. The development USVFS override remains for isolated tests.

The UI follows MVVM without an external dependency-injection container. Main-screen logic is divided by user scenario, and major areas of the window are separate controls.

The classic and PDA interfaces share the same data model and commands. PDA mode has two visual themes, PDA UI and PDA UI 2; both reuse the same views, data, and commands. In PDA mode, settings, profile status, the catalog, log, screenshots, and the profile creation wizard are hosted inside one shell; only the true fullscreen screenshot viewer opens a separate monitor-sized window. Errors are shown inside the shell while retaining the standard system error sound; Classic UI uses modal system dialogs.

## 16. Build, tests, and release packaging

.NET 8 SDK is required for development:

```powershell
dotnet build .\StalkerModLauncher.sln -c Release
dotnet test .\StalkerModLauncher.sln -c Release
dotnet run --project .\src\StalkerModLauncher\StalkerModLauncher.csproj
```

NuGet dependencies are pinned by per-project lock files. Built-in .NET analyzers and warnings-as-errors are configured in `Directory.Build.props` and run during every build. GitHub Actions restores in locked mode, verifies formatting and repository guards, builds Release, runs all tests, and uploads Cobertura coverage on every push to `main` and every pull request.

The current UI tests have a process-isolation limitation: `FomodUiTests` creates and shuts down a WPF `Application`, which can interfere with other UI classes in the same test host. For a repeatable diagnostic run, execute the remaining suite and this class in separate processes; do not run the two commands concurrently:

```powershell
dotnet test .\StalkerModLauncher.sln -c Release --no-restore --filter "FullyQualifiedName!~FomodUiTests" -- xUnit.ParallelizeTestCollections=false
dotnet test .\StalkerModLauncher.sln -c Release --no-build --no-restore --filter "FullyQualifiedName~FomodUiTests"
```

Complete release packaging:

Before packaging, set `Version` and `InformationalVersion` in the application project to the intended release number and set `FileVersion`/`AssemblyVersion` to its four-part form. Commit all release changes: `Build-Release.ps1` rejects a dirty working tree, including untracked files. Its optional `-Version` must match the project version; it does not override it.

```powershell
.\scripts\Build-Release.ps1
```

The script reads the version from the project file and verifies formatting, the Release build, all unit tests, and the native x64/x86 USVFS overlay before packaging. Both smoke scenarios verify a short-lived launcher, its child process, and a changed mod file across five consecutive sessions.

To run these checks without creating archives, use `.\scripts\Verify-Release.ps1`, optionally with `-ExpectedVersion` to require a specific project version. Release packages are written to `publish\release\v<version>`; `publish\usvfs` is a separate test build. Archive creation and verification are still required before publishing a release.

The full local stress test is started with `.\scripts\Test-UsvfsStress.ps1`. By default it performs 50 consecutive x64 and x86 sessions while changing overlay contents between launches.

The script creates the main FULL Standalone package, `CORDON-v<version>-win-x64.zip`: `CORDON.exe` with the bundled .NET Runtime, the official x64/x86 USVFS runtime, x86 host, LICENSE.txt and THIRD-PARTY-NOTICES.txt. PDB, JSON, Markdown and intermediate files are excluded. The launcher is published once; the compatibility archive `CORDON-v<version>-win-x64-standalone.zip` reuses that binary as `CORDON-Standalone.exe` for old standalone updaters. No archive with the legacy USVFS runtime is created. Main runtime provenance and binary hashes are verified before packaging. **Download and install** retrieves this same package. The previous runtime is available only for development through `Build-Usvfs.ps1 -LegacyUsvfs`.

Before packaging, USVFS sources are checked against their pinned revision and tracked patches; `scripts\Prepare-UsvfsSource.ps1` prepares that state (`-LegacyUsvfs` for the previous runtime). Existing checkouts are never reset. Names, paths and versions of the four components are checked against the selected manifest. The main build saves `runtime/build-info.json` with its revision, patch hashes and binary hashes; packaging checks it against the current files. Hashes are not pinned across different compilers or SDKs. Every package contains a `checksums.txt`, and the release directory contains another checksum file for ZIP archives. After packaging, ZIPs are extracted to a temporary directory and compared completely with their prepared packages, including EXE version, source commit and absence of unexpected files.

USVFS publish:

```powershell
.\scripts\Build-UsvfsDependencies.ps1
.\scripts\Build-Usvfs.ps1
```

`Build-UsvfsDependencies.ps1` reproducibly prepares the main USVFS source, builds the x64/x86 runtime, x86 host and both x86 smoke-process executables, runs the native correctness suites through `Test-UsvfsNative.ps1` and x64/x86 smoke tests, then saves the runtime and build record. For a clean clone, pass `-BootstrapUsvfs`; Visual Studio 2022 Build Tools with MSVC v143 for x64/x86 C++, CMake, Git, an ASCII TEMP path and `VCPKG_ROOT` are required. The script forces vcpkg to use VS 2022 and temporarily maps the repository root to a free drive letter. The previous runtime is not built by default; select it explicitly with `-LegacyUsvfs`.

Run `Test-UsvfsNative.ps1` and `Test-UsvfsRuntime.ps1` sequentially. Upstream uses the same shared log queue across VFS instances; overlapping tests can disrupt proxy initialization. Both scripts reject a concurrent test process through a shared mutex. The dependency build already runs these checks in sequence.

Native listing tests probe which directory information classes the running kernel supports. Successful-listing comparisons use those classes; native-record comparisons for unavailable classes report a skip, while synthetic record tests still cover every format. Buffer rejection and unavailable-class tests compare both native entry points, including their status blocks and preservation of an active virtual scan. The runtime probes the four newer classes once on independent system-directory handles and forwards unavailable classes to the original entry point. The probe avoids compiler TLS guards so it also works on custom engine threads without a static TLS vector. Forwarded queries omit optional debug logging because the logger registry requires static TLS. The TLS regression test also uses an unsupported class through both entry points, so it exercises forwarding on newer Windows versions too.

After changing Visual Studio or vcpkg, use `-CleanUsvfsBuild`: it removes only `vsbuild64` and `vsbuild32` in the selected checkout (`.external\usvfs-pr99` by default, `.external\usvfs` with `-LegacyUsvfs`) before configuring again.

Use `.\scripts\Build-Usvfs.ps1` to publish a launcher with the validated main runtime to `publish\usvfs`; prepare its native files with `Build-UsvfsDependencies.ps1` first. The `-LegacyUsvfs` flag selects the previous runtime and a separate `publish\usvfs-legacy` directory. Publishing does not compile the native runtime itself. Both variants run x64/x86 smoke tests against the selected runtime. Normal publishing refreshes application files while preserving the complete existing `Data` subtree. `-CleanPublishRoot` refuses to delete publish if it contains a Data directory. Rebuilding the same release version similarly refuses to recreate release/staging output containing user Data. Permanent backups should still live outside build outputs; the built-in updater also preserves Data. Compiled third-party binaries are not stored in Git.

The `.github\workflows\usvfs.yml` workflow repeats the complete build and smoke test on Windows 2022 when USVFS, the native helper, or related scripts change. Failed native suites print their stdout and stderr in the job log. Once the native test directory has been created, CI uploads its `.log` and XML files as `usvfs-native-test-diagnostics`, including on failure, and retains the artifact for 14 days.

## 17. Known limitations

The main runtime pins the validated PR #99 revision `fe9f9861c90a3b09e88e1a7622e1a999e38786dd` with four tracked patches: `scripts\patches\usvfs-pr101-thread-event-leak.patch` (PR #101: removes `boost::thread_specific_ptr` from the hook barrier and `HookStack`, fixing per-thread Event handle leaks on exit), `scripts\patches\usvfs-pr93-arm64-rsp-alignment.patch` (PR #93: normalizes 16-byte `RSP` alignment in the x64 injection stub for Windows ARM64 / FEX emulation), `scripts\patches\usvfs-pr99-tests.patch` (delayimp linking, kernel directory-class probing, early-stop and 8.3-name tests, plus PR #103 and PR #98 regression tests), and `scripts\patches\usvfs-pr99-runtime.patch` (safe Win32 TLS teardown for `InternalIoScope`, per-volume unsupported directory-class caching without compiler TLS, PR #103 ancestor-based `NtQueryObject` naming for Wine/`subst`, and PR #98 missing-directory lookup caching with trailing-separator normalization). Sources live in `.external\usvfs-pr99`; its `runtime` directory contains four validated files and `build-info.json`. Revision `fe9f986` also adds wait-free `NtClose` handle-registry erasure (`HandleRegistry`), immediate physical scan-handle closing on `NtClose`, zero-byte read termination, null-pointer query forwarding, early source-scan stopping, and optional Google Benchmark builds. Known limitation: asynchronous directory enumeration sees only physical entries. The previous revision `57f1ea5e6ad13f7435a7af184748e6c1312c5637` with its MSVC patch is retained as legacy in `.external\usvfs`; the two checkouts are isolated.

- A standard profile uses its configured backend. Switch the profile to Workspace explicitly if a build is incompatible with USVFS.
- USVFS requires the Microsoft Visual C++ 2015-2022 Redistributable matching the target game's architecture.
- Bootstrap links across drives depend on Windows configuration.
- Absolute game and mod paths are not repaired automatically after folders are moved.
- A “Standalone build” profile cannot guarantee separate saves if the build itself writes to a shared external folder.
- Automatic EXE and mod-root detection cannot replace the instructions supplied by a specific mod author.
- The modification browser depends on AP-PRO availability and HTML structure.

- Writable-file protection covers known profile paths. Writing an existing unprotected mapped file can modify its source. USVFS may expose the stored copy of a protected file deleted in Workspace.
