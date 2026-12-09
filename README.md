# HackPDM Lite (`wyrmpdm-lite`)

**Open-source, local-first Product Data Management (PDM) desktop client for CAD & Odoo — Lite edition.**

**HackPDM Lite** (`wyrmpdm-lite`) is a lean, cross-platform `.NET 10` desktop PDM client (**WinUI 3** on Windows; **Uno Platform Skia Desktop** on Windows, Linux, and macOS) backed by **Odoo 16.0** (`hackpdm` addon) and **PostgreSQL 15**.

---

## Key Features

- **Core Vault File Manager:** Merged local + remote directory tree, entry list table with status badges, dockable detail/preview panes, real-time local `FileSystemWatcher` updates, and search.
- **SolidWorks & CAD Dependency Tracking:** Scans SolidWorks references, previews, and custom properties via the pure-C# cross-platform `SwFileReader`, supports batched **Check Out**, atomic multi-file commits (`hp.pdm.commit` / `hp.upload`), resumable multi-chunk downloads, and recursive dependency resolution on **Get Latest** and **Check Out**.
- **Lean Kernel Footprints:** Uses OS-native system theme and typography with the pinned 96-SVG database icon set (`86` file-type SVGs: 85 DB + `def_fi.svg`, plus `10` status SVGs).
- **Verified Automatic Updates:** Server-enforced compatibility ranges (`client_version`), recommended update checks (`client_releases_json`), and SHA-256 verification before launching any installer.
- **Production Security & Resilience:** HTTPS JSON-RPC client with streaming chunk transfers, OS keychain + DPAPI credential stores, Odoo API key support, and redacted rolling logs.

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

- **Windows (`x64`):** Run `HackPDM-Lite-<version>-win-x64-setup.exe` (installs per-user under `%LOCALAPPDATA%\Programs\HackPDM-Lite`; no local Administrator rights required).
- **Linux (`x64`):** Extract `HackPDM-Lite-<version>-linux-x64.tar.gz`, then run `./install-desktop-entry.sh` from the extracted `HackPDM-Lite/` directory to add HackPDM Lite to your application menu.
- **macOS (`arm64` / `x64`):** Extract `HackPDM-Lite-<version>-osx-<arch>.tar.gz` and launch `HackPDM.Lite`.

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
dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj -c Release
```

---

## Repository Structure

- `Src/HackPDM.Core/` — Pure `.NET 10` PDM engine, contracts (`PdmResult<T>`, `IOperationCatalog`), sealed application ports (`IPdmWorkflowService`, `IPdmReadClient`, `IOdooReadOnlyGateway`), SolidWorks file reader, and internal Odoo RPC transport.
- `Src/HackPDM.Presentation/` — Pure `.NET 10` presentation rules, `AppUiConfig` (`[JsonExtensionData]`), `AppSettingsBackend`, `FileManagerState`, and feature-module contracts.
- `Src/HackPDM.UI.Kernel/` — Shared XAML shell, `HackAppHost`, UI slots, and pinned 96-SVG database icon set (`HackPDM.UI.Kernel.projitems`).
- `Src/HackPDM.Lite/` — Lean Uno.Sdk desktop executable head (`HackPDM.Lite`).
- `Src/HackPDM.SmokeTests.Core/` — Core PDM smoke test steps (`-p:EnableSmokeTests=true`).
- `Src/HackPDM.Tests/` — Unit, architecture (`KernelArchitectureTests`), and Odoo RPC integration tests.

---

## License

HackPDM Lite (`Src/`) is licensed under the [GNU General Public License v3.0](LICENSE).
