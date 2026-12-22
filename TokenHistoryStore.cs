using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ToolDisc;

public sealed record TokenHistoryEntry(
    string Id,
    string AccountName,
    string MaskedToken,
    DateTimeOffset LastUsedAt,
    string ProtectedTokenBase64)
{
    public string DisplayText =>
        $"{AccountName} - {MaskedToken} ({LastUsedAt.ToLocalTime():dd/MM HH:mm})";

    public override string ToString() => DisplayText;
}

/// <summary>
/// Persists recently verified Discord tokens in %LocalAppData%\ToolDisc\token_history.json
/// encrypted with Windows DPAPI (CurrentUser scope) using native crypt32.dll P/Invoke (no NuGet).
/// </summary>
public sealed class TokenHistoryStore
{
    private const int MaxEntries = 20;
    private const uint CryptProtectUiForbidden = 0x1;

    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("ToolDisc.TokenHistory.v1");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;

    public string FilePath => _filePath;

    public TokenHistoryStore(string? customFilePath = null)
    {
        _filePath = customFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToolDisc",
            "token_history.json");
    }

    public List<TokenHistoryEntry> Load()
    {
        if (!File.Exists(_filePath))
            return [];

        try
        {
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            List<TokenHistoryEntry>? entries = JsonSerializer.Deserialize<List<TokenHistoryEntry>>(json);
            if (entries is null || entries.Count == 0)
                return [];

            return entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Id) && !string.IsNullOrWhiteSpace(e.ProtectedTokenBase64))
                .OrderByDescending(e => e.LastUsedAt)
                .Take(MaxEntries)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public List<TokenHistoryEntry> SaveOrUpdate(string rawToken, string accountName)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return Load();

        string cleanToken = rawToken.Trim().Trim('"');
        string id = ComputeTokenFingerprint(cleanToken);
        string safeAccount = string.IsNullOrWhiteSpace(accountName) ? "Unknown Account" : accountName.Trim();
        string masked = MaskToken(cleanToken);
        string encrypted = ProtectString(cleanToken);

        List<TokenHistoryEntry> entries = Load();
        entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        entries.Insert(0, new TokenHistoryEntry(
            id,
            safeAccount,
            masked,
            DateTimeOffset.UtcNow,
            encrypted));

        if (entries.Count > MaxEntries)
        {
            entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
        }

        WriteEntries(entries);
        return entries;
    }

    public List<TokenHistoryEntry> Remove(string entryId)
    {
        List<TokenHistoryEntry> entries = Load();
        entries.RemoveAll(e => string.Equals(e.Id, entryId, StringComparison.OrdinalIgnoreCase));
        WriteEntries(entries);
        return entries;
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
        catch
        {
        }
    }

    public string? TryUnprotect(TokenHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProtectedTokenBase64))
            return null;

        try
        {
            return UnprotectString(entry.ProtectedTokenBase64);
        }
        catch
        {
            return null;
        }
    }

    private void WriteEntries(List<TokenHistoryEntry> entries)
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(entries, JsonOptions);
        string tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public static string ComputeTokenFingerprint(string token)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    public static string MaskToken(string token)
    {
        if (token.Length <= 16)
            return "********";

        return $"{token[..4]}...{token[^4..]}";
    }

    private static string ProtectString(string plainText)
    {
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            byte[] protectedBytes = CryptProtect(plainBytes, EntropyBytes);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static string UnprotectString(string base64Cipher)
    {
        byte[] cipherBytes = Convert.FromBase64String(base64Cipher);
        byte[] plainBytes = CryptUnprotect(cipherBytes, EntropyBytes);
        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static byte[] CryptProtect(byte[] plainBytes, byte[] entropy)
    {
        DataBlob dataIn = AllocBlob(plainBytes);
        DataBlob entropyBlob = AllocBlob(entropy);
        DataBlob dataOut = default;

        try
        {
            if (!CryptProtectData(ref dataIn, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out dataOut))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            return CopyBlob(dataOut);
        }
        finally
        {
            FreeAndZeroBlob(ref dataIn);
            FreeAndZeroBlob(ref entropyBlob);
            if (dataOut.pbData != IntPtr.Zero)
            {
                LocalFree(dataOut.pbData);
            }
        }
    }

    private static byte[] CryptUnprotect(byte[] cipherBytes, byte[] entropy)
    {
        DataBlob dataIn = AllocBlob(cipherBytes);
        DataBlob entropyBlob = AllocBlob(entropy);
        DataBlob dataOut = default;

        try
        {
            if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out dataOut))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            return CopyBlob(dataOut);
        }
        finally
        {
            FreeAndZeroBlob(ref dataIn);
            FreeAndZeroBlob(ref entropyBlob);
            if (dataOut.pbData != IntPtr.Zero)
            {
                LocalFree(dataOut.pbData);
            }
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        if (bytes.Length == 0)
            return default;

        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static byte[] CopyBlob(DataBlob blob)
    {
        if (blob.cbData <= 0 || blob.pbData == IntPtr.Zero)
            return [];

        byte[] result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, blob.cbData);
        return result;
    }

    private static void FreeAndZeroBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            for (int i = 0; i < blob.cbData; i++)
            {
                Marshal.WriteByte(blob.pbData, i, 0);
            }
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
