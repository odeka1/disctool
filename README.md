# ToolDisc

Lightweight Windows desktop app (C# WinForms, .NET 8) for Discord Video Quests (1.0x speed) and Desktop Game Quests (via a tiny Win32 dummy stub for the official Discord Desktop app).

No external NuGet packages are used in the main app.

## Features

- **Video quests (`WATCH_VIDEO`, `WATCH_VIDEO_ON_MOBILE`):** Runs at normal 1.0x speed (5-8s intervals) with optional auto-enroll.
- **Desktop game quests (`PLAY_ON_DESKTOP`, `PLAY_ON_DESKTOP_V2`):** Compiles and caches a ~7 KB pure-Win32 dummy stub via Windows built-in `csc.exe` (falls back to `ToolDisc.exe` if unavailable) so Discord Desktop detects the game natively with minimal disk write and RAM (~2.25 MB working set). No fake `/heartbeat` calls.
- **Dynamic browser profile & timezone:** Detects the installed Chrome major version and converts Windows local time zone to IANA format for realistic request headers.
- **Scan, select & skip:** Use **Scan** to list eligible quests without running them, uncheck any you want to skip, or click **Skip** mid-run to jump straight to the next quest.
- **System tray & notifications:** Optional **Minimize to tray** hides the window on minimize and shows balloon notifications on completion or auth errors.
- **Saved settings:** Persists checkbox preferences in `%LocalAppData%\ToolDisc\settings.json`.
- **Update checker:** Click **Updates** to check the latest GitHub release for `odeka1/disctool`.
- **Low memory & resilient polling:** Reads `BUILD_NUMBER` directly from HTML (~67 KB), streams `/applications/detectable` via `Utf8JsonReader` (~64 KB buffer), and tolerates transient network hiccups during game quest polling.
- **Safe error handling:** Respects HTTP `429` (`retry_after + 3s`), skips age-gated `403/50165` on enroll, stops immediately on `401` and other `403` responses, and supports instant cancel.
- **Encrypted token history:** Saves verified tokens locally in `%LocalAppData%\ToolDisc\token_history.json` using Windows DPAPI (`CurrentUser` scope via `crypt32.dll`).

## Unsupported Quests

- `ACHIEVEMENT_IN_ACTIVITY`, `STREAM_ON_DESKTOP`, `PLAY_ACTIVITY`, and console quests are skipped and listed under `[Skipped]` in the log.

## Token Security

- Stored tokens are encrypted with Windows DPAPI (`CurrentUser` scope) and cannot be decrypted on another Windows account or PC.
- Tokens are masked in the UI by default (`UseSystemPasswordChar`), displayed as `abcd...wxyz` in history, redacted from log output (`[REDACTED]`), and cleared from the input box on exit.
- Only sent over HTTPS to `https://discord.com/api/v9/...` and never passed to dummy processes or static asset requests.
- Uncheck **Save verified tokens locally** to avoid storing anything on disk, or click **Clear** to delete the history file.

## Run

Requires Windows x64 and [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or install via the self-contained `.msi` release).

```powershell
dotnet run --project ToolDisc.csproj
```

## Checksums (v1.1.0)

| File | Size | SHA-256 |
| --- | --- | --- |
| `ToolDisc-Setup-x64.msi` | `65,921,024` bytes (`62.87 MB`) | `F5AA8FF88EDFE6674608AA9B1DFA85E993C250D1BA27344554B9AF25F3BA7539` |

Verify on Windows (PowerShell):

```powershell
Get-FileHash .\ToolDisc-Setup-x64.msi -Algorithm SHA256
```

## Project Layout

```text
ToolDisc/
├── ToolDisc.csproj        # .NET 8 WinForms project (zero NuGet packages)
├── app.ico                # Application icon
├── Program.cs             # Entry point & lightweight Win32 --dummy-game fallback
├── DiscordQuestClient.cs  # Discord API client, stub builder & quest runner
├── TokenHistoryStore.cs   # DPAPI-encrypted local token history
├── AppSettingsStore.cs    # Local UI preferences persistence
├── Form1.cs               # WinForms UI built in code
├── .gitignore
└── README.md
```

## Disclaimer

Automating actions with a user token may violate Discord's Terms of Service. Never share your token. Use at your own risk.
