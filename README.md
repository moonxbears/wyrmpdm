# HackPDM Lite (`wyrmpdm-lite`)

**Open-source, local-first Product Data Management (PDM) desktop client for CAD & Odoo — Lite edition.**

**HackPDM Lite** (`wyrmpdm-lite`) is a lean, cross-platform `.NET 10` desktop PDM client (**WinUI 3** on Windows; **Uno Platform Skia Desktop** on Windows, Linux, and macOS) backed by **Odoo 16.0** (`hackpdm` addon) and **PostgreSQL 15**.

---

## Key Features

- **Core Vault File Manager:** Merged local + remote directory tree, entry list table with status badges, dockable detail/preview panes, real-time local `FileSystemWatcher` updates, and search (including optional all-versions and local-presence filters).
- **Cross-Platform SolidWorks Parser (`SwFileReader`):** Pure-C# reader (`HackPDM.Core.SolidWorks.SwFileReader`) extracting references, custom properties (including Windows-1252 OLE codepage support), and preview thumbnails from both legacy OLE and 2015+ chunked SolidWorks files without SolidWorks or Document Manager. Supports batched **Check Out**, atomic multi-file commits (`hp.pdm.commit` / `hp.upload`), resumable multi-chunk downloads, and recursive dependency resolution on **Get Latest**, **Check Out**, and **Open**.
- **Lean Sealed Kernel Footprint:** Composed via `HackAppHost`, `KernelModule`, and `LiteDefaultModule` over sealed core ports (`IPdmWorkflowService`, `IPdmReadClient`, `IOdooReadOnlyGateway`), using OS-native system theme and typography with the pinned `95`-SVG icon set (`86` file-type SVGs: 85 DB + `def_fi.svg`, plus `9` status SVGs: `cm`, `co`, `dt`, `ft`, `if`, `lm`, `lo`, `nv`, `ro`) and zero protocol/automation adapters.
- **Verified Software Updates:** Server-enforced compatibility ranges (`client_version`), recommended update checks (`client_releases_json`), and SHA-256 verification. Windows launches the verified per-user installer directly; Linux and macOS download and verify the `.tar.gz` archive and open its folder for manual extraction/replacement.
- **Fail-Closed Credential & Transport Security:** HTTPS JSON-RPC client with streaming chunk transfers, OS keychain credential stores (Windows DPAPI, macOS `SecItem*`, Linux Secret Service — falling back strictly to session-only in-memory storage with a visible warning banner when unavailable, with zero static-key fallback files), Odoo API key support, and redacted rolling logs.

---

## Prerequisites

| Component | Requirement | Notes |
| :--- | :--- | :--- |
| **Client Build / Runtime** | [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.103`, `Uno.Sdk` `6.7.30`) | Pinned in [`global.json`](global.json); self-contained releases require no preinstalled .NET runtime for end users. |
| **Server** | **Odoo 16.0** + **PostgreSQL 15** | Runs `hackpdm` (`16.0.1.2.0`) behind a TLS reverse proxy. |

---

## Getting Started

### 1. Install the Client (End Users)

Download the latest release from [GitHub Releases](https://github.com/moonxbears/wyrmpdm/releases) (`wyrmpdm-lite` branch):

- **Windows (`x64`):** Run `HackPDM-Lite-<version>-win-x64-setup.exe` (installs per-user under `%LOCALAPPDATA%\Programs\HackPDM-Lite`; no local Administrator rights required) or extract `HackPDM-Lite-<version>-win-x64.zip`. In-app updates verify SHA-256 and launch the installer directly.
- **Linux (`x64`):** Extract `HackPDM-Lite-<version>-linux-x64.tar.gz`, then run `./install-desktop-entry.sh` from the extracted `HackPDM-Lite/` directory to add HackPDM Lite to your application menu. In-app updates download and SHA-256-verify the `.tar.gz` archive and open its folder so you can close HackPDM Lite and extract/replace manually.
- **macOS (`arm64` / `x64`):** Extract `HackPDM-Lite-<version>-osx-<arch>.tar.gz` and launch `HackPDM.Lite`. In-app updates download and SHA-256-verify the `.tar.gz` archive and open its folder for manual extraction/replacement.

### 2. Build, Run & Test from Source (Contributors)

```bash
# Build the solution in Release
dotnet build HackPDM.Lite.sln -c Release

# Build cross-platform Uno Skia Desktop (Windows / Linux / macOS)
dotnet build Src/HackPDM.Lite/HackPDM.Lite.csproj -f net10.0-desktop -c Release

# Build native Windows WinUI 3 (Windows only)
dotnet build Src/HackPDM.Lite/HackPDM.Lite.csproj -f net10.0-windows10.0.26100.0 -p:Platform=x64 -c Release

# Run the cross-platform desktop client from source
dotnet run --project Src/HackPDM.Lite/HackPDM.Lite.csproj -f net10.0-desktop

# Run offline unit & architecture tests
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release --filter "FullyQualifiedName!~Integration"
```

---

## Repository Structure

- `Src/HackPDM.Core/` — Pure `.NET 10` PDM engine, contracts (`PdmResult<T>`, `IOperationCatalog`), sealed application ports (`IPdmWorkflowService`, `IPdmReadClient`, `IOdooReadOnlyGateway`), pure-C# SolidWorks file reader (`SwFileReader`), and internal Odoo RPC transport.
- `Src/HackPDM.Presentation/` — Pure `.NET 10` presentation rules, `AppUiConfig` (`[JsonExtensionData]`), `AppSettingsBackend`, `FileManagerState`, and feature-module contracts.
- `Src/HackPDM.UI.Kernel/` — Shared XAML shell, `HackAppHost`, `KernelModule`, UI slots, and pinned `95`-SVG database/status icon set (`HackPDM.UI.Kernel.projitems`).
- `Src/HackPDM.Lite/` — Lean, adapter-free Uno.Sdk desktop executable head (`HackPDM.Lite`, `LiteDefaultModule`).
- `Src/HackPDM.SmokeTests.Core/` — Core PDM smoke test steps (`-p:EnableSmokeTests=true`).
- `Src/HackPDM.Tests/` — Unit, architecture (`KernelArchitectureTests`), and Odoo RPC integration tests.

---

## License

HackPDM Lite (`Src/`) is licensed under the [GNU General Public License v3.0](LICENSE).
