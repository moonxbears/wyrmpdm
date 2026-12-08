# WyrmPDM / HackPDM Codebase Map

> Authoritative architectural reference mapping every tracked source, configuration, script, workflow, documentation, fixture, and test file across the WyrmPDM / HackPDM repository—documenting **Name**, **Purpose**, **Responsibilities**, **Callers**, and **Callees**.

---

## Table of Contents

1. [High-Level System Overview ("What Happens Where")](#1-high-level-system-overview-what-happens-where)
   - [Subsystem Boundary Table](#subsystem-boundary-table)
   - [System Architecture Diagram](#system-architecture-diagram)
2. [Key End-to-End Execution Flows](#2-key-end-to-end-execution-flows)
   - [2.1 App Startup & Login](#21-app-startup--login)
   - [2.2 Vault Browse & File Status Resolution](#22-vault-browse--file-status-resolution)
   - [2.3 Checkout & Un-checkout](#23-checkout--un-checkout)
   - [2.4 Commit / Staged Upload](#24-commit--staged-upload)
   - [2.5 Get Latest / Resumable Download](#25-get-latest--resumable-download)
   - [2.6 Delete & Restore](#26-delete--restore)
   - [2.7 Dependency Graph Load & Layout](#27-dependency-graph-load--layout)
   - [2.8 Client Auto-Update](#28-client-auto-update)
   - [2.9 Automation Bridge RPC](#29-automation-bridge-rpc)
3. [Desktop Client (`Src/HackPDM`)](#3-desktop-client-srchackpdm)
   - [3.1 Entry, Composition, Project & Manifests](#31-entry-composition-project--manifests)
   - [3.2 Shell (`Src/HackPDM/Shell/`)](#32-shell-srchackpdmshell)
   - [3.3 File Manager (`Src/HackPDM/FileManager/`)](#33-file-manager-srchackpdmfilemanager)
   - [3.4 Login & Updates (`Src/HackPDM/Login/`)](#34-login--updates-srchackpdmlogin)
   - [3.5 Search (`Src/HackPDM/Search/`)](#35-search-srchackpdmsearch)
   - [3.6 Dependency Graph UI (`Src/HackPDM/Graph/`)](#36-dependency-graph-ui-srchackpdmgraph)
   - [3.7 Settings (`Src/HackPDM/Settings/`)](#37-settings-srchackpdmsettings)
   - [3.8 Status & Progress (`Src/HackPDM/Status/`)](#38-status--progress-srchackpdmstatus)
   - [3.9 Themes (`Src/HackPDM/Themes/`)](#39-themes-srchackpdmthemes)
   - [3.10 UI Automation (`Src/HackPDM/Automation/`)](#310-ui-automation-srchackpdmautomation)
   - [3.11 Shared Controls (`Src/HackPDM/Controls/`)](#311-shared-controls-srchackpdmcontrols)
   - [3.12 Dialogs, Storage, Windowing & Infrastructure](#312-dialogs-storage-windowing--infrastructure)
   - [3.13 Styles & Bundled Assets (`Src/HackPDM/Styles/`, `Src/HackPDM/Assets/`)](#313-styles--bundled-assets-srchackpdmstyles-srchackpdmassets)
4. [Core Library (`Src/HackPDM.Core`)](#4-core-library-srchackpdmcore)
   - [4.1 Project Definition & Native Interop](#41-project-definition--native-interop)
   - [4.2 Core Automation (`Src/HackPDM.Core/Automation/`)](#42-core-automation-srchackpdmcoreautomation)
   - [4.3 Configuration & Logging (`Src/HackPDM.Core/Configuration/`)](#43-configuration--logging-srchackpdmcoreconfiguration)
   - [4.4 Cross-Platform Credentials (`Src/HackPDM.Core/Credentials/`)](#44-cross-platform-credentials-srchackpdmcorecredentials)
   - [4.5 Dependency Graph Engine (`Src/HackPDM.Core/Graph/`)](#45-dependency-graph-engine-srchackpdmcoregraph)
   - [4.6 Odoo Transport & Typed Models (`Src/HackPDM.Core/Odoo/`)](#46-odoo-transport--typed-models-srchackpdmcoreodoo)
   - [4.7 PDM Domain Engine (`Src/HackPDM.Core/Pdm/`)](#47-pdm-domain-engine-srchackpdmcorepdm)
   - [4.8 PDM Operations (`Src/HackPDM.Core/Ops/`)](#48-pdm-operations-srchackpdmcoreops)
   - [4.9 Read Queries (`Src/HackPDM.Core/Queries/`)](#49-read-queries-srchackpdmcorequeries)
   - [4.10 Application Services (`Src/HackPDM.Core/Services/`)](#410-application-services-srchackpdmcoreservices)
   - [4.11 SolidWorks Readers (`Src/HackPDM.Core/SolidWorks/`)](#411-solidworks-readers-srchackpdmcoresolidworks)
   - [4.12 Theming (`Src/HackPDM.Core/Theming/`)](#412-theming-srchackpdmcoretheming)
5. [Odoo 16.0 Backend (`Odoo/addons/hackpdm` & `Odoo/addons/hackpdm_test`)](#5-odoo-160-backend-odooaddonshackpdm--odooaddonshackpdm_test)
   - [5.1 Addon Bootstrap, Security, Views, Data & Migrations](#51-addon-bootstrap-security-views-data--migrations)
   - [5.2 Odoo Models (`Odoo/addons/hackpdm/models/`)](#52-odoo-models-odooaddonshackpdmmodels)
   - [5.3 Test-Only Addon (`Odoo/addons/hackpdm_test/`)](#53-test-only-addon-odooaddonshackpdm_test)
6. [Production Deployment, Packaging, Installer, CI/CD, Docs & Root Config](#6-production-deployment-packaging-installer-cicd-docs--root-config)
   - [6.1 Production Deployment, Reverse Proxies & Odoo Scripts (`Odoo/deploy/`, `Odoo/config/`, `Odoo/ci/`, `Odoo/*.sh`)](#61-production-deployment-reverse-proxies--odoo-scripts-odoodeploy-odooconfig-odooci-odoosh)
   - [6.2 Installer, Linux Packaging & GitHub Actions Workflows](#62-installer-linux-packaging--github-actions-workflows)
   - [6.3 Root Build, Workspace Config & Repository Documentation](#63-root-build-workspace-config--repository-documentation)
7. [Automated Test Suites](#7-automated-test-suites)
   - [7.1 Unit, Characterization, Compatibility, Client, Operations & Integration Tests (`Src/HackPDM.Tests/` & `support_files/`)](#71-unit-characterization-compatibility-client-operations--integration-tests-srchackpdmtests--support_files)
   - [7.2 Live Desktop Smoke Runner (`Src/HackPDM.SmokeTests/`)](#72-live-desktop-smoke-runner-srchackpdmsmoketests)
   - [7.3 Odoo Server Unit & Security Tests (`Odoo/addons/hackpdm/tests/`)](#73-odoo-server-unit--security-tests-odooaddonshackpdmtests)
   - [7.4 End-to-End Docker, Security & Client Suites (`tests/e2e/`)](#74-end-to-end-docker-security--client-suites-testse2e)
8. [Cross-Layer Dependency Matrix](#8-cross-layer-dependency-matrix)
   - [8.1 Desktop Client (`Src/HackPDM`) ↔ Core Library (`Src/HackPDM.Core`) & OS APIs](#81-desktop-client-srchackpdm--core-library-srchackpdmcore--os-apis)
   - [8.2 Core Library & Tooling ↔ Odoo 16.0 Backend (`Odoo/addons/hackpdm`)](#82-core-library--tooling--odoo-160-backend-odooaddonshackpdm)

---

## 1. High-Level System Overview ("What Happens Where")

WyrmPDM / HackPDM is a cross-platform engineering Product Data Management (PDM) suite built around an **Uno Platform (.NET 10 / WinUI 3 / Skia X11 / macOS)** desktop client (`Src/HackPDM`), a UI-agnostic **Core Engine** (`Src/HackPDM.Core`), and an **Odoo 16.0** server addon (`Odoo/addons/hackpdm`, v`16.0.1.2.0`). Supporting subsystems handle CAD dependency/property extraction (SolidWorks Document Manager COM or cross-platform OLE2/ZIP binary parser), local IPC automation (`AutomationBridgeServer` + unified `CommandGroup` DSL), SHA-256-verified client updates, container/reverse-proxy production deployment, installers, and multi-tier automated test suites.

### Subsystem Boundary Table

| Subsystem | Root Location | Primary Runtime / Stack | Core Responsibilities | Primary Upstream Callers | Primary Downstream Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Desktop UI Client** | `Src/HackPDM` | C# 14 / .NET 10 (`Uno.Sdk` 6.7.30: `net10.0-windows10.0.26100.0` WinUI 3 + `net10.0-desktop` Uno Skia) | Windowing (`Windowing/`), left-rail navigation shell (`Shell/`), Material themes (`Themes/`), File Manager (`FileManager/`), shared tables/trees/detail tabs (`Controls/`), Dependency Graph canvas (`Graph/`), Search (`Search/`), Profile/Login (`Login/`), Settings (`Settings/`), Status/Progress drawer (`Status/`), dialogs/pickers (`Dialogs/`), debounced settings storage (`Storage/`), infrastructure (`Infrastructure/`), UI automation hooks (`Automation/`) | OS launcher (`Program.Main` / WinUI `Main`), `AutomationHost` | `AppComposition`, `Src/HackPDM.Core` (`Ops`, `Queries`, `Services`, `Pdm`, `Graph`, `Odoo`, `Theming`), `UIStorage` / `AppSettingsStore` |
| **Core Engine** | `Src/HackPDM.Core` | C# 14 / .NET 10 class library (`AllowUnsafeBlocks=true`) | Reflection-free streaming Odoo JSON-RPC transport (`Odoo/`), `OpRunner`-orchestrated PDM operations (`Ops/`), read/shape queries (`Queries/`), `PdmOperationLock` + `PdmWorkflowService` + `LocalFileWatcher` (`Services/`), vault path/checksum/status/transfer throttling (`Pdm/`), Sugiyama graph layout + `ArrayPool` BGRA rasterizer (`Graph/`), OS credential stores (`Credentials/`), atomic file store & redacted rolling logger (`Configuration/`), Material theme definitions (`Theming/`) | `Src/HackPDM`, `Src/HackPDM.Tests`, `Src/HackPDM.SmokeTests` | Odoo `/jsonrpc` (`OdooRpc` / `OdooTransport`), local vault filesystem (`PwaPaths`, `LocalFileWriter`, `AtomicFileStore`), OS keyrings, `SolidWorks` readers |
| **Odoo 16.0 Backend** | `Odoo/addons/hackpdm` (+ `hackpdm_test`) | Python 3 / Odoo 16.0 ORM & PostgreSQL 15 | 17 `hp.*` domain models (`hp.entry`, `hp.version`, `hp.directory` with `_parent_store` single-query tree assembly, `hp.pdm.commit`, `hp.upload`, `hp.record.staged`, `hp.settings`, etc.), 3-tier RBAC groups/ACLs/rules, `hp.domain.guard` + `res.users` anti-oracle guards, batched `hp.version.checkout_entry`, `FOR UPDATE` commit serialization, chunked spool uploads, daily GC cron | `OdooRpc` from `HackPDM.Core`, Odoo web/cron, `tests/e2e`, `publish_client_release.py` | PostgreSQL, Odoo `ir.attachment` / filestore |
| **SolidWorks Reader** | `Src/HackPDM.Core/SolidWorks` | C# (.NET + Windows COM / cross-platform binary parser) | Extract SolidWorks custom properties, configurations, PNG thumbnails, and assembly/drawing references (Windows COM `SWDocMgr` or cross-platform OLE2/ZIP `SwFileReader`) plus vault-safe reference resolution (`SwReferenceResolver`) | `OpCommit`, `OpCommitStaging`, `DependencyScanner`, `QueryEntryDetails`, `SolidWorksUtil` | `SolidWorks.Interop.swdocumentmgr.dll` (Windows), `SwStreamStore` / `OlePropertySet` / `ConfigHeaderReader` |
| **Automation Bridge** | `Src/HackPDM.Core/Automation` & `Src/HackPDM/Automation` | Named pipe / Unix domain socket NDJSON-RPC 2.0 server | Exposes **87** commands (`4` built-ins + `51` Core + `32` UI) via unified `CommandGroup` + `SchemaBuilder` DSL, live XAML visual-tree inspection/PNG capture (`UiInspector`), ViewModel reflection (`ViewModelAutomation`), bounded event stream (`AutomationEventHub`), and in-process `IAutomationPlugin`s behind `AutomationRegistry` policy | External E2E drivers (`tests/e2e/harness/client_driver.py`), local automation clients, unit tests | `AutomationRegistry`, `CoreAutomationCommands`, `UiAutomationCommands`, `UiInspector`, `ViewModelAutomation` |
| **Updater & Releases** | `Src/HackPDM/Login/HackUpdater.cs`, `Src/HackPDM.Core/Pdm/ClientUpdate.cs`, `Odoo/deploy/publish_client_release.py` | C# + Python 3 | Enforces `hp.settings` `client_version` compatibility, checks `client_latest_version` or GitHub Releases, downloads & SHA-256 verifies installers, publishes release metadata to Odoo | `ProfileManagerViewModel`, `AboutUpdatesViewModel`, CI release workflows | Odoo `hp.settings`, GitHub Releases API, OS installer launcher |
| **Deploy, Packaging & CI** | `Odoo/deploy`, `Odoo/ci`, `Odoo/config`, `installer/`, `packaging/`, `.github/workflows/` | Docker Compose, Caddy/Nginx, Bash, Inno Setup 6.3+, GitHub Actions | Production container & bare-metal stacks, TLS reverse proxies, DB/filestore backup & restore, healthchecks, Windows Inno Setup & Linux desktop packaging, CI build/test/rollout | Operators, GitHub Actions events/tags | Docker/Odoo/Postgres services, `dotnet publish`, `ISCC.exe`, `publish_client_release.py` |
| **Automated Test Suites** | `Src/HackPDM.Tests`, `Src/HackPDM.SmokeTests`, `Odoo/addons/hackpdm/tests`, `tests/e2e`, `support_files/` | xUnit v2, Python `unittest` harness, Odoo `TransactionCase`, in-app smoke runner | Unit/characterization/linked-client (24 rules files)/mock-Odoo/contract/lock/integration tests, Odoo RBAC/attack/transfer tests, full ephemeral-Docker + live-client E2E & security suites | `dotnet test`, `odoo --test-tags /hackpdm`, `tests/e2e/run_e2e.py`, `HACKPDM_SMOKE_TEST=1` | `HackPDM.Core`, `HackPDM`, ephemeral Odoo container, `AutomationBridgeServer` |

### System Architecture Diagram

```mermaid
flowchart LR
    User["Engineer / Operator"] --> UI["Desktop Client (Src/HackPDM)"]
    AutoClient["External Automation / E2E Driver"] <-->|"Named Pipe / UDS NDJSON-RPC"| Bridge["Automation Bridge (AutomationHost + AutomationBridgeServer)"]
    Bridge <--> UI
    Bridge --> Core

    UI -->|"AppComposition DI & ViewModels"| Core["Core Engine (Src/HackPDM.Core: Ops, Queries, Services, Pdm, Graph)"]
    Core -->|"SolidWorks COM / Cross-Platform OLE2+ZIP"| SW["SolidWorks Readers (SWDocMgr / SwFileReader)"]
    Core -->|"Vault I/O & FileSystemWatcher"| LocalFS["Local Vault Workspace (PwaPaths / LocalFileWriter / AtomicFileStore)"]
    Core -->|"OS Keyring (Win32 / SecretService / Keychain)"| Creds["CrossPlatformCredentialManager"]
    Core -->|"HTTP/HTTPS POST /jsonrpc (Zero-Clone Streaming)"| Odoo["Odoo 16.0 Backend (Odoo/addons/hackpdm)"]

    Odoo -->|"ORM + PostgreSQL 15"| PG["PostgreSQL + Odoo Filestore"]
    Odoo -->|"hp.settings client_version / download_url"| Updater["Client Updater (HackUpdater + ClientUpdate)"]
    Updater -->|"HTTPS + SHA-256 Verify"| Releases["GitHub Releases / Update Server"]

    CI["CI/CD & Packaging (.github/workflows, installer/, packaging/)"] -->|"Builds & Publishes"| Releases
    CI -->|"publish_client_release.py (/xmlrpc/2)"| Odoo
    Deploy["Prod Stack (Odoo/deploy, Caddy/Nginx, Backup/Restore)"] --> Odoo
    Tests["Test Suites (xUnit, Odoo Tests, tests/e2e, SmokeTests)"] --> Core
    Tests --> Bridge
    Tests --> Odoo
```

---

## 2. Key End-to-End Execution Flows

### 2.1 App Startup & Login

1. **Host & Application Boot**:
   - On non-Windows desktop targets, `Program.Main` (`Src/HackPDM/Platforms/Desktop/Program.cs`) selects the X11 renderer (`software` default via `ConfigureX11Renderer`) and runs `HackApp` in `UnoPlatformHostBuilder`.
   - `HackApp` constructor (`Src/HackPDM/App.xaml.cs`) starts `AppSettingsStore.StartPreload()` immediately before `InitializeComponent()` so `settings.json` / `ui-config.json` load off the UI thread in parallel with XAML resource parsing; sets `DefaultTextFontFamily` to Roboto and installs `SupplementalBindableMetadataProvider` on `!WINDOWS`; hooks crash handlers (`RegisterCrashHandlers`), resolves startup theme (`ThemeService.StartupTheme`), and applies initial resources (`ThemeService.ApplyStartupResources(..., deferCompactRemoval: true)`).
   - `HackApp.OnLaunched` creates `MainWindow`, initializes `UiDispatcher` (`AppComposition.Initialize`), hooks `X11WindowInterop.KeepRenderChildInSync` and close handlers (`MainWindow_Closing` / `Window_Closed`), awaits `AppSettingsStore.EnsureLoadedAsync()`, applies saved theme & `AccessibilityService.ApplyStartupTextScale()`, initializes `HackDefaults`/`OdooDefaults` (`AppComposition.InitializeDefaults`), applies startup window bounds (`WindowHelper.ApplyMainWindowStartupState`), mounts `HomeView` and calls `AppComposition.Theme.Attach(Window)` **before** `Window.Activate()` + `WindowHelper.FinishActivation()` to eliminate blank-frame flash; then ensures `PdmConstants.TemporaryPath` off-thread and boots `AutomationHost.Initialize(Window)` (which defers `AutomationBridgeServer.Start()` until `HomePage.Loaded` at `DispatcherQueuePriority.Low`).
   - `HomeView` (`Src/HackPDM/Shell/HomeView.xaml.cs`) defaults navigation to `ProfileManagerView`.
2. **Authentication, Cancellable Busy Operations & Session Bootstrap**:
   - User triggers `ProfileManagerViewModel.TestConnectionCommand` or `LoginCommand` (`Src/HackPDM/Login/ProfileManagerViewModel.cs`), both backed by a replaceable `_operationCts` and cancellable via `CancelOperationCommand` in the Profile Manager busy card.
   - `LoginCommand` validates endpoint policy (`OdooEndpoint.InsecureReason`), tests host DNS/TCP reachability (`OdooConnection`), and authenticates via `OdooRpc.LoginAsync` (`POST /jsonrpc`, `common.login`), setting `OdooDefaults.OdooId`.
   - `OdooLookupCache.LoadAsync` loads `hp.node` (registering the workstation node), `hp.directory` (`id=1`), `res.users`, `hp.property`, `hp.type`, `hp.category`, `hp.entry.name.filter`, and `hp.settings`.
   - Enforces client version policy via `HackUpdater.EnsureUpdatedAsync` -> `UpdateRules.ResolveServerUpdateInfo` / `ClientUpdate.CheckVersion`; if blocked, `LoginSession.VersionMismatchMessage` locks PDM routes (`NotLoggedInView`).
   - On success, updates `LoginSession.LoggedInAs`, saves credentials via `OdooDefaults.SaveCredentials` -> `CrossPlatformCredentialManager`, triggers `SearchOdooViewModel.LoadLookups`, calls `AppComposition.OnVaultPathChangedAsync` (resets `FileManagerState`, clears server icon cache, refreshes resumable download state, starts `LocalFileWatcher.Watch`), and navigates to `HackFileManagerView`.

### 2.2 Vault Browse & File Status Resolution

1. `HackFileManagerView` (`Src/HackPDM/FileManager/HackFileManagerView.*.cs`) and `HackFileManagerViewModel` (`HackFileManagerViewModel.*.cs`) request folder trees and entry listings, honoring `FileManagerState` staleness and `HackFileManagerViewModel.Watcher.cs` debounced incremental updates.
2. **Directory Tree**: `QueryTree.LoadAsync` (`Src/HackPDM.Core/Queries/QueryTree.cs`) calls `HpDirectory.GetSubdirectoriesAsync` (`hp.directory.get_children_directories_by_id`) in parallel with `LocalTreePathSet` scanning `PwaPathAbsolute`. On the server (`Odoo/addons/hackpdm/models/hp_directory.py`), `_build_directory_tree` exploits `_parent_store = True` to fetch the entire active subtree in a single `search([("id", "child_of", root.id), ("deleted", "=", False)]).read(["name", "parent_id"], load=None)` query and assemble the nested dict in memory. `QueryTree.Shape` merges remote and local-only folders via `DirectoryTreeMerger.AddLocalDirectories` into `DirectoryNode` trees; `TreeRules` projects filtered `TreePlanNode` hierarchies into `FolderTreeView`.
3. **Directory Entries & Status**: `QueryEntryList.LoadAsync` (`Src/HackPDM.Core/Queries/QueryEntryList.cs`) calls `HpDirectory.GetEntriesAsync` (`hp.directory.get_entries`) in parallel with `ScanLocalDirectory`. For matched local files, `TryFastChecksum` short-circuits disk reads when the entry is deleted/checked-out, lacks a remote checksum, is empty (`Checksums.EmptySha1`), or has a size mismatch (`"!"` sentinel); remaining candidates reuse `_checksumCache` (bounded `10,000`-entry `(Length, LastWriteUtcTicks, Sha1)` cache) before computing SHA-1 in parallel (`Checksums.OfFile`), and `EntryStatusResolver` assigns each `EntryRow`'s `FileStatus` (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `Dt`, `Ft`, `If`, `NoVersions`, `Unknown`).
4. **Entry Detail Inspector & Search**:
   - `EntryDetailStore` (`Src/HackPDM/Controls/EntryDetailStore.cs`) memoizes loaded detail tabs per `(Id, LatestId, FullName)` entry key so switching tabs or re-visiting loaded tabs avoids redundant RPCs; `EntryDetailTabs` (`Src/HackPDM/Controls/EntryDetailTabs.cs`) lazily realizes each tab's `EntryTableView` with theme-aware alternating row tinting (`TableViewRowBackgroundAlternate`).
   - `QueryEntryDetails` (`Src/HackPDM.Core/Queries/QueryEntryDetails.cs`) passes explicit `includedFields` to exclude heavy binary blobs (`file_contents`, `preview_image`) and loads `Properties` in a single `related_browse` RPC via `"version_ids.version_property_ids"`.
   - `SearchOdooViewModel.SearchCommand` (`AllowConcurrentExecutions = true`) supersedes any in-flight search by atomically replacing `_searchCts` (`CtsHelper.Replace`), discarding stale results from superseded requests, while `SearchOdooView` auto-focuses the search box on `Ctrl+F`/open/mode-switch.

### 2.3 Checkout & Un-checkout

1. `HackFileManagerViewModel.Commands.cs` previews impact via `IPdmWorkflowService.PlanCheckoutAsync` (`Src/HackPDM.Core/Services/PdmWorkflowService.cs`), optionally expanding dependencies via `QueryDependencies.ExpandWithDependenciesAsync` (`hp.version.get_recursive_dependency_entries_by_entries`) and checking modified local files via `OpCheckout.FindModifiedLocalPathsAsync` (which compares file size before hashing via `VersionFileService.IsLocalFileModified`).
2. **Checkout** (`CheckoutAsync` or `CheckoutLatestAsync`, which acquires `PdmOperationLock`, runs `GetLatestCoreAsync` first, then checks out): `PdmWorkflowService.ChangeCheckoutAsync` runs `OpCheckout.RunWorkflowAsync` inside `OpRunner.RunFuncAsync` (acquiring `IPdmOperationLock` and suspending `LocalFileWatcher`). `OpCheckout.TryBatchCheckOutAsync` batches `hp.version.checkout_entry` RPCs in chunks of `500` (`[versionIds, nodeId]`), which Odoo (`hp_version.py`) validates and writes in one ORM batch, falling back to parallel per-entry `CheckOutEntryAsync` on failure, and clears the local read-only flag via `FileOps.SetReadOnly`.
3. **Un-checkout** (`UnCheckoutAsync`): `OpCheckout.RunWorkflowAsync` delegates to `VersionFileService.ReleaseCheckoutsAsync`, writing `checkout_user=false`, `checkout_date=false`, `checkout_node=false`, `is_checked_out=false` onto `hp.entry`; if `revertLocalChanges` is chosen, re-downloads latest version bytes and restores local read-only flags (otherwise keeping modified files writable with a warning).

### 2.4 Commit / Staged Upload

1. `HackFileManagerViewModel.Commands.cs` gathers candidate files (`CollectCommitFilesAsync` / `CollectFolderCommitFilesAsync`), calling `DependencyScanner` (`Src/HackPDM.Core/Pdm/DependencyScanner.cs`), which reuses a single `ScanContext` (`_depCache` + `_fileCache` + shared `SwReferenceResolver`) across multi-file and folder SolidWorks dependency walks, rejecting commits if any dependency is broken (`OutOfPWA`, `MissingFile`, `CorruptDepFile`).
2. `PdmWorkflowService.CommitAsync` tracks `HasActiveCommit` and executes `OpCommit.RunWorkflowAsync` via `OpRunner.RunFuncAsync` (pausable, watcher-suspended, lock-guarded).
3. `OpCommit.SegmentCommitFilesAsync` classifies candidates into `LocalOnly`, `RemoteExisting`, and `UnchangedCheckedOut` (using `hp.entry.name.filter`, `restrict_types`, remote lookup chunks, parallel local SHA-1 hashing, and checkout state); if only unchanged checked-out files exist, `FinalizeCommittedFilesAsync` releases their checkouts without creating new versions.
4. Creates a commit header (`HpPDMCommit.CreateCommitAsync` -> `hp.pdm.commit.create`) and pre-resolves missing `HpDirectory` paths (`PreResolveDirectoriesAsync` -> `HpDirectory.CreateNew`).
5. **Parallel Staging & Upload**: `OpCommit.StageBatchAsync` shares one `SwReferenceResolver` across parallel workers (`OdooRpc.ChunkParallelism`). Each worker opens a SolidWorks file once (`ReadSwCommitMetadata` -> `SwFileReader.OpenStore`) to extract preview PNG, external references, and custom properties; uploads files `> ContentTransfer.InlineLimitBytes` (`4 MiB`) via `ContentTransfer.UploadFileAsync` (`hp.upload.upload_begin` / `upload_chunk` using zero-copy `ReadOnlyMemory<byte>` base64 serialization / `upload_finish`, max `8 MiB` chunk) or inline payloads; creates `hp.record.staged` rows for entries and versions (`OpCommitStaging.StageEntryAsync`/`StageVersionAsync`); and stages both `hp.version.relationship` and `hp.version.property` rows in **one** batched `HpRecordStaged.MultiCreateAsync` call via `OpCommitStaging.StageMetadataAsync`.
6. **Atomic Server Execution**: `HpPDMCommit.ServerCommit` invokes `hp.pdm.commit.start_commit` (with resilient `ReadOutcomeAsync` polling on mid-transit network errors). Odoo processes staged rows inside a PostgreSQL savepoint (`hp.version.create` locks `hp_entry` `FOR UPDATE`), attaches spooled uploads (`hp.upload._attach_to`), clears prior checkouts, and cleans up staged rows (with `ir_cron_hp_upload_gc` sweeping orphan spools daily). On cancellation or staging error, `commit.ServerClear()` cleans up staged rows.

### 2.5 Get Latest / Resumable Download

1. `HackFileManagerViewModel.Commands.cs` (or `StatusDialogViewModel` resume action) calls `IPdmWorkflowService.GetLatestAsync`, `DownloadVersionsAsync`, or `ResumeDownloadAsync` (`Src/HackPDM.Core/Services/PdmWorkflowService.cs`).
2. `PdmWorkflowService.RunDownloadOpAsync` runs inside `OpRunner.RunFuncAsync` with `CanPause: true`, `SuspendWatcher: true`, `IPdmOperationLock`, and a `DownloadCheckpointTracker` backed by `OpDownloadResume` (`<Data>/download-resume.json` via `AtomicFileStore`).
3. `OpDownload.RunLatestAsync` expands recursive dependencies via `QueryDependencies.ExpandWithDependenciesAsync`, fetches minimal latest-version metadata (`OpDownload.LatestVersionIncludedFields`, chunked at `2000` IDs), and filters up-to-date or locally modified files (`OpDownload.FilterVersionsToDownloadAsync` -> `VersionFileService.FilterVersionsForDownloadAsync`).
4. `OpDownload.TransferResolvedAsync` schedules missing/stale versions through `InterleavedDownloadQueue` + `TransferThrottle` (targeting ~`2.0s` per RPC, RAM-pressure aware). `VersionFileService` reuses already-loaded metadata (`HasDownloadMetadata`) so inline batches request only `FileContentsOnlyFields` (`id`, `file_contents`) and large files skip redundant `hp.version.read` metadata RPCs.
5. `OdooRpc.ExecuteAndParseAsync` + `OdooTransport.ParseRpcResult<T>` parse JSON responses directly from the `JsonDocument` with zero `JsonElement.Clone()` copies; large files stream via `ContentTransfer` (`hp.version.read_contents` decoded into an `ArrayPool<byte>` scratch buffer via `DecodeReadContents`), verify SHA-1/size, write atomically via `LocalFileWriter`, and checkpoint progress to `DownloadCheckpointTracker` (preserved on pause/shutdown/partial failure for `ResumeDownloadAsync`).

### 2.6 Delete & Restore

1. **Logical Delete**: `PdmWorkflowService.LogicalDeleteAsync` runs `OpDelete.SetDeletedByIdsAsync(..., deleted: true)` inside `OpRunner`, fetching `HpEntry` records (excluding heavy relation fields) and calling `OpDelete.SetDeletedAsync` -> `hp.entry.write` (`deleted=True`, subject to `hp_guard` checkout/permission checks, with per-entry fallback on partial batch failure).
2. **Restore**: `PdmWorkflowService.RestoreDeletedInDirectoryAsync` runs `OpDelete.RestoreDirectoryAsync`, querying deleted entries in the target directory (recursively via `HpDirectory.GetDirectoryEntryIDsAsync` when requested) and calling `OpDelete.SetDeletedAsync(..., deleted: false)`.
3. **Permanent Delete**: `PdmWorkflowService.IsCurrentUserPdmAdminAsync` checks `hackpdm.group_pdm_admin` via `res.users.has_group`; `PermanentDeleteAsync` runs `OpDelete.PermanentDeleteEntry` -> `hp.entry.permanent_delete` in Odoo (atomically unlinking releases, reviews, properties, versions, and the entry).

### 2.7 Dependency Graph Load & Layout

1. `DependencyGraphView` / `DependencyGraphViewModel` (`Src/HackPDM/Graph/`) calls `DependencyGraphLoader.LoadAsync(entryIds, direction)` (`Src/HackPDM.Core/Graph/DependencyGraph.cs`).
2. `DependencyGraphLoader` invokes `OdooRpc.ExecuteAsync<OdooRow>("hp.entry", "dependency_graph", [entryIds, dir])`, triggering `hp_entry_dependency_graph` (`_inherit = "hp.entry"` in `Odoo/addons/hackpdm/models/hp_dependency_graph.py`) bidirectional BFS traversal and returning `{roots, nodes, edges, truncated}`.
3. `GraphFilter.Filter` applies depth/breadth limits and `paths_to` reachability; `GraphLayout.Compute` executes the 6-stage Sugiyama pipeline (`GraphLayerAssigner` -> `GraphCrossingMinimizer` -> `GraphCoordinateAssigner` -> `GraphEdgeRouter`).
4. `DependencyGraphViewModel` emits `GraphArranged` to `NodeGraphView` (`Src/HackPDM/Graph/NodeGraphView.cs`), which rasterizes background grid/edges/overview LoD off-thread via `LinkRaster` (renting coverage/glow buffers from `ArrayPool<byte>.Shared`, culling out-of-viewport straight edges, skipping empty pixels, and culling overview boxes to the target `Rect`) into a `WriteableBitmap`, debounces `UpdateLitLinks()` (`RasterDebounceMs = 40`) inside `RenderLinksAsync` rather than running synchronously on every pan/zoom frame, virtualizes visible node boxes, and loads selected-node details via `EntryDetailStore` / `EntryDetailTabs` / `QueryEntryDetails` and `PreviewImageLoader`.

### 2.8 Client Auto-Update

1. **Release Publishing (CI/Ops)**: `.github/workflows/windows-release.yml` (`rollout-odoo` job) or `.github/workflows/rollout-update.yml` runs `Odoo/deploy/publish_client_release.py`, which authenticates over `/xmlrpc/2/common` and upserts `hp.settings` (`client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256`).
2. **Client Check & Install**:
   - At login (`ProfileManagerViewModel`) or manually in `AboutUpdatesViewModel`, `HackUpdater.EnsureUpdatedAsync` / `CheckForUpdateAsync` validates `ClientUpdate.Current` against `hp.settings` via `ClientUpdate.CheckVersion` and `UpdateRules.ResolveServerUpdateInfo` (falling back to `ClientUpdate.CheckGitHubLatestReleaseAsync` on manual checks).
   - When confirmed, `HackUpdater.InstallUpdateAsync` calls `ClientUpdate.DownloadInstallerAsync` (streams package, verifies exact 64-char SHA-256 hex digest), runs `HackApp.ShutdownForUpdateAsync` to flush layout/settings/automation/logs, and launches the Windows Inno Setup `.exe` (`/CLOSEAPPLICATIONS`) or opens the download folder on Linux/macOS.

### 2.9 Automation Bridge RPC

1. `AutomationHost.Initialize` (`Src/HackPDM/Automation/AutomationHost.cs`) reads `AutomationOptions.FromEnvironment` (`HACKPDM_AUTOMATION`, `HACKPDM_AUTOMATION_TOKEN`, `HACKPDM_AUTOMATION_READONLY`, `HACKPDM_AUTOMATION_NO_DESTRUCTIVE`, `HACKPDM_AUTOMATION_DENY`, `HACKPDM_AUTOMATION_PLUGINS`), registers **87** commands (`4` built-ins + `51` `CoreAutomationCommands` + `32` `UiAutomationCommands`) using `AutomationRegistry.Group(...)` (`CommandGroup` DSL) and `SchemaBuilder`, hooks `AutomationEventHub` (`2000`-event capacity), loads `IAutomationPlugin`s (`AutomationPluginLoader`), and starts `AutomationBridgeServer` after `HomePage.Loaded` when `BridgeEnabled` is true.
2. External clients (such as `tests/e2e/harness/client_driver.py`) read the `0600` `bridge-<pid>.json` discovery file, connect over named pipe / Unix domain socket, authenticate with `initialize` + token, and send NDJSON-RPC 2.0 requests (`commands.list`, `commands.invoke`, `$/cancelRequest`, `events.subscribe`).
3. `AutomationRegistry` enforces `ReadOnly`/`AllowDestructive`/`Denied`/`RequiresUi`/`RequiresLogin` gates, maps `PdmOperationInProgressException` to `Busy`, dispatches Core commands (inside `DialogCaptureRun` / `AutomationDialogScope` and `IPdmOperationLock`) and UI commands onto `UiThread` (`UiInspector`, `ViewModelAutomation`).

---

## 3. Desktop Client (`Src/HackPDM`)

Multi-targeted `Uno.Sdk` 6.7.30 application (`net10.0-windows10.0.26100.0` WinUI 3 and `net10.0-desktop` Uno Skia) containing **130** tracked non-asset files plus **591** bundled assets under `Assets/`.

### 3.1 Entry, Composition, Project & Manifests

- **Name**: `Src/HackPDM/Platforms/Desktop/Program.cs` (`HackPDM.Program`)
  - **Purpose**: Desktop application entry point (`#if !WINDOWS`) configuring the Uno Skia renderer and launching `HackApp`.
  - **Responsibilities**: Reads `HACKPDM_X11_RENDERER` (`software` default, `opengl`, `vulkan`) and `HACKPDM_X11_OPENGL=1` to select X11 rendering order; builds `UnoPlatformHostBuilder` across `.UseX11()`, `.UseLinuxFrameBuffer()`, `.UseMacOS()`, `.UseWin32()`; catches fatal startup/run exceptions to write a crash dump and dispose watchers.
  - **Callers**: OS process launcher on non-Windows desktop targets (`net10.0-desktop`).
  - **Callees**: `Uno.UI.Hosting.UnoPlatformHostBuilder`, `HackApp`, `AppComposition.DisposeLocalFilesIfCreated()`, `HackLogger.WriteCrashDump(...)`, `HackLogger.Critical(...)`.

- **Name**: `Src/HackPDM/App.xaml` & `Src/HackPDM/App.xaml.cs` (`HackPDM.HackApp : Application`)
  - **Purpose**: Application root initializing global XAML styles/resources, crash reporting, theme/accessibility scaling, early settings preload, main window lifecycle, and graceful shutdown.
  - **Responsibilities**:
    - `App.xaml`: Merges `XamlControlsResources`, `MaterialToolkitTheme`, `Compact.xaml`, `WinUI.TableView` dictionaries, `Styles/HackControls.xaml`, shared `Infrastructure` value converters, and `Controls/DetailCellTemplates.xaml`; defines `ThemeDictionaries` for `HackSurfaceContainer*`, `TableViewRowBackgroundAlternate`, panel strokes/corners, and dense `CompactTableView*` styles.
    - `App.xaml.cs`: Exposes `HomePage`, `Window`, and `ShutdownForUpdateAsync()`; kicks off `AppSettingsStore.StartPreload()` first in constructor; sets Roboto default font and `SupplementalBindableMetadataProvider.Install()` on `!WINDOWS`; hooks crash handlers (non-fatal under `SMOKE_TESTS`); applies startup theme (`deferCompactRemoval: true`), then saved theme + `AccessibilityService.ApplyStartupTextScale()`; mounts `HomeView` and attaches `ThemeService` before `Window.Activate()` + `WindowHelper.FinishActivation()`; initializes `AutomationHost`; intercepts `AppWindow.Closing` and `Window.Closed` to confirm active commit/operation abort (`OperationLock.IsLocked`), flush workflow/layout/settings, stop automation, and flush `HackLogger`.
  - **Callers**: `Platforms/Desktop/Program.cs` (desktop) or WinUI generated `Main` (Windows); `HackUpdater` (`ShutdownForUpdateAsync`).
  - **Callees**: `AppComposition`, `MainWindow`, `HomeView`, `AppSettingsStore`, `ThemeService`, `AccessibilityService`, `SupplementalBindableMetadataProvider`, `WindowHelper`, `WindowStateTracker`, `X11WindowInterop`, `AutomationHost`, `HackLogger`, `PdmConstants`.

- **Name**: `Src/HackPDM/AppComposition.cs` (`HackPDM.AppComposition`)
  - **Purpose**: Central UI composition root owning lazy shared services/ViewModels and factory methods for page ViewModels.
  - **Responsibilities**: Holds singletons for `Settings`, `Dialogs`, `FilePickers`, `Navigation`, `Theme`, `Reporter` (`StatusWindowReporter`), `OperationLock` (`PdmOperationLock`), `Workflow` (`PdmWorkflowService`), `EntryFiles` (`EntryFileService`), `EntryDetails` (`QueryEntryDetails`), `Session` (`LoginSession`), `FileManagerState`, `LocalFiles` (`LocalFileWatcher`), `StatusLog` (`StatusDialogViewModel`), and `SearchOdoo` (`SearchOdooViewModel`); exposes factories `CreateProfileManager()`, `CreateFileManager()`, `CreateHackSettings()`, `CreateOdooSettings()`, `CreateStatusSettings()`, `CreateThemeEditor()`; handles `Initialize()`, `InitializeDefaults()`, `OnVaultPathChangedAsync()`, `LocateInFileManagerAsync()`, `DisposeLocalFilesIfCreated()`, and `InspectSettingsStatus()`.
  - **Callers**: `HackApp`, `HomeView`, all page code-behinds, `StatusWindowReporter`, `ProfileManagerViewModel`, `SearchOdooViewModel`, `StatusDialogViewModel`, `AccessibilityService`, `AutomationHost`, `UiAutomationCommands`.
  - **Callees**: `Src/HackPDM.Core` (`PdmOperationLock`, `PdmWorkflowService`, `EntryFileService`, `QueryEntryDetails`, `QuerySearch`, `QueryTree`, `QueryEntryList`, `OpDownloadResume`, `LoginSession`, `LocalFileWatcher`, `HackDefaults`, `OdooDefaults`, `PdmConstants`) and UI services (`AppSettingsStore`, `DialogService`, `FilePickerService`, `NavigationService`, `ThemeService`, `StatusWindowReporter`, `UiDispatcher`).

- **Name**: `Src/HackPDM/MainWindow.xaml` & `Src/HackPDM/MainWindow.xaml.cs` (`HackPDM.MainWindow : Window`)
  - **Purpose**: Primary application window hosting `RootFrame` (`ContentFrame`) with Windows `MicaBackdrop` and the HackPDM app icon.
  - **Responsibilities**: Configures `MicaBackdrop` in XAML; exposes `internal Frame ContentFrame => RootFrame`; calls `WindowHelper.ApplyAppIcon(this)` on construction.
  - **Callers**: `HackApp.OnLaunched`.
  - **Callees**: `WindowHelper.ApplyAppIcon`, `Microsoft.UI.Xaml.Media.MicaBackdrop`.

- **Name**: `Src/HackPDM/HackPDM.csproj`
  - **Purpose**: Multi-targeted `Uno.Sdk` project definition targeting `net10.0-windows10.0.26100.0` and `net10.0-desktop`.
  - **Responsibilities**: Configures `UnoFeatures=Svg;Material;Toolkit`, references `HackPDM.Core`, `CommunityToolkit.Mvvm` (8.4.2), `WinUI.TableView` (1.5.1), `Microsoft.WindowsAppSDK` (1.8.260529003); conditionally compiles `../HackPDM.SmokeTests/*.cs` when `EnableSmokeTests=true`; runs `RemoveTransitiveWindowsDesktopDependenciesForExe` and `GenerateAssetMap` (emitting `AssetMap.g.cs` in `HackPDM.Infrastructure.Assets` for `Assets/**/*`).
  - **Callers**: MSBuild / `dotnet build` / `dotnet publish` / `HackPDM.sln`.
  - **Callees**: `Src/HackPDM.Core/HackPDM.Core.csproj`, `Src/HackPDM.SmokeTests/SmokeTestRunner.cs`, `Assets/**/*`, `app.manifest`, `Package.appxmanifest`.

- **Name**: `Src/HackPDM/app.manifest`
  - **Purpose**: Windows executable manifest declaring Windows 10 compatibility and PerMonitorV2 DPI awareness.
  - **Responsibilities**: Declares `supportedOS` GUID and `<dpiAwareness>PerMonitorV2</dpiAwareness>`.
  - **Callers**: Windows loader / `HackPDM.csproj` (`ApplicationManifest`).
  - **Callees**: Windows OS shell/DPI subsystem.

- **Name**: `Src/HackPDM/Package.appxmanifest`
  - **Purpose**: MSIX packaging manifest for Windows Store/sideloaded packaging builds.
  - **Responsibilities**: Declares app identity, visual tile/splash assets under `Assets/`, `Windows.Universal` / `Windows.Desktop` MinVersion `10.0.17763.0`, and `runFullTrust` + `internetClient` capabilities.
  - **Callers**: MSIX build/packaging pipeline.
  - **Callees**: `Assets/Square*`, `Assets/StoreLogo*`, `Assets/SplashScreen*`, `Assets/LockScreenLogo*`, `Assets/Wide310x150Logo*`.

- **Name**: `Src/HackPDM/Properties/launchSettings.json`, `Src/HackPDM/Properties/PublishProfiles/win-x64.pubxml`, `Src/HackPDM/Properties/PublishProfiles/win-x86.pubxml` & `Src/HackPDM/Properties/PublishProfiles/win-arm64.pubxml`
  - **Purpose**: IDE debug launch profiles (`MsixPackage`, `Project`) and Windows self-contained publish profiles (`win-x64`, `win-x86`, `win-arm64`).
  - **Responsibilities**: Defines `HackPDM (Package)`/`HackPDM (Unpackaged)` launch targets and `Release` / `SelfContained=true` / `WindowsPackageType=None` publish settings per architecture.
  - **Callers**: `dotnet publish` / Visual Studio / IDE debuggers.
  - **Callees**: MSBuild publish pipeline.

### 3.2 Shell (`Src/HackPDM/Shell/`)

- **Name**: `Src/HackPDM/Shell/HomeView.xaml` & `Src/HackPDM/Shell/HomeView.xaml.cs` (`INavigationService`, `DockPanelKind`, `NavigationService`, `HomeView : Page`, `PageSpec`)
  - **Purpose**: Persistent application shell hosting the 80px left navigation rail, main content `NavFrame`, dockable Search & Status drawers, hover overlay canvas, and decoupled `NavigationService`.
  - **Responsibilities**: Owns `NavRail` (`Alt+Left` back, `Files` `Ctrl+1`, `Graph` `Ctrl+2`, `Profiles` `Ctrl+3`, `Configs` `Ctrl+4`, `Search` `Ctrl+F`, `Status` `Alt+S`, `Settings` `Ctrl+5`) with active drawer indicators; gates protected routes via `LoginSession.IsVersionMismatch` and `IsLoggedIn` redirecting to `NotLoggedInView`; manages `DockedSearchDrawer` and `DockedStatusDrawer` splitters/minimal modes/detachment and `ShellOverlayCanvas`; coordinates `WindowHelper` resize settle before `NavFrame.Navigate` (`ContentFrame.Navigated`), runs `NavigationTransitions.Play`, and hosts `NavigationService` (`WeakReference<HomeView>`).
  - **Callers**: `HackApp.OnLaunched`, `AppComposition.Navigation`, `DialogService`, `StatusDialogView`, `ProfileManagerViewModel`, `HackFileManagerView`, `DependencyGraphView`, `NotLoggedInView`, `SearchOdooView`, `UiAutomationCommands`.
  - **Callees**: `AppComposition`, `ProfileManagerView`, `HackFileManagerView`, `DependencyGraphView`, `ConfigurationView`, `ApplicationSettingsView`, `NotLoggedInView`, `SearchOdooView`, `StatusDialogView`, `WindowHelper`, `WindowStateTracker`, `NavigationTransitions`, `NavRailItem`, `KeyboardHelper`.

- **Name**: `Src/HackPDM/Shell/NotLoggedInView.xaml` & `Src/HackPDM/Shell/NotLoggedInView.xaml.cs` (`NotLoggedInView : Page`)
  - **Purpose**: Gatekeeper page displayed when signed out or blocked by a server client-version policy mismatch.
  - **Responsibilities**: Displays context-specific guidance for signed-out vs `Session.IsVersionMismatch` states and routes directly to `ProfileManager` and `Configuration`.
  - **Callers**: `HomeView` when protected-page access is blocked.
  - **Callees**: `AppComposition.Session`, `AppComposition.Navigation`, `HackUpdater`.

### 3.3 File Manager (`Src/HackPDM/FileManager/`)

- **Name**: `Src/HackPDM/FileManager/HackFileManagerView.xaml` & `Src/HackPDM/FileManager/HackFileManagerView.xaml.cs` (`HackFileManagerView : Page`)
  - **Purpose**: Primary PDM workspace view orchestrating the folder toolbar, reusable `FolderTreeView`, flat/grouped entry list, Changes tab, `EntryDetailTabs` 5-tab inspector, image preview/PiP, and drag-to-dock workspace panes.
  - **Responsibilities**: Wires ViewModel events, phased initial load (`PageHelpers.RunPhasedLoadAsync`), detail-table realization (`EntryDetailTabs`), preview decoding (`PreviewImageLoader`) + detachable `PipWindow`, top toolbar (`ToggleFolderPaneButton`, `Alt+Up`, breadcrumb, origin pill, copy path, subfolders, layout menu, download-resume banner), and context menus; delegates tree, entry-list, and layout mechanics to its three code-behind partials.
  - **Callers**: `HomeView` (`NavigatePageMenu.HackFileManager`), `UiAutomationCommands.Workflows`.
  - **Callees**: `AppComposition.CreateFileManager()`, `HackFileManagerViewModel`, `FolderTreeView`, `EntryTableView`, `EntryDetailTabs`, `EntryListGrouping`, `PreviewImageLoader`, `PipWindow`, `WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>`, `ClipboardHelper`, `RowSizing`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerView.Tree.cs` (`HackFileManagerView` partial)
  - **Purpose**: Controls `FolderTreeView` population, debounced filter rebuilds (`Escape` to clear), lazy child realization, breadcrumbs, origin pills, and transient folder-change badges.
  - **Responsibilities**: Builds tree nodes via `DirectoryTreeBuilder` + `TreeRules`; debounces `FolderFilterBox`; updates `BreadcrumbPath`, `NavigateUpButton`, `CopyPathButton`, `SubfolderMenuButton`, and `CurrentFolderOriginPill`; attaches/fades transient `( + )`/`( . )`/`( - )` badges (`FolderBadgeRules`); handles locate requests and entry reloads.
  - **Callers**: `HackFileManagerView.xaml.cs`, `UiAutomationCommands.Workflows`.
  - **Callees**: `HackFileManagerViewModel`, `FolderTreeView`, `DirectoryTreeBuilder`, `TreeRules`, `FolderBadgeRules`, `TreeBranchGuides`, `PwaPaths`, `UiDispatcher`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerView.EntryList.cs` (`HackFileManagerView` partial)
  - **Purpose**: Manages flat `EntryTableView` columns/sorting/selection and cross-platform grouped `ListView` sliced rendering, sort indicators, and alternating row tinting.
  - **Responsibilities**: Applies persisted `UIStorage.ColumnsInfo` via `ColumnRules`, builds column-visibility and `GroupBy` flyouts, switches between `EntryTableView` and sliced grouped `ListView` (`GroupedInitialSeedCount=3`, `GroupedSliceSize=3`), paints theme-aware alternating row tints on grouped rows (`ApplyGroupedRowBackground`), reconciles selections (`SelectionRules`), and exposes `SelectEntriesForAutomationAsync`.
  - **Callers**: `HackFileManagerView.xaml.cs`, `HackFileManagerView.Tree.cs`, `UiAutomationCommands.Workflows`.
  - **Callees**: `HackFileManagerViewModel`, `EntryTableView`, `EntryListGrouping`, `ColumnRules`, `SelectionRules`, `EntryRowKeys`, `UIStorage`, `UiDispatcher`, `CtsHelper`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerView.Layout.cs` (`HackFileManagerView` partial)
  - **Purpose**: Manages File Manager workspace pane docking, splitter resizing, preset switching, and pointer-driven drag-to-dock overlays (`PaneDragThresholdPx = 6.0`).
  - **Responsibilities**: Rebuilds Grid definitions from `UIStorage.WorkspaceLayout` using `LayoutRules`, drives `PaneSplitter` drags, hit-tests `DockDropOverlay` zones after the 6px drag threshold, toggles hidden panes (allowing preview visibility / PiP awareness), and schedules debounced layout saves.
  - **Callers**: `HackFileManagerView.xaml.cs`.
  - **Callees**: `LayoutRules`, `WorkspaceLayoutSettings`, `UIStorage`, `PaneSplitter`, `HackFileManagerViewModel.SetInspectorVisibility`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerViewModel.cs` (`HackFileManagerViewModel : OperationViewModel`)
  - **Purpose**: Core state container and lifecycle coordinator for File Manager tree loading, sliced entry/changes rendering, sorting/grouping, and `FileManagerState` persistence.
  - **Responsibilities**: Manages `ObservableProperty` loading/filter/grouping/phased-load flags, `RangeObservableCollection`s (`Entries`, `FlatEntries`, `LocalChanges`, `RemoteChanges`), debounced `UIStorage` save timer, `TreeLoaded`/`LocateRequested` events, `LoadDirectoryTreeAsync`, `LoadEntriesAsync`, `EnsureChangesListsPopulatedAsync`, `SyncFlatEntriesSlicedAsync`, and `BuildTreePlanAsync`.
  - **Callers**: `HackFileManagerView.*`, `AppComposition.CreateFileManager()`, `UiAutomationCommands.Workflows`.
  - **Callees**: `FileManagerState`, `IPdmWorkflowService`, `IEntryFileService`, `IQueryEntryDetails`, `IQueryTree`, `IQueryEntryList`, `ILocalFileWatcher`, `IFilePickerService`, `EntryDetailStore`, `TreeRules`, `EntryListRules`, `ActionRules`, `UIStorage`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerViewModel.Commands.cs` (`HackFileManagerViewModel` partial)
  - **Purpose**: Implements all File Manager PDM toolbar, folder, entry, and version-history `RelayCommand`s with confirmation prompts and `IPdmOperationLock` serialization.
  - **Responsibilities**: Executes directory and entry `GetLatest`, `Checkout`, `UndoCheckout` (via `PlanCheckoutAsync` + revert prompt), `Commit` (SolidWorks/CAD scan + prompt), `LocalDelete`, `LogicalDelete`, `Restore`, `PermanentDelete`, `ResumeSavedDownload`/`ClearSavedDownload`, `Open`, `Show in Dependency Graph`, and version history download/open/move actions gated by `ActionRules`.
  - **Callers**: `HackFileManagerView.xaml`, `UiAutomationCommands.Workflows`.
  - **Callees**: `IPdmWorkflowService`, `IEntryFileService`, `ILocalFileWatcher`, `IDialogService`, `IOperationReporter`, `ActionRules`, `FileManagerState`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerViewModel.Inspector.cs` (`HackFileManagerViewModel` partial)
  - **Purpose**: Manages visibility-aware lazy detail-tab loading (`EntryDetailStore`), image preview fetching, and custom preview image upload.
  - **Responsibilities**: Skips detail/preview RPCs while both panes are hidden (`SetInspectorVisibility`, loading lazily when shown or PiP is active); loads active detail tabs via `EntryDetailStore` (`ShowEntryDetailsAsync`, `LoadSelectedDetailTabAsync`); fetches/cancels version/local previews (`PreviewVersionAsync`); validates file size (`<= 4 MiB`) and uploads previews via `IQueryEntryDetails.UploadPreviewImageAsync`.
  - **Callers**: `HackFileManagerView.xaml.cs`, `HackFileManagerView.Layout.cs`, `HackFileManagerViewModel.cs`.
  - **Callees**: `EntryDetailStore`, `IQueryEntryDetails`, `IDialogService`, `IOperationReporter`, `IFilePickerService`, `CtsHelper`, `HackLogger`.

- **Name**: `Src/HackPDM/FileManager/HackFileManagerViewModel.Watcher.cs` (`HackFileManagerViewModel` partial, `LiveBatchUpdate`)
  - **Purpose**: Coalesces live `LocalFileWatcher` notifications and applies incremental tree/entry-list/badge updates without full reloads.
  - **Responsibilities**: Classifies batches via `WatcherRules`, refreshes affected current-folder `EntryRow`s via `IQueryEntryList.RefreshRowAsync`, updates `DirectoryNode` local flags, emits folder badge events, and falls back to ancestor folders when an open local folder is deleted.
  - **Callers**: `HackFileManagerViewModel.cs`, `FileManagerState.LocalFilesChanged`.
  - **Callees**: `WatcherRules`, `EntryListRules`, `IQueryEntryList`, `FileManagerState`, `PwaPaths`, `UiDispatcher`.

- **Name**: Pure-C# File Manager Policy/Rules Modules (`Src/HackPDM/FileManager/*Rules.cs`)

| Name | Types | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `Src/HackPDM/FileManager/ActionRules.cs` | `PromptSpec`, `ActionRules` | Authorization & confirmation-prompt policy | Computes `Can*` command gates across selected directory/entries and builds revert/delete confirmation prompt specs | `HackFileManagerViewModel.Commands.cs`, `M4_2FileManagerPolicyTests` | `DirectoryRef`, `EntryRow`, `FileStatus`, `OdooDefaults` |
| `Src/HackPDM/FileManager/ColumnRules.cs` | `ResolvedColumnSpec`, `ColumnRules` | Entry table column layout clamping & defaults | Resolves default headers, clamped widths (`MinWidth=24`), visibility, sort-member fallback, and `OdooEntryColumnID` updates | `HackFileManagerView.EntryList.cs`, `M4_2FileManagerPolicyTests` | `OdooEntryColumnID` (`UiSettings`), `EntryRowKeys` |
| `Src/HackPDM/FileManager/EntryListRules.cs` | `EntryLabelsSnapshot`, `PreparedEntriesPresentation`, `EntryListRules`, `SafeComparableComparer` | Entry list formatting, sorting & change partitioning | Formats status/count labels, sorts rows null/case-insensitively, partitions `LocalPending`/`RemotePending` changes, restores selection | `HackFileManagerViewModel.cs`, `HackFileManagerViewModel.Watcher.cs`, `M4_2FileManagerPolicyTests` | `EntryListResult`, `EntryRow`, `EntryRowKeys`, `FileStatus`, `Converters` |
| `Src/HackPDM/FileManager/FolderBadgeRules.cs` | `FolderBadgeRules` | Transient folder-change badge visuals | Maps `LocalChangeKind` to `( + )`, `( . )`, `( - )` glyphs, accessible titles, and theme color roles | `HackFileManagerView.Tree.cs`, `M4_2FileManagerPolicyTests` | `LocalChangeKind` |
| `Src/HackPDM/FileManager/LayoutRules.cs` | `LayoutRules` | Workspace pane sizing & dock-zone mutation rules | Clamps pane dimensions (`Folders` 190–520, `Details`, `Preview`), computes splitter deltas, and mutates `WorkspaceLayoutSettings` for drop zones | `HackFileManagerView.Layout.cs`, `M4_2FileManagerPolicyTests` | `WorkspaceLayoutSettings`, `WorkspaceLayoutPreset` |
| `Src/HackPDM/FileManager/SelectionRules.cs` | `IndexRange`, `SelectionRules` | Contiguous selection range & group expansion planner | Computes contiguous index ranges, reconciles row selections across refreshes, and identifies collapsed groups needing expansion | `HackFileManagerView.EntryList.cs`, `M4_2FileManagerPolicyTests` | `EntryRow` |
| `Src/HackPDM/FileManager/TreeRules.cs` | `PlannedFolderOrigin`, `TreePlanNode`, `TreeRules` | Filtered directory tree & origin projection | Projects `DirectoryNode` hierarchies into `TreePlanNode` preserving expansion state and formats Synced/Local/Remote origin display | `HackFileManagerViewModel.cs`, `HackFileManagerView.Tree.cs`, `M4_2FileManagerPolicyTests` | `DirectoryNode`, `FolderOriginKind`, `PwaPaths` |
| `Src/HackPDM/FileManager/WatcherRules.cs` | `ClassifiedWatcherBatch`, `WatcherRules` | Filesystem watcher batch classifier | Merges bursts (`LocalChangeBatcher.Merge`), updates `DirectoryNode` local flags, separates file vs directory events, resolves ancestor fallback | `HackFileManagerViewModel.Watcher.cs`, `M4_2FileManagerPolicyTests` | `LocalFileChange`, `LocalChangeBatcher`, `DirectoryNode`, `EntryRow`, `PwaPaths` |

### 3.4 Login & Updates (`Src/HackPDM/Login/`)

- **Name**: `Src/HackPDM/Login/ProfileManagerView.xaml` & `Src/HackPDM/Login/ProfileManagerView.xaml.cs` (`ProfileManagerView : Page`)
  - **Purpose**: Startup and authentication view displaying the active profile badge, cancellable busy card, connection diagnostics, message log, and login/profile actions.
  - **Responsibilities**: Renders Active Profile card with `Sign Out`, dynamic `ResultBanner`, busy `ProgressBar` with `Cancel` button (`CancelOperationCommand`), filterable `StatusMessages` `EntryTableView`, `Configurations…`, `Test Connection`, `Odoo Login`, and JSON Profile menu (`Load`, `Save w/ or w/o password`, `Create Template`).
  - **Callers**: `HomeView` (`NavigatePageMenu.ProfileManager`), `NotLoggedInView`.
  - **Callees**: `AppComposition.CreateProfileManager()`, `ProfileManagerViewModel`, `EntryTableView`, `HackControls.xaml`.

- **Name**: `Src/HackPDM/Login/ProfileManagerViewModel.cs` (`ProfileManagerViewModel : OperationLockedViewModelBase`)
  - **Purpose**: Orchestrates cancellable connection testing, Odoo authentication, automatic client-update enforcement, profile JSON import/export, and status message buffering.
  - **Responsibilities**: Subscribes to `LoginSession` and `IPdmOperationLock`; runs `TestConnectionCommand` (endpoint policy -> DNS -> TCP -> `common.version`), `LoginCommand` (`OdooDefaults` -> `HackUpdater.EnsureUpdatedAsync` -> navigate `HackFileManager`), `CancelOperationCommand` (cancels active `_operationCts`), `LogoutCommand`, `OpenSettingsCommand`, `LoadProfileCommand`/`SaveProfile*`, and status table filtering.
  - **Callers**: `ProfileManagerView`, `AppComposition.CreateProfileManager()`, `UiAutomationCommands.Workflows`.
  - **Callees**: `LoginSession`, `IDialogService`, `INavigationService`, `IFilePickerService`, `ProfileStore`, `ProfileStatusRules`, `HackUpdater`, `OdooDefaults`, `OdooConnection`, `OdooRpc`, `OdooEndpoint`, `SearchOdooViewModel`, `AppComposition.Settings`.

- **Name**: `Src/HackPDM/Login/ProfileStatusRules.cs` (`StatusCounts`, `ProfileStatusRules`)
  - **Purpose**: Pure-C# filtering, counting, area extraction, and formatting helpers for `ProfileManagerViewModel` status logs.
  - **Responsibilities**: Computes `StatusCounts` (info/warning/error/total), extracts distinct areas, matches category/level filters, and formats connection summary labels.
  - **Callers**: `ProfileManagerViewModel`, `M3_2LoginUpdaterTests`.
  - **Callees**: `BasicStatusMessage`, `StatusMessage`.

- **Name**: `Src/HackPDM/Login/HackUpdater.cs` & `Src/HackPDM/Login/UpdateRules.cs` (`HackUpdater`, `UpdateRules`)
  - **Purpose**: Enforces server-mandated or GitHub-published client updates with SHA-256 verification and installer launch/handoff.
  - **Responsibilities**: `UpdateRules.ResolveServerUpdateInfo` validates mandatory (`client_version`) vs recommended (`client_latest_version`) updates against `ClientUpdate.Current` and `client_download_url`/`sha256`; `HackUpdater` prompts via `IDialogService`, downloads/verifies via `ClientUpdate.DownloadInstallerAsync`, calls `HackApp.ShutdownForUpdateAsync()`, and launches the Windows `.exe` (`/CLOSEAPPLICATIONS`) or opens the download folder on Unix.
  - **Callers**: `ProfileManagerViewModel`, `AboutUpdatesViewModel`, `NotLoggedInView`, `M3_2LoginUpdaterTests`.
  - **Callees**: `ClientUpdate`, `UpdateInfo`, `OdooDefaults`, `IDialogService`, `HackApp.ShutdownForUpdateAsync`, `ShellLauncher`, `Process.Start`, `HackLogger`.

### 3.5 Search (`Src/HackPDM/Search/`)

- **Name**: `Src/HackPDM/Search/SearchOdooView.xaml` & `Src/HackPDM/Search/SearchOdooView.xaml.cs` (`SearchOdooView : Page, IDockablePanel`)
  - **Purpose**: Dockable, minimal-collapsible, or detachable search workspace supporting filename/scope queries, multi-rule property filters, and quick vault file actions.
  - **Responsibilities**: Provides full mode (query builder, `Max Results`, `Checked Out to Me`/`Local Only`/`Deleted on Server`, responsive Property Filter Builder, `Active Rules` & `Results` `EntryTableView`s w/ context menu) and minimal bar mode (`MiniBarPanel`); auto-focuses the active search box on open/`Ctrl+F`/mode change; handles Enter/Escape shortcuts (`PageHelpers.ExecuteOnEnterAsync`).
  - **Callers**: `DialogService` (docked in `HomeView.DockedSearchDrawer` or floating window).
  - **Callees**: `AppComposition.SearchOdoo`, `SearchOdooViewModel`, `AppComposition.Dialogs`, `AppComposition.EntryFiles`, `AppComposition.LocateInFileManagerAsync`, `EntryTableView`, `PageHelpers`.

- **Name**: `Src/HackPDM/Search/SearchOdooViewModel.cs` (`SearchOdooViewModel : OperationViewModel`, `ActionAlert`)
  - **Purpose**: Holds search criteria, property rules, operator lists, and search results, executing superseding vault searches and checkout/open actions.
  - **Responsibilities**: Owns `NameFilter`, `MaxResults`, `SelectedNameOp`, scope flags, property filter builder state, `SearchResults`, and commands (`AddProperty`, `RemoveProperty`, `Search` with `AllowConcurrentExecutions = true` + `_searchCts` superseding, `Clear`, `Checkout`, `CheckoutAndOpen`, `UndoCheckout`); lazily loads `HpProperty` definitions via `IQuerySearch`.
  - **Callers**: `SearchOdooView`, `AppComposition.SearchOdoo`, `ProfileManagerViewModel`, `OdooSettingsViewModel`, `UiAutomationCommands`.
  - **Callees**: `IQuerySearch`, `IPdmWorkflowService`, `IEntryFileService`, `IDialogService`, `IOperationReporter`, `SearchRules`, `HpProperty`, `CtsHelper`.

- **Name**: `Src/HackPDM/Search/SearchRules.cs` (`SearchRules`)
  - **Purpose**: Pure-C# query validation and `EntrySearchQuery` builder for search inputs and typed property filter rules.
  - **Responsibilities**: Exposes operator lists, validates `MaxResults`, parses typed property values (`PropertyType`), determines `CanSearch`, and builds `EntrySearchQuery`.
  - **Callers**: `SearchOdooViewModel`, `M4_2SearchAndCommonLogicTests`.
  - **Callees**: `EntrySearchQuery`, `Operators`, `PropertyType`, `HpProperty`.

### 3.6 Dependency Graph UI (`Src/HackPDM/Graph/`)

- **Name**: `Src/HackPDM/Graph/DependencyGraphView.xaml` & `Src/HackPDM/Graph/DependencyGraphView.xaml.cs` (`DependencyGraphView : Page`)
  - **Purpose**: Interactive assembly/part dependency graph workspace combining a collapsible `FolderTreeView`/file picker, virtualized zoomable `NodeGraphView` canvas, and reusable `EntryDetailTabs` 5-tab inspector.
  - **Responsibilities**: Hosts header toolbar (`Folders`/`Files` toggles, `Refresh` `F5`), searchable `FolderTreeView` & multi-select `FilesList`, center canvas (direction chips, zoom controls, `Limits` flyout with Reset, `Clear` path-focus pill, `NodeGraphView` w/ context menu), and bottom `DetailsPanel` (thumbnail via `PreviewImageLoader`, `Graph around it`, `Show in file manager`, `EntryDetailTabs`).
  - **Callers**: `HomeView` (`NavigatePageMenu.DependencyGraph`), `HackFileManagerViewModel.Commands.cs` (`ShowSelectedInGraph`).
  - **Callees**: `DependencyGraphViewModel`, `NodeGraphView`, `GraphViewRules`, `FolderTreeView`, `EntryDetailTabs`, `AppComposition.EntryDetails`, `AppComposition.LocateInFileManagerAsync`, `AppComposition.Theme`, `DirectoryTreeBuilder`, `PreviewImageLoader`, `ClipboardHelper`.

- **Name**: `Src/HackPDM/Graph/DependencyGraphViewModel.cs` (`GraphEntryItem`, `GraphDetailTab`, `DependencyGraphViewModel : ObservableObject, IDisposable`, `OpSlot`)
  - **Purpose**: Manages graph tree/file data, background `DependencyGraphLoader` expansion, direction/depth/breadth filtering, layout calculation, and memoized selected-node detail loading (`EntryDetailStore`).
  - **Responsibilities**: Loads `DirectoryNode` tree (`IQueryTree`) + folder `HpEntry` lists; loads `DependencyGraph` via `DependencyGraphLoader.LoadAsync`; filters & lays out graph via `GraphFilter` and `GraphLayout`; tracks path-isolation focus and `EntryDetailStore` collections; consumes `FileManagerState.TakePendingGraphRoots()`.
  - **Callers**: `DependencyGraphView`.
  - **Callees**: `IQueryTree`, `IQueryEntryDetails`, `EntryDetailStore`, `FileManagerState`, `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `GraphViewRules`, `HpDirectory.GetEntriesAsync`, `HackLogger`.

- **Name**: `Src/HackPDM/Graph/GraphViewRules.cs` (`GraphThemeTransitionKind`, `GraphThemeTransition`, `FocusNodePlan`, `GraphViewRules`)
  - **Purpose**: Pure-C# theme transition, formatting, and path-isolation helpers for the Dependency Graph UI.
  - **Responsibilities**: Classifies theme change impact (`GraphThemeTransitionKind`), maps `GraphDirection`, formats node counts and detail subtitles, and computes `FocusNodePlan` (`ComputePathNodeIds`).
  - **Callers**: `DependencyGraphViewModel`, `DependencyGraphView`, `M3_2GraphLogicTests`.
  - **Callees**: `DependencyGraph`, `GraphDirection`, `GraphTheme`, `GraphThemes`.

- **Name**: `Src/HackPDM/Graph/NodeGraphView.cs` (`NodeGraphView : Grid`, `NodeVisual`, `LinkVisual`)
  - **Purpose**: High-performance custom pan/zoom interactive DAG canvas with background `LinkRaster` rasterization, virtualized node boxes, and overview LoD rendering.
  - **Responsibilities**: Tracks `PanX`/`PanY`/`Zoom` (`0.1`–`4.0`); uses `LinkRaster` + `WriteableBitmap` off-thread for grid dots, cubic Bezier edges, and viewport-culled overview thumbnails above `MaxDetailedNodes`; debounces `UpdateLitLinks()` (`RasterDebounceMs = 40`) inside `RenderLinksAsync` after layout/pan settle; virtualizes node boxes inside viewport bounds; handles pointer pan/drag/hover/double-click/wheel zoom, focus dimming, context menus, and `ZoomToFit`/`ZoomToNode`/`ZoomBy`.
  - **Callers**: `DependencyGraphView`.
  - **Callees**: `GraphLayout`, `GraphLayoutModels`, `LinkRaster`, `GraphTheme`, `GraphThemes`, `WriteableBitmap`, `HackLogger`.

### 3.7 Settings (`Src/HackPDM/Settings/`)

- **Name**: `Src/HackPDM/Settings/ApplicationSettingsView.xaml` & `Src/HackPDM/Settings/ApplicationSettingsView.xaml.cs` (`ApplicationSettingsView : Page`)
  - **Purpose**: Tabbed preferences hub hosting Theme, Status, Accessibility, and About & Updates sections.
  - **Responsibilities**: Hosts `SettingsSections` (`TabView`) and `SectionFrame` embedding `ThemeEditorView`, `StatusSettingsView`, `AccessibilitySettingsView`, and `AboutUpdatesView`, refreshing `StatusSettingsView` when opened.
  - **Callers**: `HomeView` (`NavigatePageMenu.Settings`).
  - **Callees**: `ThemeEditorView`, `StatusSettingsView`, `AccessibilitySettingsView`, `AboutUpdatesView`.

- **Name**: `Src/HackPDM/Settings/AccessibilitySettingsView.xaml` & `Src/HackPDM/Settings/AccessibilitySettingsView.xaml.cs` (`AccessibilitySettingsView : Page`)
  - **Purpose**: Provides live UI controls for text scale, high-contrast text mode, and comfortable row spacing.
  - **Responsibilities**: Binds `TextSizeCombo`, `HighContrastToggle`, and `RowSpacingToggle` directly to `AccessibilityService` and `ThemeService`.
  - **Callers**: `ApplicationSettingsView` (`AccessibilityTab`).
  - **Callees**: `AccessibilityService`, `AccessibilitySettings`, `AppComposition.Theme`, `UIStorage`.

- **Name**: `Src/HackPDM/Settings/AboutUpdatesView.xaml`, `Src/HackPDM/Settings/AboutUpdatesView.xaml.cs` & `Src/HackPDM/Settings/AboutUpdatesViewModel.cs` (`AboutUpdatesView : Page`, `AboutUpdatesViewModel : ObservableObject, IDisposable`)
  - **Purpose**: Displays client build/runtime/license metadata, logs/documentation links, and manual update checking/installation.
  - **Responsibilities**: Displays `ClientVersion`, `RuntimeInfo`, server update policy, `Check for Updates`, `Download & Install`, `Release Notes`, `Open Logs Folder`, and `Project Documentation`; refreshes on `Session` version checks.
  - **Callers**: `ApplicationSettingsView` (`AboutTab`).
  - **Callees**: `HackUpdater`, `ClientUpdate`, `AppComposition.Session`, `AppComposition.Dialogs`, `ShellLauncher`, `HackLogger.LogDirectory`.

- **Name**: `Src/HackPDM/Settings/ConfigurationView.xaml` & `Src/HackPDM/Settings/ConfigurationView.xaml.cs` (`ConfigurationView : Page`)
  - **Purpose**: Settings container stacking the Odoo Connection (`OdooSettingsView`) and Local Folders (`HackSettingsView`) cards.
  - **Responsibilities**: Hosts scrollable layout embedding `OdooSettingsView` and `HackSettingsView`.
  - **Callers**: `HomeView` (`NavigatePageMenu.Configuration`), `NotLoggedInView`, `ProfileManagerViewModel`.
  - **Callees**: `OdooSettingsView`, `HackSettingsView`.

- **Name**: `Src/HackPDM/Settings/OdooSettingsView.xaml`, `Src/HackPDM/Settings/OdooSettingsView.xaml.cs`, `Src/HackPDM/Settings/OdooSettingsViewModel.cs` & `Src/HackPDM/Settings/OdooSettingsRules.cs`
  - **Purpose**: Manages Odoo server address, port, HTTPS toggle, database, user login, and password/API key configuration guarded by `IPdmOperationLock`.
  - **Responsibilities**: View/ViewModel (`OperationLockedViewModelBase`) binds endpoint and credential fields (`PasswordBox` synced cleanly without cursor jump); `OdooSettingsRules` (`EndpointValidationResult`, `CredentialSavePlan`, `CredentialPersistenceAction`) normalizes endpoints, warns on plain HTTP to non-loopback hosts, persists credentials via `OdooDefaults.SaveCredentials()`, and notifies `ProfileManagerViewModel` / `SearchOdooViewModel`.
  - **Callers**: `ConfigurationView`, `M3_2OdooSettingsLogicTests`.
  - **Callees**: `AppComposition.CreateOdooSettings()`, `AppComposition.Dialogs`, `OdooDefaults`, `OdooEndpoint`, `UIStorage`, `ProfileManagerViewModel`.

- **Name**: `Src/HackPDM/Settings/HackSettingsView.xaml`, `Src/HackPDM/Settings/HackSettingsView.xaml.cs`, `Src/HackPDM/Settings/HackSettingsViewModel.cs` & `Src/HackPDM/Settings/HackSettingsRules.cs`
  - **Purpose**: Configures the local workspace vault (`PWA`) folder and temporary preview/download folder with validation against nested/overlapping paths.
  - **Responsibilities**: View/ViewModel (`OperationLockedViewModelBase`) binds paths, opens folder pickers, saves settings, and calls `AppComposition.OnVaultPathChangedAsync` on PWA change; `HackSettingsRules` normalizes paths, blocks overlapping/nested PWA & Temp paths (`ArePathsOverlapping`), and checks writeability.
  - **Callers**: `ConfigurationView`, `M3_2HackSettingsLogicTests`.
  - **Callees**: `AppComposition.CreateHackSettings()`, `AppComposition.Dialogs`, `AppComposition.FilePickers`, `AppComposition.OnVaultPathChangedAsync`, `HackDefaults`, `UIStorage`.

- **Name**: `Src/HackPDM/Settings/OdooFileTypeManagerView.xaml`, `Src/HackPDM/Settings/OdooFileTypeManagerView.xaml.cs`, `Src/HackPDM/Settings/OdooFileTypeManagerViewModel.cs` & `Src/HackPDM/Settings/OdooFileTypeRules.cs`
  - **Purpose**: Secondary tool window displaying read-only server-configured `hp.type` file types and `hp.entry.name.filter` exclusion rules.
  - **Responsibilities**: Loads `OdooLookupCache` entries, debounces (120ms) search filtering via `OdooFileTypeRules` (`OdooSessionEpoch`), binds `FilteredTypes` & `FilteredFilters` `EntryTableView`s, and closes on `Escape`.
  - **Callers**: `HackFileManagerView`, `M3_2OdooFileTypeLogicTests`.
  - **Callees**: `OdooLookupCache`, `WindowHelper.CloseWindowAsync`, `EntryTableView`, `HpType`, `HpEntryNameFilter`.

- **Name**: `Src/HackPDM/Settings/StatusSettingsView.xaml`, `Src/HackPDM/Settings/StatusSettingsView.xaml.cs` & `Src/HackPDM/Settings/StatusSettingsViewModel.cs`
  - **Purpose**: Configures Status Log retention limits, auto-close preference, download resume persistence, and clears saved download state or status logs.
  - **Responsibilities**: `OperationLockedViewModelBase` editing `LogHistoryLimit` (10–1,000,000), `AutoCloseAfterSuccess`, `PersistDownloadState`; invokes `ClearSavedDownloadCommand`, `ClearStatusLogsCommand`, and `SaveCommand` updating `AppComposition.StatusLog`.
  - **Callers**: `ApplicationSettingsView` (`StatusTab`), `StatusDialogView`.
  - **Callees**: `AppComposition.CreateStatusSettings()`, `AppComposition.StatusLog`, `AppComposition.Dialogs`, `AppComposition.Workflow`, `UIStorage`.

### 3.8 Status & Progress (`Src/HackPDM/Status/`)

- **Name**: `Src/HackPDM/Status/StatusDialogView.xaml` & `Src/HackPDM/Status/StatusDialogView.xaml.cs` (`StatusDialogView : Page, IDockablePanel`, `CategoryMeta`)
  - **Purpose**: Dockable/detachable live PDM operation console showing resumable downloads, `x:Load`-deferred 3-pane logs, byte/file counters, ETA, pause/cancel controls, and minimal status-strip hover popups.
  - **Responsibilities**: Defers `FullStatusRoot` via `x:Load="{x:Bind IsFullMode, Mode=OneWay}"` so minimal mode skips instantiating the 3 `EntryTableView` log tables until expanded (`WireFullStatusIfLoaded`); full mode renders Resumable Download banner, `Operations` / `Info` / `Warnings & Errors` panes, `ProgressBar` + throughput/ETA chips, `Auto-close`, `Pause`/`Resume`, `Cancel`, `Logs Folder`, `Copy Diagnostics`, `Configure Settings`, `Minimal`, `Dock`/`Detach`, and `Close`; Minimal strip (`MinimalStatusRoot`) renders clickable hover pills opening a floating `HoverCard` in `HomeView`'s `ShellOverlayCanvas` (when docked) or `StatusHoverPopup` (when detached).
  - **Callers**: `DialogService` (docked in `HomeView.DockedStatusDrawer` or floating window).
  - **Callees**: `AppComposition.StatusLog`, `StatusDialogViewModel`, `HomeView.ShowOverlay`/`HideOverlay`, `PopupPositioner`, `AppComposition.Dialogs`, `ShellLauncher.OpenFolder`, `ClipboardHelper`, `HackLogger`.

- **Name**: `Src/HackPDM/Status/StatusDialogViewModel.cs` (`StatusDialogViewModel : OperationLockedViewModelBase`, `DebouncedSetting<T>`)
  - **Purpose**: Aggregates streamed operation logs (`LogDrainBuffer`) and progress/throughput metrics (`TransferProgressModel`) with pause/cancel/diagnostics/auto-close controls.
  - **Responsibilities**: Routes live `StatusMessage` logs into `ObservableRingBuffer<BasicStatusMessage>` collections, drains incrementally on the UI dispatcher and in a single pass on completion (`FlushPendingLogsCore(drainAllPriority: true)`), computes ETA/throughput via `TransferProgressModel`, manages `OperationCts` & `OperationPauseController`, exports redacted diagnostics (`HackLogger`), handles resumable download actions, and raises `OperationCompleted`.
  - **Callers**: `AppComposition.StatusLog`, `StatusDialogView`, `StatusWindowReporter`, `StatusSettingsViewModel`, `HackFileManagerViewModel`, `UiAutomationCommands`.
  - **Callees**: `LogDrainBuffer`, `TransferProgressModel`, `IPdmWorkflowService`, `ObservableRingBuffer<T>`, `OperationPauseController`, `LogRedactor`, `UIStorage`, `HackLogger`, `UiDispatcher`.

- **Name**: `Src/HackPDM/Status/StatusWindowReporter.cs` (`StatusWindowReporter : IOperationReporter`, `OperationScope`, `OperationState`)
  - **Purpose**: Implements Core's `IOperationReporter` to bridge background PDM progress/logs/dialogs to the UI status drawer and message boxes.
  - **Responsibilities**: Streams `StatusMessage` logs, manages `BeginOperation()` / `BeginTrackingScope()` / `Complete()` / `SetTotal` / `SetProcessed` / `Advance` / `AddDownloadedBytes` / `AddUploadedBytes` / `PauseController` / `ShowWindow` / `NotifyAsync` / `ConfirmAsync`, and supports silent cancellation (`CancelSilent`).
  - **Callers**: `AppComposition.Reporter`, `PdmWorkflowService`, `EntryFileService`, `HackFileManagerViewModel.*`, `SearchOdooViewModel`.
  - **Callees**: `StatusDialogViewModel`, `IDialogService`, `HackLogger`.

- **Name**: `Src/HackPDM/Status/LogDrainBuffer.cs` (`LogDrainBatch`, `LogDrainBuffer`)
  - **Purpose**: Thread-safe coalescing log buffer decoupling high-rate background logs from bounded UI collection drains.
  - **Responsibilities**: Queues log items, caps incremental UI drain ticks (`IncrementalBatchCap`), and supports single-pass completion drain (`drainAllPriority: true`) enforcing `MaxHistory`.
  - **Callers**: `StatusDialogViewModel`, `M4_2StatusLogicTests`.
  - **Callees**: `BasicStatusMessage`, `StatusMessage`.

- **Name**: `Src/HackPDM/Status/TransferProgressModel.cs` (`OperationOutcome`, `TransferChannelSnapshot`, `ProgressSnapshot`, `UiProgressState`, `TransferProgressModel`, `TransferChannel`)
  - **Purpose**: Pure-C# state machine tracking token-gated operations, download/upload channels, bytes/items counts, moving throughput, ETA formatting, and per-operation error isolation.
  - **Responsibilities**: Prevents stale callbacks from earlier cancelled runs from clobbering active progress and formats ETA, byte totals, Mbps rates (`TransferRateTracker`), and overall percentages.
  - **Callers**: `StatusDialogViewModel`, `M4_2StatusLogicTests`.
  - **Callees**: `TransferRateTracker`, `ByteSize.Format`, `Stopwatch`.

### 3.9 Themes (`Src/HackPDM/Themes/`)

- **Name**: `Src/HackPDM/Themes/ThemeEditorView.xaml`, `Src/HackPDM/Themes/ThemeEditorView.xaml.cs` & `Src/HackPDM/Themes/ThemeEditorViewModel.cs` (`SampleRow`, `ThemeEditorView : Page`, `ThemeColorItem`, `ThemeEditorViewModel : OperationLockedViewModelBase`)
  - **Purpose**: Live theme customization editor pairing palette/corner-style presets, live `ColorPicker` role editors, and a phased live Material component preview gallery.
  - **Responsibilities**: Binds `PaletteName` (`Light`/`Dark`/`NavyBlue`/`System`), `FormName` (`Compact`/`Default`/`Modern`/`Fancy`), `ShowTreeBranchLines`, color role list, live `ColorPicker` + hex `TextBox`, `Save`/`Revert`/`ResetPalette`/`ResetAll` commands, and phased `x:Load` preview gallery.
  - **Callers**: `ApplicationSettingsView` (`ThemeTab`), `AppComposition.CreateThemeEditor()`.
  - **Callees**: `ThemeService`, `ThemeRules`, `MaterialRoles`, `ThemePresets`, `AppComposition.Dialogs`, `TreeBranchGuides`, `EntryTableView`.

- **Name**: `Src/HackPDM/Themes/ThemeService.cs` (`ThemeService`, `ThemeDictionaryBinding`)
  - **Purpose**: Applies Material color palettes, shape styles, high-contrast overrides, alternating table row tints (`TableViewRowBackgroundAlternate`), and per-role custom hex overrides across the live XAML resource tree.
  - **Responsibilities**: Applies startup `Compact.xaml` resource management and palette/shape resources (`ApplyStartupResources`, `Attach`, `SetPalette`, `SetForm`, `SetHighContrastText`, `SetShowTreeBranchLines`, `SetColor`, `Save`, `Revert`); recolors live `ThemeDictionaries` including alternating row brushes, coalesces color-picker drag updates (`ColorDragCoalesceMs = 30`), computes `GraphTheme`, raises `ThemeChanged` and `BranchLinesChanged`, and persists `UIStorage.GlobalData.Theme`.
  - **Callers**: `HackApp`, `AppComposition.Theme`, `ThemeEditorViewModel`, `AccessibilityService`, `HackFileManagerView`, `DependencyGraphView`, `EntryTableView`, `SmokeTestRunner`.
  - **Callees**: `ThemeRules`, `ThemePresets`, `MaterialRoles`, `GraphThemes`, `UIStorage`, `UiColors`, `HackLogger`.

- **Name**: `Src/HackPDM/Themes/ThemeRules.cs` (`ThemeRules`)
  - **Purpose**: Pure-C# helper functions for theme preset/scheme resolution, equality checks, and restart detection.
  - **Responsibilities**: Provides `EffectiveScheme`, `DisplayScheme`, `CloneSettings`, `SettingsEqual`, `DictionariesEqual`, `DropUnknownOverrides`, `ResolveStartupDark`, `NeedsRestart`, `PresetApplies`, and `StyleNeedsRestart`.
  - **Callers**: `ThemeService`, `ThemeEditorViewModel`, `HackApp`, `M3_1ThemeLogicTests`.
  - **Callees**: `ThemeSettings`, `ThemePresets`, `FormName`, `AppThemeMode`.

### 3.10 UI Automation (`Src/HackPDM/Automation/`)

- **Name**: `Src/HackPDM/Automation/AutomationHost.cs` (`AutomationHost`)
  - **Purpose**: Bootstraps the in-process UI/Core automation bridge server, plugin loader, window registry, and live event hooks.
  - **Responsibilities**: Parses `AutomationOptions.FromEnvironment()`; fills `AutomationRegistry.Shared` with `CoreAutomationCommands` (51) + `UiAutomationCommands` (32) + built-ins (4) = **87** commands; subscribes to `AppComposition.Reporter.Logged`, `AppComposition.Session.MessageLogged`, `MessageBox.DialogChanged`, `AutomationWindows.Changed`, `HomeView.ContentFrame.Navigated`, `AppComposition.LocalFiles.Changed`, and `registry.Invoked`; tracks windows; loads `IAutomationPlugin`s; defers `AutomationBridgeServer` start until `HomePage.Loaded` (`DispatcherQueuePriority.Low`).
  - **Callers**: `HackApp.OnLaunched`, `HackApp.MainWindow_Closing`, `HackApp.ShutdownForUpdateAsync`, `WindowHelper`.
  - **Callees**: `AutomationOptions`, `AutomationRegistry`, `AutomationBridgeServer`, `CoreAutomationCommands`, `UiAutomationCommands`, `AutomationPluginLoader`, `AutomationWindows`, `AppComposition`, `HackLogger`.

- **Name**: `Src/HackPDM/Automation/UiAutomationCommands.cs` & `Src/HackPDM/Automation/UiAutomationCommands.Workflows.cs` (`UiAutomationCommands` partial)
  - **Purpose**: Registers all **32** UI, Navigation, Panel, Visual-Tree, Dialog, ViewModel, Operation, FileManager, and Session RPC commands on `AutomationRegistry` using the `CommandGroup` + `AddUi`/`AddVm` DSL.
  - **Responsibilities**:
    - `UiAutomationCommands.cs` (24 commands): `nav.{current,pages,go,back}`, `panels.{status,search}`, `ui.{snapshot,find,element,act,wait_for,screenshot,close_window}`, `dialogs.{list,respond}`, `vm.{list,describe,get,set,invoke,call}`, `operations.{cancel,toggle_pause,status}`.
    - `UiAutomationCommands.Workflows.cs` (8 commands): `file_manager.{state,open_folder,select_entries,action,refresh}` and `session.{login,logout,apply_profile}` (serialized via `SessionGate` + `IPdmOperationLock`).
  - **Callers**: `AutomationHost.Initialize`.
  - **Callees**: `AutomationRegistry`, `UiInspector`, `UiThread`, `AutomationWindows`, `ViewModelAutomation`, `AppComposition`, `HomeView`, `HackFileManagerView`, `ProfileManagerViewModel`, `MessageBox`, `ProfileStore`.

- **Name**: `Src/HackPDM/Automation/UiInspector.cs` (`UiQuery`, `UiInspector`)
  - **Purpose**: Unified live XAML visual-tree inspector, user-interaction synthesizer, and PNG screenshot capturer.
  - **Responsibilities**: Walks XAML visual tree assigning deterministic element IDs (`Snapshot`, `Find`, `Describe`, `DescribeWithAncestors`, `DescribeWindow`); executes `SupportedActions` (`invoke`/`toggle`/`set_text`/`set_value`/`select`/`expand`/`collapse`/`focus`/`scroll_into_view`) via `AutomationPeer`s and control fallbacks (`PerformAsync`); captures element/window BGRA pixels (`CapturePixelsAsync` via `RenderTargetBitmap`, encoded off-thread by `PngEncoder.FromBgra`).
  - **Callers**: `UiAutomationCommands`.
  - **Callees**: `UiThread`, `AutomationWindows`, `RenderTargetBitmap`, `VisualTreeHelper`, `FrameworkElementAutomationPeer`.

- **Name**: `Src/HackPDM/Automation/UiThread.cs` (`UiThread`, `AutomationWindows`)
  - **Purpose**: Marshals automation inspection/actions onto the WinUI/Uno dispatcher thread and maintains weak-referenced open window tracking.
  - **Responsibilities**: `UiThread.RunAsync`/`WaitUntilAsync` via `DispatcherQueue`; `AutomationWindows` tracks registered windows and raises `Changed` (`Action<int, Window, bool>`).
  - **Callers**: `AutomationHost`, `UiAutomationCommands.*`, `UiInspector`, `ViewModelAutomation`, `WindowHelper`, `PipWindow`.
  - **Callees**: `UiDispatcher`, `HackApp.Window`, `DispatcherQueue`.

- **Name**: `Src/HackPDM/Automation/ViewModelAutomation.cs` & `Src/HackPDM/Automation/ViewModelRules.cs` (`LiveViewModel`, `ViewModelAutomation`, `ViewModelRules`)
  - **Purpose**: Reflection-based command/property/method inspector and invoker for live ViewModels with deterministic framework-property pruning.
  - **Responsibilities**: Lists live ViewModel instances; inspects/reads/writes properties, invokes `ICommand`s, and calls methods with JSON coercion; `ViewModelRules` filters out `DependencyObject` / `ICommand` framework clutter.
  - **Callers**: `UiAutomationCommands.*` (`vm.*`, `file_manager.action`, `operations.status`), `ViewModelDiscoveryPolicyTests`.
  - **Callees**: `UiThread`, `AppComposition`, `HomeView`, `CommunityToolkit.Mvvm.Input.IRelayCommand`.

### 3.11 Shared Controls (`Src/HackPDM/Controls/`)

- **Name**: `Src/HackPDM/Controls/DetailCellTemplates.xaml` & `Src/HackPDM/Controls/DetailCellTemplates.xaml.cs` (`DetailCellTemplates : ResourceDictionary`)
  - **Purpose**: Compiled `x:DataType` `DataTemplate` library for `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, and `VersionRow` columns.
  - **Responsibilities**: Defines shared detail inspector table cell templates consumed by `EntryDetailTabs` in both File Manager and Dependency Graph.
  - **Callers**: `App.xaml`, `EntryDetailTabs`.
  - **Callees**: `HackPDM.Core.Services.*Row`, `Infrastructure/Converters.cs`.

- **Name**: `Src/HackPDM/Controls/EntryDetailStore.cs` (`EntryDetailStore`, `TableColumnSpec`, `TableColumns`)
  - **Purpose**: Shared memoized 5-tab entry detail state store and declarative `TableViewColumn` builder.
  - **Responsibilities**: Holds `History`, `Parents`, `Children`, `Properties`, and `Versions` `RangeObservableCollection`s; tracks `_loadedEntryKey` + `_loadedTabs` so re-selecting an already-loaded tab for the same entry skips duplicate RPCs; exposes `TableColumns` helper building `TableViewTemplateColumn`s from `TableColumnSpec`.
  - **Callers**: `HackFileManagerViewModel.Inspector.cs`, `DependencyGraphViewModel`, `EntryDetailTabs`, `SearchOdooView`, `StatusDialogView`, `ProfileManagerView`, `OdooFileTypeManagerView`.
  - **Callees**: `IQueryEntryDetails`, `RangeObservableCollection<T>`, `PdmConstants`, `WinUI.TableView`.

- **Name**: `Src/HackPDM/Controls/EntryDetailTabs.cs` (`EntryDetailTabs : TabView`, `DetailCol`, `TabSpec`)
  - **Purpose**: Reusable five-tab entry detail inspector control (`History`, `Where Used`, `Dependents`, `Properties`, `Info`) with lazy per-tab `EntryTableView` realization.
  - **Responsibilities**: Realizes each tab's `EntryTableView` only when first activated, configures shared declarative columns (`DetailCol` compact/full widths), applies alternating row tinting, and raises `TableRealized` for host context menus/double-click actions.
  - **Callers**: `HackFileManagerView.xaml`, `HackFileManagerView.xaml.cs`, `DependencyGraphView.xaml`, `DependencyGraphView.xaml.cs`.
  - **Callees**: `EntryDetailStore`, `EntryTableView`, `DetailCellTemplates`, `PdmConstants`.

- **Name**: `Src/HackPDM/Controls/EntryListGrouping.cs` (`EntryGroupHeader`, `EntryGroupTemplateSelector`, `EntryListGrouping`, `SelectorGroupDescription`)
  - **Purpose**: Implements cross-platform entry grouping (`CollectionViewSource` on Windows vs flattened header+row `ListView` models on Uno Desktop).
  - **Responsibilities**: Groups entries by key selector, maintains `IsExpanded` + chevron glyph + count text on `EntryGroupHeader`, builds alternating-row sets for grouped rows, and selects header/row templates.
  - **Callers**: `HackFileManagerView.EntryList.cs`, `HackFileManagerView.xaml`.
  - **Callees**: `EntryRow`, `WinUI.TableView.TableView` (`#if WINDOWS`).

- **Name**: `Src/HackPDM/Controls/EntrySelectionRules.cs` & `Src/HackPDM/Controls/EntryTableView.cs` (`EntrySelectionRules`, `EntryTableView : WinUI.TableView.TableView`, `RowHighlightHost`, `HighlightPalette`)
  - **Purpose**: Deterministic click/Shift/Ctrl table selection, theme-aware alternating row tinting, crisp selection/hover overlays, and Uno/WinUI `TableView` layout fixes.
  - **Responsibilities**: `EntrySelectionRules` plans single/toggle/Shift-range selections; `EntryTableView` exposes `UseAlternatingRowColorsProperty`, maintains per-row `RowHighlightHost` tint/selection/hover layers synced with `ThemeService`, avoids selection churn via `SetSelectionBatch`, and repairs `TableViewRow` layout via `[UnsafeAccessor]` on `!WINDOWS`.
  - **Callers**: `HackFileManagerView.*`, `EntryDetailTabs`, `ProfileManagerView`, `SearchOdooView`, `StatusDialogView`, `OdooFileTypeManagerView`, `ThemeEditorView`, `M4_2SearchAndCommonLogicTests`.
  - **Callees**: `EntrySelectionRules`, `ThemeService`, `SelectionExtensions`, `UiHelpers`, `RowSizing`, `WinUI.TableView`.

- **Name**: `Src/HackPDM/Controls/FolderIcon.xaml` & `Src/HackPDM/Controls/FolderIcon.xaml.cs` (`FolderIcon : UserControl`, `FolderPalette`)
  - **Purpose**: Vector folder icon control visualizing open/closed states, vault root, and Synced / LocalOnly (`+`) / RemoteOnly (dot) badges.
  - **Responsibilities**: Exposes `Origin`, `IsOpen`, `IsRoot`, `IconSize` dependency properties and toggles vector styles/badges.
  - **Callers**: `FolderTreeView.xaml`, `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `FolderOriginKind` (`TreeData.cs`).

- **Name**: `Src/HackPDM/Controls/FolderTreeView.xaml` & `Src/HackPDM/Controls/FolderTreeView.xaml.cs` (`FolderTreeView : UserControl`)
  - **Purpose**: Reusable folder-tree pane card with branch-guide toggle, expand/collapse controls, shared node template, loading overlay, and optional header/filter/empty/footer slots.
  - **Responsibilities**: Encapsulates `TreeView`, `FolderIcon`, `TreeBranchGuides`, loading overlay (`IsLoading`, `LoadingStatus`), and node expansion/selection events shared between File Manager and Dependency Graph.
  - **Callers**: `HackFileManagerView.xaml`, `HackFileManagerView.Tree.cs`, `DependencyGraphView.xaml`, `DependencyGraphView.xaml.cs`.
  - **Callees**: `TreeData`, `FolderIcon`, `TreeBranchGuides`, `PageHelpers`, `AppComposition.Theme`.

- **Name**: `Src/HackPDM/Controls/PaneSplitter.cs` (`PaneSplitter : UserControl`)
  - **Purpose**: Pointer-captured draggable horizontal/vertical splitter bar emitting drag deltas and completion notifications.
  - **Responsibilities**: Captures pointer drags, sets resize cursor on Windows, draws visual grip, and raises `DragDelta` / `DragCompleted`.
  - **Callers**: `HomeView`, `HackFileManagerView`, `DependencyGraphView`.
  - **Callees**: `Microsoft.UI.Input.InputSystemCursor`, `Application.Current.Resources`.

- **Name**: `Src/HackPDM/Controls/RowSizing.cs` (`GroupedEntryColumnWidths`, `RowSizing`)
  - **Purpose**: Scales list/table/tree row heights, font sizes, and grouped column widths dynamically from `AccessibilitySettings`.
  - **Responsibilities**: Tracks weak-referenced targets for `BaseHeight`, `BaseFontSize`, and `ScalesColumns` refreshed by `RefreshAll()`.
  - **Callers**: `HackFileManagerView`, `DependencyGraphView`, `EntryTableView`, `AccessibilityService`.
  - **Callees**: `AccessibilityService`, `UIStorage`, `Windows.UI.ViewManagement.UISettings`.

- **Name**: `Src/HackPDM/Controls/TreeBranchGeometry.cs` & `Src/HackPDM/Controls/TreeBranchGuides.cs` (`BranchAncestorNode`, `BranchRectSpec`, `BranchRowGeometryInput`, `TreeBranchGeometry`, `TreeBranchGuides : Canvas`, `CachedDrawKey`, `TreeRenderState`)
  - **Purpose**: Draws cached tree-view connector lines and highlights active-path ancestry in `TreeView` controls.
  - **Responsibilities**: `TreeBranchGeometry` calculates ancestor continuation flags and segment rectangles; `TreeBranchGuides` pools elements, skips redundant redraws via `CachedDrawKey`, and toggles visibility via `ThemeService.ShowTreeBranchLines`.
  - **Callers**: `FolderTreeView`, `HackFileManagerView.Tree.cs`, `DependencyGraphView`, `ThemeEditorViewModel`, `M4_2SearchAndCommonLogicTests`.
  - **Callees**: `TreeData`, `AppComposition.Theme`, `UIStorage`.

- **Name**: `Src/HackPDM/Controls/TreeData.cs` (`FolderOriginKind`, `TreeData : ObservableObject`, `TreeViewExtensions`, `DirectoryTreeBuilder`)
  - **Purpose**: Observable tree-node view model and synchronous/sliced-async builder turning `DirectoryNode`s into `TreeViewNode`s.
  - **Responsibilities**: Exposes `DirectoryRef`, `Origin`, `IsRootNode`, `IsExpanded`, `HasUnrealizedChildren`, `SubfolderCountText`, `TooltipText`; builds tree structures asynchronously in slices and resolves nodes by full path.
  - **Callers**: `FolderTreeView`, `HackFileManagerView.Tree.cs`, `DependencyGraphView`, `TreeBranchGuides`, `FolderIcon`.
  - **Callees**: `DirectoryNode`, `DirectoryRef`, `TreePlanNode`, `PlannedFolderOrigin`, `PwaPaths`, `UiDispatcher`.

### 3.12 Dialogs, Storage, Windowing & Infrastructure

| Name | Types | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `Src/HackPDM/Dialogs/DialogRules.cs` | `PanelToggleAction`, `DialogRules` | Modal dialog & dock-panel policy rules | Plans panel toggle/dock/detach transitions, dialog sizing bounds, and confirmation rules | `DialogService`, `MessageBox`, `M3_1DialogPolicyTests` | `PdmEnums` |
| `Src/HackPDM/Dialogs/DialogService.cs` | `IDialogService`, `DialogService`, `PanelSpec<TPage>`, `DockablePanelController<TPage>` | Central dialog & dockable/detachable tool-window controller | Shows `MessageBox` (honoring `AutomationDialogScope` and Win32 fallback); toggles Search & Status between `HomeView` docked drawers and detached windows | `AppComposition.Dialogs`, `HomeView`, `StatusWindowReporter`, all ViewModels, `UiAutomationCommands` | `MessageBox`, `DialogRules`, `HomeView`, `StatusDialogView`, `SearchOdooView`, `WindowHelper`, `AutomationDialogScope`, `UIStorage`, `UiDispatcher` |
| `Src/HackPDM/Dialogs/FilePickerService.cs` | `IFilePickerService`, `FilePickerService` | Cross-platform file/folder picker abstraction | Wraps `FileOpenPicker`, `FileSavePicker`, and `FolderPicker` with `MainWindow` HWND initialization on Windows | `AppComposition.FilePickers`, `ProfileManagerViewModel`, `HackFileManagerViewModel.Inspector.cs`, `HackSettingsViewModel` | `Windows.Storage.Pickers.*`, `WinRT.Interop`, `HackApp.Window` |
| `Src/HackPDM/Dialogs/MessageBox.xaml` & `Src/HackPDM/Dialogs/MessageBox.xaml.cs` | `MessageBox : Page`, `OpenDialog` | Themed async modal dialog window | Renders dynamic buttons/icons, handles Enter/Escape, tracks `OpenDialogs` & `DialogChanged` + `RespondForAutomation(...)`, and falls back to Win32 `MessageBoxW` on Windows | `DialogService`, `UiAutomationCommands` (`dialogs.*`) | `DialogRules`, `WindowHelper`, `UiDispatcher`, `user32.dll MessageBoxW`, `HackLogger` |
| `Src/HackPDM/Storage/AppSettingsBackend.cs` | `AppSettingsBackend` | Debounced atomic settings persistence engine | Manages preload, deadline-coalesced debounced saves (`250ms` default), section-by-section corrupt JSON recovery, backup creation, and legacy config migration | `AppSettingsStore`, `M3_1AppSettingsStoreTests` | `JsonFileSettingsProvider`, `AppUiConfig`, `AtomicFileStore`, `HackLogger` |
| `Src/HackPDM/Storage/AppSettingsStore.cs` | `AppSettingsStore`, `UIStorage` | Process-wide UI/app settings facade | Exposes `StartPreload()`, `EnsureLoadedAsync()`, `GetOrOpen()`, `GlobalData` (including `Win.PresetWindowConfig`), `WorkspaceLayout`, `ColumnsInfo`, `FlushAsync()`, `BeginFlushFromUiThread()` | `HackApp`, `AppComposition`, `ThemeService`, `AccessibilityService`, `WindowStateTracker`, `HackFileManagerView.*`, `Settings/*`, `Status/*` | `AppSettingsBackend`, `AppDataPaths.Config`, `JsonFileSettingsProvider`, `AppUiConfig` |
| `Src/HackPDM/Windowing/PipWindow.xaml` & `Src/HackPDM/Windowing/PipWindow.xaml.cs` | `PipWindow : Window` | Always-on-top Picture-in-Picture preview window | Configures `CompactOverlay` on Windows (or `IsAlwaysOnTop` on Desktop), registers with `AutomationWindows`, displays preview/status text, raises `ReturnRequested` | `HackFileManagerView.xaml.cs` | `WindowHelper`, `WindowStateTracker`, `AutomationWindows`, `AppComposition.Theme` |
| `Src/HackPDM/Windowing/WindowHelper.cs` | `WindowPreset`, `WindowHelper`, `Presets`, `WindowExtensions` | Secondary window factory, page preset applicator & Win32 interop | Creates styled secondary windows (`CreateWindowAndPageAsync`), maps page types to adaptive `WindowPreset`s (`ApplyMainWindowStartupState`, `FinishActivation`), resolves `DisplayArea` work-area rects, calls `user32.dll` for DPI/icons/styles | `HackApp`, `HomeView`, `DialogService`, `HackFileManagerView`, `OdooFileTypeManagerView`, `PipWindow`, `MessageBox` | `WindowPresetRules`, `WindowStateTracker`, `UIStorage`, `X11WindowInterop`, `AutomationWindows`, `AppWindow`, `DisplayArea`, `user32.dll` |
| `Src/HackPDM/Windowing/WindowPresetRules.cs` | `ResolvedWindowBounds`, `ResolvedPresetSpec`, `WindowPresetRules` | Pure-C# window bounds & DPI clamping rules | Computes minimum dimensions per `WindowPresetKeys`, clamps bounds to work area, converts DIP <-> physical pixels, detects programmatic resize echoes | `WindowHelper`, `WindowStateTracker`, `M3_1WindowPresetTests` | `WindowPresetKeys`, `WindowConfigData` (`UiSettings`) |
| `Src/HackPDM/Windowing/WindowStateTracker.cs` | `WindowStateTracker`, `CallbackRegistration`, `TrackedWindowSession` | Debounced persistent window geometry tracker | Tracks window move/resize/maximize across sessions, captures all tracked layouts on shutdown/update, and persists bounds to `UIStorage.GlobalData.Win.PresetWindowConfig` | `HackApp`, `HomeView`, `WindowHelper`, `PipWindow` | `WindowPresetRules`, `UIStorage`, `X11WindowInterop`, `AppWindow` |
| `Src/HackPDM/Windowing/X11WindowInterop.cs` | `X11WindowInterop`, `RenderChildWatchState` | Linux X11 window & render-child interop (`#if HAS_UNO`) | P/Invokes `libX11.so.6` to resize top-level windows, keep Uno's native render-child surface aligned, and query screen dimensions | `HackApp.OnLaunched`, `WindowHelper`, `WindowStateTracker` | `libX11.so.6`, `Uno.UI.NativeElementHosting` |
| `Src/HackPDM/Infrastructure/AccessibilityService.cs` | `AccessibilityService` | Live accessibility preference applicator | Sets `Uno.UI.FeatureConfiguration.Font.TextScaleFactor` on `!WINDOWS`, refreshes `RowSizing.RefreshAll()`, delegates high contrast to `ThemeService`, persists `UIStorage.GlobalData.Accessibility` | `HackApp`, `AccessibilitySettingsView`, `RowSizing` | `AccessibilitySettings`, `AppComposition.Theme`, `RowSizing`, `UIStorage`, `HackLogger` |
| `Src/HackPDM/Infrastructure/Assets.cs` | `Assets` (partial), `EntryIcons`, `TypeIconConverter`, `StatusIconConverter`, `FileStatusDescriptionConverter` | Bundled & server icon loader/cache | Loads `ms-appx:///Assets/...` (`AssetMap.g.cs`), user overrides under `AppDataPaths.Data/Assets/Images`, and base64 `HpType.icon` images; provides `FileStatus` icon/description converters | `App.xaml`, `HackFileManagerView`, `SearchOdooView`, `OdooFileTypeManagerView`, `DependencyGraphView`, `AppComposition` | `AssetMap.g.cs`, `AppDataPaths.Data`, `OdooLookupCache`, `FileStatus`, `UiDispatcher`, `HackLogger` |
| `Src/HackPDM/Infrastructure/Converters.cs` | `OneWayConverter`, `ValueTextConverter`, `FileSizeConverter`, `LocalDateTimeConverter`, `OperatorConverter`, `HexToBrushConverter`, `BoolToVisibilityConverter`, `StatusBrushes`, `StatusRowBackgroundConverter`, `StatusTextBrushConverter` | Shared XAML value converters & status brushes | Formats byte counts, local timestamps, `Operators` labels, hex brushes, bool->Visibility, and status row tint/text brushes across themes | `App.xaml`, `HackFileManagerView`, `DetailCellTemplates`, `SearchOdooView`, `ThemeEditorView`, `StatusDialogViewModel`, `TransferProgressModel`, `EntryListRules` | `FileStatus`, `Operators`, `UiColors`, `ThemeService` |
| `Src/HackPDM/Infrastructure/NavigationTransitions.cs` | `NavigationSlideAxis`, `NavigationTransitions` | Subtle page navigation transition helper | Animates `Opacity`/`TranslateTransform` on `#if WINDOWS` or clears transforms immediately on `!WINDOWS` | `HomeView` | `Microsoft.UI.Xaml.Media.Animation.Storyboard` |
| `Src/HackPDM/Infrastructure/OperationViewModel.cs` | `RangeObservableCollection<T>`, `OperationLockGate`, `OperationLockedViewModelBase`, `OperationViewModel` | Shared MVVM base & batched collections | Provides `ReplaceAll`/`AddRange`/`ClearIfNonEmpty`, lock-gated `OperationLockedViewModelBase` reacting to `IPdmOperationLock.StateChanged`, and `GuardAsync`/`RunWithLockAsync`/`RemoteIds` | `HackFileManagerViewModel`, `SearchOdooViewModel`, `ProfileManagerViewModel`, `StatusDialogViewModel`, `Settings/*ViewModel`, `ThemeEditorViewModel`, `EntryDetailStore`, `StatusDialogView` | `IPdmOperationLock`, `IDialogService`, `IOperationReporter`, `EntryRow`, `UiDispatcher`, `HackLogger` |
| `Src/HackPDM/Infrastructure/PreviewImageLoader.cs` | `EntryPreview`, `IPreviewImageLoader`, `PreviewImageLoader` | Entry preview decoder & shell thumbnail extractor | Decodes `byte[]` via `InMemoryRandomAccessStream` + `BitmapImage`, or loads Windows shell thumbnails via `StorageFile.GetThumbnailAsync` with `EntryIcons` fallback on Unix | `HackFileManagerView.xaml.cs`, `DependencyGraphView.xaml.cs` | `BitmapImage`, `InMemoryRandomAccessStream`, `StorageFile.GetThumbnailAsync`, `EntryIcons` |
| `Src/HackPDM/Infrastructure/SupplementalBindableMetadataProvider.cs` | `SupplementalBindableMetadataProvider` | `#if !WINDOWS` Uno metadata supplement | Wraps `Uno.UI.DataBinding.BindableMetadata.Provider` so third-party bindings (`ToolTipService`, `TableViewFilterItem`) succeed on Uno Desktop | `HackApp` (`#if !WINDOWS`) | `Uno.UI.DataBinding.BindableMetadata`, `ToolTipService`, `WinUI.TableView.TableViewFilterItem` |
| `Src/HackPDM/Infrastructure/UiDispatcher.cs` | `IUiDispatcher`, `UiDispatcher`, `UiFlushScheduler`, `UiThreadProgress<T>`, `InlineUiDispatcher`, `DispatcherQueueUiDispatcher` | Dispatcher-thread marshaling & coalescing scheduler | Provides `RunOrPost`, `Post`, `RunAsync`, `YieldSliceAsync`, `UiFlushScheduler`, and 75ms-coalesced `UiThreadProgress<T>` | `AppComposition`, `HackFileManagerView*`, `StatusDialogViewModel`, `TreeData`, `UiThread`, `DialogService`, `MessageBox`, `Assets` | `Microsoft.UI.Dispatching.DispatcherQueue` |
| `Src/HackPDM/Infrastructure/UiHelpers.cs` | `NavRailItem`, `IDockablePanel`, `SelectionExtensions`, `UiColors`, `CtsHelper`, `VisibilityExtensions`, `ThemeResources`, `ClipboardHelper`, `KeyboardHelper`, `BitmapImageLoader`, `VisualTreeExtensions`, `PopupPositioner`, `UiGuards`, `PageHelpers` | Shared cross-feature UI utilities & nav-rail item control | Defines `NavRailItem` button, `IDockablePanel`, `CtsHelper`, `ClipboardHelper`, `KeyboardHelper`, `PopupPositioner`, `UiGuards`, `PageHelpers` (`RunPhasedLoadAsync`, `ExecuteOnEnterAsync`, `RegisterBoolDp`), and visual-tree helpers | Nearly every View and ViewModel across `Src/HackPDM` | `Clipboard`, `InputKeyboardSource`, `VisualTreeHelper`, `VisualStateManager`, `Application.Current.Resources`, `HackLogger` |

### 3.13 Styles & Bundled Assets (`Src/HackPDM/Styles/`, `Src/HackPDM/Assets/`)

- **Name**: `Src/HackPDM/Styles/HackControls.xaml` (`ResourceDictionary`)
  - **Purpose**: Central Material component style library defining surfaces, toolbars, banners, chips, buttons, tabs, tables, trees, and navigation rail styles.
  - **Responsibilities**: Defines `HackPaneTintedStyle`, `HackPaneOutlinedStyle`, `HackToolbarStyle`, `HackPaneTitleStyle`, `HackCaptionStyle`, `HackBanner{Info,Warning,Error}Style`, `HackOutlinedComboBoxStyle`, `PaneIconButtonStyle`, `PaneIconToggleButtonStyle`, `AssistChipButtonStyle`, `GroupedBarTextButtonStyle`, `GroupedSortHeaderButtonStyle`, `HackSecondaryTabForegroundSelectedBrush`, `TabView*`/`TableViewHeader*`/`TreeViewItem*` overrides, and `HackNavRailItemStyle`.
  - **Callers**: `App.xaml`, all XAML views.
  - **Callees**: Theme brush keys (`SurfaceBrush`, `HackSurfaceContainer*Brush`, `OutlineVariantBrush`, `PrimaryBrush`, etc.), `NavRailItem`, Uno Material `ToolkitResources`.

- **Name**: Root App Branding & Bundled Assets (`Src/HackPDM/Assets/`) — **591** tracked files (12 root + 579 subfolder icons)
  - **Root files (12)**: `Src/HackPDM/Assets/delete_image_button.png`, `Src/HackPDM/Assets/hackpdm-icon.ico`, `Src/HackPDM/Assets/loading.gif`, `Src/HackPDM/Assets/LockScreenLogo.scale-200.png`, `Src/HackPDM/Assets/SplashScreen.scale-200.png`, `Src/HackPDM/Assets/Square150x150Logo.scale-200.png`, `Src/HackPDM/Assets/Square44x44Logo.scale-200.png`, `Src/HackPDM/Assets/Square44x44Logo.targetsize-24_altform-unplated.png`, `Src/HackPDM/Assets/square_empty.png`, `Src/HackPDM/Assets/StoreLogo.png`, `Src/HackPDM/Assets/UnknownImage.png`, `Src/HackPDM/Assets/Wide310x150Logo.scale-200.png` (plus `Assets/ExtensionIcons/` [86], `Assets/FolderIcons/` [7], `Assets/Icons/` [456], `Assets/StatusIcons/` [30]).
  - **Purpose**: Bundled application icons, Windows Store/tile/splash branding, UI placeholders, file-extension thumbnails, folder icons, and PDM status overlays.
  - **Responsibilities**: Packaged as `Content` by `HackPDM.csproj`, indexed at compile time by `GenerateAssetMap` into `AssetMap.g.cs` (`HackPDM.Infrastructure.Assets.BundledImages`), and referenced by MSIX/installer/desktop packaging.
  - **Callers**: `Infrastructure/Assets.cs`, `Windowing/WindowHelper.cs`, `Package.appxmanifest`, `HackPDM.csproj`, `installer/HackPDM.iss`, `packaging/linux/install-desktop-entry.sh`.
  - **Callees**: None (static binary/vector assets).

---

## 4. Core Library (`Src/HackPDM.Core`)

UI-framework-agnostic .NET 10 class library (`AllowUnsafeBlocks=true`) containing **91** C# source files, `HackPDM.Core.csproj`, and `lib/SolidWorks.Interop.swdocumentmgr.dll` (**93** tracked files total). Exposes internals to `HackPDM` and `HackPDM.Tests`.

### 4.1 Project Definition & Native Interop

- **Name**: `Src/HackPDM.Core/HackPDM.Core.csproj`
  - **Purpose**: Defines the UI-independent .NET 10 library build, NuGet dependencies, friend assemblies, and SolidWorks COM interop reference.
  - **Responsibilities**: Declares `TargetFramework=net10.0`, `AllowUnsafeBlocks=true`, `InternalsVisibleTo` (`HackPDM`, `HackPDM.Tests`), NuGet packages (`Meziantou.Framework.Win32.CredentialManager` 1.7.15, `System.IO.Hashing` 10.0.12, `System.Security.Cryptography.ProtectedData` 10.0.12), and reference to `lib/SolidWorks.Interop.swdocumentmgr.dll`.
  - **Callers**: `Src/HackPDM/HackPDM.csproj`, `Src/HackPDM.Tests/HackPDM.Tests.csproj`, `HackPDM.sln`.
  - **Callees**: .NET 10 SDK, NuGet packages, `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll`.

- **Name**: `Src/HackPDM.Core/lib/SolidWorks.Interop.swdocumentmgr.dll`
  - **Purpose**: Primary Interop Assembly (PIA) exposing SolidWorks Document Manager COM interfaces (`SwDMClassFactory`, `SwDMApplication`, `SwDMDocument`) on Windows.
  - **Responsibilities**: Enables high-speed Windows COM reading of SolidWorks references, configurations, custom properties, and preview bitmaps when SolidWorks Document Manager and a valid `swdocmgr_key` are available.
  - **Callers**: `Src/HackPDM.Core/SolidWorks/SWDocMgr.cs`, `Src/HackPDM.Core/SolidWorks/SwContracts.cs`, `Src/HackPDM.Core/HackPDM.Core.csproj`.
  - **Callees**: Windows COM / SolidWorks Document Manager runtime (`SwDocumentMgr.dll`).

### 4.2 Core Automation (`Src/HackPDM.Core/Automation/`)

- **Name**: `Src/HackPDM.Core/Automation/AutomationBridgeServer.cs` (`AutomationBridgeServer`, `RpcErrorException`, `Connection`, `InFlightRequest`, `EventSubscriptionPump`)
  - **Purpose**: Hosts the local current-user-only named-pipe / Unix-domain-socket JSON-RPC 2.0 server and discovery file lifecycle.
  - **Responsibilities**: Enforces `ProtocolVersion="1.0"`, `MaxConnections=8`, `MaxLineBytes=32 MiB`, `ChannelCapacity=2000` (`DropOldest`), `CurrentUserOnly` ACLs, atomic `0600` `<Data>/automation/bridge-<pid>.json` discovery lifecycle (`AtomicFileStore`), token handshake (`initialize`), `ping`, `commands.list`, concurrent `commands.invoke`, `events.subscribe`/`unsubscribe`, and `$/cancelRequest`.
  - **Callers**: `Src/HackPDM/Automation/AutomationHost.cs`, `AutomationTests`, `AutomationBridgeHardeningTests`, `CoreAutomationCommandsTests`.
  - **Callees**: `AutomationRegistry`, `AutomationOptions`, `AutomationEventHub`, `AtomicFileStore`, `ClientUpdate.CurrentText`, `HackLogger`, `AppDataPaths`, `NamedPipeServerStream`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationCommand.cs` (`AutomationHints`, `AutomationCommandInfo`, `IAutomationCommand`, `DelegateAutomationCommand`, `AutomationContext`, `AutomationException`, `AutomationErrorCodes`, `AutomationResult`, `AutomationArgs`, `AutomationSafe`)
  - **Purpose**: Defines core automation command contracts, behavior hints, typed argument reader, safe invocation helpers, and structured result/error types.
  - **Responsibilities**: Maps `AutomationHints` flags to `AutomationCommandInfo` schemas, validates/coerces typed arguments (`AutomationArgs`), provides `AutomationSafe` guard helpers, and defines standard error codes (including `Busy`).
  - **Callers**: `AutomationRegistry`, `CoreAutomationCommands*`, `AutomationBridgeServer`, `UiAutomationCommands*`, `AutomationTests`.
  - **Callees**: `AutomationJson`, `SchemaBuilder`, `AutomationEventHub`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationDialogScope.cs` (`AutomationDialogMode`, `CapturedDialog`, `DialogCaptureRun`, `AutomationDialogScope`, `Scope`)
  - **Purpose**: Propagates per-invocation modal dialog handling policy via `AsyncLocal` and captures dialog + status-log transcripts without affecting human UI clicks.
  - **Responsibilities**: Parses `show`/`auto_ok`/`auto_accept`/`auto_decline`, records `CapturedDialog`s, auto-answers prompts via `TryAutoAnswer`, and packages `DialogCaptureRun` log/dialog summaries for Core and UI automation commands.
  - **Callers**: `CoreAutomationCommands.RunOperationAsync`, `UiAutomationCommands`, `MessageBox.xaml.cs`, `DialogService.cs`, `AutomationTests`.
  - **Callees**: `PdmEnums` (`DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`), `AutomationEventHub`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationEventHub.cs` (`AutomationEvent`, `AutomationEventHub`)
  - **Purpose**: Thread-safe bounded event bus backing `events.poll`, `events.wait`, and `events.subscribe`.
  - **Responsibilities**: Assigns monotonic sequence numbers (`seq`), caps backlog (`capacity = 2000`), and supports prefix-filtered polling, waiting, and channel fan-out.
  - **Callers**: `AutomationRegistry`, `AutomationContext.Emit`, `AutomationBridgeServer`, `AutomationPluginLoader`, `AutomationHost`, `AutomationTests`.
  - **Callees**: `System.Threading.Channels`, `AutomationJson`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationJson.cs` (`AutomationJson`, `SnapshotLimits`)
  - **Purpose**: Safely serializes arbitrary .NET/UI/Odoo objects and cycles into depth/size-capped JSON nodes and converts typed arguments.
  - **Responsibilities**: Enforces `SnapshotLimits`, guards against cycles/opaque handles/getter exceptions, converts `OdooRow`/`JsonElement`, and powers `ConvertTo`.
  - **Callers**: `AutomationBridgeServer`, `AutomationCommand`, `AutomationEventHub`, `AutomationRegistry`, `ViewModelAutomation`, `AutomationTests`.
  - **Callees**: `OdooValues` (`OdooRow`), `System.Reflection`, `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationOptions.cs` (`AutomationOptions`, `IAutomationPlugin`, `AutomationPluginContext`, `AutomationPluginLoader`)
  - **Purpose**: Loads opt-in bridge startup switches, token/pipe settings, execution policy, and external in-process automation plugins.
  - **Responsibilities**: Parses `HACKPDM_AUTOMATION*` env vars (overriding `settings.json`), enforces `>= 16`-char token or generates random 32-byte hex, parses `HACKPDM_AUTOMATION_DENY`, resolves `DiscoveryDirectory`, and loads `IAutomationPlugin` assemblies from `HACKPDM_AUTOMATION_PLUGINS` via `AssemblyLoadContext.Default`.
  - **Callers**: `AutomationBridgeServer`, `AutomationHost`, `AutomationTests`, `AutomationBridgeHardeningTests`.
  - **Callees**: `AppDataPaths`, `ISettingsProvider`, `AutomationPolicy`, `AutomationRegistry`, `AutomationEventHub`, `HackLogger`, `RandomNumberGenerator`, `AssemblyLoadContext`.

- **Name**: `Src/HackPDM.Core/Automation/AutomationRegistry.cs` (`AutomationPolicy`, `CommandGroup`, `AutomationRegistry`)
  - **Purpose**: Central thread-safe command catalog, `CommandGroup` registration DSL, policy/lock error mapper, and built-in discovery/event registrar.
  - **Responsibilities**: Registers 4 built-ins (`automation.list`, `automation.describe`, `events.poll`, `events.wait`), provides `Group(category, defaultHints)` (`CommandGroup`) DSL, enforces `ReadOnly`/`AllowDestructive`/`Denied`/`RequiresUi`/`RequiresLogin` gates, maps `PdmOperationInProgressException` -> `Busy`, and raises `Invoked`.
  - **Callers**: `AutomationBridgeServer`, `CoreAutomationCommands`, `AutomationHost`, `UiAutomationCommands*`, `AutomationTests`, `AutomationRegistryHardeningTests`, `PdmOperationLockTests`.
  - **Callees**: `AutomationCommand`, `AutomationEventHub`, `AutomationJson`, `PdmOperationInProgressException`, `OdooDefaults`, `ClientUpdate`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Automation/CoreAutomationCommands.cs` (`OperationOutcome`, `CoreAutomationServices`, `CoreAutomationCommands` partial, `OdooModelDoc`)
  - **Purpose**: Entry point registering all **51** Core commands, shared lock-guarded PDM operation runner, and `odoo.*` (12) + `pdm.*` (15) commands.
  - **Responsibilities**: Delegates to `RegisterSession`, `RegisterOdoo`, `RegisterPdm`, `RegisterDirectoriesAndEntries`, `RegisterSearchAndGraph`, `RegisterPathsSettingsLogs`; implements `RunOperationAsync` (acquiring `IPdmOperationLock`, opening `DialogCaptureRun`, forwarding cancellation, emitting `operation.*` events), `ExecuteKwAsync`, `EntryToJson`, `odoo.{models,version,search_read,search,search_count,read,fields_get,create,write,unlink,execute,call}`, and `pdm.{get_latest,checkout,undo_checkout,commit,commit_preview,delete,restore,permanent_delete,is_admin,plan_version_download,download_versions,resumable_download,resume_download,clear_resumable_download,has_active_commit}`.
  - **Callers**: `AutomationHost.Initialize`, `CoreAutomationCommandsTests`, `AutomationRegistryHardeningTests`, `M4_1CoreHardeningTests`, `PdmOperationLockTests`.
  - **Callees**: `CoreAutomationCommands.Vault.cs`, `AutomationDialogScope`, `AutomationRegistry`, `IPdmWorkflowService`, `IPdmOperationLock`, `OdooRpc`, `OdooDefaults`, `EntryRow`.

- **Name**: `Src/HackPDM.Core/Automation/CoreAutomationCommands.Vault.cs` (`CoreAutomationCommands` partial, 24 commands)
  - **Purpose**: Exposes read and targeted write commands over session state, directories, entries, versions, local files, search, dependency graph, path conversion, config, settings, and client logs.
  - **Responsibilities**: Registers `session.{status,lookups}`, `dirs.{tree,find}`, `entries.{list,history,parents,children,properties,versions,preview,upload_preview,directory_entry_ids}`, `files.{open,open_folder,list_local}`, `search.{entries,properties}`, `graph.load`, `paths.convert`, `config.get`, conditional `settings.{get,set}`, and `logs.tail`.
  - **Callers**: `CoreAutomationCommands.Register`, `CoreAutomationCommandsTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `OdooDefaults`, `OdooRpc`, `HpDirectory`, `HpEntry`, `HpVersion`, `IQueryTree`, `IQueryEntryList`, `IQueryEntryDetails`, `IEntryFileService`, `IQuerySearch`, `IPdmWorkflowService`, `DependencyGraphLoader`, `PwaPaths`, `ISettingsProvider`, `HackLogger`, `AppDataPaths`.

- **Name**: `Src/HackPDM.Core/Automation/PngEncoder.cs` (`PngEncoder`)
  - **Purpose**: Encodes raw BGRA8888 pixel buffers into standard RGBA PNG byte arrays off the UI thread.
  - **Responsibilities**: Unpremultiplies alpha and writes PNG signature, `IHDR`, zlib `IDAT`, `IEND`, and CRC-32.
  - **Callers**: `UiAutomationCommands.CaptureScreenshotAsync`, `PngEncoderTests`.
  - **Callees**: `System.IO.Compression.ZLibStream`, `System.IO.Hashing.Crc32`.

- **Name**: `Src/HackPDM.Core/Automation/SchemaBuilder.cs` (`SchemaBuilder`)
  - **Purpose**: Fluent JSON Schema builder with shared HackPDM parameter helpers (`Model`, `Domain`, `Ids`, `EntryIds`, `DirectoryId`, `VersionId`, `VaultPaths`, `TimeoutMs`, `Dialogs`, `Vm`, `WindowId`, etc.).
  - **Responsibilities**: Builds `type: "object"` schemas with typed fields, `required` arrays, `@enum` constraints, and `additionalProperties`.
  - **Callers**: `AutomationRegistry`, `CoreAutomationCommands*`, `UiAutomationCommands*`.
  - **Callees**: `System.Text.Json.Nodes`.

### 4.3 Configuration & Logging (`Src/HackPDM.Core/Configuration/`)

- **Name**: `Src/HackPDM.Core/Configuration/AtomicFileStore.cs` (`AtomicFileStore`)
  - **Purpose**: Shared atomic file write, backup, and safe-delete utility across settings, credentials, checkpoints, and IPC discovery files.
  - **Responsibilities**: Writes temp files (`CreateNew`, optional `UnixFileMode` `0600`, `flushToDisk`), atomically replaces targets via `File.Move(..., overwrite: true)`, backs up unreadable files (`TryBackUp`/`HasBackup`), and safely deletes read-only files (`TryDelete`).
  - **Callers**: `AppSettings`, `AppSettingsBackend`, `OpDownloadResume`, `ProfileStore`, `AutomationBridgeServer`, `CrossPlatformCredentialManager`, `CoreRefactorContractsTests`.
  - **Callees**: `System.IO.File`, `System.IO.FileStream`.

- **Name**: `Src/HackPDM.Core/Configuration/AppSettings.cs` (`AppSettingsJsonContext`, `ISettingsProvider`, `JsonFileSettingsProvider`)
  - **Purpose**: Thread-safe, cross-process-synchronized JSON file replacement for UWP/WinUI `LocalSettings`.
  - **Responsibilities**: Stores settings in `<Config>/settings.json` with AOT source-generated JSON, cross-process named `Mutex`, atomic writes via `AtomicFileStore`, external modification merge/reload, corrupt-file backup, overwrite protection, and `ImportMissing` migration.
  - **Callers**: `AppSettingsBackend.cs`, `AppSettingsStore.cs`, `HackDefaults`, `OdooDefaults`, `CoreAutomationCommands.Vault.cs`, `JsonFileSettingsProviderTests`, `M3_1AppSettingsStoreTests`.
  - **Callees**: `AppDataPaths`, `AtomicFileStore`, `HackLogger`, `System.Threading.Mutex`, `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Configuration/ColorNames.cs` (`ColorNames`)
  - **Purpose**: Maps legacy named UI status/accent colors and parses hex/named strings to packed ARGB integers.
  - **Responsibilities**: Defines `StandardColors` map and `TryParse` for named colors, `#RGB`, `#RRGGBB`, `#AARRGGBB`.
  - **Callers**: `UiSettings`, `Converters.cs`, `UiHelpers.cs`.
  - **Callees**: `System.Globalization`.

- **Name**: `Src/HackPDM.Core/Configuration/HackDefaults.cs` (`AppDataPaths`, `HackDefaults`, `DisposeAction`)
  - **Purpose**: Resolves platform-standard configuration/data directories (`AppDataPaths`), stores client workspace/behavioral defaults (`HackDefaults`), and provides lightweight `DisposeAction`.
  - **Responsibilities**: Resolves `AppDataPaths.Config` (`HACKPDM_CONFIG_DIR` or OS config dir) and `AppDataPaths.Data` (`HACKPDM_DATA_DIR` or OS local-data dir); manages `PwaPathAbsolute`, `PwaPathRelative`, and `PersistDownloadResume` backed by `ISettingsProvider`.
  - **Callers**: `AppComposition`, `AppSettings`, `HackLogger`, `AutomationOptions`, `PwaPaths`, `OpDownloadResume`, `CoreAutomationCommands.*`, `QueryTree`, `QueryEntryList`, `OpCommit`, `ProfileStore`, `HackSettingsViewModel`, `PlatformCompatibilityTests`.
  - **Callees**: `ISettingsProvider`, `PdmConstants`.

- **Name**: `Src/HackPDM.Core/Configuration/HackLogger.cs` (`HackLogLevel`, `LogRedactor`, `HackLogger`)
  - **Purpose**: Asynchronous rolling file logger with secret/credential redaction and crash-dump diagnostics.
  - **Responsibilities**: Drains unbounded `Channel<string>` batches to `<Data>/logs/hackpdm-yyyyMMdd.log`, rotates at 10 MiB (keeping 10 files), honors `HACKPDM_LOG_LEVEL`, redacts passwords/tokens/cookies/URL userinfo/large base64 (`LogRedactor`), and writes crash dumps (`WriteCrashDump`).
  - **Callers**: Used across `HackPDM.Core` and `Src/HackPDM`, `CoreAutomationCommands.Vault` (`logs.tail`), `HackLoggerTests`.
  - **Callees**: `AppDataPaths`, `System.Threading.Channels`.

- **Name**: `Src/HackPDM.Core/Configuration/UiSettings.cs` (`Vector4<T>`, JSON converters, layout/column/theme enums, `WindowPresetKeys`, `OdooEntryColumns`, `ColorSettingsData`, `WindowConfigData`, `WindowSettingsData`, `WorkspaceLayoutSettings`, `AccessibilitySettings`, `AppUiConfig`, `AppUiConfigJsonContext`)
  - **Purpose**: Defines the AOT source-generated UI/workspace/accessibility/window/color configuration schema stored in `ui-config.json`.
  - **Responsibilities**: Provides safe enum JSON converters, clamps/sanitizes workspace layout & window bounds, defines accessibility text-size scaling, and holds root `AppUiConfig`.
  - **Callers**: `AppSettingsBackend.cs`, `AppSettingsStore.cs`, `WindowPresetRules.cs`, `WindowStateTracker.cs`, `AccessibilityService.cs`, `LayoutRules.cs`, `ColumnRules.cs`, `Themes/*`, `Settings/*`, `UiSettingsTests`, `Vector4Tests`, `CoreRefactorContractsTests`, `M3_1AppSettingsStoreTests`, `M4_2FileManagerPolicyTests`.
  - **Callees**: `ThemeSettings`, `GraphTheme`, `ColorNames`, `PdmConstants`.

### 4.4 Cross-Platform Credentials (`Src/HackPDM.Core/Credentials/`)

- **Name**: `Src/HackPDM.Core/Credentials/ICredentialStore.cs` (`StoredCredential`, `ICredentialStore`, `CredentialSecretPayload`, `CredentialEntry`, `CredentialJsonContext`, `CredentialSecret`)
  - **Purpose**: Defines the OS credential store abstraction and shared AOT-safe UTF-8 JSON credential payload serializer.
  - **Responsibilities**: Declares `Save`/`Load`/`Delete` and packs/unpacks `(UserName, Password)` payloads with legacy fallback decoding.
  - **Callers**: `CrossPlatformCredentialManager`, `WindowsCredentialStore`, `MacKeychainStore`, `SecretServiceStore`, `CredentialStoreTests`.
  - **Callees**: `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Credentials/CrossPlatformCredentialManager.cs` (`CrossPlatformCredentialManager`, `WindowsCredentialStore`, `CredentialLog`)
  - **Purpose**: Public facade selecting the active platform keychain (including embedded `WindowsCredentialStore` via `Meziantou.Framework.Win32.CredentialManager`) or `HACKPDM_CREDENTIAL_STORE=file` fallback and transparently migrating legacy credentials.
  - **Responsibilities**: Routes Windows -> `WindowsCredentialStore`, macOS -> `MacKeychainStore`, Linux -> `SecretServiceStore`; migrates legacy `~/.hackpdm/credentials.dat`; secures fallback file with DPAPI + `advapi32.dll` user ACL on Windows or `0600` + AES-CBC on Unix under cross-process locking (`AtomicFileStore`).
  - **Callers**: `OdooDefaults`, `OdooSettingsViewModel`, `CredentialStoreTests`, `PlatformCompatibilityTests`.
  - **Callees**: `MacKeychainStore`, `SecretServiceStore`, `ICredentialStore`, `CredentialSecret`, `AtomicFileStore`, `Meziantou.Framework.Win32.CredentialManager`, `HackLogger`, `ProtectedData`, `advapi32.dll`, `Aes`.

- **Name**: `Src/HackPDM.Core/Credentials/MacKeychainStore.cs` (`MacKeychainStore`)
  - **Purpose**: `ICredentialStore` adapter calling macOS `Security.framework` and `CoreFoundation.framework` P/Invoke APIs.
  - **Responsibilities**: Queries, adds/updates, and deletes generic passwords (`SecItemAdd`, `SecItemCopyMatching`, `SecItemUpdate`, `SecItemDelete`).
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `Security.framework`, `CoreFoundation.framework`, `CredentialSecret`.

- **Name**: `Src/HackPDM.Core/Credentials/SecretServiceStore.cs` (`SecretServiceStore`)
  - **Purpose**: `ICredentialStore` adapter calling Linux `libsecret-1.so.0` and `libglib-2.0.so.0` via P/Invoke.
  - **Responsibilities**: Defines schema `org.hackpdm.Credential`, calls `secret_password_{store,lookup,clear}_sync`, and detects unavailable DBus/Secret Service daemons cleanly.
  - **Callers**: `CrossPlatformCredentialManager`, `CredentialStoreTests`.
  - **Callees**: `libsecret-1.so.0`, `libglib-2.0.so.0`, `CredentialSecret`, `HackLogger`.

### 4.5 Dependency Graph Engine (`Src/HackPDM.Core/Graph/`)

- **Name**: `Src/HackPDM.Core/Graph/DependencyGraph.cs` (`GraphDirection`, `GraphNode`, `GraphEdge`, `DependencyGraph`, `DependencyGraphLoader`)
  - **Purpose**: Immutable graph domain models and Odoo RPC loader (`DependencyGraphLoader`) fetching dependency subgraphs.
  - **Responsibilities**: Holds root ids, direction (`Children`, `Parents`, `Both`), `GraphNode` metadata, and directed `GraphEdge`s; calls `OdooRpc.ExecuteAsync<OdooRow>("hp.entry", "dependency_graph", [entryIds, dir])` and parses `{roots, nodes, edges, truncated}`.
  - **Callers**: `GraphFilter`, `GraphLayout`, `CoreAutomationCommands.Vault` (`graph.load`), `FileManagerState`, `Src/HackPDM/Graph/*`, `DependencyGraphLoaderTests`, `Graph*Tests`.
  - **Callees**: `OdooRpc`, `OdooValues` (`OdooRow`).

- **Name**: `Src/HackPDM.Core/Graph/GraphLayoutModels.cs` (`LayoutOptions`, `NodeBox`, `EdgeRoute`, `GraphLayoutResult`)
  - **Purpose**: Holds configuration options and geometric outputs (`NodeBox`, `EdgeRoute`, canvas bounds) for graph arrangement.
  - **Responsibilities**: Stores node padding, layer gaps, box bounds, edge control points, and arrow tips.
  - **Callers**: `GraphLayout`, `GraphLayerAssigner`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `LinkPath`, `LinkRaster`, `Src/HackPDM/Graph/*`.
  - **Callees**: `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphLayout.cs` (`GraphLayout`)
  - **Purpose**: Executes the Sugiyama-style layered DAG/cyclic graph layout pipeline and computes size-scaled box geometry.
  - **Responsibilities**: Handles `Children`, `Parents`, and `Both` directions; breaks cycles, assigns layers, inserts dummy nodes, minimizes crossings, assigns coordinates, routes edges around boxes, and scales box sizes.
  - **Callers**: `DependencyGraphViewModel`, `NodeGraphView`, `GraphLayoutTests`, `GraphThemeTests`.
  - **Callees**: `GraphLayerAssigner`, `GraphCrossingMinimizer`, `GraphCoordinateAssigner`, `GraphEdgeRouter`, `GraphLayoutModels`, `GraphTheme`, `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphLayerAssigner.cs` (`GraphLayerAssigner`)
  - **Purpose**: Performs cycle removal and longest-path / balanced layer assignment with cycle depth guards.
  - **Responsibilities**: Identifies back edges via DFS and assigns integer layers safely on cyclic or multi-root graphs.
  - **Callers**: `GraphLayout`.
  - **Callees**: `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphCrossingMinimizer.cs` (`GraphCrossingMinimizer`)
  - **Purpose**: Reorders nodes within layers via barycenter/median sweeps and adjacent swaps to minimize edge crossings.
  - **Responsibilities**: Runs forward/backward sweeps across layers including dummy corridor nodes.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: `Src/HackPDM.Core/Graph/GraphCoordinateAssigner.cs` (`GraphCoordinateAssigner`)
  - **Purpose**: Computes concrete `(X, Y)` positions for nodes and dummy bends while respecting column widths and node heights.
  - **Responsibilities**: Aligns parents with children, avoids node overlaps, and separates disconnected components.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: `Src/HackPDM.Core/Graph/GraphEdgeRouter.cs` (`GraphEdgeRouter`, `EdgeChain`)
  - **Purpose**: Converts dummy-node chains and back edges into smooth/corridor-routed polyline/cubic waypoints.
  - **Responsibilities**: Collapses dummy waypoints, clears widest boxes on back-edges, emits corridor bends, and computes arrow tips.
  - **Callers**: `GraphLayout`.
  - **Callees**: `GraphLayoutModels`.

- **Name**: `Src/HackPDM.Core/Graph/GraphFilter.cs` (`GraphLimits`, `FilteredGraph`, `GraphFilter`)
  - **Purpose**: Filters large dependency graphs by depth, per-node child breadth, and target `paths_to` reachability.
  - **Responsibilities**: Prunes `Children`/`Parents`/`Both` subtrees up to `Depth`, caps siblings at `Breadth`, and isolates paths to selected targets.
  - **Callers**: `DependencyGraphViewModel`, `GraphFilterTests`.
  - **Callees**: `DependencyGraph`.

- **Name**: `Src/HackPDM.Core/Graph/GraphTheme.cs` (`HeaderStyle`, `LinkStyle`, `NodeKind`, `GraphPalette`, `GraphForm`, `GraphTheme`, `GraphThemes`)
  - **Purpose**: Derives dependency graph visual styles (colors, node kind accents, typography, spacing, header/link style) from `ThemePresets` and `ThemeSettings`.
  - **Responsibilities**: Maps extensions to `NodeKind`, selects readable header contrast, and resolves `GraphPalette`/`GraphForm`/`GraphTheme`.
  - **Callers**: `GraphLayout`, `LinkRaster`, `UiSettings`, `ThemeService`, `Src/HackPDM/Graph/*`, `GraphThemeTests`, `UiSettingsTests`, `M3_2GraphLogicTests`.
  - **Callees**: `ThemePresets`, `MaterialRoles`, `ThemeSettings`, `ColorNames`.

- **Name**: `Src/HackPDM.Core/Graph/LinkPath.cs` (`ILinkPathSink`, `LinkPath`)
  - **Purpose**: Converts routed `EdgeRoute` waypoints into Bezier/line geometry emitted into an `ILinkPathSink`.
  - **Responsibilities**: Emits `MoveTo`, `LineTo`, `CubicTo`, or elbow segments (`LinkStyle.Curve`/`GlowCurve` vs `Elbow`).
  - **Callers**: `LinkRaster`, `NodeGraphView`, `LinkRasterTests`.
  - **Callees**: `GraphLayoutModels`, `GraphTheme`.

- **Name**: `Src/HackPDM.Core/Graph/LinkRaster.cs` (`LinkRasterRequest`, `RasterBox`, `LinkRasterImage`, `LinkRaster`)
  - **Purpose**: Off-thread CPU software rasterizer drawing dependency graph grid lines, node fill masks, and anti-aliased edge curves into premultiplied BGRA buffers.
  - **Responsibilities**: Rents coverage and glow buffers from `ArrayPool<byte>.Shared` (`RasterizeLinks`), culls straight edges outside the viewport Y range, skips empty pixels in `Compose`, clips to visible tiles, renders background grid + links + masked node shadows, and supports `CancellationToken`.
  - **Callers**: `NodeGraphView`, `LinkRasterTests`.
  - **Callees**: `LinkPath`, `GraphLayoutModels`, `GraphTheme`, `System.Buffers.ArrayPool<byte>`.

### 4.6 Odoo Transport & Typed Models (`Src/HackPDM.Core/Odoo/`)

- **Name**: `Src/HackPDM.Core/Odoo/OdooTransport.cs` (`JsonRpcRequest`, `JsonRpcParams`, `JsonRpcResponse`, `JsonRpcError`, `JsonRpcData`, `OdooTransport`, `PooledBufferWriter`, `PooledJsonContent`)
  - **Purpose**: Reflection-free JSON-RPC 2.0 wire envelopes, pooled streaming serializer, and Werkzeug HTTP/1.0-tolerant `SocketsHttpHandler` pipeline.
  - **Responsibilities**: Serializes requests into `PooledBufferWriter` / `PooledJsonContent` (including zero-copy `ReadOnlyMemory<byte>` base64 chunks), parses RPC responses directly without intermediate `JsonElement.Clone()` via `ParseRpcResult<T>`, and handles HTTP/1.0 connection closes cleanly.
  - **Callers**: `OdooRpc`, `RpcConnectionReuseTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `SocketsHttpHandler`, `System.Text.Json`, `OdooDomain`, `OdooValues`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooEndpoint.cs` (`OdooEndpoint`, `OdooConnection`)
  - **Purpose**: Parses, normalizes, and security-validates Odoo server addresses, ports, schemes, and URLs.
  - **Responsibilities**: Defaults to HTTPS; rejects plain HTTP on non-loopback hosts unless `allowPlainHttp` (`!OdooUseHttps`); strips/rejects embedded userinfo, query strings, fragments, and invalid ports; exposes `BuildUrl`, `ResolveEndpoint`, `InsecureReason`, `CorrectOdooAddress`, `CorrectOdooPort`.
  - **Callers**: `OdooDefaults`, `OdooRpc`, `ProfileManagerViewModel`, `OdooSettingsRules`, `OdooSettingsViewModel`, `OdooEndpointTests`.
  - **Callees**: `System.Uri`, `System.Net.IPAddress`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooDefaults.cs` (`OdooConnectionSettings`, `OdooLookupCache`, `OdooDefaults`)
  - **Purpose**: Holds active Odoo session credentials, connection configuration, workstation node registration, and cached server lookup tables.
  - **Responsibilities**: Manages `OdooUrl`, `OdooDb`, `OdooUser`, `OdooPass` (persisted via `CrossPlatformCredentialManager`), `OdooId`, `MyNode`, and `OdooLookupCache` (`HpNodes`, `MyNode`, `HpDirectoryRoot`, `HpUsers`, `HpProperties`, `HpTypes`, `HpCategories`, `HpEntryNameFilters`, `HpSettings`, `ExtToType`, `ExtToCat`, `ExtToProp`, `IdToProp`, `IdToUser`, `NameToCategory`); serializes concurrent `InitializeLoginAsync` calls.
  - **Callers**: `AppComposition`, `OdooRpc`, `LoginSession`, `ProfileStore`, `PdmWorkflowService`, `Ops/*`, `Queries/*`, `CoreAutomationCommands*`, `Src/HackPDM/Login/*`, `Src/HackPDM/Settings/*`, `HackPDM.Tests`.
  - **Callees**: `OdooRpc`, `OdooEndpoint`, `CrossPlatformCredentialManager`, `HpLookupModels`, `HpDirectory`, `ISettingsProvider`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooDomain.cs` (`Operators`, `OperatorNames`, `DomainTerm`, `OdooDomain`)
  - **Purpose**: Fluent immutable builder for Odoo prefix-notation search domains (`[field, op, value]`, `&`, `|`, `!`).
  - **Responsibilities**: Constructs typed terms, combines domains via `And` (`&`) / `Or` (`|`) / `Not` (`!`), and converts to raw lists for `OdooTransport`.
  - **Callers**: `OdooRpc`, `HpRecord`, `OpCommit`, `OpCommitStaging`, `OpCheckout`, `OpDelete`, `QuerySearch`, `QueryDependencies`, `CoreAutomationCommands.Vault`, `SearchRules`, `OdooDomainTests`, `EntrySearchDomainTests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/Odoo/OdooRpc.cs` (`OdooRpc`)
  - **Purpose**: High-level static RPC client wrapping `/jsonrpc` calls (`common.login`, `common.version`, `object.execute`) with zero-`Clone()` streaming parsing, idempotent transport retries, and chunked fetching.
  - **Responsibilities**: Provides `LoginAsync`, `CallAsync` / `CallAndParseAsync<T>`, `ExecuteAsync<T>` / `ExecuteAndParseAsync<T>` (3-attempt transient transport retry for `IdempotentObjectMethods` + `common.version`), `SearchAsync`, `SearchReadAsync`, `SearchCountAsync`, `ReadAsync`, `CreateAsync`, `MultiCreateAsync`, `WriteAsync`, `UnlinkAsync`, `FetchChunksAsync` / `FetchFlatChunksAsync` (pausable/parallel), `SliceChunk`, and reflection-free `Convert<T>`.
  - **Callers**: `OdooDefaults`, `HpRecord` & subclasses, `DependencyGraphLoader`, `Ops/*`, `Queries/*`, `ContentTransfer`, `VersionFileService`, `PdmWorkflowService`, `CoreAutomationCommands*`, `HackPDM.Tests`.
  - **Callees**: `OdooTransport`, `OdooEndpoint`, `OdooValues`, `OdooDefaults`, `OdooDomain`, `OperationPauseController`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/OdooValues.cs` (`Result<T>`, `OdooException`, `OdooRow`, `OdooValues`)
  - **Purpose**: Shared error-value envelope (`Result<T>`), RPC exception type, row dictionary (`OdooRow`), and strict wire-value codecs.
  - **Responsibilities**: Converts between `JsonElement` and `OdooRow`/`Many2One`/primitives, treating Odoo `false` safely as null.
  - **Callers**: `OdooRpc`, `OdooTransport`, `HpRecord` & subclasses, `Queries/*`, `Ops/*`, `DependencyGraphLoader`, `CoreAutomationCommands*`, `OdooRowParsingTests`.
  - **Callees**: `HpRecord` (`Many2One`, `Many2Many`).

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpRecord.cs` (`HpModel`, `Many2One`, `MultiRecord`, `Many2Many`, `One2Many`, `IOdooModel<TSelf>`, `HpRecordBase`, `HpRecord<T>`, `RecordIds`, `FieldSelection`, `Repository<T>`, `RemoteEntryDto`, `SubdirectoryDto`, `LastAvailableDirectory`)
  - **Purpose**: Base Active-Record/Repository ORM machinery and lightweight DTOs mapping Odoo `hp.*` records without reflection.
  - **Responsibilities**: Defines `Many2One`/`Many2Many` relation wrappers; provides `Repository<T>` (`SearchReadAsync`, `ReadAsync`, `RelatedAsync`, `SearchReadChunksOrThrowAsync`, `MultiCreateAsync`) parsing JSON directly inside `OdooRpc.ExecuteAndParseAsync` (`ParseRecords`); skips excluded field getters before evaluation; stages `hp.record.staged` payloads via `PreStageRec`; maps directory/entry DTOs.
  - **Callers**: All `Hp*` models, `Ops/*`, `Queries/*`, `OdooDefaults`, `OdooRowParsingTests`, `CoreRefactorContractsTests`.
  - **Callees**: `OdooRpc`, `OdooValues`, `OdooDomain`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpDirectory.cs` (`HpDirectory`)
  - **Purpose**: Typed ORM model and RPC adapter for Odoo `hp.directory`.
  - **Responsibilities**: Maps directory fields (`name`, `complete_name`, `parent_id`, `sandbox_id`); wraps `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, `last_available_directory`, and recursive `CreateNew` directory creation.
  - **Callers**: `OdooDefaults`, `QueryTree`, `QueryEntryList`, `QuerySearch`, `PdmWorkflowService`, `OpCommit`, `OpDelete`, `CoreAutomationCommands.Vault`, `DirectoryCreationTests`, `DirectoryNavigationTests`, `PathAndTreeCaseTests`.
  - **Callees**: `HpRecord<HpDirectory>`, `OdooRpc`, `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpEntry.cs` (`HpEntry`)
  - **Purpose**: Typed ORM model for Odoo `hp.entry` (a versioned file inside a directory).
  - **Responsibilities**: Maps `name`, `dir_id`, `type_id`, `cat_id`, `latest_version_id`, `checkout_user`, `checkout_node`, `deleted`, `windows_complete_name`, `latest_release_id`.
  - **Callers**: `OpCommit`, `OpCommitStaging`, `OpCheckout`, `OpDelete`, `QueryDependencies`, `QueryEntryDetails`, `QuerySearch`, `OdooRowParsingTests`, `M4_1CoreHardeningTests`, `PdmDeleteOperationsValidationTests`.
  - **Callees**: `HpRecord<HpEntry>`, `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpLookupModels.cs` (`HpCategory`, `HpEntryNameFilter`, `HpNode`, `HpProperty`, `HpRecordStaged`, `HpSetting`, `HpType`, `HpUser`, `HpVersionRelationship`, `IrAttachment`)
  - **Purpose**: Typed ORM models for Odoo lookup/configuration tables, staged commit records, file relationships, and attachments.
  - **Responsibilities**: Maps `hp.category`, `hp.entry.name.filter`, `hp.node`, `hp.property`, `hp.record.staged`, `hp.settings`, `hp.type`, `res.users`, `hp.version.relationship`, and `ir.attachment`.
  - **Callers**: `OdooDefaults`, `OpCommitStaging`, `QueryDependencies`, `QueryEntryList`, `QueryEntryDetails`, `QuerySearch`, `RowModels`, `OdooFileTypeManagerViewModel`, `OdooIntegrationTests`, `CoreRefactorContractsTests`.
  - **Callees**: `HpRecord<T>`, `OdooRpc`, `OdooValues`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpPDMCommit.cs` (`HpPDMCommit`)
  - **Purpose**: Typed ORM model and atomic server-commit execution coordinator for `hp.pdm.commit`.
  - **Responsibilities**: Creates staged commit headers (`CreateCommitAsync`); runs `hp.pdm.commit.start_commit` (`ServerCommit`) with `ReadOutcomeAsync` poll recovery on mid-transit errors; clears batches via `hp.pdm.commit.clear_commit` (`ServerClear`).
  - **Callers**: `OpCommitStaging`, `OpCommit`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpRecord<HpPDMCommit>`, `OdooRpc`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpVersion.cs` (`HpVersion`)
  - **Purpose**: Typed ORM model for Odoo `hp.version` (immutable committed file snapshot).
  - **Responsibilities**: Maps `name`, `file_ext`, `checksum`, `windows_complete_name`, `entry_id`, `node_id`, `dir_id`, `checkout_user`, `attachment_id`, `parent_ids`, `child_ids`, `file_modify_stamp`, `file_size`, `preview_image`, `file_contents` (excluding blobs in `UsualExcludedFields`); derives `WinPathway`.
  - **Callers**: `VersionFileService`, `OpDownload`, `OpCheckout`, `OpCommit`, `OpCommitStaging`, `QueryDependencies`, `QueryEntryDetails`, `CoreAutomationCommands.*`, `OdooRowParsingTests`, `CoreRefactorContractsTests`, `VersionPreviewTests`.
  - **Callees**: `HpRecord<HpVersion>`, `PwaPaths`, `OdooValues`.

- **Name**: `Src/HackPDM.Core/Odoo/Models/HpVersionProperty.cs` (`HpVersionProperty`)
  - **Purpose**: Typed ORM model for Odoo `hp.version.property` (SolidWorks/CAD custom metadata on a version).
  - **Responsibilities**: Maps configuration name, property id/name, and typed value columns (`yesno_value`, `number_value`, `text_value`, `date_value`); constructs staged rows via `FromSwProperty`.
  - **Callers**: `OpCommitStaging`, `QueryEntryDetails`, `QuerySearch`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpRecord<HpVersionProperty>`, `PdmEnums` (`PropertyType`), `OdooDefaults`.

### 4.7 PDM Domain Engine (`Src/HackPDM.Core/Pdm/`)

- **Name**: `Src/HackPDM.Core/Pdm/PdmEnums.cs` (`FileStatus`, `EntryReturnType`, `EntryReprType`, `ChecksumType`, `HackResult`, `PropertyType`, `StatusMessage`, `NavigatePageMenu`, `DialogResult`, `MessageBoxButtons`, `MessageBoxIcon`, `ProfileStatusCategory`, `PdmConstants`, `ByteSize`)
  - **Purpose**: Shared PDM domain enumerations, constants, UI navigation/dialog enums, and byte-size formatting helpers.
  - **Responsibilities**: Defines file sync status codes (`Ok`, `Cm`, `Co`, `Lm`, `Nv`, `Lo`, `Ro`, `Dt`, `Ft`, `If`, `Ds`, `NoVersions`, `Unknown`), `PdmConstants` (tab keys, `ClientVersionKey`, `SwKeyName`, temp paths), and dialog/status enums.
  - **Callers**: Used across `HackPDM.Core.*`, `Src/HackPDM/*`, `HackPDM.Tests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/Pdm/Checksums.cs` (`Checksums`)
  - **Purpose**: Computes canonical lowercase SHA-1 hex digests for local files and byte buffers.
  - **Responsibilities**: Exposes `EmptySha1` and streaming `SHA1` computation with `FileShare.ReadWrite | Delete` retry logic returning canonical lowercase hex.
  - **Callers**: `HackFile`, `ContentTransfer`, `VersionFileService`, `QueryEntryList`, `OpCheckout`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `System.Security.Cryptography.SHA1`.

- **Name**: `Src/HackPDM.Core/Pdm/PwaPaths.cs` (`PwaPaths`)
  - **Purpose**: Bidirectional path translation and traversal/symlink-escape security guard between Odoo vault paths and the local working folder.
  - **Responsibilities**: Converts Odoo `dir.complete_name`, server `\` paths, tree relative paths, and local OS paths; blocks `..` traversal and out-of-vault symlinks (`ResolveLocalDirectory`); supplies platform `PathComparer` and LIKE escaping (`EscapeLikeLiteral`).
  - **Callers**: `HackFile`, `LocalFileWriter`, `SwReferenceResolver`, `Ops/*`, `Queries/*`, `EntryFileService`, `CoreAutomationCommands.*`, `Src/HackPDM/FileManager/*`, `PathConversionTests`, `WorkingFolderTests`, `PathAndTreeCaseTests`.
  - **Callees**: `HackDefaults`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/LocalFileWriter.cs` (`FileOps`, `LocalFileWriter`)
  - **Purpose**: Local filesystem enumeration/attribute utilities (`FileOps`) and PDM checkout-aware atomic local file placement (`LocalFileWriter`).
  - **Responsibilities**: Provides `FileOps.DiskParallelism`, `ShallowEnumOptions`, `RecursiveEnumOptions`, `SetReadOnly`, and vault-confined atomic writes (`LocalFileWriter.WriteAsync` verifying symlink containment and read-only state).
  - **Callers**: `QueryTree`, `QueryEntryList`, `QuerySearch`, `DependencyScanner`, `ContentTransfer`, `VersionFileService`, `OpCheckout`, `OpCommit`, `EntryFileService`, `HackLoggerTests`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PwaPaths`, `AtomicFileStore`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/HackFile.cs` (`HackFile`)
  - **Purpose**: Represents a local/vault file snapshot with lazy or eager SHA-1 checksum, timestamps, extension, and relative path identity.
  - **Responsibilities**: Constructs from disk `FileInfo`, path string, or downloaded fields; caches relative path under `PwaPaths`; identifies restricted extensions; implements path equality.
  - **Callers**: `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `QueryEntryList`, `PdmWorkflowService`, `CoreAutomationCommands`, `HackFileConstructionTests`, `CommitDirectorySegmentsTests`, `PdmWorkflowTests`.
  - **Callees**: `PwaPaths`, `Checksums`, `OdooDefaults`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/DirectoryNode.cs` (`DirectoryRef`, `DirectoryNode`, `DirectoryTreeMerger`)
  - **Purpose**: Hierarchical directory tree model representing merged remote Odoo directories and local workspace folders.
  - **Responsibilities**: Tracks `Name`, `DirectoryId` (`0` = local-only), `ExistsLocally`, child nodes, recursive counts, case-insensitive subtree lookup/filtering, and in-place watcher mutations (`DirectoryTreeMerger`).
  - **Callers**: `QueryTree`, `FileManagerState`, `LocalFileWatcher`, `CoreAutomationCommands.Vault`, `Controls/TreeData.cs`, `FileManager/*`, `EntryStatusAndTreeTests`, `FileManagerStateTests`, `PathAndTreeCaseTests`.
  - **Callees**: `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Pdm/EntryStatusResolver.cs` (`EntryStatusResolver`, `EntryOpenTarget`, `FileStatusPolicy`, `PreviewImageValidator`)
  - **Purpose**: Pure status classification rules, filename filter matching, open-action target selection, and magic-byte image validation for previews.
  - **Responsibilities**: Resolves `FileStatus` from deleted flags, checkout user, checksums, and timestamps; matches `hp.entry.name.filter` (`IsFilteredName`); decides local vs remote open; validates PNG/JPEG/BMP/GIF/WebP headers and 4 MiB limits.
  - **Callers**: `QueryEntryList`, `QueryEntryDetails`, `EntryFileService`, `OpCommit`, `DependencyScanner`, `EntryStatusAndTreeTests`, `FileStatusPolicyTests`, `PreviewImageValidatorTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `PdmEnums`, `Checksums`, `HackFile`, `OdooDefaults`.

- **Name**: `Src/HackPDM.Core/Pdm/TransferThrottle.cs` (`TransferRateTracker`, `TransferThrottle`, `InterleavedDownloadQueue`)
  - **Purpose**: Dynamically tunes RPC batch byte/file budgets, chunk sizes, and download ordering based on live transfer throughput and GC memory pressure.
  - **Responsibilities**: `TransferRateTracker` measures active-window Mbps; `TransferThrottle` scales batch (`<=50` files, `512 KiB`–`16 MiB` RAM-tiered) and chunk sizes (`<=8 MiB`) targeting `2.0s/RPC`; `InterleavedDownloadQueue` interleaves large (`>4 MiB`) files with medium and small inline batches.
  - **Callers**: `OpDownload`, `VersionFileService`, `ContentTransfer`, `TransferProgressModel`, `AdaptiveTransferTests`, `PauseAndDownloadResumeTests`.
  - **Callees**: `HpVersion`, `ContentTransfer`.

- **Name**: `Src/HackPDM.Core/Pdm/ContentTransfer.cs` (`ContentTransfer`)
  - **Purpose**: Chunked RPC upload (`hp.upload`) and chunked RPC download (`hp.version.read_contents`) for files `> ContentTransfer.InlineLimitBytes` (`4 MiB`).
  - **Responsibilities**: Streams large uploads (`upload_begin` / `upload_chunk` passing `ReadOnlyMemory<byte>` slices directly to `OdooTransport` / `upload_finish`) and downloads (`OdooRpc.ExecuteAndParseAsync` decoding `read_contents` directly into a pooled `ArrayPool<byte>` scratch buffer via `DecodeReadContents` -> `.part` file -> atomic `LocalFileWriter`), enforcing SHA-1 integrity and pause/cancellation.
  - **Callers**: `OpCommitStaging`, `OpDownload`, `VersionFileService`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`, `PdmWorkflowTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `Checksums`, `LocalFileWriter`, `TransferThrottle`, `OperationPauseController`, `ArrayPool<byte>`.

- **Name**: `Src/HackPDM.Core/Pdm/VersionFileService.cs` (`VersionFileService`)
  - **Purpose**: Core version download execution, metadata-reusing inline/large batch transfer, checkout release, and safe local file copy/move helpers.
  - **Responsibilities**: Reuses already-loaded `HpVersion` metadata (`HasDownloadMetadata`) to request only `FileContentsOnlyFields` on inline batches and skip duplicate metadata reads on large files; performs size-before-hash local change checks (`IsLocalFileModified`); verifies SHA-1 and writes version files enforcing read-only vs checkout ownership and symlink safety; releases checkouts (`ReleaseCheckoutsAsync`).
  - **Callers**: `OpDownload`, `OpCheckout`, `OpCommit`, `EntryFileService`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `OdooRpc`, `HpVersion`, `ContentTransfer`, `TransferThrottle`, `Checksums`, `LocalFileWriter`, `PwaPaths`, `OperationPauseController`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Pdm/DependencyScanner.cs` (`BrokenDependency`, `DependencyScanner`)
  - **Purpose**: Recursively walks SolidWorks assemblies/drawings in the local vault before commit, resolving foreign paths with shared caching and reporting broken/missing references.
  - **Responsibilities**: Runs `ScanContext` (sharing `_depCache`, `_fileCache`, and `SwReferenceResolver` across folder/multi-entry scans), reads external references via `SwDependencies.Of`, validates vault containment (`OutOfPWA`) and file existence, and reports broken dependency trees.
  - **Callers**: `PdmWorkflowService`, `SwReferenceResolverTests`, `WorkingFolderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `SolidWorksUtil`, `SwContracts` (`SwDocumentTypes`, `SwDependencies`), `SwReferenceResolver`, `EntryStatusResolver`, `HackFile`, `LocalFileWriter` (`FileOps`), `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Pdm/ClientUpdate.cs` (`VersionCheckResult`, `UpdateInfo`, `ClientUpdate`)
  - **Purpose**: Checks client compatibility against `hp.settings` (`client_version`), queries GitHub Releases, downloads installer/archive updates, and verifies SHA-256 checksums.
  - **Responsibilities**: Parses version ranges (`CheckVersion`, `IsOutdated`), downloads payloads from HTTP/HTTPS/`file://` URIs (`DownloadInstallerAsync`), verifies exact SHA-256 digests, and cleans up failed partials.
  - **Callers**: `HackUpdater`, `AboutUpdatesViewModel`, `HackApp`, `Program`, `AutomationRegistry`, `CoreAutomationCommands.Vault`, `ClientUpdateTests`, `AddonSeedDataTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooDefaults`, `HackDefaults`, `ShellLauncher`, `HttpClient`, `SHA256`.

### 4.8 PDM Operations (`Src/HackPDM.Core/Ops/`)

- **Name**: `Src/HackPDM.Core/Ops/OpRunner.cs` (`IOp<TReq, TPlan, TOutcome, TRes>`, `OpRunResult<TRes>`, `OpRunOptions`, `OpContext`, `OpRunner`)
  - **Purpose**: Standard four-phase operation execution runner (`PrepAsync` -> `ExecuteAsync` -> `FinishAsync`, plus `RollbackAsync`) centralizing locking, pause/resume, cancellation linking, and watcher suspension.
  - **Responsibilities**: Acquires `IPdmOperationLock`, links external and reporter `CancellationToken`s, suspends `ILocalFileWatcher`, wires `OperationPauseController` state handlers, executes rollback safely on failure/cancellation without masking errors, and tracks upload/download transfer scopes.
  - **Callers**: `PdmWorkflowService`, `CoreRefactorContractsTests`.
  - **Callees**: `IPdmOperationLock`, `IOperationReporter`, `ILocalFileWatcher`, `OperationPauseController`, `AsyncHelper`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Ops/OpCheckout.cs` (`UnCheckoutSummary`, `OpCheckout`)
  - **Purpose**: Executes batched entry checkouts (`hp.version.checkout_entry`), checkout releases, and uncommitted local modification checks.
  - **Responsibilities**: Runs batched checkouts in chunks of `500` (`TryBatchCheckOutAsync`) with parallel per-entry fallback (`CheckOutEntryAsync`), toggles local read-only state, detects modified local files (`FindModifiedLocalPathsAsync`), and delegates un-checkout to `VersionFileService.ReleaseCheckoutsAsync`.
  - **Callers**: `PdmWorkflowService`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `OdooDefaults`, `HpVersion`, `HpEntry`, `QueryDependencies`, `VersionFileService`, `LocalFileWriter` (`FileOps`).

- **Name**: `Src/HackPDM.Core/Ops/OpCommit.cs` (`OpCommit`, `SwCommitMetadata`)
  - **Purpose**: Plans directory segmentation, pre-resolves server folders, coordinates parallel SolidWorks metadata extraction & staging, and commits atomically via `hp.pdm.commit`.
  - **Responsibilities**: Filters against `restrict_types` & name filters, segments candidates (`LocalOnly`, `RemoteExisting`, `UnchangedCheckedOut`), pre-resolves missing `HpDirectory` paths, shares one `SwReferenceResolver` across parallel workers (`StageBatchAsync`), opens each SW file once (`ReadSwCommitMetadata`), commits atomically (`HpPDMCommit.ServerCommit`), rolls back on cancel/failure (`ServerClear`), marks committed files read-only, and releases unchanged checkouts.
  - **Callers**: `PdmWorkflowService`, `CommitDirectorySegmentsTests`, `AttackTests`, `RpcAndWorkflowProductionTests`, `M4_1CoreHardeningTests`.
  - **Callees**: `OpCommitStaging`, `QueryDependencies`, `HpDirectory`, `HpEntry`, `HpVersion`, `HpPDMCommit`, `SolidWorksUtil`, `SwFileReader`, `SwReferenceResolver`, `VersionFileService`, `HackFile`, `PwaPaths`, `LocalFileWriter` (`FileOps`).

- **Name**: `Src/HackPDM.Core/Ops/OpCommitStaging.cs` (`OpCommitStaging`)
  - **Purpose**: Builds and stages entry, version, dependency relationship, and SolidWorks property records for a commit batch.
  - **Responsibilities**: Uploads large files via `ContentTransfer` or inline base64 (`StageVersionAsync`), prepares `HpVersion` with pre-read previews, and batches both `hp.version.relationship` and `hp.version.property` staged rows into one `HpRecordStaged.MultiCreateAsync` call (`StageMetadataAsync`).
  - **Callers**: `OpCommit`, `SwFileReaderTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpPDMCommit`, `HpEntry`, `HpVersion`, `HpVersionProperty`, `HpLookupModels` (`HpRecordStaged`, `HpVersionRelationship`), `ContentTransfer`, `SolidWorksUtil`, `SwContracts`, `SwReferenceResolver`, `OdooRpc`, `PwaPaths`.

- **Name**: `Src/HackPDM.Core/Ops/OpDelete.cs` (`OpDelete`)
  - **Purpose**: Executes logical delete/restore (`hp.entry.write`) and atomic permanent admin deletion (`hp.entry.permanent_delete`).
  - **Responsibilities**: Validates positive entry IDs, falls back to per-entry `WriteAsync` on partial batch failure, resolves recursive deleted directory entries (`RestoreDirectoryAsync`), and invokes `hp.entry.permanent_delete`.
  - **Callers**: `PdmWorkflowService`, `PdmDeleteOperationsValidationTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `HpEntry`, `HpDirectory`, `OdooDomain`.

- **Name**: `Src/HackPDM.Core/Ops/OpDownload.cs` (`OpDownload`, `DownloadSummary`)
  - **Purpose**: Orchestrates Get Latest, explicit version downloads, recursive dependency queries, RAM-aware adaptive batching, and resume checkpoint integration.
  - **Responsibilities**: Queries recursive dependencies (`get_recursive_dependency_*`), fetches minimal `LatestVersionIncludedFields` metadata in `2000`-ID chunks, skips up-to-date or locally modified files (`FilterVersionsToDownloadAsync`), drives `VersionFileService.DownloadAdaptiveCoreAsync` via `TransferThrottle`, persists failed IDs for resume (`ReportDownloadAsync`), and updates `DownloadCheckpointTracker`.
  - **Callers**: `PdmWorkflowService`, `QueryDependencies`, `GetLatestDownloadTests`, `PauseAndDownloadResumeTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `QueryDependencies`, `VersionFileService`, `ContentTransfer`, `TransferThrottle`, `OpDownloadResume` (`DownloadCheckpointTracker`), `HpEntry`, `HpVersion`, `OdooRpc`, `IOperationReporter`.

- **Name**: `Src/HackPDM.Core/Ops/OpDownloadResume.cs` (`DownloadResumeKind`, `DownloadResumeState`, `DownloadResumeJsonContext`, `OpDownloadResume`, `DownloadCheckpointTracker`)
  - **Purpose**: Persists interrupted download checkpoints per Odoo account/vault so downloads resume cleanly across restarts.
  - **Responsibilities**: Atomically persists pending/remaining version IDs and byte counters under `<Data>/download-resume.json` (`AtomicFileStore`) scoped by server URL + DB + user + vault root; throttles disk flushes (`2000ms` or `25` items) in `DownloadCheckpointTracker`.
  - **Callers**: `AppComposition`, `PdmWorkflowService`, `OpDownload`, `PauseAndDownloadResumeTests`.
  - **Callees**: `AppDataPaths`, `AtomicFileStore`, `HackDefaults`, `OdooDefaults`, `HackLogger`.

### 4.9 Read Queries (`Src/HackPDM.Core/Queries/`)

- **Name**: `Src/HackPDM.Core/Queries/QueryTree.cs` (`IQueryTree`, `QueryTree`)
  - **Purpose**: Builds the merged remote + local directory hierarchy (`LoadAsync` -> pure `Shape`) for File Manager, Dependency Graph, and `dirs.tree`.
  - **Responsibilities**: Fetches `HpDirectory.GetSubdirectoriesAsync` in parallel with `LocalTreePathSet`, merges local-only directories via `DirectoryTreeMerger.AddLocalDirectories`, and sorts recursively.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault` (`dirs.tree`), `HackFileManagerViewModel`, `DependencyGraphViewModel`, `CoreRefactorContractsTests`, `PathAndTreeCaseTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpDirectory`, `DirectoryNode`, `OdooDefaults`, `HackDefaults`, `PwaPaths`, `LocalFileWriter` (`FileOps`), `HackLogger`.

- **Name**: `Src/HackPDM.Core/Queries/QueryEntryList.cs` (`EntryLoadProgress`, `IQueryEntryList`, `QueryEntryList`, `CachedChecksum`)
  - **Purpose**: Combines Odoo directory entries (`HpDirectory.GetEntriesAsync`) with local workspace files (`LoadAsync` -> pure `Shape`) and resolves sync statuses with fast-path checksum skipping and caching.
  - **Responsibilities**: Scans local directory parallel to RPC, applies `TryFastChecksum` (skipping hashing when deleted/checked-out/no remote checksum/empty/size mismatch), caches `(Length, LastWriteUtcTicks, Sha1)` in `_checksumCache` (capped at `10,000`), hashes remaining files in parallel, applies `EntryStatusResolver`, and provides single-row `RefreshRowAsync` with retry backoff.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.*`, `HackFileManagerViewModel.*`, `CoreRefactorContractsTests`, `EntryListServiceTests`, `PathAndTreeCaseTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `HpDirectory`, `OdooDefaults`, `PwaPaths`, `Checksums`, `EntryStatusResolver`, `LocalFileWriter` (`FileOps`), `RowModels`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Queries/QueryEntryDetails.cs` (`IQueryEntryDetails`, `QueryEntryDetails`)
  - **Purpose**: Loads entry detail tabs (History, Where Used, Dependents, Properties, Version Info) without heavy blobs and reads/uploads preview images.
  - **Responsibilities**: Passes explicit `includedFields` (`HistoryIncludedFields`, `RelationIncludedFields`, `VersionInfoIncludedFields`) on `related_browse`/`read` to avoid binary blob fields; fetches `Properties` in 1 RPC (`"version_ids.version_property_ids"`); shapes pure DTOs (`ShapeHistory`, `ShapeRelatedRows`, `ShapeProperties`, `ShapeVersionInfo`); reads remote/local SolidWorks previews; validates (`PreviewImageValidator`) and uploads `preview_image` under `IPdmOperationLock`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault`, `EntryDetailStore`, `HackFileManagerViewModel.Inspector.cs`, `DependencyGraphViewModel`, `CoreRefactorContractsTests`, `RpcAndWorkflowProductionTests`, `PdmOperationLockTests`.
  - **Callees**: `HpEntry`, `HpVersion`, `HpVersionProperty`, `OdooRpc`, `OdooDefaults`, `OdooValues`, `IPdmOperationLock`, `EntryStatusResolver` (`PreviewImageValidator`), `SolidWorksUtil`, `RowModels`.

- **Name**: `Src/HackPDM.Core/Queries/QuerySearch.cs` (`EntrySearchQuery`, `IQuerySearch`, `QuerySearch`)
  - **Purpose**: Searches Odoo entries and the local workspace folder by filename, scope flags, and typed custom property filters (`hp.version.property`).
  - **Responsibilities**: Builds typed property filter domains (`TryBuildPropertyFilterTerm`), runs parallel property queries intersecting matching versions, resolves `LocalOnly` files against chunked server lookups, surfaces RPC errors cleanly via `Result<List<SearchRow>>`, and computes vault tree segments.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault` (`search.*`), `SearchOdooViewModel`, `CoreRefactorContractsTests`, `EntrySearchDomainTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooRpc`, `OdooDomain`, `OdooDefaults`, `QueryDependencies`, `HpEntry`, `HpVersionProperty`, `PwaPaths`, `LocalFileWriter` (`FileOps`), `RowModels`.

- **Name**: `Src/HackPDM.Core/Queries/QueryDependencies.cs` (`QueryDependencies`)
  - **Purpose**: Batch-queries recursive SolidWorks dependency trees, latest version metadata, entry search chunks, and parent-entry checkout ownership from Odoo.
  - **Responsibilities**: Expands dependencies via `get_recursive_dependency_entries_by_entries` (with legacy fallback cached per server URL), chunks `Repository<HpVersion>.ReadAsync` (`2000`) and `Repository<HpEntry>.SearchReadAsync` (`10,000`) under `OperationPauseController`, and builds escaped `ILike` OR domains (`BuildILikeOrDomain`).
  - **Callers**: `PdmWorkflowService`, `OpCheckout`, `OpCommit`, `OpDownload`, `QuerySearch`, `CoreRefactorContractsTests`.
  - **Callees**: `OdooRpc`, `OpDownload`, `HpEntry`, `HpVersion`, `OdooDomain`, `OperationPauseController`.

### 4.10 Application Services (`Src/HackPDM.Core/Services/`)

- **Name**: `Src/HackPDM.Core/Services/PdmOperationLock.cs` (`PdmOperationInProgressException`, `IPdmOperationLock`, `PdmOperationLock`, `OwnerToken`, `NoOpOperationLock`)
  - **Purpose**: Exclusive, `AsyncLocal`-reentrant operation lock guarding state-changing PDM workflows, settings saves, preview uploads, and file opens.
  - **Responsibilities**: Tracks active operation name and nested depth, allows re-entrant acquisition on the owning async flow, rejects concurrent callers with `PdmOperationInProgressException`, and raises `StateChanged` so UI ViewModels disable conflicting commands.
  - **Callers**: `AppComposition`, `OpRunner`, `PdmWorkflowService`, `EntryFileService`, `QueryEntryDetails`, `CoreAutomationCommands`, `UiAutomationCommands.Workflows`, `OperationLockedViewModelBase`, `HackApp`, `PdmOperationLockTests`, `CoreRefactorContractsTests`.
  - **Callees**: `HackDefaults` (`DisposeAction`), `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/PdmWorkflowService.cs` (`VersionDownloadPlan`, `CheckoutPlan`, `IPdmWorkflowService`, `PdmWorkflowService`)
  - **Purpose**: Unified public workflow facade coordinating all PDM operations (Get Latest, Checkout/Un-checkout, Commit, Logical/Permanent Delete, Restore, Version Downloads, Resume, Shutdown prep) via `OpRunner` and `Ops/*`.
  - **Responsibilities**: Exposes `OperationLock`, `HasActiveCommit`, `ResumableDownloadChanged`, `GetDirectoryEntryIdsAsync`, `IsCurrentUserPdmAdminAsync`, `PlanCheckoutAsync`, `CheckoutAsync`, `CheckoutLatestAsync`, `UnCheckoutAsync`, `CommitAsync`, `CollectCommitFilesAsync`, `CollectFolderCommitFilesAsync`, `LogicalDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `PermanentDeleteAsync`, `GetLatestAsync`, `PlanVersionDownloadAsync`, `DownloadVersionsAsync`, `GetResumableDownload`, `ResumeDownloadAsync`, `ClearResumableDownload`, `PrepareForShutdown`, and `WaitActiveCommitCleanupAsync`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands`, `HackFileManagerViewModel.Commands.cs`, `SearchOdooViewModel`, `StatusSettingsViewModel`, `HackApp`, `PdmWorkflowTests`, `M4_1CoreHardeningTests`, `PauseAndDownloadResumeTests`, `RpcAndWorkflowProductionTests`, `PdmOperationLockTests`.
  - **Callees**: `OpRunner`, `OpCheckout`, `OpCommit`, `OpDelete`, `OpDownload`, `OpDownloadResume`, `QueryDependencies`, `DependencyScanner`, `PdmOperationLock`, `HpDirectory`, `HpEntry`, `HpVersion`, `OdooRpc`, `IOperationReporter`.

- **Name**: `Src/HackPDM.Core/Services/EntryFileService.cs` (`EntryOpenMode`, `VersionMovePlan`, `IEntryFileService`, `EntryFileService`)
  - **Purpose**: Handles opening vault files locally or via temporary remote download, opening containing folders, deleting local files, checking conflicts, and moving version paths under `IPdmOperationLock`.
  - **Responsibilities**: Computes open mode (`FileStatusPolicy`), downloads single versions on demand, checks uncommitted local conflicts, deletes local files safely, and plans vault moves.
  - **Callers**: `AppComposition`, `CoreAutomationCommands.Vault`, `HackFileManagerViewModel.*`, `SearchOdooViewModel`, `WorkingFolderTests`, `M4_1CoreHardeningTests`, `RpcAndWorkflowProductionTests`, `PdmOperationLockTests`.
  - **Callees**: `VersionFileService`, `EntryStatusResolver`, `LocalFileWriter`, `PwaPaths`, `Checksums`, `ShellLauncher`, `IPdmOperationLock`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/FileManagerState.cs` (`GraphViewSnapshot`, `FileManagerRefresh`, `FileManagerState`)
  - **Purpose**: Preserves file manager navigation context, cached directory tree, bounded entry rows, and pending locate/graph requests across page visits.
  - **Responsibilities**: Tracks selected directory/filter/entry snapshots, bumps `StaleVersion` on writes (`MarkStale`), dispatches `LocalFilesChanged`, handles `RequestLocateAsync`, and caches `GraphViewSnapshot`.
  - **Callers**: `AppComposition`, `CoreAutomationCommands`, `Src/HackPDM/FileManager/*`, `Src/HackPDM/Graph/*`, `Src/HackPDM/Search/*`, `FileManagerStateTests`.
  - **Callees**: `DirectoryNode`, `DependencyGraph`, `GraphFilter`, `RowModels` (`EntryRow`).

- **Name**: `Src/HackPDM.Core/Services/IOperationReporter.cs` (`IOperationReporter`, `ShellLauncher`, `AsyncHelper`, `DeltaProgressCoalescer`)
  - **Purpose**: Abstracts operation status reporting (`IOperationReporter`), OS file/folder launching (`ShellLauncher`), async task/parallelism utilities (`AsyncHelper`), and progress delta coalescing (`DeltaProgressCoalescer`).
  - **Responsibilities**: Decouples core workflows from UI dialogs; opens local files/folders cross-platform (`UseShellExecute`, `xdg-open`, `open`); provides `AsyncHelper.AsyncRunner`/`ParallelOptions`/`WaitUntil` and coalesced progress reporting.
  - **Callers**: `OpRunner`, `Ops/*`, `PdmWorkflowService`, `ClientUpdate`, `StatusWindowReporter`, `AsyncHelperTests`, `PauseAndDownloadResumeTests`.
  - **Callees**: `OperationPauseController`, `PdmEnums`, `System.Diagnostics.Process`.

- **Name**: `Src/HackPDM.Core/Services/LocalFileWatcher.cs` (`LocalChangeKind`, `LocalFileChange`, `LocalChangeBatcher`, `ILocalFileWatcher`, `NoOpDisposable`, `LocalFileWatcher`)
  - **Purpose**: Watches the active vault folder for filesystem changes and coalesces bursts into debounced batches.
  - **Responsibilities**: Filters SolidWorks lock/temp files, coalesces bursts (`LocalChangeBatcher`), emits `Changed` batches and `Overflowed` signals, and supports `Suspend()` scopes.
  - **Callers**: `AppComposition`, `OpRunner`, `HackFileManagerViewModel.Watcher.cs`, `LocalFileWatcherTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `FileSystemWatcher`, `PwaPaths`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/Services/LoginSession.cs` (`LoginSession`)
  - **Purpose**: Tracks login status, workstation account switches, version mismatch lock, and bounded connection status logs (`MessageLogged`).
  - **Responsibilities**: Emits `BasicStatusMessage` notifications capped at 200 messages, tracks `IsLoggedIn`/`VersionMismatchMessage`/`Account`, and detects account switches across re-login (`LoggedInAs`).
  - **Callers**: `AppComposition`, `AutomationHost`, `UiAutomationCommands.Workflows`, `Src/HackPDM/Login/*`, `Src/HackPDM/Shell/*`, `Src/HackPDM/Settings/*`, `ProfileStatusSessionTests`, `M3_2OdooFileTypeLogicTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `RowModels` (`BasicStatusMessage`), `PdmEnums`.

- **Name**: `Src/HackPDM.Core/Services/ObservableRingBuffer.cs` (`ObservableRingBuffer<T>`)
  - **Purpose**: Thread-safe bounded `INotifyCollectionChanged` / `IList` circular buffer supporting oldest-first vs. newest-first display ordering via `bool NewestFirst`.
  - **Responsibilities**: Implements WinUI-compatible `IList` with O(1) append/prepend, oldest eviction, `AddRange`, and live `Resize`.
  - **Callers**: `StatusDialogViewModel`, `ObservableRingBufferTests`, `M4_2StatusLogicTests`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `INotifyCollectionChanged`.

- **Name**: `Src/HackPDM.Core/Services/OperationPauseController.cs` (`OperationPauseState`, `OperationPauseController`, `WorkScope`)
  - **Purpose**: Thread-safe cooperative pause/resume/cancel state machine for long-running downloads and commits.
  - **Responsibilities**: Transitions through `Running`/`Pausing`/`Paused`/`Cancelled`, suspends workers via `WaitIfPausedAsync`, and tracks active `WorkScope` guards (`RunScopedAsync`).
  - **Callers**: `IOperationReporter`, `OdooRpc`, `ContentTransfer`, `VersionFileService`, `OpRunner`, `Ops/*`, `QueryDependencies`, `Src/HackPDM/Status/*`, `PauseAndDownloadResumeTests`, `PdmWorkflowTests`, `CoreRefactorContractsTests`.
  - **Callees**: `TaskCompletionSource`.

- **Name**: `Src/HackPDM.Core/Services/ProfileStore.cs` (`SavedProfileData`, `ProfileJsonContext`, `ProfileStore`)
  - **Purpose**: Reads, writes, and applies portable connection + workspace `.json` profile files.
  - **Responsibilities**: Atomically writes profile snapshots via `AtomicFileStore.WriteAtomic` and applies profile settings to `OdooDefaults` and `HackDefaults`.
  - **Callers**: `ProfileManagerViewModel`, `UiAutomationCommands.Workflows`, `RpcAndWorkflowProductionTests`.
  - **Callees**: `OdooDefaults`, `HackDefaults`, `AtomicFileStore`, `System.Text.Json`.

- **Name**: `Src/HackPDM.Core/Services/RowModels.cs` (`BasicStatusMessage`, `RowData`, `EntryRow`, `EntryRowKeys`, `EntryListResult`, `HistoryRow`, `ParentRow`, `ChildrenRow`, `PropertiesRow`, `VersionRow`, `SearchRow`, `SearchPropertiesRow`, `OperatorsRow`, `FileTypeRow`, `FileTypeEntryFilterRow`)
  - **Purpose**: Presentation-independent row DTOs, status log message records, and entry-list summary contracts.
  - **Responsibilities**: Provides strongly typed row records for file manager, entry detail tabs, search results/filters, file-type admin grids, and session status logs.
  - **Callers**: `Queries/*`, `Services/*`, `CoreAutomationCommands*`, `Src/HackPDM/FileManager/*`, `Controls/*`, `Search/*`, `Settings/*`, `Login/*`, `Status/*`.
  - **Callees**: `PdmEnums`, `HpLookupModels`.

### 4.11 SolidWorks Readers (`Src/HackPDM.Core/SolidWorks/`)

- **Name**: `Src/HackPDM.Core/SolidWorks/SwContracts.cs` (`ISwDocumentReader`, `SwDocumentTypes`, `SwDependencies`, `SwDependencies.Reference`)
  - **Purpose**: Unified SolidWorks document reader contract, extension classifier, and resolved-reference domain model.
  - **Responsibilities**: Declares `ISwDocumentReader` (`GetDependencies`, `GetProperties`, `GetPreviewPng`); maps `.sldprt`/`.sldasm`/`.slddrw` extensions (`SwDocumentTypes`); resolves direct document references against the local vault via `SwDependencies.Of`.
  - **Callers**: `SolidWorksUtil`, `SWDocMgr`, `SwFileReader`, `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `QueryEntryDetails`, `SwFileReaderTests`, `PlatformCompatibilityTests`.
  - **Callees**: `SolidWorks.Interop.swdocumentmgr` (`SwDmDocumentType`), `SwReferenceResolver`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SolidWorksUtil.cs` (`SolidWorksUtil`)
  - **Purpose**: Process-wide locator and lazy factory selecting `SWDocMgr` (Windows COM) or managed `SwFileReader` fallback.
  - **Responsibilities**: Exposes `DocMgr` (`Lazy<ISwDocumentReader>`), supports test overrides, and avoids COM crashes on Linux/macOS or when Document Manager is absent.
  - **Callers**: `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `QueryEntryDetails`, `SwContracts`, `SwFileReaderTests`, `PlatformCompatibilityTests`.
  - **Callees**: `ISwDocumentReader`, `SWDocMgr`, `SwFileReader`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SWDocMgr.cs` (`SWDocMgr`)
  - **Purpose**: Windows-only `ISwDocumentReader` implementation backed by SolidWorks Document Manager COM interop (`SwDMClassFactory`), falling back to `SwFileReader` on unsupported platforms/missing COM.
  - **Responsibilities**: Extracts dependencies (`GetAllExternalReferences4`), configuration names, document/configuration properties, and PNG/BMP previews via COM SAFEARRAYs with explicit COM cleanup.
  - **Callers**: `SolidWorksUtil`, `SwFileReaderTests`.
  - **Callees**: `SolidWorks.Interop.swdocumentmgr.dll`, `SwFileReader`, `SwContracts`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SwFileReader.cs` (`SwFileReader`, `SwProperty`)
  - **Purpose**: Pure managed cross-platform `ISwDocumentReader` parsing SolidWorks OLE2 and ZIP/modern containers directly without SolidWorks installed.
  - **Responsibilities**: Exposes single-open helpers (`OpenStore`, `GetPreviewPng`, `FormatDependencyPairs`, `ReadProperties`) used by `OpCommit` alongside `ISwDocumentReader` methods; reads external references from `Header2`, configuration names (`ConfigHeaderReader`), OLE summary/custom property sets (`OlePropertySet`), and embedded PNG previews, preserving Unicode paths.
  - **Callers**: `SolidWorksUtil`, `SWDocMgr` (fallback), `OpCommit`, `OpCommitStaging`, `SwFileReaderTests`, `PlatformCompatibilityTests`, `VersionPreviewTests`, `SolidWorksLifecycleTests`.
  - **Callees**: `SwStreamStore`, `ConfigHeaderReader`, `OlePropertySet`, `SwContracts`, `HackLogger`.

- **Name**: `Src/HackPDM.Core/SolidWorks/SwReferenceResolver.cs` (`SwReferenceResolver`)
  - **Purpose**: Maps stored Windows machine reference paths from SolidWorks headers to actual local vault files cleanly and thread-safely.
  - **Responsibilities**: Translates foreign drive/vault prefixes into `PwaPaths.Vault`, searches sibling directories, normalizes `..`/`.` segments blocking vault escapes, and supports shared concurrent caching across `DependencyScanner` and `OpCommit.StageBatchAsync`.
  - **Callers**: `DependencyScanner`, `OpCommit`, `OpCommitStaging`, `SwContracts`, `SwReferenceResolverTests`.
  - **Callees**: `PwaPaths`.

- **Name**: `Src/HackPDM.Core/SolidWorks/Format/ConfigHeaderReader.cs` (`ConfigHeaderReader`)
  - **Purpose**: Binary parser extracting configuration names and active configuration markers from SolidWorks `Config` / `Header2` streams.
  - **Responsibilities**: Reads UTF-16/UTF-8/C-string headers with bounds guarding against truncated/corrupt length prefixes.
  - **Callers**: `SwFileReader`, `SwFileReaderTests`.
  - **Callees**: `System.Buffers.Binary`.

- **Name**: `Src/HackPDM.Core/SolidWorks/Format/OlePropertySet.cs` (`OlePropertySet`, `VarType`)
  - **Purpose**: Binary parser for Windows Compound File OLE Property Set streams (`\x05SummaryInformation`, `\x05DocumentSummaryInformation`).
  - **Responsibilities**: Decodes section headers, codepage strings, `FILETIME`, numbers, booleans, and custom property dictionaries (`VT_*`).
  - **Callers**: `SwFileReader`, `SwFileReaderTests`.
  - **Callees**: `System.Text.Encoding`.

- **Name**: `Src/HackPDM.Core/SolidWorks/Format/SwStreamStore.cs` (`SwStreamStore`, `ContainerFormat`)
  - **Purpose**: Opens both legacy OLE2 Compound Documents and modern SolidWorks ZIP-packaged containers and enumerates/reads internal streams safely.
  - **Responsibilities**: Parses FAT/DIFAT/MiniFAT sectors (detecting cyclic DIFAT, truncated headers, oversized streams without OOM), opens ZIP entries, selects intact stream copies, and opens files with `FileShare.ReadWrite`.
  - **Callers**: `SwFileReader`, `SwFileReaderTests`, `SwReferenceResolverTests`.
  - **Callees**: `System.IO.Compression.ZipArchive`, `System.Buffers.Binary`.

### 4.12 Theming (`Src/HackPDM.Core/Theming/`)

- **Name**: `Src/HackPDM.Core/Theming/MaterialRoles.cs` (`MaterialRoles`)
  - **Purpose**: Canonical registry of all 30 Material 3 color role names, packed ARGB `Scheme(...)` constructor, and WinUI/Uno `AppBrushes` / `FluentBrushes` key mappings.
  - **Responsibilities**: Defines role constants (`Primary` .. `OutlineVariant`), maps each role to `Hack<Role>Brush` and Uno/WinUI brush keys, and validates role names.
  - **Callers**: `ThemePresets`, `ThemeSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `ThemePresetsTests`, `M3_1ThemeLogicTests`, `GraphThemeTests`.
  - **Callees**: None.

- **Name**: `Src/HackPDM.Core/Theming/ThemePresets.cs` (`PaletteName`, `FormName`, `AppPalette`, `AppForm`, `ThemePresets`)
  - **Purpose**: Single source of truth for built-in palettes (`Dark`, `Light`, `NavyBlue`), layout forms (`Compact`, `Default`, `Modern`, `Fancy`), alternating table row tint calculation, and color contrast/blending math.
  - **Responsibilities**: Stores 30-color `MaterialRoles.Scheme` dictionaries and form metrics; implements WCAG `Contrast`, `HighContrastText`, `Blend`, and alternating row tint derivation.
  - **Callers**: `ThemeSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `App.xaml.cs`, `ThemePresetsTests`, `UiSettingsTests`, `GraphThemeTests`, `M3_1ThemeLogicTests`.
  - **Callees**: `MaterialRoles`.

- **Name**: `Src/HackPDM.Core/Theming/ThemeSettings.cs` (`SafeEnumJsonConverter<TEnum>`, `AppThemeMode`, `ThemeSettings`, `ArgbColor`, `ThemeColorKey`, `ThemeColorCatalog`)
  - **Purpose**: Runtime theme preferences (mode/palette/form/color overrides/high-contrast toggle), safe JSON enum converters, and theme-editor color catalog.
  - **Responsibilities**: Validates enum values against out-of-range casts/JSON numbers preserving non-zero defaults, holds user color overrides keyed by `MaterialRoles`, and powers live theme editing.
  - **Callers**: `UiSettings`, `GraphTheme`, `Src/HackPDM/Themes/*`, `Src/HackPDM/Settings/*`, `UiSettingsTests`, `CoreRefactorContractsTests`, `M3_1ThemeLogicTests`, `ThemePresetsTests`.
  - **Callees**: `ThemePresets`, `MaterialRoles`, `ColorNames`.

---

## 5. Odoo 16.0 Backend (`Odoo/addons/hackpdm` & `Odoo/addons/hackpdm_test`)

Server-side Python 3 / Odoo 16.0 PDM domain models, security groups/ACLs/record rules, migrations, views, and isolated test-only addon.

### 5.1 Addon Bootstrap, Security, Views, Data & Migrations

- **Name**: `Odoo/addons/hackpdm/__manifest__.py` (`hackpdm` v16.0.1.2.0 manifest)
  - **Purpose**: Declares production `hackpdm` Odoo 16.0 addon metadata, dependencies, data load order, and post-init hook.
  - **Responsibilities**: Declares `depends: ['base']`, `installable: True`, `application: True`, `post_init_hook: 'post_init_hook'`, and loads `security/`, `views/`, and `data/` files in deterministic order.
  - **Callers**: Odoo module loader (`odoo -i hackpdm` / `-u hackpdm` in `docker-compose.prod.yml`, `run_local_smoke.sh`, `docker_stack.py`, `odoo-integration.yml`).
  - **Callees**: `Odoo/addons/hackpdm/__init__.py`, all listed XML/CSV data files, `base` addon.

- **Name**: `Odoo/addons/hackpdm/__init__.py` (`post_init_hook`)
  - **Purpose**: Imports addon models and seeds the vault root directory (`id = 1`) on fresh installation.
  - **Responsibilities**: Imports `models`; `post_init_hook(cr, registry)` creates `hp.directory` `{"name": "root"}` when `browse(1)` and `parent_id = False, name =ilike 'root'` do not already exist.
  - **Callers**: Odoo module installer via `__manifest__.py`.
  - **Callees**: `Odoo/addons/hackpdm/models/__init__.py`, `hp.directory`.

- **Name**: `Odoo/addons/hackpdm/models/__init__.py`
  - **Purpose**: Registers all 17 Odoo model modules in dependency order.
  - **Responsibilities**: Imports `hp_guard`, `res_users`, `hp_common_model`, `hp_category`, `hp_entry`, `hp_property`, `hp_release`, `hp_type`, `hp_version`, `hp_node`, `hp_directory`, `hp_settings`, `hp_release_review`, `hp_record_staged`, `hp_upload`, `hp_dependency_graph`, and `hp_pdm_commit`.
  - **Callers**: `Odoo/addons/hackpdm/__init__.py`.
  - **Callees**: All 17 Python modules in `Odoo/addons/hackpdm/models/`.

- **Name**: `Odoo/addons/hackpdm/security/hackpdm_groups.xml` (`module_category_hackpdm`, `group_pdm_viewer`, `group_pdm_user`, `group_pdm_admin`)
  - **Purpose**: Defines the 3-tier HackPDM RBAC group hierarchy and default internal user group assignment.
  - **Responsibilities**: Defines `group_pdm_viewer` (implies `base.group_user`), `group_pdm_user` ("Engineer", implies `group_pdm_viewer`), `group_pdm_admin` ("Administrator", implies `group_pdm_user`), wires `base.group_system` -> `group_pdm_admin`, and assigns `group_pdm_user` to `base.default_user`.
  - **Callers**: Odoo security registry, `ir.model.access.csv`, `hackpdm_rules.xml`, `hp_guard.is_pdm_admin()`, `PdmWorkflowService.IsCurrentUserPdmAdminAsync` (`res.users.has_group`).
  - **Callees**: `base.group_user`, `base.group_system`, `base.default_user`.

- **Name**: `Odoo/addons/hackpdm/security/ir.model.access.csv`
  - **Purpose**: Grants per-group CRUD permissions (`read`, `write`, `create`, `unlink`) across all 17 `hp.*` models.
  - **Responsibilities**: Grants `group_pdm_viewer` read-only on 16 models (`hp.node` gets `create`, no access on `hp.upload`); `group_pdm_user` read/create on `hp.node`/`hp.directory`/`hp.upload`, read/write/create on `hp.entry`/`hp.version`/`hp.pdm.commit`/`hp.record.staged`, read-only on lookup/config/release models; `group_pdm_admin` full CRUD on all 17 models.
  - **Callers**: Odoo ORM `check_access_rights()` on every RPC.
  - **Callees**: `hackpdm_groups.xml`, `ir.model` definitions for all `hp.*` models.

- **Name**: `Odoo/addons/hackpdm/security/hackpdm_rules.xml` (`ir.rule` record rules)
  - **Purpose**: Isolates uncommitted commits, staged rows, and chunked uploads per creator while allowing administrators full visibility.
  - **Responsibilities**: Restricts `hp.record.staged` (`committing_id.create_uid = user.id`), `hp.upload` (`create_uid = user.id`), and `hp.pdm.commit` (`create_uid = user.id`) for non-admins; grants `group_pdm_admin` `[(1, '=', 1)]`.
  - **Callers**: Odoo ORM `search`/`read`/`write`/`unlink`/`check_access_rule()`.
  - **Callees**: `hp.record.staged`, `hp.upload`, `hp.pdm.commit`, `hackpdm_groups.xml`.

- **Name**: `Odoo/addons/hackpdm/data/hp_settings_data.xml` (`noupdate="1"` `hp.settings` seeds)
  - **Purpose**: Seeds default server-enforced policy and client-update `hp.settings` records without overwriting admin changes on upgrade.
  - **Responsibilities**: Seeds `restrict_properties` (`bool=True`), `restrict_types` (`bool=True`), `client_version` (`char='>=1.1.0, <2.0.0'`), `client_latest_version` (`char`), `client_download_url` (`char`), and `client_download_sha256` (`char`).
  - **Callers**: `hp_entry.py`, `hp_pdm_commit.py`, `publish_client_release.py`, `OdooDefaults.cs`, `ClientUpdate.cs`, `HackUpdater.cs`, `AddonSeedDataFileTests.cs`.
  - **Callees**: `hp.settings`.

- **Name**: `Odoo/addons/hackpdm/data/hp_upload_cron.xml` (`ir_cron_hp_upload_gc`)
  - **Purpose**: Schedules daily garbage collection of committed and expired `hp.upload` records and spool files.
  - **Responsibilities**: Invokes `model._gc_uploads()` on `hp.upload` every 1 day (`numbercall=-1`, `active=True`).
  - **Callers**: Odoo cron runner (`--max-cron-threads=1`).
  - **Callees**: `hp.upload._gc_uploads()`.

- **Name**: `Odoo/addons/hackpdm/views/hp_directory_views.xml`
  - **Purpose**: Defines the Odoo web UI tree view, window action, and top-level `hackpdm` menu for `hp.directory`.
  - **Responsibilities**: Declares `hp_directory_view_tree`, `action_hp_directory`, `hack_menu_root`, and `hack_menu_directory`.
  - **Callers**: Odoo web client.
  - **Callees**: `hp.directory`.

- **Name**: `Odoo/addons/hackpdm/views/hp_entry_views.xml`
  - **Purpose**: Defines the Odoo web UI form view and window action for `hp.entry`.
  - **Responsibilities**: Declares `hp_entry_view_form` and `ir_actions_act_window_hp_entry`.
  - **Callers**: Odoo web client.
  - **Callees**: `hp.entry`.

- **Name**: `Odoo/addons/hackpdm/views/hp_version_views.xml`
  - **Purpose**: Defines the Odoo web UI form view and window action for `hp.version`.
  - **Responsibilities**: Declares `hp_version_view_form` and `ir_actions_act_window_hp_version`.
  - **Callers**: Odoo web client.
  - **Callees**: `hp.version`.

- **Name**: `Odoo/addons/hackpdm/migrations/16.0.1.1.0/post-migrate.py` (`migrate`)
  - **Purpose**: Migrates legacy `hp_entry` checkout columns onto each checked-out entry's latest `hp_version` row during upgrade to `16.0.1.1.0`.
  - **Responsibilities**: Inspects `information_schema.columns` on `hp_entry` and copies active checkouts to the latest `hp_version` per `entry_id`.
  - **Callers**: Odoo migration manager on module upgrade; `Odoo/addons/hackpdm/tests/test_functions.py`.
  - **Callees**: PostgreSQL `hp_entry` and `hp_version` tables.

- **Name**: `Odoo/addons/hackpdm/migrations/16.0.1.2.0/post-migrate.py` (`migrate`)
  - **Purpose**: Upgrades pre-RBAC databases by adding all existing internal users to `hackpdm.group_pdm_user`.
  - **Responsibilities**: Searches `res.users` (`active_test=False`, `share=False`) and adds `hackpdm.group_pdm_user`.
  - **Callers**: Odoo migration manager on module upgrade to `16.0.1.2.0`.
  - **Callees**: `res.users`, `hackpdm.group_pdm_user`.

### 5.2 Odoo Models (`Odoo/addons/hackpdm/models/`)

- **Name**: `Odoo/addons/hackpdm/models/hp_guard.py` (`hp.domain.guard`, `hp.admin.only`, guard helpers)
  - **Purpose**: Provides central RBAC (`hp.admin.only` mixin), path-safe filename validation, ID-list validation (`clean_id_list`), case-insensitive SQL unique index creation, and domain/field-traversal anti-oracle guards (`hp.domain.guard`).
  - **Responsibilities**: `is_pdm_admin`/`require_admin` and `hp.admin.only` (`create`/`write`/`unlink` admin enforcement mixin); `clean_id_list`/`require_int`/`require_record`; `name_problem`/`check_name` (blocks traversal, illegal chars, trailing dots/spaces, Windows device stems); `create_case_insensitive_unique_index`; `check_field_path`/`check_domain`/`check_order_spec`/`check_read_group_args` enforcing `_SAFE_RES_USERS_TRAVERSAL_FIELDS`, `_SAFE_IR_ATTACHMENT_TRAVERSAL_FIELDS`, `_SENSITIVE_*`, and `_FORBIDDEN_TRAVERSAL_MODELS`; overrides `_search`, `_read_group_raw`, `_name_search` on `hp.domain.guard`.
  - **Callers**: `hp_common_model.py`, `res_users.py`, `hp_settings.py`, `hp_upload.py`, and all `hp_*.py` models.
  - **Callees**: Odoo `models.AbstractModel`, `odoo.tools.sql`, PostgreSQL cursor.

- **Name**: `Odoo/addons/hackpdm/models/res_users.py` (`ResUsersDomainGuard`, `_inherit = "res.users"`)
  - **Purpose**: Prevents non-admin credential/login/group enumeration on `res.users` while avoiding schema DDL locks during `hackpdm` module init/upgrade.
  - **Responsibilities**: Skips `_auto_init` when `context.get("module") == "hackpdm"`; restricts non-admin `read` of other users to `_SAFE_RES_USERS_TRAVERSAL_FIELDS`; validates `_search`, `read_group`, `_read_group_raw`, `_name_search` (name-only for non-admins).
  - **Callers**: `OdooDefaults` (`res.users` `search_read`), `PdmWorkflowService.IsCurrentUserPdmAdminAsync` (`has_group`), Odoo ORM, `hp.common.model` traversals.
  - **Callees**: `hp_guard`, `base` `res.users`.

- **Name**: `Odoo/addons/hackpdm/models/hp_common_model.py` (`hp.common.model`, `AbstractModel`, `_inherit = "hp.domain.guard"`)
  - **Purpose**: Base abstract model shared by most `hp.*` models providing `commit_id` provenance and guarded RPC read helpers.
  - **Responsibilities**: Defines `commit_id`; exposes `smart_read(domain, ids, fields)`, `fast_read(ids, fields)`, and `related_browse(ids, field_name, fields)` with `hp_guard` validation.
  - **Callers**: `Repository<T>.RelatedAsync` (`HpRecord.cs`), `QueryEntryDetails`, `OdooRpc` (`smart_read`/`related_browse`), `Odoo/addons/hackpdm/tests`, `tests/e2e/security/`.
  - **Callees**: `hp_guard`, `hp.pdm.commit`, Odoo ORM `search`/`browse`/`read`.

- **Name**: `Odoo/addons/hackpdm/models/hp_category.py` (`hp.category`, `hp.category.property`)
  - **Purpose**: Defines file categories (`track_version`, `track_depends`) and category-to-property mappings editable only by administrators.
  - **Responsibilities**: Defines `hp.category` and `hp.category.property`; enforces `hp_guard.require_admin` in `create`/`write`/`unlink`.
  - **Callers**: `OdooDefaults` (`HpCategory`), `hp.directory.default_cat`, `hp.type.cat_id`, `hp.entry.cat_id`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.property`.

- **Name**: `Odoo/addons/hackpdm/models/hp_property.py` (`hp.property`)
  - **Purpose**: Defines searchable custom property definitions (`name`, `prop_type`, `active`) editable only by administrators.
  - **Responsibilities**: Defines `name`, `prop_type` (`text`/`number`/`yesno`/`date`), `active`; enforces `hp_guard.require_admin` on `create`/`write`/`unlink`.
  - **Callers**: `OdooDefaults` (`HpProperty`), `QuerySearch`, `hp.version.property`, `hp.category.property`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`, `hp.common.model`.

- **Name**: `Odoo/addons/hackpdm/models/hp_type.py` (`hp.type`)
  - **Purpose**: Defines allowed vault file extensions, MIME/regex hints, icons, and default categories editable only by administrators.
  - **Responsibilities**: Defines `description`, `file_ext`, `type_regex`, `icon`, `cat_id`; enforces `hp_guard.require_admin` on `create`/`write`/`unlink`.
  - **Callers**: `OdooDefaults` (`HpType`), `OdooFileTypeManagerViewModel`, `hp.entry.type_id`, `hp.entry._check_restricted_type()`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.category`.

- **Name**: `Odoo/addons/hackpdm/models/hp_node.py` (`hp.node`)
  - **Purpose**: Represents client workstation machines (`name`, `node_latest_ids`) registered by users at login.
  - **Responsibilities**: Stores machine node names and latest-version links; blocks non-admins from supplying `node_latest_ids` on `create`.
  - **Callers**: `OdooLookupCache.LoadAsync`, `OpCheckout`, `HpPDMCommit` (`node_by`).
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.version`.

- **Name**: `Odoo/addons/hackpdm/models/hp_directory.py` (`hp.directory`)
  - **Purpose**: Hierarchical vault folder model (`_parent_store = True`) providing single-query tree assembly, entry listing, and commit path lookup RPCs.
  - **Responsibilities**: Enforces `hp_directory_parent_name_ci_uniq` index, path-safe names, valid non-deleted parent/ancestor checks, and CTE cascading `deleted=True`; `_build_directory_tree` fetches the entire active subtree via `_parent_store` `child_of` in one read; exposes `get_children_directories_by_id`, `get_entries`, `get_all_entry_ids`, and `last_available_directory`.
  - **Callers**: `HpDirectory` (`HpDirectory.cs`), `QueryTree`, `QueryEntryList`, `PdmWorkflowService`, `OpCommit`, `OpDelete`, `DependencyGraphViewModel`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.entry`, `hp.category`, PostgreSQL `hp_directory`.

- **Name**: `Odoo/addons/hackpdm/models/hp_entry.py` (`hp.entry.name.filter`, `hp.entry`)
  - **Purpose**: Represents logical vault files, filename filter rules, checkout proxy fields, latest version/release resolution, and atomic permanent delete.
  - **Responsibilities**: Enforces `hp_entry_dir_name_ci_uniq` and `hp_entry_windows_complete_name_ci_idx` indexes, `hp.entry.name.filter` regexes, `restrict_types`, non-deleted `dir_id` + ancestors, and `_HOLDER_ONLY_FIELDS` checkout lock; clearing `is_checked_out=False` clears `checkout_*`; exposes admin-only `permanent_delete(entry_ids)`.
  - **Callers**: `HpEntry`, `OpDelete`, `OpCheckout`, `QuerySearch`, `QueryDependencies`, `OpCommit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.directory`, `hp.type`, `hp.version`, `hp.release`, `hp.release.review`, `hp.release.version.rel`, `hp.version.property`, `hp.settings`.

- **Name**: `Odoo/addons/hackpdm/models/hp_dependency_graph.py` (`hp.entry` extension)
  - **Purpose**: Computes multi-direction dependency graphs across latest file versions for the client Dependency Graph view.
  - **Responsibilities**: Exposes `dependency_graph(entry_ids, direction="children", max_depth=50, max_nodes=2000)` using level-by-level bidirectional BFS (`_walk_bidirectional`) returning `{roots, nodes, edges, truncated}`.
  - **Callers**: `DependencyGraphLoader` (`Src/HackPDM.Core/Graph/DependencyGraph.cs`), `TestDependencyGraph`, `tests/e2e`.
  - **Callees**: `hp.entry`, `hp.version` (`child_ids`, `latest_version_id`).

- **Name**: `Odoo/addons/hackpdm/models/hp_version.py` (`hp.version`, `hp.version.property`)
  - **Purpose**: Stores immutable file revisions, binary attachments, preview thumbnails, dependency links, checkout state, recursive dependency queries, chunked downloads, batched checkouts, and filestore GC.
  - **Responsibilities**: Locks `hp_entry` `FOR UPDATE` on `create` (MVCC `40001` safe), requires prior checkout for `v2+`, enforces `_IMMUTABLE_VERSION_FIELDS` and `preview_image` validation (`<= 4 MiB` PNG/JPEG/GIF/BMP/WebP); exposes `get_recursive_dependency*` CTEs, `read_contents` (`<= 8 MiB`), single-or-batch `checkout_entry(version_id, node)` (`hp_guard.clean_id_list`), and admin-only `cleanup_filestore`.
  - **Callers**: `HpVersion`, `OpCheckout`, `ContentTransfer`, `OpDownload`, `QueryDependencies`, `VersionFileService`, `QueryEntryDetails`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.entry`, `hp.node`, `hp.release`, `hp.upload`, `ir.attachment`, PostgreSQL `hp_version_relationship`.

- **Name**: `Odoo/addons/hackpdm/models/hp_settings.py` (`hp.settings`, `_inherit = "hp.domain.guard"`)
  - **Purpose**: Stores typed server configuration key-value pairs (`restrict_types`, `restrict_properties`, `client_version*`, `client_download_*`, `max_batch_size`, `max_concurrency`, `swdocmgr_key`).
  - **Responsibilities**: Enforces unique `name` SQL constraint across typed columns (`bool`/`int`/`char`/`float`/`date`) and exposes `get_bool(name, default=False)`.
  - **Callers**: `OdooLookupCache.LoadAsync`, `HackUpdater` / `AboutUpdatesViewModel`, `publish_client_release.py`, `hp.entry`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`.

- **Name**: `Odoo/addons/hackpdm/models/hp_release.py` (`hp.release`, `hp.release.version.rel`)
  - **Purpose**: Records approved file version releases and related release version links, restricted to administrator mutation.
  - **Responsibilities**: Defines release metadata/relations and enforces `hp_guard.require_admin` on `create`/`write`/`unlink`.
  - **Callers**: `hp.release.review.reviewer_decision()`, `hp.entry`, `hp.version`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.version`, `hp.release.review`, `res.users`.

- **Name**: `Odoo/addons/hackpdm/models/hp_release_review.py` (`hp.release.review`)
  - **Purpose**: Tracks release review requests and exposes an atomic administrator approval/rejection RPC.
  - **Responsibilities**: Restricts CRUD to admins and exposes `reviewer_decision(review_id, accepted, note=None)` creating `hp.release` and linking `version.release_id` on approval.
  - **Callers**: Odoo web UI / admin RPC (`tests/e2e`), `hp.entry.permanent_delete()`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.release`, `hp.version`, `hp.entry`.

- **Name**: `Odoo/addons/hackpdm/models/hp_record_staged.py` (`hp.record.staged`, `TransientModel`)
  - **Purpose**: Ephemeral staging table (`_transient_max_hours = 24.0`) holding JSON payloads for an in-progress `hp.pdm.commit` batch.
  - **Responsibilities**: Restricts non-admins to their own commit, validates dict payloads, and enforces `_STAGEABLE` model allowlist.
  - **Callers**: `OpCommitStaging`, `HpRecord.PreStageRec`, `hp.pdm.commit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.pdm.commit`.

- **Name**: `Odoo/addons/hackpdm/models/hp_upload.py` (`hp.upload`, `_inherit = "hp.domain.guard"`)
  - **Purpose**: Implements chunked binary file uploads spooled to `<filestore>/hackpdm_uploads/` so large files bypass single JSON-RPC body limits and DB bloat.
  - **Responsibilities**: Exposes `upload_begin(size, checksum)` (`MAX_FILE_BYTES = 2^31 - 1`, `8 MiB` chunks), `upload_chunk(upload_id, offset, data)` (`FOR UPDATE` contiguous/idempotent offset check), `upload_finish(upload_id)` (SHA-1 verification), `_committable`/`_attach_to` (hard-link/copy without text indexing), and `_gc_uploads()`.
  - **Callers**: `ContentTransfer`, `hp.pdm.commit`, `hp.version.cleanup_filestore()`, `ir_cron_hp_upload_gc`.
  - **Callees**: `hp_guard`, `ir.attachment`, `odoo.tools.config.filestore`, `python-magic`.

- **Name**: `Odoo/addons/hackpdm/models/hp_pdm_commit.py` (`hp.pdm.commit`)
  - **Purpose**: Coordinates atomic all-or-nothing multi-model PDM commits and staged-batch resets.
  - **Responsibilities**: Enforces commit ownership; exposes `clear_commit(rec_id)` and `start_commit(commit_ids)` executing staged `model_order` inside a DB savepoint, attaching uploads, clearing prior checkouts, re-raising transient PG `40001`/`40P01`/`55P03` errors, or recording `handle_commit_failure`.
  - **Callers**: `OdooRpc`, `HpPDMCommit` (`HpPDMCommit.cs`), `OpCommit`.
  - **Callees**: `hp_guard`, `hp.common.model`, `hp.record.staged`, `hp.directory`, `hp.entry`, `hp.version`, `hp.version.property`, `hp.upload`, `hp.settings`, `hp.entry.name.filter`, `hp.property`.

### 5.3 Test-Only Addon (`Odoo/addons/hackpdm_test/`)

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Odoo/addons/hackpdm_test/__manifest__.py` | Isolated dev/CI test addon manifest (`hackpdm_test` v16.0.1.0.0) | Declares `depends: ['hackpdm']`, `application: False`, loads ACL CSV and XML test data (excluded from prod & E2E) | Dev/CI installs only | `hackpdm`, `Odoo/addons/hackpdm_test/__init__.py` |
| `Odoo/addons/hackpdm_test/__init__.py` | Addon Python package initializer | Imports `models` subpackage | Odoo addon loader | `Odoo/addons/hackpdm_test/models/__init__.py` |
| `Odoo/addons/hackpdm_test/models/__init__.py` | Test model subpackage initializer | Imports `hp_test` module | `Odoo/addons/hackpdm_test/__init__.py` | `Odoo/addons/hackpdm_test/models/hp_test.py` |
| `Odoo/addons/hackpdm_test/models/hp_test.py` | Sandbox `hp.test` model (`_inherit = "hp.common.model"`) | Exercises every Odoo field type (`Binary`, `Json`, `Html`, `Monetary`, M2O/O2M/M2M, `_parent_store`) | Dev/test fixtures when installed | `hp.common.model`, `res.currency` |
| `Odoo/addons/hackpdm_test/data/hp_test_data.xml` | Seed fixture data for `hp.test` | Creates `hp_test_data_one` and `hp_test_data_two` sample records | Odoo data loader (`hackpdm_test`) | `hp.test` |
| `Odoo/addons/hackpdm_test/security/ir.model.access.csv` | Access control list for `hp.test` | Restricts `hp.test` full CRUD strictly to `hackpdm.group_pdm_admin` | Odoo ORM access checks | `hp.test`, `hackpdm.group_pdm_admin` |

---

## 6. Production Deployment, Packaging, Installer, CI/CD, Docs & Root Config

### 6.1 Production Deployment, Reverse Proxies & Odoo Scripts (`Odoo/deploy/`, `Odoo/config/`, `Odoo/ci/`, `Odoo/*.sh`)

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Odoo/deploy/docker-compose.prod.yml` | Production Docker Compose stack (`postgres`, `odoo`, `caddy`) | Runs `postgres:15-alpine` (SCRAM-SHA-256), builds `Odoo/ci/Dockerfile` mounting only `Odoo/addons/hackpdm/` read-only, writes `/var/lib/odoo/.odoo-prod.conf`, exposes `caddy:2-alpine` on 80/443 | Operators (`docker compose -f docker-compose.prod.yml`) | `Odoo/deploy/.env.example`, `Odoo/ci/Dockerfile`, `Odoo/deploy/caddy/Caddyfile`, `Odoo/addons/hackpdm/` |
| `Odoo/deploy/.env.example` | Production Compose environment template | Documents `HACKPDM_DOMAIN`, `ODOO_DB`, `POSTGRES_*`, `ODOO_ADMIN_PASSWD`, `ODOO_WORKERS`, and PostgreSQL tuning vars | Operators creating their local `.env` | `Odoo/deploy/docker-compose.prod.yml` |
| `Odoo/deploy/caddy/Caddyfile` | Caddy 2 production TLS reverse proxy config | Terminates automatic HTTPS (TLS 1.2+/1.3), sets security headers, `160MB` body limit, blocks `/web/database*` (403), proxies `/websocket*` (`8072`) & `/` (`8069`) with 1200s timeouts | `caddy` container in `docker-compose.prod.yml` | `odoo:8069`, `odoo:8072` |
| `Odoo/deploy/nginx/hackpdm.conf` | Bare-metal Nginx TLS reverse proxy config | Redirects 80->443, enforces TLS 1.2/1.3 + security headers, `160m` body limit, blocks `/web/database`, rate-limits login (`5r/m`) & `/jsonrpc` (`30r/s`), proxies to loopback Odoo | Bare-metal Nginx service | `127.0.0.1:8069`, `127.0.0.1:8072` |
| `Odoo/deploy/backup.sh` | Atomic DB + filestore backup script | Runs `pg_dump -Fc`, tars filestore, emits `SHA256SUMS` (`0600`), supports bare-metal or `DOCKER_PG`/`DOCKER_ODOO`, prunes backups older than `RETENTION_DAYS` | Cron / systemd timer | `pg_dump`, `tar`, `sha256sum`, Docker or `DATA_DIR` |
| `Odoo/deploy/restore.sh` | Disaster-recovery DB + filestore restore script | Verifies `SHA256SUMS`, creates `TARGET_DB`, runs `pg_restore`, restores matching filestore (bare-metal or `DOCKER_PG`/`DOCKER_ODOO`) | Operator DR procedures | `sha256sum`, `createdb`, `pg_restore`, `tar` |
| `Odoo/deploy/healthcheck.sh` | Nagios-compatible health/cert/disk monitor | Checks `/web/health`, HTTP->HTTPS redirect, `/web/database/manager` block, TLS cert expiry (`CERT_MIN_DAYS`), and disk usage (`DISK_WARN_PCT`/`DISK_CRIT_PCT`) | Cron / monitoring agent | `curl`, `openssl`, `df`, HTTPS endpoint |
| `Odoo/deploy/publish_client_release.py` | XML-RPC client release metadata publisher | Validates version spec, 64-char SHA-256, and `https://`/UNC URL; authenticates `/xmlrpc/2/common`; upserts `hp.settings` `client_*` keys | `windows-release.yml`, `rollout-update.yml`, operator CLI | Odoo `/xmlrpc/2/common`, `/xmlrpc/2/object` (`hp.settings`) |
| `Odoo/deploy/logrotate-odoo` | Bare-metal Odoo log rotation config | Daily rotation, 30 compressed logs, `copytruncate`, `create 0640 odoo odoo` | `Odoo/setup.sh`, system `logrotate` | `/var/log/odoo/odoo.log` |
| `Odoo/deploy/README.md` | Production server deployment & ops runbook | Documents Docker Compose & bare-metal setup, RBAC/firewall checklist, backup/restore/healthcheck, logrotate, and `publish_client_release.py` | Operators / admins | `Odoo/deploy/*`, `Odoo/config/odoo.conf.example`, `Odoo/setup.sh` |
| `Odoo/config/odoo.conf.example` | Bare-metal production `odoo.conf` template | Sets loopback binding (`127.0.0.1`), `proxy_mode=True`, `list_db=False`, `without_demo=all`, `workers=5`, 1200s timeouts, memory limits | Operators configuring `/etc/odoo/odoo.conf` | Odoo 16.0 server |
| `Odoo/setup.sh` | Hardened Ubuntu/Debian bare-metal installer | Installs deps & PG non-superuser role, clones Odoo 16.0 + `venv` + `python-magic`, writes `/etc/odoo/odoo.conf` (`0600`), installs `logrotate-odoo` and `odoo.service` | Server provisioning admin | `apt-get`, `postgresql`, `git`, `systemd`, `Odoo/deploy/logrotate-odoo` |
| `Odoo/launch_odoo_gui.sh` | Developer convenience local Odoo launcher | Restarts local Odoo inside `gnome-terminal` with `-u hackpdm` | Local Linux developer | `/opt/odoo/odoo-bin`, `Odoo/config/odoo.conf.example` |
| `Odoo/pyrightconfig.json` | Pyright Python 3.11 analysis configuration | Sets `extraPaths` (`addons`, `odoo-app/addons`, `odoo-app/odoo`) with `typeCheckingMode: off` | VS Code / Pyright | `Odoo/addons/` |
| `Odoo/ci/Dockerfile` | Odoo 16.0 + `python-magic` Docker image | Extends `odoo:16.0` installing `python-magic` via `pip3` | `docker-compose.prod.yml`, `run_local_smoke.sh`, `docker_stack.py`, `odoo-integration.yml` | `odoo:16.0` base image |
| `Odoo/ci/run_local_smoke.sh` | Local mirror of `odoo-integration.yml` | Boots `hackpdm-smoke-*` PG + Odoo, runs `/hackpdm` tests, seeds data, runs `HackPDM.Tests`, builds & runs multi-theme `xvfb-run` smoke tests | Developers (`--tests-only` / `--smoke-only`) | `docker`, `Odoo/ci/Dockerfile`, `seed_smoke_data.py`, `HackPDM.Tests`, `HackPDM` |
| `Odoo/ci/seed_smoke_data.py` | XML-RPC CI/smoke vault seeder | Idempotently ensures `root` (`id=1`), types, properties, `~$*` filter, text files, and 5-file CAD assembly DAG | `odoo-integration.yml`, `run_local_smoke.sh` | Odoo `/xmlrpc/2/common`, `/xmlrpc/2/object` |

### 6.2 Installer, Linux Packaging & GitHub Actions Workflows

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `installer/HackPDM.iss` | Inno Setup 6.3+ Windows x64 installer script | Packages self-contained publish into per-user `{localappdata}\Programs\HackPDM` (`PrivilegesRequired=lowest`, `CloseApplications=yes`, LZMA2) | `windows-release.yml`, `ISCC.exe` | Publish output, `Src/HackPDM/Assets/hackpdm-icon.ico`, `LICENSE` |
| `packaging/linux/hackpdm.desktop` | XDG desktop entry template for Linux tarballs | Declares desktop launcher metadata (`Exec=HackPDM`, `Icon=hackpdm`, `StartupWMClass=HackPDM`) | `desktop-release.yml`, `install-desktop-entry.sh` | `HackPDM` executable |
| `packaging/linux/install-desktop-entry.sh` | Per-user Linux desktop entry installer | Copies `Square150x150Logo.scale-200.png` icon, rewrites `Exec=` to `$APP_DIR/HackPDM`, runs `update-desktop-database` | Linux end users | `hackpdm.desktop`, `Src/HackPDM/Assets/Square150x150Logo.scale-200.png` |
| `.github/workflows/windows-release.yml` | Windows CI build, test, signing, GitHub Release & Odoo rollout | Runs `HackPDM.Tests`, publishes `win-x64`, optionally Authenticode-signs `.exe`/installer, releases `.zip` + `-setup.exe` + `.sha256` on `v*`, runs `publish_client_release.py` | GitHub `push`/`pull_request`/`workflow_dispatch` | `HackPDM.Tests`, `HackPDM`, `HackPDM.iss`, `signtool.exe`, `publish_client_release.py` |
| `.github/workflows/desktop-release.yml` | Linux & macOS CI build, test, tarball & GitHub Release | Runs `HackPDM.Tests`, publishes `net10.0-desktop` (`linux-x64`, `osx-arm64`, `osx-x64`), bundles `packaging/linux/*`, uploads `.tar.gz` + `.sha256` on `v*` | GitHub `push` (`v*` tags), `workflow_dispatch` | `HackPDM.Tests`, `HackPDM`, `packaging/linux/*`, `gh-release` |
| `.github/workflows/odoo-integration.yml` | Full Odoo 16.0 + .NET + WinUI Smoke CI pipeline | Builds `Odoo/ci/Dockerfile`, runs `--test-tags /hackpdm`, seeds `seed_smoke_data.py`, runs `dotnet test HackPDM.Tests`, runs `xvfb-run` `SmokeTestRunner`, uploads `TestResults` | GitHub `push`/`pull_request` on `Odoo/**` or `Src/**`, `workflow_dispatch` | `Odoo/ci/*`, `Odoo/addons/hackpdm/`, `HackPDM.Tests`, `HackPDM` |
| `.github/workflows/rollout-update.yml` | Manual release-to-Odoo rollout/rollback workflow | Downloads `<SETUP_NAME>.sha256` from GitHub Release, computes `client_version` rule (`soft`/`mandatory`/`exact`/`custom`), calls `publish_client_release.py` | Operators via GitHub `workflow_dispatch` | GitHub Releases (`gh`), `publish_client_release.py`, Odoo `hp.settings` |

### 6.3 Root Build, Workspace Config & Repository Documentation

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `HackPDM.sln` | Visual Studio / `dotnet` solution file | Registers `HackPDM`, `HackPDM.Core`, and `HackPDM.Tests` | `dotnet` CLI, Visual Studio, `.agents/environment.json` | All 3 `.csproj` files |
| `global.json` | Pins .NET SDK (`10.0.103`) & `Uno.Sdk` (`6.7.30`) | Guarantees reproducible .NET 10 / Uno SDK builds across local & CI | `dotnet` CLI, GitHub Actions workflows | .NET SDK 10.0.103, Uno.Sdk 6.7.30 |
| `Directory.Build.props` | Shared MSBuild version & C# 14 properties | Sets `LangVersion=14`, default `HackPdmVersion=1.1.0`, `AssemblyVersion`/`FileVersion`/`InformationalVersion`/`ApplicationDisplayVersion`, GPL-3.0 metadata | MSBuild / all `.csproj` projects | `Src/*/*.csproj` |
| `.editorconfig` | Repository-wide C# / XAML formatting & analyzer rules | Enforces tab indentation, CRLF for C#, naming, style rules, and analyzer severities | IDE / Roslyn analyzers / `dotnet build` | All `.cs`/`.xaml` files |
| `.gitattributes` | Git line-ending and binary-file handling rules | Marks `* text=auto` and binary attributes for `.psd`, `.xcf`, `.ico`, `.png`, `.jpg`, `.gif`, `.SLDPRT`, `.SLDASM`, `.dll` | Git checkout/diff/merge | Repo files |
| `.gitignore` | Git ignore rules for build/IDE/secret artifacts | Excludes `bin/`, `obj/`, `.vs/`, `.vscode/`, `*.user`, `TestResults/`, credentials, and local logs | Git CLI / IDE | Working tree |
| `LICENSE` | Repository open-source software license (GPL-3.0) | Declares legal licensing terms; bundled in Windows installer | Legal / `installer/HackPDM.iss` / `AboutUpdatesView` | None |
| `.agents/environment.json` | Linux agent sandbox bootstrap script | Installs .NET SDK (`global.json`), restores `HackPDM.sln`, configures PG 15, clones Odoo 16.0, builds `uv` `odoo-venv` | Coding agent sandbox init | `global.json`, `HackPDM.sln`, Odoo 16.0 |
| `.junie/mcp/mcp.json` | JetBrains Junie MCP server configuration | Registers `UnoApp` (`uno.devserver`) and `UnoDocs` (`mcp.platform.uno/v1`) MCP endpoints | JetBrains Junie | `uno.devserver`, `mcp.platform.uno` |
| `README.md` | Top-level project overview & documentation index | Summarizes WyrmPDM architecture, quickstart, build/test commands, and links to all repository docs | Engineers, operators, contributors | `CODEBASE_MAP.md`, `ARCHITECTURE.md`, `API.md`, `docs/*` |
| `ARCHITECTURE.md` | System architecture & design guide | Explains desktop client, `HackPDM.Core`, Odoo 16.0 backend, and key data flows | Engineers, architects | `CODEBASE_MAP.md`, `Src/*`, `Odoo/*` |
| `API.md` | Odoo JSON-RPC & model API specification | Documents all 17 `hp.*` models, custom RPC signatures, 3-tier RBAC ACL/rule matrices, chunked transfers, `hp.settings`, and retry semantics | Client devs, integrators, security reviewers | `Odoo/addons/hackpdm/`, `Src/HackPDM.Core/Odoo/` |
| `CODEBASE_MAP.md` | Comprehensive codebase map (this document) | Maps name, purpose, responsibilities, callers, and callees for every file and end-to-end flow in the repository | Engineers, agents, reviewers | All repository subsystems |
| `docs/ADMIN_RUNBOOK.md` | Production administrator & security operations runbook | Covers RBAC provisioning, `hp.settings` policy keys, migrations, backup/restore, healthchecks, logrotate, filestore GC, and client log/credential paths | System/PDM administrators | `Odoo/addons/hackpdm/`, `Odoo/deploy/*`, `AppDataPaths` |
| `docs/AUTOMATION.md` | Automation Bridge IPC & command reference | Documents env/token configuration, UDS/pipe NDJSON-RPC 2.0 protocol, event hub, dialog scopes, and all 87 commands | Test engineers, plugin/automation authors | `Src/HackPDM.Core/Automation/`, `Src/HackPDM/Automation/` |
| `docs/ENGINEER_QUICKSTART.md` | End-user engineer onboarding & workflow guide | Walks through installation, config/login, File Manager status codes, checkout/commit/get-latest/undo, SolidWorks workflows, Search, Graph, PiP, and logs | Mechanical/CAD engineers | `Src/HackPDM/` workflows & UI views |
| `docs/RELEASING.md` | Client build, signing, packaging & release rollout guide | Documents `Directory.Build.props`, `HackPDM.iss`, Linux packaging, CI release workflows, `publish_client_release.py`, and `HackUpdater` behavior | Release engineers | `Directory.Build.props`, `installer/`, `packaging/`, `.github/workflows/*`, `publish_client_release.py` |
| `docs/analysis/AUDIT_REPORT.md` | Historical codebase audit report | Records earlier architectural/code quality/stability audit findings and remediation notes | Engineering maintainers | `Src/*`, `Odoo/*` |
| `docs/analysis/PRODUCTION_AUDIT_REPORT.md` | Production readiness & security audit report | Records production security, concurrency, transport, and reliability audit findings across client, core, and Odoo | Engineering/security maintainers | `Src/*`, `Odoo/*`, `Odoo/deploy/*` |

---

## 7. Automated Test Suites

### 7.1 Unit, Characterization, Compatibility, Client, Operations & Integration Tests (`Src/HackPDM.Tests/` & `support_files/`)

- **Name**: `Src/HackPDM.Tests/HackPDM.Tests.csproj`
  - **Purpose**: xUnit v2 (`2.9.3`) test assembly (`net10.0`) testing `HackPDM.Core` plus **24** pure-logic client files linked from `Src/HackPDM/` under `LinkedClient/` (`Storage/AppSettingsBackend.cs`, `Windowing/WindowPresetRules.cs`, `Dialogs/DialogRules.cs`, `Themes/ThemeRules.cs`, `Graph/GraphViewRules.cs`, `Login/{ProfileStatusRules,UpdateRules}.cs`, `Settings/{OdooFileTypeRules,HackSettingsRules,OdooSettingsRules}.cs`, `Controls/{TreeBranchGeometry,EntrySelectionRules}.cs`, `FileManager/{LayoutRules,ColumnRules,SelectionRules,FolderBadgeRules,TreeRules,WatcherRules,EntryListRules,ActionRules}.cs`, `Status/{LogDrainBuffer,TransferProgressModel}.cs`, `Search/SearchRules.cs`, `Automation/ViewModelRules.cs`).
  - **Responsibilities**: Configures `Microsoft.NET.Test.Sdk` (`18.0.1`), `coverlet.collector` (`6.0.4`), `HackPDM.Core` project reference, implicit global usings across Core namespaces, and 24 linked pure-C# UI rules/logic files; executed via `dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj`.
  - **Callers**: `dotnet test`, `Odoo/ci/run_local_smoke.sh`, GitHub Actions CI workflows, `HackPDM.sln`.
  - **Callees**: `Src/HackPDM.Core/HackPDM.Core.csproj`, 24 linked files in `Src/HackPDM/`, `xunit`.

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Src/HackPDM.Tests/Automation/AutomationBridgeHardeningTests.cs` | Verifies `AutomationBridgeServer` lifecycle/security hardening | Tests `DisposeAsync`, discovery cleanup, cancel races, malformed payloads, `timeoutMs` | `dotnet test` | `AutomationBridgeServer`, `AutomationOptions`, `AutomationRegistry`, `AutomationPipeClient` |
| `Src/HackPDM.Tests/Automation/AutomationRegistryHardeningTests.cs` | Verifies `AutomationRegistry` policy enforcement | Tests `AllowDestructive=false`, `Denied` patterns, cancel mapping, `odoo.*` schemas | `dotnet test` | `AutomationRegistry`, `CoreAutomationCommands` |
| `Src/HackPDM.Tests/Automation/CoreAutomationCommandsTests.cs` | Verifies `CoreAutomationCommands` execution & redaction | Tests pre/mid-flight cancel, error codes, `config.get` password omission, `RunOperationAsync` | `dotnet test` | `CoreAutomationCommands`, `AutomationRegistry`, `AutomationBridgeServer` |
| `Src/HackPDM.Tests/Automation/PngEncoderTests.cs` | Verifies `PngEncoder.FromBgra` encoding | Tests PNG header, CRC-32, alpha unpremultiplication, span/array parity | `dotnet test` | `PngEncoder` |
| `Src/HackPDM.Tests/Automation/ViewModelDiscoveryPolicyTests.cs` | Verifies `ViewModelRules` pruning | Tests VM property discovery caching and visual-subtree pruning | `dotnet test` | `ViewModelRules` (`Src/HackPDM/Automation/ViewModelRules.cs`) |
| `Src/HackPDM.Tests/Characterization/CommitDirectorySegmentsTests.cs` | Verifies commit directory segmentation | Tests `OpCommit` + `HackFile` segmentation for subfolder/root/outside-vault | `dotnet test` | `OpCommit`, `HackFile`, `SharedStateCollection` |
| `Src/HackPDM.Tests/Characterization/EntrySearchDomainTests.cs` | Verifies `QuerySearch` domain building | Tests domain construction, local-only filtering, and typed property filters | `dotnet test` | `QuerySearch`, `OdooDefaults`, `PwaPaths` |
| `Src/HackPDM.Tests/Characterization/HackFileConstructionTests.cs` | Verifies `HackFile` construction & checksums | Tests factories, lazy SHA-1 calculation, and path equality | `dotnet test` | `HackFile`, `SharedStateCollection` |
| `Src/HackPDM.Tests/Characterization/OdooDomainTests.cs` | Verifies `OdooDomain` prefix syntax | Tests operators, combinators, and serialization | `dotnet test` | `OdooDomain` |
| `Src/HackPDM.Tests/Characterization/OdooRowParsingTests.cs` | Verifies `OdooValues` & DTO row parsing | Tests `FromJson`, `OdooRpc.Convert<T>`, `HpEntry`, `HpVersion`, directory/entry DTOs | `dotnet test` | `OdooValues`, `OdooRpc`, `HpEntry`, `HpVersion`, `HpRecord` |
| `Src/HackPDM.Tests/Characterization/PathConversionTests.cs` | Verifies `PwaPaths` path conversions | Tests bidirectional vault/server/tree conversions & `IsInside` prefix guard | `dotnet test` | `PwaPaths`, `SharedStateCollection` |
| `Src/HackPDM.Tests/Characterization/SharedStateCollection.cs` | Defines sequential `SharedStateCollection` & `PwaScope` | Isolates `HackDefaults`/`OdooDefaults` mutations with `InMemorySettingsProvider` + temp vault | Sequential test classes | `HackDefaults`, `OdooDefaults`, `TestMocks` |
| `Src/HackPDM.Tests/Client/M3_1AppSettingsStoreTests.cs` | Tests linked `AppSettingsBackend` & `JsonFileSettingsProvider` | Tests preload idempotency, debounced save serialization, legacy migration, corrupt backup | `dotnet test` | `AppSettingsBackend`, `AppUiConfig`, `JsonFileSettingsProvider` |
| `Src/HackPDM.Tests/Client/M3_1DialogPolicyTests.cs` | Tests linked `DialogRules` | Tests confirmation rules, panel toggle state machine, dialog sizing bounds | `dotnet test` | `DialogRules` (`Src/HackPDM/Dialogs/DialogRules.cs`) |
| `Src/HackPDM.Tests/Client/M3_1ThemeLogicTests.cs` | Tests linked `ThemeRules` | Tests scheme overrides, high-contrast boosts, restart detection, deep equality | `dotnet test` | `ThemeRules`, `MaterialRoles`, `ThemePresets` |
| `Src/HackPDM.Tests/Client/M3_1WindowPresetTests.cs` | Tests linked `WindowPresetRules` | Tests saved bounds, display work-area clamping, minimum sizes, DPI math | `dotnet test` | `WindowPresetRules` (`Src/HackPDM/Windowing/WindowPresetRules.cs`) |
| `Src/HackPDM.Tests/Client/M3_2GraphLogicTests.cs` | Tests linked `GraphViewRules` & `GraphTheme` | Tests theme transitions, focus planning, and status formatting | `dotnet test` | `GraphViewRules`, `GraphTheme` |
| `Src/HackPDM.Tests/Client/M3_2HackSettingsLogicTests.cs` | Tests linked `HackSettingsRules` | Tests folder validation, overlap/symlink detection, case sensitivity | `dotnet test` | `HackSettingsRules` (`Src/HackPDM/Settings/HackSettingsRules.cs`) |
| `Src/HackPDM.Tests/Client/M3_2LoginUpdaterTests.cs` | Tests linked `ProfileStatusRules` & `UpdateRules` | Tests message cap/eviction (200) and mandatory/optional update rules | `dotnet test` | `ProfileStatusRules`, `UpdateRules` |
| `Src/HackPDM.Tests/Client/M3_2OdooFileTypeLogicTests.cs` | Tests linked `OdooFileTypeRules` & `LoginSession` | Tests file type sorting/filtering, cache checks, session epoch invalidation | `dotnet test` | `OdooFileTypeRules`, `LoginSession`, `OdooDefaults` |
| `Src/HackPDM.Tests/Client/M3_2OdooSettingsLogicTests.cs` | Tests linked `OdooSettingsRules` | Tests endpoint normalization, credential handling, connection diffing | `dotnet test` | `OdooSettingsRules` (`Src/HackPDM/Settings/OdooSettingsRules.cs`) |
| `Src/HackPDM.Tests/Client/M4_2FileManagerPolicyTests.cs` | Tests 8 linked File Manager rules classes | Tests `LayoutRules`, `ColumnRules`, `SelectionRules`, `FolderBadgeRules`, `TreeRules`, `WatcherRules`, `EntryListRules`, `ActionRules` | `dotnet test` | Linked `Src/HackPDM/FileManager/*Rules.cs`, `DirectoryNode`, `PwaPaths`, `UiSettings` |
| `Src/HackPDM.Tests/Client/M4_2SearchAndCommonLogicTests.cs` | Tests linked `SearchRules`, `TreeBranchGeometry`, `EntrySelectionRules` | Tests typed query building, tree branch connectors, table click/range selection | `dotnet test` | `SearchRules`, `TreeBranchGeometry`, `EntrySelectionRules` |
| `Src/HackPDM.Tests/Client/M4_2StatusLogicTests.cs` | Tests linked `LogDrainBuffer`, `TransferProgressModel`, `ObservableRingBuffer` | Tests log drain coalescing/completion drain, ETA/throughput math, out-of-order token isolation | `dotnet test` | `LogDrainBuffer`, `TransferProgressModel`, `ObservableRingBuffer` |
| `Src/HackPDM.Tests/Compatibility/CredentialStoreTests.cs` | Tests cross-platform credential stores | Tests `CrossPlatformCredentialManager` routing, legacy migration, `0600` file store, `libsecret` fallback | `dotnet test` | `CrossPlatformCredentialManager`, OS credential stores |
| `Src/HackPDM.Tests/Compatibility/PlatformCompatibilityTests.cs` | Tests cross-platform OS compatibility | Tests fallback encryption, `PwaPaths` separators, `AppDataPaths`, `SolidWorksUtil`/`SwFileReader` | `dotnet test` | `CrossPlatformCredentialManager`, `PwaPaths`, `AppDataPaths`, `SolidWorksUtil` |
| `Src/HackPDM.Tests/Core/AdaptiveTransferTests.cs` | Tests `TransferThrottle` & `InterleavedDownloadQueue` | Tests `TransferRateTracker`, batch/chunk scaling, memory pressure tiers, `InterleavedDownloadQueue` | `dotnet test` | `TransferThrottle` |
| `Src/HackPDM.Tests/Core/AsyncHelperTests.cs` | Tests `AsyncHelper` async utilities | Tests `AsyncHelper.WaitUntil` completion, timeout, cancellation | `dotnet test` | `IOperationReporter` (`AsyncHelper`) |
| `Src/HackPDM.Tests/Core/AutomationTests.cs` | Tests Core `Automation*` subsystems end-to-end | Tests registry, JSON serializer, args, dialog scope, and real pipe `AutomationBridgeServer` | `dotnet test` | `Automation*`, `AutomationPipeClient` |
| `Src/HackPDM.Tests/Core/CoreRefactorContractsTests.cs` | Verifies Wave 2 Core refactor invariants | Tests `HpRecord` excluded-getter short-circuiting & blob omission, `IrAttachment` round-trip, non-zero `SafeEnumJsonConverter` fallbacks, `AtomicFileStore` concurrency/backup/0600, `OpRunner` lifecycle/rollback/pause/lock, and pure `Query*.Shape` helpers | `dotnet test` | `HpRecord`, `AtomicFileStore`, `OpRunner`, `Queries/*`, `ThemeSettings` |
| `Src/HackPDM.Tests/Core/EntryListServiceTests.cs` | Tests `QueryEntryList` | Tests local-only listing and cancellation | `dotnet test` | `QueryEntryList` |
| `Src/HackPDM.Tests/Core/EntryStatusAndTreeTests.cs` | Tests `EntryStatusResolver` & `DirectoryTreeMerger` | Tests status precedence rules and directory tree sorting/filtering | `dotnet test` | `EntryStatusResolver`, `DirectoryNode` |
| `Src/HackPDM.Tests/Core/FileManagerStateTests.cs` | Tests `FileManagerState` | Tests context preservation, stale invalidation, locate requests, `GraphViewSnapshot` | `dotnet test` | `FileManagerState` |
| `Src/HackPDM.Tests/Core/FileStatusPolicyTests.cs` | Tests `FileStatusPolicy` | Tests local vs remote open rules | `dotnet test` | `EntryStatusResolver` (`FileStatusPolicy`) |
| `Src/HackPDM.Tests/Core/GraphFilterTests.cs` | Tests `GraphFilter` | Tests depth/breadth limits, `paths_to` reachability, bidirectional cycles | `dotnet test` | `GraphFilter`, `DependencyGraph` |
| `Src/HackPDM.Tests/Core/GraphLayoutTests.cs` | Tests `GraphLayout` Sugiyama pipeline | Tests orientation, cycle breaking, overlap prevention, back-edge routing, determinism | `dotnet test` | `GraphLayout`, `DependencyGraph` |
| `Src/HackPDM.Tests/Core/GraphThemeTests.cs` | Tests `GraphTheme` | Tests contrast selection, fallbacks, live overrides | `dotnet test` | `GraphTheme`, `MaterialRoles`, `ThemePresets` |
| `Src/HackPDM.Tests/Core/HackLoggerTests.cs` | Tests `HackLogger`, `LogRedactor`, `LocalFileWriter` | Tests secret redaction, log rotation/pruning, crash dumps, atomic writes | `dotnet test` | `HackLogger`, `LocalFileWriter` |
| `Src/HackPDM.Tests/Core/JsonFileSettingsProviderTests.cs` | Tests `JsonFileSettingsProvider` | Tests persistence, external change merging, backup recovery, overwrite protection, mutex | `dotnet test` | `AppSettings` (`JsonFileSettingsProvider`) |
| `Src/HackPDM.Tests/Core/LinkRasterTests.cs` | Tests `LinkRaster` & `LinkPath` | Tests BGRA software rasterization, `ArrayPool` reuse, tile clipping, grid drawing, cancellation | `dotnet test` | `LinkRaster`, `LinkPath` |
| `Src/HackPDM.Tests/Core/LocalFileWatcherTests.cs` | Tests `LocalFileWatcher` & `LocalChangeBatcher` | Tests OS event debouncing, lock-file filtering, suspend/resume, burst recovery | `dotnet test` | `LocalFileWatcher` |
| `Src/HackPDM.Tests/Core/ObservableRingBufferTests.cs` | Tests `ObservableRingBuffer<T>` | Tests WinUI `IList` semantics, wrapping, resizing, ordering | `dotnet test` | `ObservableRingBuffer<T>` |
| `Src/HackPDM.Tests/Core/PathAndTreeCaseTests.cs` | Tests case-variant paths & trees | Tests `PwaPaths`, `LocalFileWriter`, `QueryTree`, `QueryEntryList` case rules | `dotnet test` | `PwaPaths`, `LocalFileWriter`, `QueryTree`, `QueryEntryList` |
| `Src/HackPDM.Tests/Core/PreviewImageValidatorTests.cs` | Tests `PreviewImageValidator` | Tests magic-byte headers & 4 MiB limits | `dotnet test` | `EntryStatusResolver` (`PreviewImageValidator`) |
| `Src/HackPDM.Tests/Core/ProfileStatusSessionTests.cs` | Tests `LoginSession` | Tests log capping, events, logout/re-login account switch detection | `dotnet test` | `LoginSession` |
| `Src/HackPDM.Tests/Core/SwFileReaderTests.cs` | Tests `SwFileReader`, `SwStreamStore`, `ConfigHeaderReader`, `OlePropertySet`, `OpCommitStaging` | Tests OLE2/ZIP fixtures under `support_files/`, corrupt streams, previews, `SWDocMgr` fallback | `dotnet test` | `SolidWorks/*`, `OpCommitStaging`, `support_files/` |
| `Src/HackPDM.Tests/Core/SwReferenceResolverTests.cs` | Tests `SwReferenceResolver` & `DependencyScanner` | Tests foreign path mapping, vault escape blocking, concurrent assembly resolution | `dotnet test` | `SwReferenceResolver`, `DependencyScanner` |
| `Src/HackPDM.Tests/Core/ThemePresetsTests.cs` | Tests `ThemePresets`, `MaterialRoles` & alternating row tints | Tests palette/form integrity, WCAG contrast, alternating row contrast, blending, enum clamping | `dotnet test` | `ThemePresets`, `MaterialRoles`, `ThemeSettings` |
| `Src/HackPDM.Tests/Core/UiSettingsTests.cs` | Tests `AppUiConfig` & `WorkspaceLayoutSettings` | Tests JSON round-tripping and sanitization | `dotnet test` | `UiSettings`, `GraphTheme`, `ThemePresets` |
| `Src/HackPDM.Tests/Core/WorkingFolderTests.cs` | Tests vault path containment | Tests symlink-escape blocking across `PwaPaths`, `LocalFileWriter`, `VersionFileService`, `EntryFileService`, `DependencyScanner` | `dotnet test` | `PwaPaths`, `LocalFileWriter`, `VersionFileService`, `EntryFileService`, `DependencyScanner` |
| `Src/HackPDM.Tests/Domain/Vector4Tests.cs` | Tests `Vector4<T>` | Tests constructor, indexer, tuple conversion, bounds checking | `dotnet test` | `UiSettings` (`Vector4<T>`) |
| `Src/HackPDM.Tests/Integration/OdooIntegrationTests.cs` | Live Odoo fixture & core smoke tests (`[OdooFact]`/`[BigFileFact]`) | Defines `OdooTestServer`, `OdooCollection`; tests auth, errors, settings, category CRUD | `dotnet test` (when `ODOO_URL` set) | `OdooRpc`, `OdooDefaults`, `HpCategory`, `TestMocks` |
| `Src/HackPDM.Tests/Integration/LiveVaultTests.cs` | Abstract live-vault test fixture | Manages temp vault setup/teardown and `PdmWorkflowService` instance | Live `Integration/*` tests | `PdmWorkflowService`, `HackDefaults`, `OdooDefaults` |
| `Src/HackPDM.Tests/Integration/AddonSeedDataTests.cs` | Live `hp.settings` & addon isolation checks | Cross-checks `hp.settings` and verifies `hp.test` is absent | `dotnet test` (`ODOO_URL`) | `OdooRpc`, `hp.settings`, `ClientUpdate` |
| `Src/HackPDM.Tests/Integration/AttackTests.cs` | Live 2-user security/permission tests | Exercises Alice/Bob permission & guard scenarios via Core RPC/workflow | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `OpCommit`, `OdooRpc` |
| `Src/HackPDM.Tests/Integration/ConcurrencyLoadTests.cs` | Live multi-user concurrency & race tests | Tests concurrent reads, checkout serialization, unique constraints | `dotnet test` (`ODOO_URL`) | `OdooRpc`, `HpEntry`, `HpVersion` |
| `Src/HackPDM.Tests/Integration/DirectoryCreationTests.cs` | Live nested directory creation tests | Tests `HpDirectory.CreateNew` nested server folders | `dotnet test` (`ODOO_URL`) | `HpDirectory` |
| `Src/HackPDM.Tests/Integration/DirectoryNavigationTests.cs` | Live directory/entry/version load tests | Tests `HpDirectory` & `HpVersion` tree/entry loading & decoding | `dotnet test` (`ODOO_URL`) | `HpDirectory`, `HpVersion` |
| `Src/HackPDM.Tests/Integration/FolderActionsTests.cs` | Live recursive folder workflow tests | Tests folder commit, get latest, checkout, undo, delete, restore | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `QueryEntryList` |
| `Src/HackPDM.Tests/Integration/GetLatestDownloadTests.cs` | Live download batching & timeout tests | Tests `OpDownload` batching, timeout scaling, error reporting | `dotnet test` (`ODOO_URL`) | `OpDownload`, `PdmWorkflowService` |
| `Src/HackPDM.Tests/Integration/PdmWorkflowTests.cs` | Live full `PdmWorkflowService` lifecycle tests | Tests commit, chunked large upload/download, SW dependencies, checkout, delete/restore/purge | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `RecordingReporter` |
| `Src/HackPDM.Tests/Integration/SolidWorksLifecycleTests.cs` | Live SolidWorks assembly/part lifecycle test | Tests `PdmWorkflowService` + `SwFileReader` + `QueryEntryList` end-to-end | `dotnet test` (`ODOO_URL`) | `PdmWorkflowService`, `SwFileReader`, `QueryEntryList` |
| `Src/HackPDM.Tests/Integration/VersionPreviewTests.cs` | Live SolidWorks preview round-trip test | Verifies `SwFileReader` preview extraction stored & read via `HpVersion.preview_image` | `dotnet test` (`ODOO_URL`) | `SwFileReader`, `HpVersion`, `QueryEntryDetails` |
| `Src/HackPDM.Tests/Mocks/TestMocks.cs` | Consolidated test doubles (`InMemorySettingsProvider`, `RecordingReporter`, `FakeWorkflowService`, `MockStatusLogger`) | Provides reusable settings, reporter, workflow, and status-logger fakes across all test tiers | `HackPDM.Tests` | `ISettingsProvider`, `IOperationReporter`, `IPdmWorkflowService`, `PdmEnums` |
| `Src/HackPDM.Tests/Operations/MockOdooServer.cs` | Offline loopback HTTP mock Odoo JSON-RPC server | Simulates Odoo responses, HTTP/1.0 connection closes, truncated bodies | `Operations/*` tests | `System.Net.Sockets`, `System.Text.Json` |
| `Src/HackPDM.Tests/Operations/AddonSeedDataFileTests.cs` | Offline XML validation for `hp_settings_data.xml` | Ensures seed file declares only `hp.settings` records | `dotnet test` | `Odoo/addons/hackpdm/data/hp_settings_data.xml` |
| `Src/HackPDM.Tests/Operations/ClientUpdateTests.cs` | Offline `ClientUpdate` tests | Tests version range checks, SHA-256 verification, failed-download cleanup | `dotnet test` | `ClientUpdate` |
| `Src/HackPDM.Tests/Operations/DependencyGraphLoaderTests.cs` | Offline `DependencyGraphLoader` tests | Tests `hp.entry.dependency_graph` response parsing via `MockOdooServer` | `dotnet test` | `DependencyGraphLoader`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/M4_1CoreHardeningTests.cs` | Offline Core hardening tests | Tests `OdooDefaults`, `OpCommit`, `OpCheckout`, `OpDownload`, `Queries/*`, `CoreAutomationCommands` | `dotnet test` | Core `Ops`/`Queries`/`Services`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/OdooEndpointTests.cs` | Offline `OdooEndpoint` validation tests | Tests HTTPS defaults, port/scheme/userinfo/query rejection | `dotnet test` | `OdooEndpoint` |
| `Src/HackPDM.Tests/Operations/PauseAndDownloadResumeTests.cs` | Offline pause/resume/checkpoint tests | Tests `OperationPauseController`, `OpDownloadResume`, `OpDownload`, `ContentTransfer` | `dotnet test` | `OperationPauseController`, `OpDownloadResume`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/PdmDeleteOperationsValidationTests.cs` | Offline `OpDelete` validation tests | Tests positive ID validation, batch partial-failure fallback, cancellation | `dotnet test` | `OpDelete`, `MockOdooServer` |
| `Src/HackPDM.Tests/Operations/PdmOperationLockTests.cs` | Offline `PdmOperationLock` & automation busy-gate tests | Verifies exclusive/re-entrant lock semantics, `StateChanged` isolation, and `Busy` errors across all PDM/file/settings/preview automation commands | `dotnet test` | `PdmOperationLock`, `AutomationRegistry`, `CoreAutomationCommands`, `PdmWorkflowService`, `EntryFileService`, `QueryEntryDetails` |
| `Src/HackPDM.Tests/Operations/RpcAndWorkflowProductionTests.cs` | Comprehensive offline production contract suite (43 `[Fact]`/`[Theory]`) | Tests `OdooRpc`, `OdooTransport`, `HpPDMCommit` recovery, staging, batched checkout, metadata reuse, transfer, workflows, watcher, `ClientUpdate` | `dotnet test` | `MockOdooServer`, Core `Odoo`/`Pdm`/`Ops`/`Queries`/`Services` |
| `Src/HackPDM.Tests/Operations/RpcConnectionReuseTests.cs` | Offline HTTP/1.0 delayed-FIN socket close test | Verifies `JsonRpcRequest.SendJsonAsync` handles Werkzeug connection closes cleanly | `dotnet test` | `OdooTransport`, `MockOdooServer` |
| `Src/HackPDM.Tests/TestHelpers/AutomationPipeClient.cs` | Shared named-pipe JSON-RPC test client (`AutomationPipeClient`, `BridgeSession`) | Connects to `AutomationBridgeServer`, runs `initialize`/invoke/cancel/events in tests | `Automation/*Tests`, `Core/AutomationTests` | `AutomationBridgeServer`, `AutomationOptions`, `NamedPipeClientStream` |
| `Src/HackPDM.Tests/TestHelpers/GlobalUsings.cs` | Shared test-project `global using` declarations | Imports common `System.Text*`, Core Graph/Theming, and test helper namespaces | All files in `Src/HackPDM.Tests/` | `HackPDM.Core`, `HackPDM.Tests.*` |
| `Src/HackPDM.Tests/TestHelpers/TestFs.cs` | Auto-cleaned temporary filesystem helper (`TempDir`) | Creates/cleans unique temp directories and writes test text/binary files | `Src/HackPDM.Tests/` | `System.IO` |
| `support_files/old.SLDPRT`, `support_files/old.SLDASM`, `support_files/new.SLDPRT`, `support_files/new.SLDASM`, `support_files/asm.delta`, `support_files/asm.signature` | Binary SolidWorks CAD test fixtures & non-SW negative samples | Exercises `SwFileReader`, `SwStreamStore`, `ConfigHeaderReader`, `OlePropertySet`, preview PNG extraction, dependency parsing, and negative non-SW handling | `SwFileReaderTests.cs` | None (static binary fixtures) |

### 7.2 Live Desktop Smoke Runner (`Src/HackPDM.SmokeTests/`)

- **Name**: `Src/HackPDM.SmokeTests/SmokeTestRunner.cs` (`SmokeTestRunner`)
  - **Purpose**: Drives the real WinUI/Uno desktop client end-to-end against a live Odoo server when `HACKPDM_SMOKE_TEST=1` (compiled into `HackPDM` when `-p:EnableSmokeTests=true`).
  - **Responsibilities**: Configures server/vault from `HACKPDM_*` env vars, logs in, navigates pages, loads tree/entries, verifies `LocalFileWatcher` updates, executes PDM write flows, renders/zooms `DependencyGraphView`, captures screenshots / optional accessibility (`HACKPDM_SMOKE_A11Y`) or responsiveness (`HACKPDM_SMOKE_PERF`) runs, detects UI thread stalls, and exits `0`/`1`/`2` writing `smoke-report.json`.
  - **Callers**: `Src/HackPDM/HackPDM.csproj` (`EnableSmokeTests=true`), `HackApp`, `ThemeService`, `odoo-integration.yml`, `run_local_smoke.sh`.
  - **Callees**: `HackPDM.*` UI pages/ViewModels/controls and `HackPDM.Core.*` services/queries/ops/models.

### 7.3 Odoo Server Unit & Security Tests (`Odoo/addons/hackpdm/tests/`)

- **Trigger / Runner**: `odoo --test-enable --test-tags /hackpdm` (run in `Odoo/ci/run_local_smoke.sh` and `.github/workflows/odoo-integration.yml`).

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `Odoo/addons/hackpdm/tests/__init__.py` | Addon test package initializer | Imports all 5 Odoo test modules | Odoo `--test-enable` runner | `test_safeguards`, `test_functions`, `test_attacks`, `test_transfer`, `test_dependency_graph` |
| `Odoo/addons/hackpdm/tests/common.py` | Shared `TransactionCase` helpers (`HackpdmCase`, `b64`) | Simulates RPC boundaries (`_next_rpc`, `_create_user`, `_checkout`, `_commit`, `_stage`) | All 5 Odoo test modules | `odoo.tests.TransactionCase`, `hp.version`, `hp.pdm.commit`, `hp.record.staged` |
| `Odoo/addons/hackpdm/tests/test_safeguards.py` | Tests server-side domain/path/lock safeguards (`TestSafeguards`) | Verifies path safety, CI unique indexes, `_like_literal`, `hp.version` immutability, `smart_read`/`fast_read`/`related_browse`, deleted-dir guards, `cleanup_filestore` | Odoo `/hackpdm` runner | `hp_guard`, `hp.directory`, `hp.entry`, `hp.version`, `hp.pdm.commit` |
| `Odoo/addons/hackpdm/tests/test_functions.py` | Tests all client-facing server RPCs (`TestServerFunctions`) | Verifies commits, single/batched checkouts, `16.0.1.1.0` migration, directory tree/entry/dependency RPCs, `reviewer_decision`, `preview_image`, `permanent_delete`, `40001` retry | Odoo `/hackpdm` runner | `hp.directory`, `hp.entry`, `hp.version`, `hp.pdm.commit`, `hp.release.review` |
| `Odoo/addons/hackpdm/tests/test_attacks.py` | White-box RPC privilege-escalation & oracle suite (`TestAttacks`) | Verifies commit/upload hijacking blocks, domain/read_group/web_read_group secret-oracle blocks, `res.users` blocks, admin-only guards, `_auto_init` | Odoo `/hackpdm` runner | `hp_guard`, `res.users`, all `hp.*` models |
| `Odoo/addons/hackpdm/tests/test_transfer.py` | Tests chunked upload/download & spool GC (`TestTransfer`) | Verifies >8 MiB chunked transfers, non-indexed attachments, SHA-1 dedup, idempotent chunk retries, savepoint spool preservation, `_gc_uploads` `SKIP LOCKED` | Odoo `/hackpdm` runner | `hp.upload`, `hp.version`, `hp.pdm.commit`, `ir.attachment` |
| `Odoo/addons/hackpdm/tests/test_dependency_graph.py` | Tests `hp.entry.dependency_graph` traversal (`TestDependencyGraph`) | Verifies `children`/`parents`/`both` traversal, cycle handling, `max_depth`, `max_nodes` fairness, bad-arg rejection | Odoo `/hackpdm` runner | `hp.entry`, `hp.version` |

### 7.4 End-to-End Docker, Security & Client Suites (`tests/e2e/`)

- **Trigger / Runner**: `python3 tests/e2e/run_e2e.py [--suite all|security|client|self-check] [--tier 1,2,3,4]` (ephemeral `e2e_*` Docker PostgreSQL 15 + Odoo 16.0 stack + real `net10.0-desktop` client via Automation Bridge).

| Name | Purpose | Responsibilities | Callers | Callees |
| :--- | :--- | :--- | :--- | :--- |
| `tests/e2e/__init__.py` | E2E package root marker | Marks `tests.e2e` Python package | `python3 -m tests.e2e` / `run_e2e.py` | None |
| `tests/e2e/README.md` | E2E harness & suite documentation | Documents CLI flags, `HACKPDM_E2E_*` env vars, isolation guards, and security/client suites | Engineers, CI maintainers | `run_e2e.py`, `harness/*`, `security/*`, `client/*` |
| `tests/e2e/run_e2e.py` | Unified E2E CLI runner | Orchestrates ephemeral Docker stack, vault seeding, desktop build, self-checks, tier/substring filtering, and JSON report output | Operators, CI | `tests/e2e/harness/*`, `security/*`, `client/*` |
| `tests/e2e/harness/__init__.py` | Harness public re-exports | Exports config, Docker stack, RPC client, bridge driver, reporting, and seeder APIs | `tests/e2e/` modules | `tests/e2e/harness/*.py` |
| `tests/e2e/harness/config.py` | `E2EConfig` & container/port isolation guard | Loads `HACKPDM_E2E_*` env/CLI config; blocks non-`e2e_` prefixes, dev containers, and ports `8069`/`5432` | `run_e2e.py`, `docker_stack.py`, `client_driver.py`, `_helpers.py` | `os.environ`, `HackPDM.csproj` |
| `tests/e2e/harness/docker_stack.py` | `EphemeralOdooStack` Docker lifecycle manager | Starts isolated `e2e_*` Postgres 15 + Odoo 16.0 mounting only `Odoo/addons/hackpdm/` read-only, polls `/web/health`, captures logs, tears down cleanly | `run_e2e.py`, `client/_helpers.py` | `docker`, `Odoo/ci/Dockerfile`, `Odoo/addons/hackpdm/` |
| `tests/e2e/harness/odoo_rpc.py` | Opaque-box HTTP `/jsonrpc` 2.0 client | Implements `OdooJsonRpcClient`, `AuthenticatedSession`, and `OdooRpcFault` parsing | `run_e2e.py`, `seed_e2e.py`, `security/*`, `client/*` | Odoo `/jsonrpc` |
| `tests/e2e/harness/client_driver.py` | `DesktopClientProcess` & `AutomationBridgeClient` | Builds & launches isolated `HackPDM` under Xvfb/X11, connects to `0600` `bridge-*.json` UDS NDJSON-RPC, probes UI stall latency, shuts down cleanly | `run_e2e.py`, `tests/e2e/client/*` | `dotnet`, `xvfb-run`, `wmctrl`, `xprop`, `HackPDM` (`AutomationBridgeServer`) |
| `tests/e2e/harness/reporting.py` | Tier/feature test registry & reporter | Provides `@tier`/`@feature` decorators, `TestRegistry`, `E2ERunner`, and `E2ESuiteReport` JSON output | `run_e2e.py`, all E2E test classes | Python `unittest` |
| `tests/e2e/harness/seed_e2e.py` | Deterministic JSON-RPC vault seeder (`seed_vault`) | Seeds RBAC roles (`e2e_viewer`, `e2e_engineer`, `e2e_engineer2`, `e2e_pdm_admin`, `e2e_sys_admin`), CAD DAG, releases, filters, `hp.settings` | `run_e2e.py`, `security/_helpers.py`, `client/_helpers.py` | `OdooJsonRpcClient` (`/jsonrpc`) |
| `tests/e2e/security/__init__.py` | Security suite package initializer | Marks `tests.e2e.security` package | `TestRegistry` discovery | None |
| `tests/e2e/security/_helpers.py` | Shared security contexts, fault assertions & fixtures | Caches role sessions, provides `assert_rpc_fault`, `upload_bytes`, `stage_and_commit`, image fixtures, settings restore | `tests/e2e/security/test_*.py` | `tests/e2e/harness/*` |
| `tests/e2e/security/test_rbac_acls.py` | Live RBAC hierarchy & 17-model ACL suite (`TestRbacAndAcls`) | Tests viewer/engineer/`pdm_admin`/`sys_admin` permissions, auth failures, `_method` & `hp.test` blocks | `run_e2e.py --suite security` | `OdooJsonRpcClient`, `hackpdm` ACLs/groups |
| `tests/e2e/security/test_record_rules_and_guards.py` | Live record-rule & guard suite (`TestRecordRulesAndGuards`) | Tests user isolation on commits/staged/uploads, version immutability, preview/settings/type/property guards, `res.users` blocks | `run_e2e.py --suite security` | `OdooJsonRpcClient`, `hackpdm_rules.xml`, `hp_guard.py`, `res_users.py` |
| `tests/e2e/security/test_rpc_injection_and_input.py` | Live injection, traversal & malformed RPC suite (`TestRpcInjectionAndInput`) | Tests path traversal, CI uniqueness, LIKE escaping, SQLi domains, malformed JSON-RPC, `smart_read`/`fast_read`/`related_browse` | `run_e2e.py --suite security` | `OdooJsonRpcClient`, `hp_guard.py`, `hp_common_model.py`, `hp_*.py` |
| `tests/e2e/security/test_server_rpcs_and_invariants.py` | Live RPC invariant & Tier 4 security suite (`TestServerRpcsAndInvariants`) | Tests recursive dependencies, `read_contents`, `dependency_graph`, `reviewer_decision`, chunked uploads/commits, `FOR UPDATE`, `SKIP LOCKED` GC | `run_e2e.py --suite security` | `OdooJsonRpcClient`, all `hackpdm` RPCs |
| `tests/e2e/client/__init__.py` | Client E2E suite package initializer | Marks `tests.e2e.client` package | `TestRegistry` discovery | None |
| `tests/e2e/client/_helpers.py` | Client E2E fixtures, bridge login & CAD fixture builders | Provides `E2EContext`, `SharedClientTestCase`, `spawn_client`, `login_bridge`, KitBot/large-file helpers, X11 helpers | `tests/e2e/client/test_*.py` | `tests/e2e/harness/*`, `support_files/` |
| `tests/e2e/client/test_automation_bridge.py` | F4 Automation Bridge protocol & policy E2E tests | Tests `0600` discovery, handshake, 17 `odoo.models`, events, cancellation, `READONLY`/`NO_DESTRUCTIVE`/`DENY`, shutdown | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `AutomationBridgeServer` |
| `tests/e2e/client/test_startup_settings_shell.py` | F5 Startup/Settings & F6 Shell/Dialogs E2E tests | Tests <250ms startup, `settings.*`, corrupt JSON/legacy migration, `nav.*`, `panels.*`, `dialogs.*`, `PipWindow` | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, Shell/Settings views |
| `tests/e2e/client/test_auth_updater_themes.py` | F7 Auth, Updater & Themes E2E tests | Tests profiles, connection diagnostics, `client_version` block, `credentials.dat` `0600` relogin, theme persistence | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `HackUpdater`, `ThemeEditorViewModel` |
| `tests/e2e/client/test_graph_and_filemanager_async.py` | F8 Graph & F9 Async File Manager E2E tests | Tests `graph.load`, theme switch preservation, 150-entry sorting/grouping/filtering/screenshots with <=250ms UI latency | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `DependencyGraphViewModel`, `HackFileManagerViewModel` |
| `tests/e2e/client/test_pdm_workflows.py` | F10 End-to-End Desktop PDM Workflows tests | Tests get latest, checkout/undo, KitBot SolidWorks commit, delete/restore/purge, >8 MiB chunked transfer, redaction | `run_e2e.py --suite client` | `DesktopClientProcess`, `AutomationBridgeClient`, `PdmWorkflowService`, `SwFileReader`, `ContentTransfer` |
| `tests/e2e/client/test_pairwise_tier3.py` | Tier 3 cross-feature pairwise E2E tests | Tests RBAC x workflows, `$/cancelRequest` x bulk get-latest, account/theme x graph, X11 resize x panels, release x purge | `run_e2e.py --suite client --tier 3` | `DesktopClientProcess`, `AutomationBridgeClient`, `OdooJsonRpcClient` |
| `tests/e2e/client/test_scenarios_tier4.py` | Tier 4 multi-actor end-to-end scenarios (1–6) | Tests multi-user CAD assembly lifecycle, checkout conflict, >8 MiB chunked stall probing, graph+search+back, release+purge, lockdown | `run_e2e.py --suite client --tier 4` | `DesktopClientProcess`, `AutomationBridgeClient`, `OdooJsonRpcClient` |

---

## 8. Cross-Layer Dependency Matrix

### 8.1 Desktop Client (`Src/HackPDM`) ↔ Core Library (`Src/HackPDM.Core`) & OS APIs

| Desktop Client Surface (`Src/HackPDM`) | Core / Platform Target | Direction & Contract |
| :--- | :--- | :--- |
| `AppComposition`, `HackFileManagerViewModel.Commands.cs`, `SearchOdooViewModel`, `StatusSettingsViewModel`, `HackApp` | `IPdmWorkflowService` / `PdmWorkflowService`, `IPdmOperationLock` / `PdmOperationLock` | UI -> Core: Lock-serialized `GetLatestAsync`, `CheckoutAsync`, `CheckoutLatestAsync`, `PlanCheckoutAsync`, `UnCheckoutAsync`, `CommitAsync`, `CollectCommitFilesAsync`, `LogicalDeleteAsync`, `RestoreDeletedInDirectoryAsync`, `PermanentDeleteAsync`, `ResumeDownloadAsync`, `PrepareForShutdown` |
| `AppComposition`, `HackFileManagerViewModel.*`, `SearchOdooViewModel` | `IEntryFileService` / `EntryFileService` | UI -> Core: Vault path resolution, single-version download/copy, open local/temp files, delete local files |
| `AppComposition`, `EntryDetailStore`, `HackFileManagerViewModel.Inspector.cs`, `DependencyGraphViewModel` | `IQueryEntryDetails` / `QueryEntryDetails` | UI -> Core: Blob-free `HistoryRow`/`ParentRow`/`ChildrenRow`/`PropertiesRow` (1-RPC)/`VersionRow` tabs, previews, `UploadPreviewImageAsync` |
| `AppComposition`, `HackFileManagerViewModel`, `DependencyGraphViewModel` | `IQueryTree` / `QueryTree` | UI -> Core: Load merged server + local vault `DirectoryNode` tree |
| `AppComposition`, `HackFileManagerViewModel.*` | `IQueryEntryList` / `QueryEntryList` | UI -> Core: Load folder `EntryListResult` rows/statuses (`TryFastChecksum` + `_checksumCache`) and refresh individual local changes |
| `AppComposition`, `SearchOdooViewModel` | `IQuerySearch` / `QuerySearch` | UI -> Core: Execute `EntrySearchQuery` searches and load `HpProperty` filter definitions |
| `AppComposition`, `HackFileManagerViewModel.Watcher.cs` | `ILocalFileWatcher` / `LocalFileWatcher`, `LocalChangeBatcher` | Bidirectional: Watch `PwaPaths.Vault` and consume coalesced `LocalFileChange` batches |
| `AppComposition`, `ProfileManagerViewModel`, `NotLoggedInView`, `AboutUpdatesViewModel`, `HomeView` | `LoginSession`, `ProfileStore`, `OdooDefaults`, `HackDefaults`, `OdooEndpoint`, `OdooConnection` | Bidirectional: Cancellable login/connection checks, logout lifecycle, JSON profile load/save, keyring persistence, `VersionMismatchMessage` gating |
| `OdooFileTypeManagerViewModel`, `Infrastructure/Assets.cs` | `OdooLookupCache`, `HpDirectory`, `HpType`, `HpEntryNameFilter`, `HpProperty`, `HpEntry`, `HpVersion` | UI -> Core: Refresh/read cached lookup tables, query folder entries in Graph, resolve custom type icons |
| `DependencyGraphViewModel`, `NodeGraphView`, `ThemeService` | `DependencyGraphLoader`, `GraphFilter`, `GraphLayout`, `LinkRaster`, `LinkPath`, `GraphTheme` | UI -> Core: Fetch graph, filter depth/breadth/paths, Sugiyama layout, `ArrayPool` CPU BGRA rasterization & graph palettes |
| `HackUpdater`, `AboutUpdatesViewModel`, `NotLoggedInView` | `ClientUpdate`, `UpdateInfo`, `VersionCheckResult` | UI -> Core: Check `client_version` / GitHub latest release, download & SHA-256 verify installers (`DownloadInstallerAsync`) |
| `AppSettingsBackend`, `AppSettingsStore`, `ThemeService`, `AccessibilityService`, `StatusDialogViewModel` | `AppDataPaths`, `AtomicFileStore`, `JsonFileSettingsProvider`, `AppUiConfig`, `PwaPaths`, `ThemePresets`, `MaterialRoles` | UI -> Core: Atomic `settings.json` / `ui-config.json` storage, vault/temp path rules, Material palette/form/alternating-row definitions |
| `HackApp`, `Program`, `StatusDialogViewModel`, `StatusWindowReporter`, `TransferProgressModel` | `HackLogger`, `LogRedactor`, `IOperationReporter`, `OperationPauseController`, `ObservableRingBuffer<T>`, `TransferRateTracker` | Bidirectional: Buffered redacted logs, crash dumps, operation progress/pause/cancel/rate streaming |
| `AutomationHost`, `UiAutomationCommands.*`, `UiInspector`, `ViewModelAutomation`, `MessageBox`, `DialogService` | `AutomationOptions`, `AutomationRegistry`, `AutomationBridgeServer`, `CoreAutomationCommands`, `AutomationPluginLoader`, `AutomationDialogScope`, `PngEncoder` | Bidirectional: Expose 87 Core + UI commands, live events, screenshots, and `AsyncLocal` dialog auto-answering |
| `FilePickerService`, `WindowHelper`, `MessageBox`, `AccessibilityService`, `X11WindowInterop` | WinRT Pickers / `AppWindow` / `user32.dll` / Linux `libX11.so.6` | UI -> OS: Native file pickers, Win32 fallback dialogs/DPI/icons, Linux X11 render-child sync and screen geometry |

### 8.2 Core Library & Tooling ↔ Odoo 16.0 Backend (`Odoo/addons/hackpdm`)

| Core / Tooling Caller | Odoo Endpoint / Model & Method | Direction & Purpose |
| :--- | :--- | :--- |
| `OdooRpc.LoginAsync`, `ProfileManagerViewModel.TestConnectionAsync` | `POST /jsonrpc` (`common.login`, `common.version`) | Authenticate user UID and probe Odoo server version |
| `OdooRpc`, `Repository<T>`, `CoreAutomationCommands` | `object.execute` / `execute_kw` (`search`, `search_count`, `search_read`, `read`, `create`, `write`, `unlink`, `fields_get`, `related_browse`) | Guarded ORM CRUD and zero-`Clone()` streaming relation projection (`hp_common_model.py`, `hp_guard.py`) |
| `PdmWorkflowService.IsCurrentUserPdmAdminAsync` | `res.users.has_group("hackpdm.group_pdm_admin")` | Check administrator privilege before permanent delete |
| `OdooLookupCache.LoadAsync` | `res.users`, `hp.node`, `hp.settings`, `hp.category`, `hp.type`, `hp.property`, `hp.entry.name.filter`, `hp.directory(1)` | Warm session lookup caches and register workstation `hp.node` |
| `Odoo/deploy/publish_client_release.py` | `/xmlrpc/2/common`, `/xmlrpc/2/object` (`hp.settings`) | Upsert `client_version`, `client_latest_version`, `client_download_url`, `client_download_sha256` |
| `HpDirectory` (`QueryTree`, `QueryEntryList`, `PdmWorkflowService`, `OpCommit`, `OpDelete`) | `hp.directory`: `get_children_directories_by_id` (`_parent_store` single query), `get_entries`, `get_all_entry_ids`, `last_available_directory`, `create` | Browse directory tree, list entries, expand directory IDs, create nested folders |
| `OpDelete` (`PdmWorkflowService`) | `hp.entry`: `write` (`deleted`), `permanent_delete` | Soft delete/restore and atomic admin purge |
| `DependencyGraphLoader` (`DependencyGraphViewModel`, `CoreAutomationCommands.Vault`) | `hp.entry.dependency_graph` | Bidirectional BFS dependency graph (`roots`, `nodes`, `edges`, `truncated`) |
| `OpCheckout`, `VersionFileService` (`PdmWorkflowService`) | `hp.version.checkout_entry` (single or batched `[versionIds, nodeId]`); `hp.entry.write` (`is_checked_out=False`, `checkout_*=false`) | Check out entry/batch to user + node or release checkout lock |
| `OpDownload`, `QueryDependencies` | `hp.version`: `get_recursive_dependency_entries`, `get_recursive_dependency_entries_by_entries`, `get_recursive_dependency_versions` | Resolve transitive assembly/drawing dependencies |
| `ContentTransfer`, `VersionFileService`, `QueryEntryDetails` | `hp.version`: `read` (metadata or `file_contents` only), `read_contents` (`<= 8 MiB`), `write` (`preview_image`); `hp.entry.related_browse` (`version_ids.version_property_ids`) | Inline/chunked binary downloads, 1-RPC property inspection, and preview upload |
| `ContentTransfer`, `OpCommitStaging`, `HpPDMCommit` | `hp.upload`: `upload_begin`, `upload_chunk`, `upload_finish`; `hp.record.staged.create` (batched relationships+properties); `hp.pdm.commit`: `create`, `start_commit`, `clear_commit`, `read` | Chunked spool upload (`> 4 MiB`), multi-model staging, atomic commit execution & transit-error polling |
| `hp.release.review` / `hp.version` (Admin RPC / Odoo Web / E2E) | `hp.release.review.reviewer_decision`, `hp.version.cleanup_filestore`, `hp.common.model` (`smart_read`, `fast_read`) | Admin release approval/rejection, orphan filestore GC, and guarded read RPCs |
