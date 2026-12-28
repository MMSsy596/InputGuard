# InputGuard — Windows productivity & input control

Ứng dụng desktop cho Windows, kết hợp quản lý thao tác đầu vào trên máy cá nhân với công cụ làm việc hàng ngày. Built with **C# · .NET 10 · WPF · Win32/WinRT interop**.

[![Windows CI](https://github.com/MMSsy596/InputGuard/actions/workflows/ci.yml/badge.svg)](https://github.com/MMSsy596/InputGuard/actions/workflows/ci.yml)

## Preview

| Settings | Command palette |
| --- | --- |
| ![Settings](docs/screenshots/settings-lock.jpg) | ![Command palette](docs/screenshots/command-palette.png) |

| Desktop widget | Authentication dialog |
| --- | --- |
| ![Desktop widget](docs/screenshots/desktop-widget.png) | ![Authentication dialog](docs/screenshots/unlock-dialog.jpg) |

## What it does

- Productivity: command palette, timers, calculator, text snippets, clipboard history, screenshots and offline OCR.
- Desktop tools: window layouts, sticky notes, color picker, themes and floating widgets.
- Input control: configurable keyboard/mouse filtering for the user's own PC, with authentication and recovery paths.
- Optional local-network remote control and file transfer; use only on trusted networks and devices.

## Run locally

Requires Windows 10/11 (x64 recommended) and the .NET 10 SDK. Windows-specific hardware and API features vary by device and OS.

```powershell
dotnet restore InputGuard.slnx
dotnet build InputGuard.slnx -c Release --no-restore
dotnet test tests/InputGuard.Tests/InputGuard.Tests.csproj -c Release --no-build
dotnet run --project src/InputGuard.App/InputGuard.App.csproj
```

Start by trying the command palette, calculator or timer. Use a test machine or VM for input filtering; do not enable automatic locking or remote control until recovery has been verified. The default settings shortcut is Ctrl+Alt+Shift+U and default lock/unlock shortcut is Ctrl+Alt+U; configured shortcuts may differ. Use Windows' own lock screen (Win+L) for actual OS-level protection.

## Architecture

| Directory | Responsibility |
| --- | --- |
| `src/InputGuard.Core` | Domain policy, authentication, persistence, productivity and session models |
| `src/InputGuard.App` | WPF UI, Windows interop, tray and application lifecycle |
| `tests/InputGuard.Tests` | xUnit tests for domain behavior, persistence and recovery invariants |

Windows CI restores, compiles and runs unit tests on a Windows runner. It does not validate every hardware device, native hook, biometric device or interactive desktop behavior.

## Privacy and security boundaries

InputGuard is a user-mode utility, **not a replacement for Windows authentication or a certified security product**. Use it only on systems you own or have permission to operate. Clipboard, notification, OCR and remote-control features may process sensitive information; keep them disabled when not needed. Do not expose the LAN server to the public internet or rely on LAN HTTP for confidential data. No absolute CPU/RAM, lock reliability, privacy or security guarantees are claimed without measured evidence.

Review the [manual acceptance checklist](docs/WINDOWS_ACCEPTANCE.md) before distributing a build. No official signed installer or independently verified security audit is claimed. The repository is a portfolio project; native/hardware behavior needs manual testing.
