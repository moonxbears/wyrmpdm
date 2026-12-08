# HackPDM (`wyrmpdm`) Architecture

High-level production architecture for the HackPDM desktop client, pure `.NET 10` core engine, and Odoo 16.0 `hackpdm` server addon. For a complete file-by-file catalog of **names, purposes, responsibilities, callers, and callees**, see [`CODEBASE_MAP.md`](CODEBASE_MAP.md).

---

## 1. System Topology & Solution Layout

```text
wyrmpdm/
├── Src/
│   ├── HackPDM.Core/         # Pure .NET 10 domain, Odoo JSON-RPC, Queries, Ops, PDM, SolidWorks, Graph, Credentials, Theming, Automation
│   ├── HackPDM/              # Uno Platform (net10.0-desktop) & WinUI 3 (net10.0-windows10.0.26100.0) desktop client
│   ├── HackPDM.SmokeTests/   # In-process smoke runner compiled into HackPDM when -p:EnableSmokeTests=true
│   └── HackPDM.Tests/        # xUnit suite (Core, Graph, Automation, live [OdooFact] tests, + 24 LinkedClient\ pure-C# UI rules/models)
├── Odoo/
│   ├── addons/hackpdm/       # Production Odoo 16.0.1.2.0 server addon (17 concrete hp.* models, RBAC, guards, cron, migrations)
│   ├── addons/hackpdm_test/  # Test-only addon helpers (NEVER deploy to production)
│   ├── deploy/               # Docker Compose prod stack, Caddy/nginx configs, backup/restore/healthcheck, release publisher
│   ├── config/               # Production odoo.conf.example
│   └── ci/                   # CI Odoo 16.0 image (Dockerfile) and smoke data seeder
├── tests/e2e/                # Opaque-box Python 3.10+ stdlib E2E test harness (Odoo security + Desktop UI/PDM/perf)
├── installer/                # Windows Inno Setup 6.3+ script (HackPDM.iss)
└── packaging/linux/          # Linux .desktop entry and installer script
```

```mermaid
flowchart LR
    UI["Desktop Client - Src/HackPDM (Uno Skia / WinUI 3)"] -->|"AppComposition / Queries / Services"| Core["Core Engine - Src/HackPDM.Core (.NET 10)"]
    Core -->|"HTTPS JSON-RPC (/jsonrpc)"| Proxy["TLS Reverse Proxy (Caddy / nginx)"]
    Proxy -->|"127.0.0.1:8069"| Odoo["Odoo 16.0 Server (Odoo/addons/hackpdm)"]
    Odoo --> PG[("PostgreSQL 15 Metadata & ACLs")]
    Odoo --> FS[("Odoo Filestore Attachments & Upload Spools")]
    Core <-->|"OS Keychain / DPAPI"| Creds["Credential Stores (Win32 / SecretService / Keychain)"]
    Core <-->|"SwFileReader / SWDocMgr COM"| CAD["Local Vault (PWA) & SolidWorks Files"]
    UI <-->|"NDJSON Pipe / Unix Socket"| Auto["Automation Bridge (87 Commands)"]
    UI -->|"HTTPS + SHA-256"| Updates["GitHub Releases or Internal Share"]
```

### Dependency Direction & Testability Contract
1. **`HackPDM.Core`** targets `net10.0` (C# 14) with **zero UI dependencies** (no `Microsoft.UI.Xaml`, Uno, or `CommunityToolkit.Mvvm`). All RPC transport, hashing, local file watching, query/operation pipelines, SolidWorks compound-file parsing, credential management, theming models, Sugiyama graph layout/rasterization, and the automation bridge server run headlessly and are unit-tested directly in `HackPDM.Tests`.
2. **`HackPDM`** references `HackPDM.Core` and wires singleton/factory services in [`AppComposition`](Src/HackPDM/AppComposition.cs). Every feature area follows a strict three-tier split:
   - **Pure-C# Rules & Models (`LinkedClient`)** — `24` WinUI-free modules compiled directly into [`Src/HackPDM.Tests/HackPDM.Tests.csproj`](Src/HackPDM.Tests/HackPDM.Tests.csproj) via `<Compile Include="..\HackPDM\..." Link="LinkedClient\..." />` so UI state machines, layout math, selection rules, and validation are unit-tested headlessly:
     - `Storage/AppSettingsBackend.cs`, `Windowing/WindowPresetRules.cs`, `Dialogs/DialogRules.cs`, `Themes/ThemeRules.cs`, `Graph/GraphViewRules.cs`
     - `Login/ProfileStatusRules.cs`, `Login/UpdateRules.cs`, `Settings/OdooFileTypeRules.cs`, `Settings/HackSettingsRules.cs`, `Settings/OdooSettingsRules.cs`
     - `Controls/TreeBranchGeometry.cs`, `Controls/EntrySelectionRules.cs`
     - `FileManager/LayoutRules.cs`, `ColumnRules.cs`, `SelectionRules.cs`, `FolderBadgeRules.cs`, `TreeRules.cs`, `WatcherRules.cs`, `EntryListRules.cs`, `ActionRules.cs`
     - `Status/LogDrainBuffer.cs`, `Status/TransferProgressModel.cs`, `Search/SearchRules.cs`, `Automation/ViewModelRules.cs`
   - **MVVM ViewModels (`*ViewModel.cs`)** — `ObservableObject` / `OperationLockedViewModelBase` state, `[RelayCommand]` entry points, and cancellation via `CtsHelper`.
   - **Views, Controls & Windowing (`*.xaml.cs`, `Controls/`, `Windowing/`, `Infrastructure/`)** — WinUI visual tree management, splitter/docking orchestration, dispatcher-sliced rendering, and modal dialogs.

---

## 2. Subsystem Architecture

### Desktop Client (`Src/HackPDM/`)
Actual feature directories: `Assets`, `Automation`, `Controls`, `Dialogs`, `FileManager`, `Graph`, `Infrastructure`, `Login`, `Platforms`, `Properties`, `Search`, `Settings`, `Shell`, `Status`, `Storage`, `Styles`, `Themes`, `Windowing`.

- **Entry, Startup & Lifecycle (`Platforms/Desktop/Program.cs`, `App.xaml.cs`, `AppComposition.cs`, `MainWindow.xaml.cs`, `Shell/`):**
  - On non-Windows desktop (`#if !WINDOWS`), `Program.Main` configures `HACKPDM_X11_RENDERER` (defaulting to `software` to avoid GPU/driver crashes in Uno 6.7; supports `opengl` and `vulkan`) and boots `UnoPlatformHostBuilder`.
  - `HackApp()` begins `AppSettingsStore.StartPreload()`, registers crash handlers (`HackLogger.WriteCrashDump`), and applies baseline startup Material resources.
  - `HackApp.OnLaunched` awaits `AppSettingsStore.EnsureLoadedAsync()`, applies saved theme & accessibility (`ApplySavedThemeAndAccessibility`), initializes `AppComposition.InitializeDefaults()`, applies the saved startup window preset (`WindowHelper.ApplyMainWindowStartupState`), mounts `HomeView` into `MainWindow.ContentFrame`, attaches `AppComposition.Theme`, and **then** calls `Window.Activate()` + `WindowHelper.FinishActivation` — preventing startup flash and post-show window jumps. `AutomationHost.Initialize(Window)` defers starting the bridge until after first frame / `HomeView.Loaded`; `SmokeTestRunner` runs when `-p:EnableSmokeTests=true`.
  - Shutdown (`MainWindow_Closing`, `Window_Closed`, `ShutdownForUpdateAsync`) waits/cleans up active commits safely, captures tracked window/workspace layouts, flushes `UIStorage` and `HackLogger`, disposes `LocalFileWatcher`, and stops `AutomationHost` without blocking the UI thread.
- **File Manager (`Src/HackPDM/FileManager/`):**
  - `HackFileManagerView` is split across focused partials (`HackFileManagerView.xaml.cs`, `.EntryList.cs`, `.Layout.cs`, `.Tree.cs`), paired with `HackFileManagerViewModel` partials (`.cs`, `.Commands.cs`, `.Inspector.cs`, `.Watcher.cs`) and pure `LinkedClient` rule modules (`ActionRules`, `ColumnRules`, `EntryListRules`, `FolderBadgeRules`, `LayoutRules`, `SelectionRules`, `TreeRules`, `WatcherRules`).
  - **Lazy visual tree (`x:Load`):** `OdooEntryList` (`IsFlatTableLoaded`), `GroupedEntryContainer` (`IsGroupedListLoaded`), `ChangesTabContent` (`IsChangesTabLoaded`), and the inspector `VersionTabs`/`PreviewWell` (`IsInspectorLoaded`) remain unloaded until actually shown.
  - **Inspector memoization & RPC gating:** `EntryDetailStore` caches loaded detail tabs per `(Id, LatestId, FullName)` entry key (`IsTabLoaded`), avoiding repeat RPCs when switching tabs on the same entry; `HackFileManagerViewModel.SetInspectorVisibility` gates detail and preview RPCs while Details or Preview panes are collapsed (keeping Preview active while `PipWindow` is open) and fetches lazily when revealed.
- **Reusable Controls (`Src/HackPDM/Controls/`):**
  - `FolderTreeView` + `TreeData` (`DirectoryTreeBuilder.BuildSlicedAsync`) + `TreeBranchGuides` (`TreeBranchGeometry`) for sliced folder tree construction and continuous indent guide lines.
  - `EntryTableView` (`EntrySelectionRules`), `EntryListGrouping`, `EntryDetailStore`, `EntryDetailTabs`, `DetailCellTemplates`, `PaneSplitter`, and `RowSizing` — including theme-aware alternating row tinting (`UseAlternatingRowColors`, `TableViewRowBackgroundAlternate`) across flat tables, detail tables, and grouped lists.
- **Status (`Src/HackPDM/Status/`):**
  - `LogDrainBuffer` (`LinkedClient`) maintains a sequence-ordered dual queue that caps/coalesces `PROCESSING` bursts (`IncrementalBatchCap = 10`) on `75ms` incremental UI flushes and drains all remaining priority logs in a single pass (`drainAllPriority: true`) on operation completion.
  - `TransferProgressModel` (`LinkedClient`) provides operation-token-isolated progress, EMA ETA, Mbps, and `BeginOuterScope`/`EndOuterScope` auto-close gating; `StatusWindowReporter` (`IOperationReporter`), `StatusDialogViewModel`, and `StatusDialogView` (deferring `FullStatusRoot` via `x:Load="{x:Bind IsFullMode}"` until full mode opens).
- **Search, Graph, Login, Settings, Themes & Storage:**
  - `Search/`: `SearchRules` (`LinkedClient`), `SearchOdooViewModel` (concurrent superseding `SearchAsync` via `[RelayCommand(AllowConcurrentExecutions = true)]` + `CtsHelper.Replace`), `SearchOdooView` (phased `x:Load` regions, input auto-focus, survives dock/detach reparenting).
  - `Graph/`: `GraphViewRules` (`LinkedClient`), `DependencyGraphViewModel`, `DependencyGraphView`, `NodeGraphView` (background `LinkRaster` rasterization with `40ms` debounce that defers `UpdateLitLinks()` until after pan/zoom settle, time-sliced node realization with `4ms` budget, and overview rendering above `MaxDetailedNodes` = `150` Windows / `60` non-Windows).
  - `Login/` & `Settings/`: `ProfileManagerViewModel` (with `CancelOperationCommand` for cancellable Login / Test Connection), `ProfileStatusRules`, `HackUpdater`, `UpdateRules`, `ConfigurationView`, `OdooSettingsViewModel`/`OdooSettingsRules`, `HackSettingsViewModel`/`HackSettingsRules`, `OdooFileTypeManagerViewModel`/`OdooFileTypeRules`, `StatusSettingsViewModel`, `AboutUpdatesViewModel`, `AccessibilitySettingsView`, `ApplicationSettingsView`.
  - `Themes/` & `Storage/`: `ThemeService` (dedicated `BranchLinesChanged` event to toggle tree guides without a full theme pass, `30ms` coalesced live color-picker drags, low-priority binding prewarm), `ThemeRules`, `ThemeEditorViewModel`; `AppSettingsStore` + `AppSettingsBackend` (`LinkedClient`, `250ms` trailing debounce, UI-thread snapshot serialization, monotonic sequence guards, atomic writes).
  - `Dialogs/`, `Infrastructure/`, `Windowing/`, `Automation/`: `DialogService`/`DialogRules`/`FilePickerService`, `UiDispatcher`/`OperationViewModel`/`PreviewImageLoader`/`AccessibilityService`/`Converters`, `WindowHelper`/`WindowPresetRules`/`WindowStateTracker`/`PipWindow`/`X11WindowInterop`, `AutomationHost`/`UiAutomationCommands*`/`UiInspector`/`UiThread`/`ViewModelAutomation`/`ViewModelRules`.

### Core Library (`Src/HackPDM.Core/`)
Actual directories: `Automation`, `Configuration`, `Credentials`, `Graph`, `Odoo` (`Models/`), `Ops`, `Pdm`, `Queries`, `Services`, `SolidWorks` (`Format/`), `Theming`, `lib`.

- **Odoo JSON-RPC (`HackPDM.Core.Odoo`):**
  - `OdooEndpoint` normalizes host/port/scheme and blocks plain HTTP to non-loopback servers unless explicitly allowed (`InsecureReason`).
  - `OdooTransport` + `OdooRpc` dispatch `/jsonrpc` (`common.*`, `object.execute`) using pooled request buffers (`PooledBufferWriter` / `PooledJsonContent`), **zero-`Clone()` streaming response parsing** (`SendJsonAsync<TResult>` parses directly from the live `JsonDocument` via `OdooTransport.ParseRpcResult`), direct base64 streaming for `ReadOnlyMemory<byte>` chunks (`Utf8JsonWriter.WriteBase64StringValue`), and up to 3 automatic retries on transient transport errors for `16` `IdempotentObjectMethods` plus `common.version`.
  - `OdooDefaults` maintains `OdooConnectionSettings` and `OdooLookupCache` (`HpTypes`, `HpCategories`, `HpProperties`, `HpEntryNameFilters`, `HpSettings`, `MyNode`, `HpDirectoryRoot`). Typed zero-reflection `HpRecord<TSelf>` / `OdooFieldMap<T>` / `Repository<T>` models cover `HpDirectory`, `HpEntry`, `HpVersion`, `HpVersionProperty`, `HpPDMCommit`, `HpRecordStaged`, `HpVersionRelationship`, `IrAttachment`, `HpCategory`, `HpEntryNameFilter`, `HpNode`, `HpProperty`, `HpSetting`, `HpType`, `HpUser`, `RemoteEntryDto`, and `SubdirectoryDto`.
- **Read-Side Queries (`HackPDM.Core.Queries`):**
  - `QueryTree` (`IQueryTree`) loads and merges the remote `hp.directory` tree with local vault folders.
  - `QueryEntryList` (`IQueryEntryList`) loads vault folders in parallel with local directory scans, matches files directly via `Path.Combine` (with lazy case-insensitive fallback), skips disk hashing via `TryFastChecksum` when remote status/size makes hashing unnecessary, and caches `(Length, LastWriteUtcTicks) -> SHA-1` in a bounded `_checksumCache` (up to `10,000` entries).
  - `QueryEntryDetails` (`IQueryEntryDetails`) loads entry inspector tabs using narrowed field projections (`HistoryIncludedFields`, `VersionInfoIncludedFields` — never fetching binary `file_contents` or `preview_image` blobs) and a single-RPC dotted `related_browse("version_ids.version_property_ids")` for Properties.
  - `QuerySearch` (`IQuerySearch`) executes Odoo/local vault searches; `QueryDependencies` expands recursive version/entry dependency closures and chunked entry lookups.
- **State-Changing Operations (`HackPDM.Core.Ops`):**
  - `OpRunner` (`IOp<TReq, TPlan, TOutcome, TRes>`, `OpContext`, `OpRunOptions`) standardizes operation locking, pause/resume wiring, cancellation linking, watcher suspension, and rollback across `OpCheckout` (batched `checkout_entry` up to `CheckoutBatchSize = 500` with parallel per-entry fallback), `OpCommit`, `OpCommitStaging` (single-open SolidWorks metadata + combined `MultiCreateAsync` for relationships & properties), `OpDownload`, `OpDownloadResume` (`DownloadResumeState`, `DownloadCheckpointTracker`), and `OpDelete`.
- **PDM Primitives & Services (`HackPDM.Core.Pdm`, `HackPDM.Core.Services`):**
  - `PwaPaths` enforces segment-level symlink/`ReparsePoint` containment below the canonicalized vault root (`IsInside`, `ResolveVaultPath`).
  - `DirectoryNode`, `HackFile`, `Checksums`, `EntryStatusResolver`, `LocalFileWriter`, `ContentTransfer` (`ArrayPool<byte>` + `ReadOnlyMemory<byte>` streaming chunks for `hp.upload` / `read_contents`), `TransferThrottle` (`TransferRateTracker`, RAM-aware adaptive batch/chunk sizing), `VersionFileService` (`DeltaProgressCoalescer`, `FileContentsOnlyFields` fast path when `HasDownloadMetadata` is already present), `DependencyScanner` (shared `ScanContext` caches), and `ClientUpdate`.
  - Services: `PdmWorkflowService` (`IPdmWorkflowService`), `EntryFileService` (`IEntryFileService`), `LoginSession` (concrete sealed class), `FileManagerState`, `LocalFileWatcher` (`ILocalFileWatcher`), `IOperationReporter`, `OperationPauseController`, `PdmOperationLock`, `ObservableRingBuffer`, `ProfileStore`, `RowModels`.
- **SolidWorks, Graph, Credentials, Configuration, Theming & Automation:**
  - `HackPDM.Core.SolidWorks`: `ISwDocumentReader` implemented by cross-platform `SwFileReader` (`Format/ConfigHeaderReader`, `OlePropertySet`, `SwStreamStore` — single-open `OpenStore` for preview + deps + properties) and Windows COM `SWDocMgr`, plus `SwReferenceResolver` (shared across commit staging workers).
  - `HackPDM.Core.Graph`: `DependencyGraphLoader` -> Sugiyama pipeline (`GraphLayout`, `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphFilter`) -> `LinkPath` / `LinkRaster` (rents coverage buffers from `ArrayPool<byte>.Shared` and culls off-screen straight/curved segments).
  - `HackPDM.Core.Credentials`: `CrossPlatformCredentialManager` (`WindowsCredentialStore`, `SecretServiceStore`, `MacKeychainStore`) with user-only DPAPI/`0600` file fallback (`HACKPDM_CREDENTIAL_STORE=file`).
  - `HackPDM.Core.Configuration` & `HackPDM.Core.Theming`: `AppDataPaths`, `JsonFileSettingsProvider`, `AtomicFileStore`, `HackDefaults`, `UiSettings`, `HackLogger` (`LogRedactor`), plus `MaterialRoles`, `ThemePresets`, `ThemeSettings`.
  - `HackPDM.Core.Automation`: `AutomationBridgeServer`, `AutomationRegistry`, `AutomationEventHub`, `SchemaBuilder`, `CoreAutomationCommands*`, `PngEncoder` — exposing `87` total commands (`4` built-ins + `51` core + `32` UI) over local NDJSON JSON-RPC 2.0. See [`docs/AUTOMATION.md`](docs/AUTOMATION.md).

### Odoo 16.0 Backend (`Odoo/addons/hackpdm/`)
- **Core Vault & Metadata Models (17 concrete models):**
  - `hp.directory` (`hp_directory.py`): Hierarchical `_parent_store` tree with case-insensitive `(parent_id, lower(name))` unique index (`hp_directory_parent_name_ci_uniq`), Windows-safe segment validation, recursive SQL soft-delete cascade (`_cascade_soft_delete_subdirs`), single-query `_parent_store` `get_children_directories_by_id` (`child_of` + `read(["name", "parent_id"], load=None)` assembled in memory), and `last_available_directory` / `get_entries` / `get_all_entry_ids` RPCs.
  - `hp.entry` (`hp_entry.py`) & `hp.entry.name.filter`: Logical file entries with CI unique `(dir_id, lower(name))` and functional `hp_entry_windows_complete_name_ci_idx`, `latest_version_id`, writable related checkout fields, `hp.entry.name.filter` regex enforcement, cycle-safe `_has_deleted_directory()` guard, and admin-only `permanent_delete()`.
  - `hp.version` (`hp_version.py`): Immutable file snapshots (`_IMMUTABLE_VERSION_FIELDS`) with `FOR UPDATE` locking + `write_date` MVCC touch on `create`, composite indexes (`hp_version_rel_parent_child_idx`, `hp_version_rel_child_parent_idx`) on `hp_version_relationship`, preview image validation (`<= 4 MiB`, PNG/JPEG/GIF/BMP/WebP), **batched** `checkout_entry(version_id, node)` accepting `int | list[int]`, recursive dependency CTEs, `read_contents`, and admin `cleanup_filestore()`.
  - `hp.entry` extension (`hp_dependency_graph.py`): `dependency_graph(entry_ids, direction="children", max_depth=50, max_nodes=2000)` with level-interleaved bidirectional BFS.
  - `hp.property` & `hp.version.property`, `hp.category` & `hp.category.property`, `hp.type`, `hp.node`, `hp.settings`, `hp.release`, `hp.release.version.rel`, `hp.release.review` (`reviewer_decision()`).
- **RBAC & Security Guards (`security/`, `models/hp_guard.py`, `models/hp_common_model.py`, `models/res_users.py`):**
  - Cumulative groups (`hackpdm_groups.xml`): `group_pdm_viewer` -> `group_pdm_user` -> `group_pdm_admin` (implied by `base.group_system`).
  - Record rules (`hackpdm_rules.xml`) isolate `hp.record.staged`, `hp.upload`, and `hp.pdm.commit` rows to their owner for non-admins; `hp.admin.only` (`hp_guard.py`) enforces admin-only writes in Python across catalog and release models.
  - `hp.domain.guard` (inherited by all `hp.*` models via `hp.common.model` or directly on `hp.upload` and `hp.settings`) + `ResUsersDomainGuard` (`res.users`) guard `_search`, `read_group`, `_read_group_raw`, `_name_search`, `smart_read`, `fast_read`, dotted `related_browse`, and cross-user `res.users.read()`.
- **Staged Uploads, Commits, Cron & Migrations:**
  - `hp.upload` (`hp_upload.py`): Streams chunks up to `MAX_CHUNK_BYTES = 8 MiB` into `<filestore>/hackpdm_uploads/<id>-<token>` (`MAX_FILE_BYTES = 2^31 - 1`), verifies size + SHA-1 in `upload_finish` (resetting `received = 0` on mismatch), locks rows `FOR UPDATE` in `_committable`, and defers spool removal to `cr.postcommit`.
  - `hp.pdm.commit` + `hp.record.staged`: Stages vault creations (`_STAGEABLE`), validates commit ownership and `restrict_properties`, re-raises PostgreSQL `40001`/`40P01`/`55P03` concurrency errors for Odoo worker retry, and returns `records.read(_COMMIT_READ_FIELDS)` from `start_commit`.
  - Hooks/Cron/Migrations: `post_init_hook` seeds root `hp.directory`; `data/hp_upload_cron.xml` runs `hp.upload._gc_uploads()` daily (`FOR UPDATE SKIP LOCKED` + post-commit unlink); `migrations/16.0.1.1.0` and `16.0.1.2.0` handle checkout-column and RBAC upgrades.

---

## 3. Core Execution Flows

1. **Startup, Login & Version Gate:**
   `HackApp()` starts `AppSettingsStore.StartPreload()` -> `OnLaunched` awaits preload, applies saved theme/accessibility and window preset, mounts `HomeView`, attaches `ThemeService`, and activates `MainWindow` -> `ProfileManagerViewModel.LoginAsync` (cancellable via `CancelOperationCommand`) -> `LoginSession` authenticates over `OdooRpc` -> `OdooDefaults` warms lookup caches -> `HackUpdater.EnsureUpdatedAsync` enforces `hp.settings.client_version` and prompts for `client_latest_version` (verifying SHA-256 via `ClientUpdate.DownloadInstallerAsync` before launching).
2. **Vault Browse, Status Resolution & Inspector:**
   `HackFileManagerViewModel` -> `QueryTree` merges remote `hp.directory` tree (1-query `_parent_store`) with local vault directories -> `TreeRules` builds immutable `TreePlanNode` off the UI thread -> `DirectoryTreeBuilder.BuildSlicedAsync` populates `FolderTreeView` -> `QueryEntryList` loads remote entries alongside local directory scans with `TryFastChecksum` + `_checksumCache` -> `EntryStatusResolver` computes `FileStatus` -> `LocalFileWatcher` + `WatcherRules` apply incremental row/badge deltas -> selecting an entry loads only visible inspector panes via `EntryDetailStore` (per-entry tab memoization + narrowed `QueryEntryDetails` RPCs).
3. **Check Out & Undo Check Out:**
   `HackFileManagerViewModel.Commands` -> `PdmWorkflowService.PlanCheckoutAsync` checks local modifications and optional dependencies -> `OpCheckout` batches checkouts (up to `500` per `hp.version.checkout_entry` RPC) or releases via `VersionFileService.ReleaseCheckoutsAsync` -> local read-only attributes update accordingly (default undo preserves writable local edits unless `revertLocalChanges` is requested).
4. **Commit (Staged + Chunked Streaming Upload):**
   `PdmWorkflowService.CommitAsync` -> `OpCommit` + `DependencyScanner` (shared `ScanContext` + `SwReferenceResolver`) + `ISwDocumentReader` (`SwFileReader.OpenStore` single-open metadata or `SWDocMgr`) extract SolidWorks references, custom properties, and thumbnails -> large files (`> 4 MiB`) stream `ReadOnlyMemory<byte>` chunks from `ArrayPool<byte>` via `ContentTransfer` to `hp.upload` -> `OpCommitStaging` stages `hp.record.staged` rows (combining relationships and properties in one `MultiCreateAsync`) -> `HpPDMCommit.ServerCommit` invokes `hp.pdm.commit.start_commit` (with idempotent outcome polling on transient failure) to create immutable `hp.version`s atomically and mark local files read-only.
5. **Get Latest & Resumable Download:**
   `PdmWorkflowService.GetLatestAsync` / `DownloadVersionsAsync` -> `OpDownload` expands transitive dependencies via `QueryDependencies`, persists checkpoints in `OpDownloadResume` (`DownloadCheckpointTracker` when `PersistDownloadResume` is enabled), adapts batch/chunk sizes via `TransferThrottle`, uses `VersionFileService` (`FileContentsOnlyFields` fast path for inline batches and `read_contents` streaming for large files), verifies SHA-1 checksums, writes safely inside `PwaPaths.Vault` via `LocalFileWriter`, and updates read-only flags.
6. **Dependency Graph:**
   `DependencyGraphViewModel` -> `DependencyGraphLoader` calls `hp.entry.dependency_graph` -> `GraphLayout` computes Sugiyama layers/crossings/coordinates/routes off the UI thread -> `NodeGraphView` renders pooled/culled `LinkRaster` bitmaps (debouncing pan/zoom redraws and `UpdateLitLinks()` at `40ms`) and time-sliced or overview node cards.
7. **Automation Bridge:**
   When `HACKPDM_AUTOMATION=1` (or `AutomationBridgeEnabled`), `AutomationHost` starts `AutomationBridgeServer` (deferred after first frame / `HomeView.Loaded`) on a `CurrentUserOnly` Named Pipe / Unix domain socket, writes `0600` discovery metadata to `<AppDataPaths.Data>/automation/bridge-<pid>.json`, authenticates clients via `initialize`, enforces `AutomationOptions.Policy` (`AutomationPolicy`: `ReadOnly`, `AllowDestructive`, `Denied`), and dispatches `87` registered built-in, core, and UI commands.

---

## 4. Threading, Performance & Platform Constraints

- **No blocking I/O on the UI thread:** Directory scans, `DirectoryNode` mutations (guarded by `_treeLock`), `TreeRules` tree planning, `LocalFileWatcher.Watch`, `PngEncoder.FromBgra`, `OdooFileTypeManagerViewModel.LoadFromCacheAsync`, `LinkRaster` rendering, and `GraphLayout` execute off the UI thread via `Task.Run`.
- **Time-sliced UI work & lazy XAML (`x:Load`):** `DirectoryTreeBuilder.BuildSlicedAsync` (`8ms` budget), `TreeBranchGuides` (`5ms` slice budget), `NodeGraphView` node realization (`4ms` slice budget), `EntryTableView.DrainCellRepairs`, grouped list slicing (`3ms` budget), and `HackFileManagerViewModel.LoadEntriesAsync` yield between small batches, while `x:Load` defers hidden panes/tabs (`OdooEntryList`, `GroupedEntryContainer`, `ChangesTabContent`, `VersionTabs`/`PreviewWell`, `FullStatusRoot`, and phased `SearchOdooView`/`ThemeEditorView` regions) so user input remains responsive.
- **Coalesced Dispatcher, Theme, Status & Settings Writes:**
  - ViewModels marshal updates through `UiDispatcher.RunOrPost` (resolving to `InlineUiDispatcher` in headless tests).
  - `AppSettingsBackend` coalesces UI config saves with a `250ms` trailing debounce (`UIStorage.SaveSafe()`), UI-thread snapshot serialization, monotonic sequence guards, and atomic writes (with immediate flush on deactivate/shutdown); `HackFileManagerViewModel` additionally debounces rapid layout/splitter changes (`300ms`).
  - `ThemeService` coalesces color-picker drags (`30ms`), prewarms theme dictionary bindings at low priority, and raises `BranchLinesChanged` separately so toggling tree guides does not recolor the app.
  - `StatusDialogViewModel` flushes incremental log/progress updates every `75ms` (`LogDrainBuffer` cap `10` for `PROCESSING`) and drains all remaining priority logs in one pass on operation completion.
- **Platform Differences:**
  - `SWDocMgr` COM interop and `GroupedEntryList.SelectRange(ItemIndexRange)` (`HackFileManagerView.EntryList.cs`) are `#if WINDOWS` only; Uno Desktop (`net10.0-desktop`) uses `SwFileReader` and `Items` batch selection fallback, and `NodeGraphView.MaxDetailedNodes` is `150` on Windows vs. `60` on non-Windows.
  - Linux desktop defaults to software rendering (`HACKPDM_X11_RENDERER=software`) to avoid Uno 6.7 / NVIDIA Vulkan and GLX crashes; `X11WindowInterop` synchronizes child render surface sizing with top-level X11 windows.
