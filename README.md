# ToolDisc

Lightweight Windows desktop app (C# WinForms, .NET 8) for Discord Video Quests (1.0x speed) and Desktop Game Quests (via a low-RAM Win32 dummy process for the official Discord Desktop app).

No external NuGet packages are used in the main app.

## Features

- **Video quests (`WATCH_VIDEO`, `WATCH_VIDEO_ON_MOBILE`):** Runs at normal 1.0x speed (5-8s intervals) with optional auto-enroll.
- **Desktop game quests (`PLAY_ON_DESKTOP`, `PLAY_ON_DESKTOP_V2`):** Launches a minimal Win32 dummy window (~3.5 MB working set) so Discord Desktop detects it natively. No fake `/heartbeat` calls.
- **Low memory:** Reads `BUILD_NUMBER` directly from HTML (~67 KB) and streams `/applications/detectable` via `Utf8JsonReader` (~64 KB buffer).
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

## Checksums (v1.0.6)

| File | Size | SHA-256 |
| --- | --- | --- |
| `ToolDisc-Setup-x64.msi` | `65,904,640` bytes (`62.85 MB`) | `A63EA9C807EF47C07F3FA719DF9AEE975C7978BF9E752DD3646FF5D339BD3BC8` |

Verify on Windows (PowerShell):

```powershell
Get-FileHash .\ToolDisc-Setup-x64.msi -Algorithm SHA256
```

## Project Layout

```text
ToolDisc/
├── ToolDisc.csproj        # .NET 8 WinForms project (zero NuGet packages)
├── app.ico                # Application icon
├── Program.cs             # Entry point & lightweight Win32 --dummy-game host
├── DiscordQuestClient.cs  # Discord API client & quest runner
├── TokenHistoryStore.cs   # DPAPI-encrypted local token history
├── Form1.cs               # WinForms UI built in code
├── .gitignore
└── README.md
```

## Disclaimer

Automating actions with a user token may violate Discord's Terms of Service. Never share your token. Use at your own risk.
