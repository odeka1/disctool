using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ToolDisc;

/// <summary>
/// Exception raised when Discord returns HTTP 401 or 403 so the runner aborts immediately.
/// </summary>
public sealed class DiscordAuthException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public DiscordAuthException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }
}

public enum QuestKind
{
    Video,
    DesktopGame
}

/// <summary>
/// Represents an eligible Discord Quest extracted from /api/v9/quests/@me.
/// </summary>
public sealed record QuestItemInfo(
    string Id,
    string Name,
    QuestKind Kind,
    string TaskType,
    int TargetSeconds,
    double InitialProgressSeconds,
    bool IsEnrolled,
    DateTimeOffset ExpiresAt,
    string? ApplicationId,
    string? ApplicationName,
    string? EmbeddedExecutablePath = null);

/// <summary>
/// Result returned by ScanQuestsAsync without running any quest.
/// </summary>
public sealed record ScanResult(
    string AccountDisplay,
    List<QuestItemInfo> Quests,
    List<string> SkippedSummaries);

/// <summary>
/// Handles Discord API requests, browser header emulation, rate-limit handling,
/// 1:1 real-time Video Quest progress, and safe dummy-process execution for Desktop Game Quests.
/// </summary>
public sealed class DiscordQuestClient
{
    private const string DiscordBaseUrl = "https://discord.com";
    private const string DiscordAppUrl = "https://discord.com/app";
    private const string DiscordApiBase = "https://discord.com/api/v9";

    private const string FallbackChromeMajorVersion = "159";
    public static string ChromeMajorVersion { get; } = DetectInstalledChromeMajorVersion();
    public static string ChromeFullVersion { get; } = $"{ChromeMajorVersion}.0.0.0";
    public static string ChromeUserAgent { get; } =
        $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{ChromeFullVersion} Safari/537.36";
    public static string ChromeSecChUa { get; } =
        $"\"Google Chrome\";v=\"{ChromeMajorVersion}\", \"Chromium\";v=\"{ChromeMajorVersion}\", \"Not?A_Brand\";v=\"24\"";
    public static string SystemTimeZoneIana { get; } = DetectSystemTimeZoneIana();

    // Fallback build number if extracting from discord.com/app fails
    public const int FallbackClientBuildNumber = 698700;

    private const int MaxRateLimitRetries = 5;
    private const int MaxTransientRetries = 3;
    private const int MaxConsecutivePollErrors = 5;
    private const string DummyStubFileName = "stub_v1.exe";
    private static readonly TimeSpan GameQuestStallTimeout = TimeSpan.FromMinutes(5);
    private static readonly object StubBuildLock = new();

    private static readonly Regex ScriptSrcRegex = new(
        @"<script[^>]+src=[""']((?:https?://[^""']+)?/assets/[^""']+\.js)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex[] JsBuildNumberRegexes =
    [
        new(@"parseInt\([""'](\d{5,7})[""']\s*,\s*10\)\)\|\|\([a-zA-Z0-9_$.]+\.client_build_number=", RegexOptions.Compiled),
        new(@"[""']?build_?[Nn]umber[""']?\s*[:=]\s*[""']?(\d{5,7})[""']?", RegexOptions.Compiled),
        new(@"Build Number:\s*(\d{5,7})", RegexOptions.Compiled)
    ];

    private static readonly Regex HtmlBuildNumberRegex = new(
        @"""BUILD_NUMBER""\s*:\s*""(\d{5,7})""",
        RegexOptions.Compiled);

    private readonly Action<string> _log;
    private readonly Action<string> _onAccountLoaded;
    private readonly Action<string, int, int> _onQuestProgress;
    private readonly Action<IReadOnlyList<QuestItemInfo>>? _onQuestsDiscovered;
    private readonly Action<string, string, int, int>? _onQuestStatusChanged;
    private readonly Dictionary<string, string?> _exePathCache = new(StringComparer.Ordinal);
    private readonly object _skipLock = new();
    private CancellationTokenSource? _activeQuestCts;
    private string? _activeToken;

    public string? LastFatalError { get; private set; }
    public int LastCompletedCount { get; private set; }
    public int LastTotalCount { get; private set; }

    private void Log(string message)
    {
        if (!string.IsNullOrEmpty(_activeToken) &&
            message.Contains(_activeToken, StringComparison.Ordinal))
        {
            message = message.Replace(_activeToken, "[REDACTED]", StringComparison.Ordinal);
        }

        _log(message);
    }

    public DiscordQuestClient(
        Action<string> onLog,
        Action<string> onAccountLoaded,
        Action<string, int, int> onQuestProgress)
        : this(onLog, onAccountLoaded, onQuestProgress, onQuestsDiscovered: null, onQuestStatusChanged: null)
    {
    }

    public DiscordQuestClient(
        Action<string> onLog,
        Action<string> onAccountLoaded,
        Action<string, int, int> onQuestProgress,
        Action<IReadOnlyList<QuestItemInfo>>? onQuestsDiscovered,
        Action<string, string, int, int>? onQuestStatusChanged)
    {
        _log = onLog ?? throw new ArgumentNullException(nameof(onLog));
        _onAccountLoaded = onAccountLoaded ?? throw new ArgumentNullException(nameof(onAccountLoaded));
        _onQuestProgress = onQuestProgress ?? throw new ArgumentNullException(nameof(onQuestProgress));
        _onQuestsDiscovered = onQuestsDiscovered;
        _onQuestStatusChanged = onQuestStatusChanged;
    }

    /// <summary>
    /// Cancels only the currently executing quest so the runner advances to the next one.
    /// </summary>
    public void SkipCurrentQuest()
    {
        lock (_skipLock)
        {
            try
            {
                _activeQuestCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public Task RunAsync(string userToken, bool autoEnroll, CancellationToken cancellationToken)
    {
        return RunAsync(userToken, autoEnroll, includeGameQuests: true, cancellationToken, preselectedQuests: null);
    }

    /// <summary>
    /// Verifies the user token and returns eligible quests without running them.
    /// Returns null when Discord rejects authentication (HTTP 401/403).
    /// </summary>
    public async Task<ScanResult?> ScanQuestsAsync(
        string userToken,
        bool includeGameQuests,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userToken))
        {
            throw new ArgumentException("User token is required.", nameof(userToken));
        }

        string cleanToken = userToken.Trim().Trim('"');
        _activeToken = cleanToken;
        LastFatalError = null;
        LastCompletedCount = 0;
        LastTotalCount = 0;

        using HttpClient httpClient = CreateHttpClient();

        Log("Fetching latest client_build_number...");
        int clientBuildNumber = await FetchLatestClientBuildNumberAsync(httpClient, cancellationToken);
        string superPropertiesBase64 = BuildSuperPropertiesBase64(clientBuildNumber);
        Log($"Client profile: Chrome {ChromeMajorVersion} (Windows), tz {SystemTimeZoneIana}, build {clientBuildNumber}.");

        try
        {
            Log("Checking token via /api/v9/users/@me...");
            string accountDisplay = await VerifyAccountAsync(httpClient, cleanToken, superPropertiesBase64, cancellationToken);
            _onAccountLoaded(accountDisplay);
            Log($"Signed in: {accountDisplay}");

            Log("Scanning quests from /api/v9/quests/@me...");
            (List<QuestItemInfo> quests, List<string> skippedSummaries) = await FetchAndInspectQuestsAsync(
                httpClient, cleanToken, superPropertiesBase64, includeGameQuests, cancellationToken);

            foreach (string skipped in skippedSummaries)
            {
                Log($"  [Skipped] {skipped}");
            }

            if (quests.Count == 0)
            {
                string kindText = includeGameQuests ? "video/game" : "video";
                Log($"No eligible {kindText} quests found.");
                _onQuestProgress("No eligible quests", 0, 100);
            }
            else
            {
                Log($"Found {quests.Count} eligible quest(s):");
                for (int i = 0; i < quests.Count; i++)
                {
                    QuestItemInfo q = quests[i];
                    string kindLabel = q.Kind == QuestKind.Video ? "Video" : "Game";
                    Log($"  [{i + 1}] ({kindLabel}) {q.Name} | {q.TaskType} | {(int)Math.Floor(q.InitialProgressSeconds)}/{q.TargetSeconds}s | Enrolled: {(q.IsEnrolled ? "Yes" : "No")}");
                }
            }

            _onQuestsDiscovered?.Invoke(quests);
            return new ScanResult(accountDisplay, quests, skippedSummaries);
        }
        catch (DiscordAuthException authEx)
        {
            LastFatalError = $"HTTP {(int)authEx.StatusCode} ({authEx.StatusCode})";
            Log($"[STOPPED - {LastFatalError}] {authEx.Message}");
            Log("Stopped to protect your account. Check your token or account status.");
            return null;
        }
        finally
        {
            _activeToken = null;
            Program.TrimProcessMemory();
        }
    }

    /// <summary>
    /// Runs the full Discord Quest automation flow until completion, cancellation, or fatal auth error.
    /// If preselectedQuests is provided, runs those quests directly instead of re-scanning.
    /// </summary>
    public async Task RunAsync(
        string userToken,
        bool autoEnroll,
        bool includeGameQuests,
        CancellationToken cancellationToken,
        IReadOnlyList<QuestItemInfo>? preselectedQuests = null)
    {
        if (string.IsNullOrWhiteSpace(userToken))
        {
            throw new ArgumentException("User token is required.", nameof(userToken));
        }

        string cleanToken = userToken.Trim().Trim('"');
        _activeToken = cleanToken;
        LastFatalError = null;
        LastCompletedCount = 0;
        LastTotalCount = 0;

        using HttpClient httpClient = CreateHttpClient();

        Log("Fetching latest client_build_number...");
        int clientBuildNumber = await FetchLatestClientBuildNumberAsync(httpClient, cancellationToken);
        string superPropertiesBase64 = BuildSuperPropertiesBase64(clientBuildNumber);
        Log($"Client profile: Chrome {ChromeMajorVersion} (Windows), tz {SystemTimeZoneIana}, build {clientBuildNumber}.");

        try
        {
            // Step 1: Verify token via /users/@me
            Log("Checking token via /api/v9/users/@me...");
            string accountDisplay = await VerifyAccountAsync(httpClient, cleanToken, superPropertiesBase64, cancellationToken);
            _onAccountLoaded(accountDisplay);
            Log($"Signed in: {accountDisplay}");

            // Step 2: Use preselected quests or fetch & filter quests
            List<QuestItemInfo> quests;
            if (preselectedQuests is not null && preselectedQuests.Count > 0)
            {
                quests = preselectedQuests.ToList();
                Log($"Running {quests.Count} selected quest(s):");
            }
            else
            {
                Log("Loading quests from /api/v9/quests/@me...");
                (List<QuestItemInfo> fetched, List<string> skippedSummaries) = await FetchAndInspectQuestsAsync(
                    httpClient, cleanToken, superPropertiesBase64, includeGameQuests, cancellationToken);

                foreach (string skipped in skippedSummaries)
                {
                    Log($"  [Skipped] {skipped}");
                }

                quests = fetched;
                if (quests.Count == 0)
                {
                    string kindText = includeGameQuests ? "video/game" : "video";
                    Log($"No eligible {kindText} quests found.");
                    _onQuestProgress("No eligible quests", 0, 100);
                    return;
                }

                Log($"Found {quests.Count} eligible quest(s):");
                _onQuestsDiscovered?.Invoke(quests);
            }

            LastTotalCount = quests.Count;
            for (int i = 0; i < quests.Count; i++)
            {
                QuestItemInfo q = quests[i];
                string kindLabel = q.Kind == QuestKind.Video ? "Video" : "Game";
                Log($"  [{i + 1}] ({kindLabel}) {q.Name} | {q.TaskType} | {(int)Math.Floor(q.InitialProgressSeconds)}/{q.TargetSeconds}s | Enrolled: {(q.IsEnrolled ? "Yes" : "No")}");
            }

            // Steps 3 & 4: Run quests sequentially
            int completedCount = 0;
            for (int i = 0; i < quests.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                QuestItemInfo quest = quests[i];
                Log($"--- [{i + 1}/{quests.Count}] {quest.Name} ({quest.TaskType}) ---");
                _onQuestStatusChanged?.Invoke(
                    quest.Id,
                    "Running",
                    Math.Clamp((int)Math.Floor(quest.InitialProgressSeconds), 0, Math.Max(1, quest.TargetSeconds)),
                    quest.TargetSeconds);

                bool done = false;
                bool skippedByUser = false;

                using (var questCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    lock (_skipLock)
                    {
                        _activeQuestCts = questCts;
                    }

                    try
                    {
                        done = quest.Kind == QuestKind.Video
                            ? await ProcessVideoQuestAsync(
                                httpClient,
                                cleanToken,
                                superPropertiesBase64,
                                quest,
                                i + 1,
                                quests.Count,
                                autoEnroll,
                                questCts.Token)
                            : await ProcessDesktopGameQuestAsync(
                                httpClient,
                                cleanToken,
                                superPropertiesBase64,
                                quest,
                                i + 1,
                                quests.Count,
                                autoEnroll,
                                questCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        skippedByUser = true;
                        Log($"Skipped \"{quest.Name}\" by user.");
                    }
                    finally
                    {
                        lock (_skipLock)
                        {
                            _activeQuestCts = null;
                        }
                    }
                }

                if (done)
                {
                    completedCount++;
                    _onQuestStatusChanged?.Invoke(quest.Id, "Done", quest.TargetSeconds, quest.TargetSeconds);
                }
                else
                {
                    _onQuestStatusChanged?.Invoke(
                        quest.Id,
                        "Skipped",
                        Math.Clamp((int)Math.Floor(quest.InitialProgressSeconds), 0, Math.Max(1, quest.TargetSeconds)),
                        quest.TargetSeconds);
                }

                _ = skippedByUser;

                // Short pause between quests (3-7s)
                if (i < quests.Count - 1)
                {
                    int cooldownMs = Random.Shared.Next(3000, 7001);
                    Log($"Waiting {cooldownMs / 1000.0:F1}s before next quest...");
                    await Task.Delay(cooldownMs, cancellationToken);
                }
            }

            LastCompletedCount = completedCount;
            Log($"Done. Completed {completedCount}/{quests.Count} quest(s).");
        }
        catch (DiscordAuthException authEx)
        {
            LastFatalError = $"HTTP {(int)authEx.StatusCode} ({authEx.StatusCode})";
            Log($"[STOPPED - {LastFatalError}] {authEx.Message}");
            Log("Stopped to protect your account. Check your token or account status.");
        }
        finally
        {
            _activeToken = null;
            Program.TrimProcessMemory();
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    private static string DetectInstalledChromeMajorVersion()
    {
        try
        {
            string[] candidates =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe")
            ];

            foreach (string path in candidates)
            {
                if (!File.Exists(path))
                    continue;

                int major = FileVersionInfo.GetVersionInfo(path).ProductMajorPart;
                if (major >= 120)
                {
                    return major.ToString(CultureInfo.InvariantCulture);
                }
            }

            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Google\Chrome\BLBeacon", "version", null) is string regVersion)
            {
                int dotIdx = regVersion.IndexOf('.');
                string majorPart = dotIdx > 0 ? regVersion[..dotIdx] : regVersion;
                if (int.TryParse(majorPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int regMajor) && regMajor >= 120)
                {
                    return regMajor.ToString(CultureInfo.InvariantCulture);
                }
            }
        }
        catch
        {
        }

        return FallbackChromeMajorVersion;
    }

    private static string DetectSystemTimeZoneIana()
    {
        try
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out string? iana) &&
                !string.IsNullOrWhiteSpace(iana))
            {
                return iana;
            }
        }
        catch
        {
        }

        return "UTC";
    }

    private async Task<int> FetchLatestClientBuildNumberAsync(HttpClient httpClient, CancellationToken cancellationToken)
    {
        try
        {
            using var appReq = CreateBrowserAssetRequest(DiscordAppUrl);
            using var appResp = await httpClient.SendAsync(appReq, cancellationToken);
            if (!appResp.IsSuccessStatusCode)
            {
                Log($"Warning: /app returned HTTP {(int)appResp.StatusCode}. Using fallback build {FallbackClientBuildNumber}.");
                return FallbackClientBuildNumber;
            }

            string html = await appResp.Content.ReadAsStringAsync(cancellationToken);

            // Read BUILD_NUMBER directly from HTML (~67 KB) to avoid fetching the ~13.5 MB JS bundle.
            if (TryExtractBuildNumberFromHtml(html, out int htmlBuildNumber))
            {
                return htmlBuildNumber;
            }

            string? mainScriptPath = FindMainScriptPath(html);
            if (!string.IsNullOrEmpty(mainScriptPath))
            {
                string scriptUrl = mainScriptPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? mainScriptPath
                    : DiscordBaseUrl + mainScriptPath;

                Log($"Scanning JS bundle stream: {mainScriptPath}");
                using var jsReq = CreateBrowserAssetRequest(scriptUrl);
                using var jsResp = await httpClient.SendAsync(jsReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (jsResp.IsSuccessStatusCode)
                {
                    await using Stream jsStream = await jsResp.Content.ReadAsStreamAsync(cancellationToken);
                    int? jsBuildNumber = await StreamScanBuildNumberFromJsAsync(jsStream, cancellationToken);
                    if (jsBuildNumber.HasValue)
                    {
                        return jsBuildNumber.Value;
                    }
                }
                else
                {
                    Log($"Warning: JS fetch failed (HTTP {(int)jsResp.StatusCode}).");
                }
            }

            Log($"Warning: Build number not found. Using fallback {FallbackClientBuildNumber}.");
            return FallbackClientBuildNumber;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Warning: Build lookup failed ({ex.Message}). Using fallback {FallbackClientBuildNumber}.");
            return FallbackClientBuildNumber;
        }
    }

    private static async Task<int?> StreamScanBuildNumberFromJsAsync(Stream jsStream, CancellationToken cancellationToken)
    {
        const int chunkChars = 65536;
        const int overlapChars = 512;
        char[] buffer = ArrayPool<char>.Shared.Rent(chunkChars + overlapChars);
        try
        {
            using var reader = new StreamReader(jsStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
            int carry = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await reader.ReadAsync(buffer.AsMemory(carry, chunkChars), cancellationToken);
                if (read == 0)
                    return null;

                int total = carry + read;
                string window = new(buffer, 0, total);
                if (TryExtractBuildNumberFromJs(window, out int found))
                {
                    return found;
                }

                if (total > overlapChars)
                {
                    Array.Copy(buffer, total - overlapChars, buffer, 0, overlapChars);
                    carry = overlapChars;
                }
                else
                {
                    carry = total;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    public static string? FindMainScriptPath(string html)
    {
        if (string.IsNullOrEmpty(html))
            return null;

        MatchCollection matches = ScriptSrcRegex.Matches(html);
        if (matches.Count == 0)
            return null;

        string? fallbackPath = null;
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            string path = matches[i].Groups[1].Value;
            fallbackPath ??= path;

            if (path.Contains("/web.", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
        }

        return fallbackPath;
    }

    public static bool TryExtractBuildNumberFromJs(string jsContent, out int buildNumber)
    {
        buildNumber = 0;
        if (string.IsNullOrEmpty(jsContent))
            return false;

        foreach (Regex regex in JsBuildNumberRegexes)
        {
            Match match = regex.Match(jsContent);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
            {
                buildNumber = parsed;
                return true;
            }
        }

        return false;
    }

    public static bool TryExtractBuildNumberFromHtml(string htmlContent, out int buildNumber)
    {
        buildNumber = 0;
        if (string.IsNullOrEmpty(htmlContent))
            return false;

        Match match = HtmlBuildNumberRegex.Match(htmlContent);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
        {
            buildNumber = parsed;
            return true;
        }

        return false;
    }

    public static string BuildSuperPropertiesBase64(int clientBuildNumber)
    {
        var payload = new
        {
            os = "Windows",
            browser = "Chrome",
            device = "",
            system_locale = "en-US",
            browser_user_agent = ChromeUserAgent,
            browser_version = ChromeFullVersion,
            os_version = "10",
            referrer = "",
            referring_domain = "",
            referrer_current = "",
            referring_domain_current = "",
            release_channel = "stable",
            client_build_number = clientBuildNumber,
            client_event_source = (string?)null
        };

        string json = JsonSerializer.Serialize(payload);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private async Task<string> VerifyAccountAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        CancellationToken cancellationToken)
    {
        (HttpStatusCode statusCode, string body) = await SendApiWithRateLimitAsync(
            httpClient,
            () => CreateApiRequest(HttpMethod.Get, $"{DiscordApiBase}/users/@me", token, superPropertiesBase64),
            cancellationToken);

        if ((int)statusCode < 200 || (int)statusCode >= 300)
        {
            throw new InvalidOperationException($"Account check failed: HTTP {(int)statusCode} - {TruncateForLog(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;

        string username = GetStringOrNull(root, "username") ?? "Unknown";
        string? globalName = GetStringOrNull(root, "global_name");
        string? discriminator = GetStringOrNull(root, "discriminator");

        if (!string.IsNullOrWhiteSpace(globalName))
        {
            return $"{globalName} (@{username})";
        }

        if (!string.IsNullOrWhiteSpace(discriminator) && discriminator != "0")
        {
            return $"{username}#{discriminator}";
        }

        return $"@{username}";
    }

    private async Task<(List<QuestItemInfo> Eligible, List<string> SkippedSummaries)> FetchAndInspectQuestsAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        bool includeGameQuests,
        CancellationToken cancellationToken)
    {
        (HttpStatusCode statusCode, string body) = await SendApiWithRateLimitAsync(
            httpClient,
            () => CreateApiRequest(HttpMethod.Get, $"{DiscordApiBase}/quests/@me", token, superPropertiesBase64),
            cancellationToken);

        if ((int)statusCode < 200 || (int)statusCode >= 300)
        {
            throw new InvalidOperationException($"Failed to load quests: HTTP {(int)statusCode} - {TruncateForLog(body)}");
        }

        return InspectQuests(body, DateTimeOffset.UtcNow, includeGameQuests);
    }

    public static List<QuestItemInfo> FilterEligibleVideoQuests(string questsJson, DateTimeOffset utcNow)
    {
        return FilterEligibleQuests(questsJson, utcNow, includeGameQuests: false);
    }

    public static List<QuestItemInfo> FilterEligibleQuests(
        string questsJson,
        DateTimeOffset utcNow,
        bool includeGameQuests)
    {
        return InspectQuests(questsJson, utcNow, includeGameQuests).Eligible;
    }

    public static (List<QuestItemInfo> Eligible, List<string> SkippedSummaries) InspectQuests(
        string questsJson,
        DateTimeOffset utcNow,
        bool includeGameQuests)
    {
        var result = new List<QuestItemInfo>();
        var skipped = new List<string>();
        using var doc = JsonDocument.Parse(questsJson);
        JsonElement root = doc.RootElement;

        JsonElement questsArray;
        int excludedCount = 0;
        if (root.ValueKind == JsonValueKind.Array)
        {
            questsArray = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("quests", out JsonElement qProp) &&
                 qProp.ValueKind == JsonValueKind.Array)
        {
            questsArray = qProp;
            if (root.TryGetProperty("excluded_quests", out JsonElement exProp) &&
                exProp.ValueKind == JsonValueKind.Array)
            {
                excludedCount = exProp.GetArrayLength();
            }
        }
        else
        {
            return (result, skipped);
        }

        int previewCount = 0;
        int expiredCount = 0;
        int completedCount = 0;
        int notStartedCount = 0;

        foreach (JsonElement quest in questsArray.EnumerateArray())
        {
            if (quest.ValueKind != JsonValueKind.Object)
                continue;

            string? questId = GetStringOrNull(quest, "id");
            if (string.IsNullOrWhiteSpace(questId))
                continue;

            // Skip preview quests
            if (IsTrue(quest, "preview"))
            {
                previewCount++;
                continue;
            }

            if (!quest.TryGetProperty("config", out JsonElement config) || config.ValueKind != JsonValueKind.Object)
                continue;

            if (IsTrue(config, "preview"))
            {
                previewCount++;
                continue;
            }

            string questName = ExtractQuestName(config, questId);

            // Skip quests that have not started yet (starts_at > UtcNow)
            string? startsAtRaw = GetStringOrNull(config, "starts_at") ?? GetStringOrNull(quest, "starts_at");
            if (!string.IsNullOrWhiteSpace(startsAtRaw) &&
                DateTimeOffset.TryParse(
                    startsAtRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset startsAt) &&
                startsAt > utcNow)
            {
                notStartedCount++;
                skipped.Add($"{questName} (Starts at {startsAt.ToLocalTime():dd/MM HH:mm})");
                continue;
            }

            // Skip expired quests (expires_at <= UtcNow)
            string? expiresAtRaw = GetStringOrNull(config, "expires_at") ?? GetStringOrNull(quest, "expires_at");
            if (string.IsNullOrWhiteSpace(expiresAtRaw) ||
                !DateTimeOffset.TryParse(
                    expiresAtRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset expiresAt) ||
                expiresAt <= utcNow)
            {
                expiredCount++;
                continue;
            }

            // Skip already completed quests
            bool isEnrolled = false;
            JsonElement? userStatusObj = null;
            if (quest.TryGetProperty("user_status", out JsonElement userStatus) && userStatus.ValueKind == JsonValueKind.Object)
            {
                userStatusObj = userStatus;
                if (HasNonNullValue(userStatus, "completed_at"))
                {
                    completedCount++;
                    continue;
                }

                isEnrolled = HasNonNullValue(userStatus, "enrolled_at");
            }

            // Prefer video tasks first, then desktop game tasks if enabled
            if (!TryExtractSupportedTask(config, includeGameQuests, out QuestKind kind, out string taskType, out int targetSeconds, out string? taskAppId))
            {
                string foundTasks = DescribeAllTaskNames(config);
                skipped.Add($"{questName} (Unsupported task: {foundTasks})");
                continue;
            }

            double initialProgress = userStatusObj.HasValue
                ? ExtractProgressSeconds(userStatusObj.Value, taskType)
                : 0.0;

            string? applicationId = taskAppId ?? ExtractApplicationId(config);
            string? applicationName = ExtractApplicationName(config) ?? questName;
            string? embeddedExe = ExtractEmbeddedExecutablePath(config);

            result.Add(new QuestItemInfo(
                questId,
                questName,
                kind,
                taskType,
                targetSeconds,
                Math.Max(0.0, initialProgress),
                isEnrolled,
                expiresAt,
                applicationId,
                applicationName,
                embeddedExe));
        }

        if (excludedCount > 0)
        {
            skipped.Add($"{excludedCount} quest(s) excluded by Discord for this account/region");
        }

        var filterStats = new List<string>(3);
        if (completedCount > 0) filterStats.Add($"{completedCount} completed");
        if (expiredCount > 0) filterStats.Add($"{expiredCount} expired");
        if (previewCount > 0) filterStats.Add($"{previewCount} preview");
        if (filterStats.Count > 0)
        {
            skipped.Add($"Filtered: {string.Join(", ", filterStats)}");
        }

        return (result, skipped);
    }

    private static string DescribeAllTaskNames(JsonElement config)
    {
        var names = new List<string>();
        foreach (string configKey in (string[])["task_config_v2", "task_config"])
        {
            if (!config.TryGetProperty(configKey, out JsonElement taskConfig) ||
                taskConfig.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            JsonElement tasksContainer = taskConfig;
            if (taskConfig.TryGetProperty("tasks", out JsonElement tasksProp) &&
                tasksProp.ValueKind == JsonValueKind.Object)
            {
                tasksContainer = tasksProp;
            }

            foreach (JsonProperty prop in tasksContainer.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object && !names.Contains(prop.Name, StringComparer.Ordinal))
                {
                    names.Add(prop.Name);
                }
            }
        }

        return names.Count > 0 ? string.Join(", ", names) : "Unknown";
    }

    private async Task<(bool CanContinue, double InitialProgress, bool AlreadyCompleted)> EnsureQuestEnrolledAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        QuestItemInfo quest,
        int index,
        int totalQuests,
        bool autoEnroll,
        CancellationToken cancellationToken)
    {
        double initialProgress = quest.InitialProgressSeconds;
        if (quest.IsEnrolled)
        {
            return (true, initialProgress, false);
        }

        if (!autoEnroll)
        {
            Log($"Skipped \"{quest.Name}\" (not enrolled, auto-enroll off).");
            return (false, initialProgress, false);
        }

        Log($"Enrolling \"{quest.Name}\"...");
        const string enrollPayload = """{"location":11,"is_targeted":false}""";

        (HttpStatusCode enrollStatus, string enrollBody) = await SendApiWithRateLimitAsync(
            httpClient,
            () => CreateApiRequest(
                HttpMethod.Post,
                $"{DiscordApiBase}/quests/{quest.Id}/enroll",
                token,
                superPropertiesBase64,
                enrollPayload),
            cancellationToken,
            allowAgeGated403Skip: true);

        if ((int)enrollStatus < 200 || (int)enrollStatus >= 300)
        {
            if (IsAgeGatedQuestError(enrollStatus, enrollBody))
            {
                Log($"Skipped \"{quest.Name}\" (HTTP 403 / 50165: age-gated or ineligible).");
            }
            else
            {
                Log($"Enroll failed for \"{quest.Name}\" (HTTP {(int)enrollStatus}): {TruncateForLog(enrollBody)}. Skipped.");
            }
            return (false, initialProgress, false);
        }

        if (TryParseUserStatusFromBody(enrollBody, quest.TaskType, out double updatedProgress, out bool alreadyCompleted))
        {
            if (alreadyCompleted)
            {
                _onQuestProgress($"[{index}/{totalQuests}] {quest.Name}", quest.TargetSeconds, quest.TargetSeconds);
                Log($"\"{quest.Name}\" is already completed.");
                return (true, quest.TargetSeconds, true);
            }

            initialProgress = Math.Max(initialProgress, updatedProgress);
        }

        int openDelayMs = Random.Shared.Next(1500, 3001);
        Log($"Enrolled. Waiting {openDelayMs / 1000.0:F1}s...");
        await Task.Delay(openDelayMs, cancellationToken);

        return (true, initialProgress, false);
    }

    private async Task<bool> ProcessVideoQuestAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        QuestItemInfo quest,
        int index,
        int totalQuests,
        bool autoEnroll,
        CancellationToken cancellationToken)
    {
        (bool canContinue, double virtualTimestamp, bool alreadyCompleted) = await EnsureQuestEnrolledAsync(
            httpClient, token, superPropertiesBase64, quest, index, totalQuests, autoEnroll, cancellationToken);

        if (!canContinue)
            return false;

        if (alreadyCompleted)
            return true;

        int currentUiSeconds = Math.Clamp((int)Math.Floor(virtualTimestamp), 0, quest.TargetSeconds);
        _onQuestProgress($"[{index}/{totalQuests}] {quest.Name}", currentUiSeconds, quest.TargetSeconds);
        _onQuestStatusChanged?.Invoke(quest.Id, "Running", currentUiSeconds, quest.TargetSeconds);
        Log($"Video progress started: \"{quest.Name}\" ({currentUiSeconds}/{quest.TargetSeconds}s).");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (virtualTimestamp < quest.TargetSeconds)
            {
                double remainingSec = quest.TargetSeconds - virtualTimestamp;
                int maxWaitMs = Math.Min(8000, Math.Max(2000, (int)Math.Ceiling((remainingSec + 0.8) * 1000)));
                int minWaitMs = Math.Min(5000, maxWaitMs);
                int waitMs = Random.Shared.Next(minWaitMs, maxWaitMs + 1);
                double waitedSec = waitMs / 1000.0;

                Log($"Waiting {waitedSec:F1}s (1.0x)...");
                await Task.Delay(waitMs, cancellationToken);

                virtualTimestamp += waitedSec;
            }
            else
            {
                await Task.Delay(1500, cancellationToken);
            }

            int timestampToSend = Math.Min(quest.TargetSeconds, (int)Math.Floor(virtualTimestamp));
            string progressPayload = JsonSerializer.Serialize(new { timestamp = timestampToSend });

            (HttpStatusCode progressStatus, string progressBody) = await SendApiWithRateLimitAsync(
                httpClient,
                () => CreateApiRequest(
                    HttpMethod.Post,
                    $"{DiscordApiBase}/quests/{quest.Id}/video-progress",
                    token,
                    superPropertiesBase64,
                    progressPayload),
                cancellationToken);

            if ((int)progressStatus < 200 || (int)progressStatus >= 300)
            {
                Log($"video-progress failed for \"{quest.Name}\" (HTTP {(int)progressStatus}): {TruncateForLog(progressBody)}. Skipped.");
                return false;
            }

            _onQuestProgress($"[{index}/{totalQuests}] {quest.Name}", timestampToSend, quest.TargetSeconds);
            _onQuestStatusChanged?.Invoke(quest.Id, "Running", timestampToSend, quest.TargetSeconds);

            bool serverCompleted = CheckTaskCompleted(progressBody, quest.TaskType);
            Log($"Sent {timestampToSend}/{quest.TargetSeconds}s (completed={serverCompleted}).");

            if (serverCompleted || timestampToSend >= quest.TargetSeconds)
            {
                _onQuestProgress($"[{index}/{totalQuests}] {quest.Name}", quest.TargetSeconds, quest.TargetSeconds);
                _onQuestStatusChanged?.Invoke(quest.Id, "Done", quest.TargetSeconds, quest.TargetSeconds);
                Log($"Completed \"{quest.Name}\".");
                return true;
            }
        }
    }

    private async Task<bool> ProcessDesktopGameQuestAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        QuestItemInfo quest,
        int index,
        int totalQuests,
        bool autoEnroll,
        CancellationToken cancellationToken)
    {
        if (!IsDiscordDesktopRunning())
        {
            Log($"Skipped \"{quest.Name}\": Discord Desktop app is not running.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(quest.ApplicationId))
        {
            Log($"Skipped \"{quest.Name}\": missing application_id.");
            return false;
        }

        (bool canContinue, double currentProgress, bool alreadyCompleted) = await EnsureQuestEnrolledAsync(
            httpClient, token, superPropertiesBase64, quest, index, totalQuests, autoEnroll, cancellationToken);

        if (!canContinue)
            return false;

        if (alreadyCompleted)
            return true;

        Log($"Resolving Windows executable for App ID {quest.ApplicationId}...");
        string? relativeExePath = await ResolveWindowsExecutableAsync(
            httpClient, token, superPropertiesBase64, quest.ApplicationId, quest.EmbeddedExecutablePath, cancellationToken);

        if (string.IsNullOrWhiteSpace(relativeExePath))
        {
            Log($"No Windows executable found for App ID {quest.ApplicationId}. Skipped.");
            return false;
        }

        Log("Tip: Make sure Discord Desktop is signed into the same account.");
        using DummyGameSession dummySession = LaunchDummyGameProcess(
            quest.ApplicationId,
            quest.ApplicationName ?? quest.Name,
            relativeExePath,
            Log);

        Log($"Dummy started: {relativeExePath} (PID {dummySession.ProcessId}). Polling every 15-20s...");

        int initialUiSeconds = Math.Clamp((int)Math.Floor(currentProgress), 0, quest.TargetSeconds);
        _onQuestProgress($"[{index}/{totalQuests}] [Game] {quest.Name}", initialUiSeconds, quest.TargetSeconds);
        _onQuestStatusChanged?.Invoke(quest.Id, "Running", initialUiSeconds, quest.TargetSeconds);

        double lastProgress = currentProgress;
        DateTimeOffset lastProgressChangedAt = DateTimeOffset.UtcNow;
        bool stallWarned = false;
        int consecutivePollErrors = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int pollDelayMs = Random.Shared.Next(15000, 20001);
            await Task.Delay(pollDelayMs, cancellationToken);

            if (dummySession.HasExited)
            {
                Log($"Warning: Dummy \"{relativeExePath}\" exited unexpectedly. Skipped.");
                return false;
            }

            if (!IsDiscordDesktopRunning())
            {
                Log("Warning: Discord Desktop closed. Stopped this quest.");
                return false;
            }

            bool found;
            bool completed;
            double latestProgress;
            bool httpOk;

            try
            {
                (found, completed, latestProgress, httpOk) = await FetchSingleQuestProgressAsync(
                    httpClient, token, superPropertiesBase64, quest.Id, quest.TaskType, lastProgress, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DiscordAuthException)
            {
                consecutivePollErrors++;
                Log($"Poll error ({consecutivePollErrors}/{MaxConsecutivePollErrors}): {ex.Message}. Retrying next cycle...");
                if (consecutivePollErrors >= MaxConsecutivePollErrors)
                {
                    Log("Too many consecutive poll errors. Skipped.");
                    return false;
                }
                continue;
            }

            if (!httpOk)
            {
                consecutivePollErrors++;
                if (consecutivePollErrors >= MaxConsecutivePollErrors)
                {
                    Log($"Progress check failed {consecutivePollErrors} times in a row. Skipped.");
                    return false;
                }
                continue;
            }

            consecutivePollErrors = 0;

            if (!found)
            {
                Log($"Quest \"{quest.Name}\" is no longer listed in /quests/@me.");
                return false;
            }

            int uiSeconds = Math.Clamp((int)Math.Floor(latestProgress), 0, quest.TargetSeconds);
            _onQuestProgress($"[{index}/{totalQuests}] [Game] {quest.Name}", uiSeconds, quest.TargetSeconds);
            _onQuestStatusChanged?.Invoke(quest.Id, "Running", uiSeconds, quest.TargetSeconds);

            if (completed || latestProgress >= quest.TargetSeconds)
            {
                _onQuestProgress($"[{index}/{totalQuests}] [Game] {quest.Name}", quest.TargetSeconds, quest.TargetSeconds);
                _onQuestStatusChanged?.Invoke(quest.Id, "Done", quest.TargetSeconds, quest.TargetSeconds);
                Log($"Completed \"{quest.Name}\" ({uiSeconds}/{quest.TargetSeconds}s).");
                return true;
            }

            if (latestProgress > lastProgress + 0.01)
            {
                Log($"Progress: {uiSeconds}/{quest.TargetSeconds}s (+{(int)Math.Floor(latestProgress - lastProgress)}s).");
                lastProgress = latestProgress;
                lastProgressChangedAt = DateTimeOffset.UtcNow;
                stallWarned = false;
            }
            else
            {
                TimeSpan stalledDuration = DateTimeOffset.UtcNow - lastProgressChangedAt;
                Log($"Waiting for Discord Desktop sync ({uiSeconds}/{quest.TargetSeconds}s, idle {(int)stalledDuration.TotalSeconds}s)...");

                if (!stallWarned && stalledDuration >= TimeSpan.FromMinutes(3))
                {
                    stallWarned = true;
                    Log("Note: No progress for 3m. Confirm Discord Desktop is signed into this account.");
                }

                if (stalledDuration >= GameQuestStallTimeout)
                {
                    Log($"Timed out after {(int)GameQuestStallTimeout.TotalMinutes}m without progress. Skipped.");
                    return false;
                }
            }
        }
    }

    private async Task<(bool Found, bool Completed, double ProgressSeconds, bool HttpOk)> FetchSingleQuestProgressAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        string questId,
        string taskType,
        double fallbackProgress,
        CancellationToken cancellationToken)
    {
        (HttpStatusCode statusCode, string body) = await SendApiWithRateLimitAsync(
            httpClient,
            () => CreateApiRequest(HttpMethod.Get, $"{DiscordApiBase}/quests/@me", token, superPropertiesBase64),
            cancellationToken);

        if ((int)statusCode < 200 || (int)statusCode >= 300)
        {
            Log($"Warning: progress check failed (HTTP {(int)statusCode}). Keeping previous value.");
            return (true, false, fallbackProgress, false);
        }

        using var doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        JsonElement questsArray;

        if (root.ValueKind == JsonValueKind.Array)
        {
            questsArray = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("quests", out JsonElement qProp) &&
                 qProp.ValueKind == JsonValueKind.Array)
        {
            questsArray = qProp;
        }
        else
        {
            return (false, false, 0, true);
        }

        foreach (JsonElement quest in questsArray.EnumerateArray())
        {
            if (quest.ValueKind != JsonValueKind.Object)
                continue;

            if (!string.Equals(GetStringOrNull(quest, "id"), questId, StringComparison.Ordinal))
                continue;

            if (!quest.TryGetProperty("user_status", out JsonElement userStatus) || userStatus.ValueKind != JsonValueKind.Object)
                return (true, false, 0, true);

            bool completed = HasNonNullValue(userStatus, "completed_at");
            double progress = ExtractProgressSeconds(userStatus, taskType);
            return (true, completed, Math.Max(0.0, progress), true);
        }

        return (false, false, 0, true);
    }

    private async Task<string?> ResolveWindowsExecutableAsync(
        HttpClient httpClient,
        string token,
        string superPropertiesBase64,
        string applicationId,
        string? embeddedExecutablePath,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(embeddedExecutablePath))
        {
            _exePathCache[applicationId] = embeddedExecutablePath;
            return embeddedExecutablePath;
        }

        if (_exePathCache.TryGetValue(applicationId, out string? cachedPath))
        {
            return cachedPath;
        }

        // 1. Try /applications/public?application_ids=... (< 2 KB)
        (HttpStatusCode pubStatus, string pubBody) = await SendApiWithRateLimitAsync(
            httpClient,
            () => CreateApiRequest(
                HttpMethod.Get,
                $"{DiscordApiBase}/applications/public?application_ids={Uri.EscapeDataString(applicationId)}",
                token,
                superPropertiesBase64),
            cancellationToken);

        if ((int)pubStatus >= 200 && (int)pubStatus < 300)
        {
            string? fromPublic = ExtractBestExeFromApplicationArray(pubBody, applicationId);
            if (!string.IsNullOrWhiteSpace(fromPublic))
            {
                _exePathCache[applicationId] = fromPublic;
                return fromPublic;
            }
        }

        // 2. Fallback: stream /applications/detectable via Utf8JsonReader (~64 KB RAM)
        Log("Streaming /applications/detectable...");
        using var req = CreateBrowserAssetRequest($"{DiscordApiBase}/applications/detectable");
        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (resp.IsSuccessStatusCode)
        {
            await using Stream stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
            string? streamed = await FindExeInDetectableStreamAsync(stream, applicationId, cancellationToken);
            _exePathCache[applicationId] = streamed;
            Program.TrimProcessMemory();
            return streamed;
        }

        return null;
    }

    private sealed record ExecutableCandidate(string Name, string Os, bool IsLauncher);

    public static string? FindExeInDetectableStream(Stream utf8JsonStream, string applicationId)
    {
        return FindExeInDetectableStreamAsync(utf8JsonStream, applicationId, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    private static async Task<string?> FindExeInDetectableStreamAsync(
        Stream utf8JsonStream,
        string applicationId,
        CancellationToken cancellationToken)
    {
        byte[] targetIdUtf8 = Encoding.UTF8.GetBytes(applicationId);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        int buffered = 0;
        bool isFinalBlock = false;
        var readerState = new JsonReaderState();

        var scanState = new DetectableScanState();
        var candidates = new List<ExecutableCandidate>(8);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!isFinalBlock)
                {
                    if (buffered == buffer.Length)
                    {
                        byte[] larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                        Buffer.BlockCopy(buffer, 0, larger, 0, buffered);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = larger;
                    }

                    int read = await utf8JsonStream.ReadAsync(
                        buffer.AsMemory(buffered, buffer.Length - buffered),
                        cancellationToken);

                    if (read == 0)
                        isFinalBlock = true;
                    else
                        buffered += read;
                }

                string? matchedPath = ScanDetectableChunk(
                    buffer.AsSpan(0, buffered),
                    isFinalBlock,
                    ref readerState,
                    ref scanState,
                    targetIdUtf8,
                    candidates,
                    out int consumed);

                if (matchedPath is not null)
                    return matchedPath;

                if (consumed > 0)
                {
                    int remaining = buffered - consumed;
                    if (remaining > 0)
                    {
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
                    }
                    buffered = remaining;
                }

                if (isFinalBlock && (consumed == 0 || buffered == 0))
                    return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private struct DetectableScanState
    {
        public int Depth;
        public bool IsTargetApp;
        public bool InExecutablesArray;
        public bool InExeObject;
        public int AppPropStage; // 0=none, 1=id, 2=executables
        public int ExePropStage; // 0=none, 1=name, 2=os, 3=is_launcher
        public string? ExeName;
        public string? ExeOs;
        public bool ExeIsLauncher;
    }

    private static string? ScanDetectableChunk(
        ReadOnlySpan<byte> data,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref DetectableScanState s,
        ReadOnlySpan<byte> targetIdUtf8,
        List<ExecutableCandidate> candidates,
        out int consumed)
    {
        var reader = new Utf8JsonReader(data, isFinalBlock, state);
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    s.Depth++;
                    if (s.Depth == 2)
                    {
                        s.IsTargetApp = false;
                        s.AppPropStage = 0;
                        s.InExecutablesArray = false;
                        candidates.Clear();
                    }
                    else if (s.Depth == 4 && s.InExecutablesArray)
                    {
                        s.InExeObject = true;
                        s.ExePropStage = 0;
                        s.ExeName = null;
                        s.ExeOs = null;
                        s.ExeIsLauncher = false;
                    }
                    break;

                case JsonTokenType.EndObject:
                    if (s.Depth == 4 && s.InExeObject)
                    {
                        if (!string.IsNullOrWhiteSpace(s.ExeName) && !string.IsNullOrWhiteSpace(s.ExeOs))
                        {
                            candidates.Add(new ExecutableCandidate(s.ExeName, s.ExeOs, s.ExeIsLauncher));
                        }
                        s.InExeObject = false;
                        s.ExePropStage = 0;
                    }
                    else if (s.Depth == 2)
                    {
                        if (s.IsTargetApp)
                        {
                            consumed = (int)reader.BytesConsumed;
                            state = reader.CurrentState;
                            return SelectBestWindowsExecutablePath(candidates);
                        }
                        candidates.Clear();
                        s.IsTargetApp = false;
                        s.AppPropStage = 0;
                        s.InExecutablesArray = false;
                    }
                    s.Depth--;
                    break;

                case JsonTokenType.StartArray:
                    if (s.Depth == 2 && s.AppPropStage == 2)
                    {
                        s.InExecutablesArray = true;
                    }
                    s.Depth++;
                    break;

                case JsonTokenType.EndArray:
                    s.Depth--;
                    if (s.Depth == 2 && s.InExecutablesArray)
                    {
                        s.InExecutablesArray = false;
                        s.AppPropStage = 0;
                    }
                    break;

                case JsonTokenType.PropertyName:
                    if (s.Depth == 2)
                    {
                        if (reader.ValueTextEquals("id"u8))
                            s.AppPropStage = 1;
                        else if (reader.ValueTextEquals("executables"u8))
                            s.AppPropStage = 2;
                        else
                            s.AppPropStage = 0;
                    }
                    else if (s.Depth == 4 && s.InExeObject)
                    {
                        if (reader.ValueTextEquals("name"u8))
                            s.ExePropStage = 1;
                        else if (reader.ValueTextEquals("os"u8))
                            s.ExePropStage = 2;
                        else if (reader.ValueTextEquals("is_launcher"u8))
                            s.ExePropStage = 3;
                        else
                            s.ExePropStage = 0;
                    }
                    break;

                case JsonTokenType.String:
                    if (s.Depth == 2 && s.AppPropStage == 1)
                    {
                        if (reader.ValueTextEquals(targetIdUtf8))
                        {
                            s.IsTargetApp = true;
                        }
                        s.AppPropStage = 0;
                    }
                    else if (s.Depth == 4 && s.InExeObject)
                    {
                        if (s.ExePropStage == 1)
                            s.ExeName = reader.GetString();
                        else if (s.ExePropStage == 2)
                            s.ExeOs = reader.GetString();
                        s.ExePropStage = 0;
                    }
                    break;

                case JsonTokenType.True:
                case JsonTokenType.False:
                    if (s.Depth == 4 && s.InExeObject && s.ExePropStage == 3)
                    {
                        s.ExeIsLauncher = reader.TokenType == JsonTokenType.True;
                        s.ExePropStage = 0;
                    }
                    break;

                default:
                    if (s.Depth == 2) s.AppPropStage = 0;
                    else if (s.Depth == 4 && s.InExeObject) s.ExePropStage = 0;
                    break;
            }
        }

        consumed = (int)reader.BytesConsumed;
        state = reader.CurrentState;
        return null;
    }

    private static string? SelectBestWindowsExecutablePath(List<ExecutableCandidate> candidates)
    {
        string? bestPath = null;
        int bestRank = int.MaxValue;

        foreach (ExecutableCandidate exe in candidates)
        {
            if (!string.Equals(exe.Os, "win32", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!TrySanitizeWindowsRelativeExePath(exe.Name, out string sanitizedPath, out bool hadStrictPrefix))
                continue;

            int rank = (exe.IsLauncher ? 2 : 0) + (hadStrictPrefix ? 1 : 0);
            if (rank < bestRank)
            {
                bestRank = rank;
                bestPath = sanitizedPath;
                if (rank == 0)
                    break;
            }
        }

        return bestPath;
    }

    public static string? ExtractBestExeFromApplicationArray(string json, string applicationId)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            foreach (JsonElement app in doc.RootElement.EnumerateArray())
            {
                if (app.ValueKind != JsonValueKind.Object)
                    continue;

                if (!string.Equals(GetStringOrNull(app, "id"), applicationId, StringComparison.Ordinal))
                    continue;

                if (!app.TryGetProperty("executables", out JsonElement executables) ||
                    executables.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                return SelectBestWindowsExecutablePath(executables);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    public static string? SelectBestWindowsExecutablePath(JsonElement executablesArray)
    {
        string? bestPath = null;
        int bestRank = int.MaxValue;

        foreach (JsonElement exe in executablesArray.EnumerateArray())
        {
            if (exe.ValueKind != JsonValueKind.Object)
                continue;

            string? os = GetStringOrNull(exe, "os");
            if (!string.Equals(os, "win32", StringComparison.OrdinalIgnoreCase))
                continue;

            string? rawName = GetStringOrNull(exe, "name");
            if (!TrySanitizeWindowsRelativeExePath(rawName, out string sanitizedPath, out bool hadStrictPrefix))
                continue;

            bool isLauncher = IsTrue(exe, "is_launcher");
            int rank = (isLauncher ? 2 : 0) + (hadStrictPrefix ? 1 : 0);

            if (rank < bestRank)
            {
                bestRank = rank;
                bestPath = sanitizedPath;
                if (rank == 0)
                    break;
            }
        }

        return bestPath;
    }

    public static bool TrySanitizeWindowsRelativeExePath(
        string? rawName,
        out string sanitizedRelativePath,
        out bool hadStrictPrefix)
    {
        sanitizedRelativePath = string.Empty;
        hadStrictPrefix = false;

        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        string trimmed = rawName.Trim();
        if (trimmed.StartsWith('>'))
        {
            hadStrictPrefix = true;
            trimmed = trimmed.TrimStart('>');
        }

        trimmed = trimmed.Trim().TrimStart('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        string[] rawSegments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
            return false;

        char[] invalidChars = Path.GetInvalidFileNameChars();
        var cleanSegments = new List<string>(rawSegments.Length);

        foreach (string seg in rawSegments)
        {
            string s = seg.Trim();
            if (s is "." or ".." || string.IsNullOrEmpty(s))
                return false;

            if (s.IndexOfAny(invalidChars) >= 0)
                return false;

            cleanSegments.Add(s);
        }

        string fileName = cleanSegments[^1];
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        sanitizedRelativePath = Path.Combine(cleanSegments.ToArray());
        return true;
    }

    private static bool IsDiscordDesktopRunning()
    {
        string[] processNames = ["Discord", "DiscordPTB", "DiscordCanary"];
        foreach (string name in processNames)
        {
            Process[] procs = Process.GetProcessesByName(name);
            try
            {
                if (procs.Length > 0)
                    return true;
            }
            finally
            {
                foreach (Process p in procs)
                {
                    p.Dispose();
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Compiles a tiny pure-Win32 dummy executable (~5 KB, .NET Framework 4.x) via Windows built-in csc.exe
    /// so game quests avoid copying the ~70 MB self-contained ToolDisc.exe binary.
    /// Returns the cached stub path or null if csc.exe is unavailable/fails.
    /// </summary>
    public static string? EnsureLightweightDummyStub(Action<string>? log = null)
    {
        lock (StubBuildLock)
        {
            string dummyRootBase = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ToolDisc",
                "DummyGames");
            string stubPath = Path.Combine(dummyRootBase, DummyStubFileName);

            try
            {
                if (File.Exists(stubPath) && new FileInfo(stubPath).Length > 1024)
                {
                    return stubPath;
                }

                string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string csc64 = Path.Combine(windowsDir, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
                string csc32 = Path.Combine(windowsDir, "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe");
                string? cscPath = File.Exists(csc64) ? csc64 : (File.Exists(csc32) ? csc32 : null);

                if (cscPath is null)
                {
                    log?.Invoke("Built-in csc.exe not found; falling back to ToolDisc.exe copy for dummy process.");
                    return null;
                }

                Directory.CreateDirectory(dummyRootBase);

                string uniqueTag = Guid.NewGuid().ToString("N");
                string tempCsPath = Path.Combine(dummyRootBase, $"stub_{uniqueTag}.cs");
                string tempExePath = Path.Combine(dummyRootBase, $"stub_{uniqueTag}.exe");

                try
                {
                    File.WriteAllText(tempCsPath, DummyStubCSharp5Source, Encoding.UTF8);

                    var psi = new ProcessStartInfo
                    {
                        FileName = cscPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("/nologo");
                    psi.ArgumentList.Add("/target:winexe");
                    psi.ArgumentList.Add("/optimize+");
                    psi.ArgumentList.Add("/out:" + tempExePath);
                    psi.ArgumentList.Add(tempCsPath);

                    using Process? proc = Process.Start(psi);
                    if (proc is null)
                    {
                        log?.Invoke("Failed to launch csc.exe; falling back to ToolDisc.exe copy.");
                        return null;
                    }

                    string stdout = proc.StandardOutput.ReadToEnd();
                    string stderr = proc.StandardError.ReadToEnd();
                    if (!proc.WaitForExit(15000))
                    {
                        try { proc.Kill(); } catch { }
                        log?.Invoke("csc.exe timed out; falling back to ToolDisc.exe copy.");
                        return null;
                    }

                    if (proc.ExitCode != 0 || !File.Exists(tempExePath) || new FileInfo(tempExePath).Length <= 1024)
                    {
                        string detail = TruncateForLog(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
                        log?.Invoke($"Stub build failed ({detail}); falling back to ToolDisc.exe copy.");
                        return null;
                    }

                    File.Move(tempExePath, stubPath, overwrite: true);
                    log?.Invoke($"Compiled lightweight dummy stub ({new FileInfo(stubPath).Length / 1024.0:F1} KB).");
                    return stubPath;
                }
                finally
                {
                    try { if (File.Exists(tempCsPath)) File.Delete(tempCsPath); } catch { }
                    try { if (File.Exists(tempExePath)) File.Delete(tempExePath); } catch { }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"Stub build error ({ex.Message}); falling back to ToolDisc.exe copy.");
                return null;
            }
        }
    }

    // Strict C# 5 syntax for Windows built-in .NET Framework 4.x csc.exe.
    private const string DummyStubCSharp5Source = """
using System;
using System.Runtime.InteropServices;

internal static class DummyStub
{
    private const uint SynchronizeAccess = 0x00100000;
    private const uint WaitTimeout = 0x00000102;
    private const uint WsOverlappedWindow = 0x00CF0000;
    private const int CwUseDefault = unchecked((int)0x80000000);
    private const int SwShowMinNoActive = 7;
    private const uint WmDestroy = 0x0002;
    private const uint WmTimer = 0x0113;
    private const uint WatchdogTimerId = 1;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public PointStruct pt;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    private static IntPtr _parentHandle = IntPtr.Zero;
    private static WndProcDelegate _wndProc;

    private static IntPtr WndProc(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (msg == WmTimer)
        {
            if (_parentHandle != IntPtr.Zero && WaitForSingleObject(_parentHandle, 0) != WaitTimeout)
            {
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }
        if (msg == WmDestroy)
        {
            KillTimer(hwnd, (UIntPtr)WatchdogTimerId);
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        int parentPid = 0;
        if (args.Length < 2 ||
            !string.Equals(args[0], "--dummy-game", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(args[1], out parentPid))
        {
            return;
        }

        string gameTitle = args.Length >= 3 ? args[2] : "Discord Game";
        _parentHandle = OpenProcess(SynchronizeAccess, false, (uint)parentPid);
        IntPtr hInstance = GetModuleHandleW(null);
        const string className = "ToolDiscDummyHost";

        _wndProc = new WndProcDelegate(WndProc);

        WndClassEx wc = new WndClassEx();
        wc.cbSize = (uint)Marshal.SizeOf(typeof(WndClassEx));
        wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc);
        wc.hInstance = hInstance;
        wc.lpszClassName = className;
        RegisterClassExW(ref wc);

        IntPtr hwnd = CreateWindowExW(
            0,
            className,
            gameTitle,
            WsOverlappedWindow,
            CwUseDefault,
            CwUseDefault,
            320,
            100,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            if (_parentHandle != IntPtr.Zero)
            {
                CloseHandle(_parentHandle);
            }
            return;
        }

        ShowWindow(hwnd, SwShowMinNoActive);
        SetTimer(hwnd, (UIntPtr)WatchdogTimerId, 2000, IntPtr.Zero);

        try
        {
            GC.Collect();
            EmptyWorkingSet(GetCurrentProcess());
        }
        catch
        {
        }

        Msg msg;
        while (GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        GC.KeepAlive(_wndProc);
        if (_parentHandle != IntPtr.Zero)
        {
            CloseHandle(_parentHandle);
        }
    }
}
""";

    private static DummyGameSession LaunchDummyGameProcess(
        string applicationId,
        string gameTitle,
        string relativeExePath,
        Action<string>? log = null)
    {
        string safeAppId = new string(applicationId.Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrEmpty(safeAppId))
        {
            safeAppId = "game";
        }

        string dummyRootBase = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToolDisc",
            "DummyGames");
        CleanupStaleDummyDirectories(dummyRootBase);

        string appRootDir = Path.Combine(
            dummyRootBase,
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            safeAppId);

        string targetExePath = Path.Combine(appRootDir, relativeExePath);
        string targetDir = Path.GetDirectoryName(targetExePath)
            ?? throw new InvalidOperationException("Invalid target executable path.");

        Directory.CreateDirectory(targetDir);

        string? stubExePath = EnsureLightweightDummyStub(log);
        if (!string.IsNullOrEmpty(stubExePath))
        {
            File.Copy(stubExePath, targetExePath, overwrite: true);
        }
        else
        {
            string templateExePath = ResolveTemplateExecutablePath();
            string templateDir = Path.GetDirectoryName(templateExePath)
                ?? throw new InvalidOperationException("Cannot determine ToolDisc.exe directory.");

            File.Copy(templateExePath, targetExePath, overwrite: true);

            // Copy runtime companions when running framework-dependent builds
            string templateDll = Path.Combine(templateDir, "ToolDisc.dll");
            if (File.Exists(templateDll))
            {
                string[] companionFiles =
                [
                    "ToolDisc.dll",
                    "ToolDisc.deps.json",
                    "ToolDisc.runtimeconfig.json"
                ];

                foreach (string fileName in companionFiles)
                {
                    string src = Path.Combine(templateDir, fileName);
                    if (File.Exists(src))
                    {
                        File.Copy(src, Path.Combine(targetDir, fileName), overwrite: true);
                    }
                }
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = targetExePath,
            WorkingDirectory = targetDir,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        psi.ArgumentList.Add(Program.DummyGameArg);
        psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(gameTitle);

        Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start dummy process at {targetExePath}.");

        return new DummyGameSession(proc, targetExePath, appRootDir);
    }

    private static void CleanupStaleDummyDirectories(string dummyRootBase)
    {
        if (!Directory.Exists(dummyRootBase))
            return;

        try
        {
            foreach (string dir in Directory.GetDirectories(dummyRootBase))
            {
                string folderName = Path.GetFileName(dir);
                if (!int.TryParse(folderName, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
                    continue;

                if (pid == Environment.ProcessId)
                    continue;

                bool alive;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    alive = !p.HasExited;
                }
                catch
                {
                    alive = false;
                }

                if (!alive)
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static string ResolveTemplateExecutablePath()
    {
        string appDirExe = Path.Combine(AppContext.BaseDirectory, "ToolDisc.exe");
        if (File.Exists(appDirExe))
            return appDirExe;

        string? currentProcExe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(currentProcExe) &&
            File.Exists(currentProcExe) &&
            !string.Equals(Path.GetFileName(currentProcExe), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return currentProcExe;
        }

        throw new FileNotFoundException(
            "ToolDisc.exe not found for dummy game process.",
            appDirExe);
    }

    private sealed class DummyGameSession : IDisposable
    {
        private readonly Process _process;
        private readonly string _cleanupRootDir;
        private bool _disposed;

        public string ExePath { get; }
        public int ProcessId => _process.Id;
        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch
                {
                    return true;
                }
            }
        }

        public DummyGameSession(Process process, string exePath, string cleanupRootDir)
        {
            _process = process;
            ExePath = exePath;
            _cleanupRootDir = cleanupRootDir;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(3000);
                }
            }
            catch
            {
            }
            finally
            {
                _process.Dispose();
            }

            TryDeleteDirectory(_cleanupRootDir);
        }

        private static void TryDeleteDirectory(string path)
        {
            if (!Directory.Exists(path))
                return;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                    return;
                }
                catch
                {
                    Thread.Sleep(150);
                }
            }
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendApiWithRateLimitAsync(
        HttpClient httpClient,
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken,
        bool allowAgeGated403Skip = false)
    {
        int rateLimitAttempts = 0;
        int transientAttempts = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HttpResponseMessage response;
            string body;
            try
            {
                using HttpRequestMessage request = requestFactory();
                response = await httpClient.SendAsync(request, cancellationToken);
                body = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (transientAttempts < MaxTransientRetries)
            {
                transientAttempts++;
                int backoffMs = Random.Shared.Next(4000, 8001);
                Log($"Temporary network error ({ex.Message}). Retry {transientAttempts}/{MaxTransientRetries} in {backoffMs / 1000.0:F1}s...");
                await Task.Delay(backoffMs, cancellationToken);
                continue;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized ||
                    response.StatusCode == HttpStatusCode.Forbidden)
                {
                    if (allowAgeGated403Skip && IsAgeGatedQuestError(response.StatusCode, body))
                    {
                        return (response.StatusCode, body);
                    }

                    throw new DiscordAuthException(
                        response.StatusCode,
                        $"Access denied: {TruncateForLog(body)}");
                }

                if (response.StatusCode == (HttpStatusCode)429)
                {
                    rateLimitAttempts++;
                    if (rateLimitAttempts > MaxRateLimitRetries)
                    {
                        return (response.StatusCode, body);
                    }

                    double retryAfterSec = ParseRetryAfterSeconds(response, body);
                    double totalWaitSec = retryAfterSec + 3.0;
                    Log($"[HTTP 429] retry_after={retryAfterSec:F2}s. Waiting {totalWaitSec:F2}s ({rateLimitAttempts}/{MaxRateLimitRetries})...");
                    await Task.Delay(TimeSpan.FromSeconds(totalWaitSec), cancellationToken);
                    continue;
                }

                if ((int)response.StatusCode >= 500 && transientAttempts < MaxTransientRetries)
                {
                    transientAttempts++;
                    int backoffMs = Random.Shared.Next(4000, 8001);
                    Log($"HTTP {(int)response.StatusCode}. Retry {transientAttempts}/{MaxTransientRetries} in {backoffMs / 1000.0:F1}s...");
                    await Task.Delay(backoffMs, cancellationToken);
                    continue;
                }

                return (response.StatusCode, body);
            }
        }
    }

    public static double ParseRetryAfterSeconds(HttpResponseMessage? response, string body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("retry_after", out JsonElement retryProp))
                {
                    if (retryProp.ValueKind == JsonValueKind.Number && retryProp.TryGetDouble(out double numVal))
                    {
                        return Math.Max(0.0, numVal);
                    }

                    if (retryProp.ValueKind == JsonValueKind.String &&
                        double.TryParse(retryProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double strVal))
                    {
                        return Math.Max(0.0, strVal);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        if (response?.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            return Math.Max(0.0, delta.TotalSeconds);
        }

        if (response?.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
        {
            return Math.Max(0.0, (retryDate - DateTimeOffset.UtcNow).TotalSeconds);
        }

        return 10.0;
    }

    private static HttpRequestMessage CreateBrowserAssetRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        req.Headers.TryAddWithoutValidation("Sec-Ch-Ua", ChromeSecChUa);
        req.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", "?0");
        req.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Platform", "\"Windows\"");
        return req;
    }

    private static HttpRequestMessage CreateApiRequest(
        HttpMethod method,
        string url,
        string token,
        string superPropertiesBase64,
        string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Authorization", token);
        req.Headers.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
        req.Headers.TryAddWithoutValidation("X-Super-Properties", superPropertiesBase64);
        req.Headers.TryAddWithoutValidation("Origin", DiscordBaseUrl);
        req.Headers.TryAddWithoutValidation("Referer", $"{DiscordBaseUrl}/quest-home");
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        req.Headers.TryAddWithoutValidation("X-Discord-Locale", "en-US");
        req.Headers.TryAddWithoutValidation("X-Discord-Timezone", SystemTimeZoneIana);
        req.Headers.TryAddWithoutValidation("Sec-Ch-Ua", ChromeSecChUa);
        req.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", "?0");
        req.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Platform", "\"Windows\"");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");

        if (jsonBody is not null)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(jsonBody));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Content = content;
        }

        return req;
    }

    private static bool TryExtractSupportedTask(
        JsonElement config,
        bool includeGameQuests,
        out QuestKind kind,
        out string taskType,
        out int targetSeconds,
        out string? taskApplicationId)
    {
        kind = QuestKind.Video;
        taskType = string.Empty;
        targetSeconds = 0;
        taskApplicationId = null;

        string[] configKeys = ["task_config_v2", "task_config"];
        string[] videoTasks = ["WATCH_VIDEO", "WATCH_VIDEO_ON_MOBILE"];
        string[] gameTasks = ["PLAY_ON_DESKTOP", "PLAY_ON_DESKTOP_V2"];

        // Prefer video tasks first (safer when a quest offers both video and play)
        foreach (string configKey in configKeys)
        {
            if (TryFindTaskInConfig(config, configKey, videoTasks, out taskType, out targetSeconds, out taskApplicationId))
            {
                kind = QuestKind.Video;
                return true;
            }
        }

        if (includeGameQuests)
        {
            foreach (string configKey in configKeys)
            {
                if (TryFindTaskInConfig(config, configKey, gameTasks, out taskType, out targetSeconds, out taskApplicationId))
                {
                    kind = QuestKind.DesktopGame;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryFindTaskInConfig(
        JsonElement config,
        string configKey,
        string[] candidateTaskNames,
        out string taskType,
        out int targetSeconds,
        out string? taskApplicationId)
    {
        taskType = string.Empty;
        targetSeconds = 0;
        taskApplicationId = null;

        if (!config.TryGetProperty(configKey, out JsonElement taskConfig) ||
            taskConfig.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        JsonElement tasksContainer = taskConfig;
        if (taskConfig.TryGetProperty("tasks", out JsonElement tasksProp) &&
            tasksProp.ValueKind == JsonValueKind.Object)
        {
            tasksContainer = tasksProp;
        }

        foreach (string candidateTask in candidateTaskNames)
        {
            if (!tasksContainer.TryGetProperty(candidateTask, out JsonElement taskObj) ||
                taskObj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (TryGetIntLike(taskObj, "target", out int target) && target > 0)
            {
                taskType = candidateTask;
                targetSeconds = target;
                taskApplicationId = ExtractFirstApplicationIdFromTask(taskObj);
                return true;
            }
        }

        return false;
    }

    private static string? ExtractFirstApplicationIdFromTask(JsonElement taskObj)
    {
        if (taskObj.TryGetProperty("applications", out JsonElement appsProp) &&
            appsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in appsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    string? id = GetStringOrNull(item, "id");
                    if (!string.IsNullOrWhiteSpace(id))
                        return id;
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    string? id = item.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                        return id;
                }
            }
        }

        return null;
    }

    private static string? ExtractApplicationId(JsonElement config)
    {
        if (config.TryGetProperty("application", out JsonElement app) &&
            app.ValueKind == JsonValueKind.Object)
        {
            string? id = GetStringOrNull(app, "id");
            if (!string.IsNullOrWhiteSpace(id))
                return id;
        }

        return GetStringOrNull(config, "application_id");
    }

    private static bool IsAgeGatedQuestError(HttpStatusCode statusCode, string body)
    {
        if (statusCode != HttpStatusCode.Forbidden || string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("code", out JsonElement codeProp) &&
                codeProp.ValueKind == JsonValueKind.Number &&
                codeProp.TryGetInt32(out int code) &&
                code == 50165)
            {
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private static string? ExtractEmbeddedExecutablePath(JsonElement config)
    {
        if (config.TryGetProperty("application", out JsonElement app) &&
            app.ValueKind == JsonValueKind.Object &&
            app.TryGetProperty("executables", out JsonElement executables) &&
            executables.ValueKind == JsonValueKind.Array)
        {
            return SelectBestWindowsExecutablePath(executables);
        }

        return null;
    }

    private static string? ExtractApplicationName(JsonElement config)
    {
        if (config.TryGetProperty("application", out JsonElement app) &&
            app.ValueKind == JsonValueKind.Object)
        {
            string? name = GetStringOrNull(app, "name");
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }

        if (config.TryGetProperty("messages", out JsonElement messages) &&
            messages.ValueKind == JsonValueKind.Object)
        {
            return GetStringOrNull(messages, "game_title");
        }

        return null;
    }

    private static double ExtractProgressSeconds(JsonElement userStatus, string taskType)
    {
        if (userStatus.TryGetProperty("progress", out JsonElement progressProp) &&
            progressProp.ValueKind == JsonValueKind.Object)
        {
            string[] candidates = [taskType, "WATCH_VIDEO", "WATCH_VIDEO_ON_MOBILE", "PLAY_ON_DESKTOP", "PLAY_ON_DESKTOP_V2"];
            foreach (string key in candidates)
            {
                if (!progressProp.TryGetProperty(key, out JsonElement entry))
                    continue;

                if (entry.ValueKind == JsonValueKind.Number && entry.TryGetDouble(out double directVal))
                    return directVal;

                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("value", out JsonElement valProp) &&
                    valProp.ValueKind == JsonValueKind.Number &&
                    valProp.TryGetDouble(out double nestedVal))
                {
                    return nestedVal;
                }
            }
        }

        if (userStatus.TryGetProperty("stream_progress_seconds", out JsonElement legacyProp) &&
            legacyProp.ValueKind == JsonValueKind.Number &&
            legacyProp.TryGetDouble(out double legacyVal))
        {
            return legacyVal;
        }

        return 0.0;
    }

    private static bool TryParseUserStatusFromBody(
        string jsonBody,
        string taskType,
        out double progressSeconds,
        out bool isCompleted)
    {
        progressSeconds = 0.0;
        isCompleted = false;

        if (string.IsNullOrWhiteSpace(jsonBody))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            isCompleted = HasNonNullValue(root, "completed_at");
            progressSeconds = ExtractProgressSeconds(root, taskType);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool CheckTaskCompleted(string jsonBody, string taskType)
    {
        if (string.IsNullOrWhiteSpace(jsonBody))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (HasNonNullValue(root, "completed_at"))
                return true;

            if (root.TryGetProperty("progress", out JsonElement progressProp) &&
                progressProp.ValueKind == JsonValueKind.Object &&
                progressProp.TryGetProperty(taskType, out JsonElement taskProgress) &&
                taskProgress.ValueKind == JsonValueKind.Object &&
                HasNonNullValue(taskProgress, "completed_at"))
            {
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ExtractQuestName(JsonElement config, string fallbackId)
    {
        if (config.TryGetProperty("messages", out JsonElement messages) &&
            messages.ValueKind == JsonValueKind.Object)
        {
            string? name = GetStringOrNull(messages, "quest_name") ?? GetStringOrNull(messages, "game_title");
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }

        if (config.TryGetProperty("application", out JsonElement app) &&
            app.ValueKind == JsonValueKind.Object)
        {
            string? appName = GetStringOrNull(app, "name");
            if (!string.IsNullOrWhiteSpace(appName))
                return appName;
        }

        return $"Quest {fallbackId}";
    }

    private static string? GetStringOrNull(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static bool IsTrue(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;
    }

    private static bool HasNonNullValue(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
            return false;

        return prop.ValueKind switch
        {
            JsonValueKind.Null => false,
            JsonValueKind.Undefined => false,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(prop.GetString()),
            _ => true
        };
    }

    private static bool TryGetIntLike(JsonElement obj, string propertyName, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
            return false;

        if (prop.TryGetInt32(out value))
            return true;

        if (prop.TryGetDouble(out double d))
        {
            value = (int)Math.Ceiling(d);
            return true;
        }

        return false;
    }

    private static string TruncateForLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "(empty)";

        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= 240 ? singleLine : singleLine[..240] + "...";
    }
}
