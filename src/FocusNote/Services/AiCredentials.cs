using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FocusNote.Services;

/// <summary>AI 解题用哪家的哪一档模型。字段会整份存到笔记库根目录，字段名就是 json 键名。</summary>
internal sealed class AiSettings
{
    /// <summary>接口根地址。默认 DeepSeek 官方；将来换别家（同为 OpenAI 兼容）只改这一项。</summary>
    public string BaseUrl { get; set; } = "https://api.deepseek.com";

    /// <summary>
    /// 解题模型。默认 flash：它是 DeepSeek 唯一原生读图的档，
    /// 单次约半分钱，普通题目完全够用。
    /// </summary>
    public string Model { get; set; } = "deepseek-flash";

    /// <summary>
    /// 两段式：先用 flash 把题抄成文字，再交给推理更强的模型解题。
    /// 好处是难题正确率高；代价是多一次请求（约 3 倍费用）和多几秒。
    /// </summary>
    public bool TwoStage { get; set; }

    /// <summary>两段式第二段用的模型（只吃文字，不需要视觉能力）。</summary>
    public string ProModel { get; set; } = "deepseek-v4-pro";
}

/// <summary>
/// AI 的 Key 与模型设置（0.9.20）。
///
/// <para>
/// **Key 绝不明文落盘**：用 Windows 的 DPAPI（<c>CryptProtectData</c>，按当前用户加密）
/// 存成 <c>ai-key.bin</c>。换电脑、换 Windows 账号都解不开 —— 这正是我们要的：
/// 别人拷走整个笔记库也拿不到 Key。
/// </para>
///
/// <para>
/// 为什么不用 <c>PasswordVault</c>：它在**无包身份**的安装版里会直接抛异常，
/// 而本项目同时有 Inno 安装版和商店 MSIX 版两种形态。DPAPI 两种形态都可用。
/// </para>
///
/// <para>
/// 模型选择这类不敏感的东西单独存 <c>ai-settings.json</c> 明文，
/// 出问题时能直接打开看配置，不用写解密工具。
/// </para>
/// </summary>
internal static class AiCredentials
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    /// <summary>附加熵：同机器上别的程序即使拿到密文，也没法直接解开。</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FocusNote.AI.Key.v1");

    private static bool _loaded;

    public static AiSettings Settings { get; private set; } = new();

    /// <summary>解密后的 Key，只在内存里留一份。空串表示还没配。</summary>
    public static string ApiKey { get; private set; } = "";

    public static bool HasKey => ApiKey.Length > 0;

    private static string RootDir => NoteLibrary.Current.RootDir;
    private static string SettingsPath => Path.Combine(RootDir, "ai-settings.json");
    private static string KeyPath => Path.Combine(RootDir, "ai-key.bin");

    /// <summary>第一次用到时读盘，之后走内存。启动时不碰，避免拖慢冷启动。</summary>
    public static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;

        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(SettingsPath));
                if (s is not null)
                {
                    if (!string.IsNullOrWhiteSpace(s.BaseUrl)) Settings.BaseUrl = s.BaseUrl.Trim();
                    if (!string.IsNullOrWhiteSpace(s.Model)) Settings.Model = s.Model.Trim();
                    if (!string.IsNullOrWhiteSpace(s.ProModel)) Settings.ProModel = s.ProModel.Trim();
                    Settings.TwoStage = s.TwoStage;
                }
            }
        }
        catch
        {
            // 配置文件坏了就用默认值，别让设置页打不开
        }

        try
        {
            if (File.Exists(KeyPath))
            {
                var plain = Unprotect(File.ReadAllBytes(KeyPath));
                if (!string.IsNullOrWhiteSpace(plain)) ApiKey = plain.Trim();
            }
        }
        catch
        {
            // 换了电脑 / 换了账号解不开很正常，当没配过，引导重新填
            ApiKey = "";
        }
    }

    /// <summary>存 Key（空串等于清除）。</summary>
    public static void SaveKey(string key)
    {
        EnsureLoaded();

        key = (key ?? "").Trim();
        if (key.Length == 0)
        {
            ClearKey();
            return;
        }

        ApiKey = key;

        try
        {
            Directory.CreateDirectory(RootDir);
            File.WriteAllBytes(KeyPath, Protect(key));
        }
        catch (Exception ex)
        {
            // 存不下来也不能让 Key 丢掉（本次会话仍可用），但要留痕
            InkProbe.Log($"AI-KEY save fail {ex.GetType().Name} {ex.Message}");
        }
    }

    public static void ClearKey()
    {
        ApiKey = "";

        try
        {
            if (File.Exists(KeyPath)) File.Delete(KeyPath);
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-KEY clear fail {ex.Message}");
        }
    }

    public static void SaveSettings(AiSettings settings)
    {
        EnsureLoaded();

        Settings = settings;

        try
        {
            Directory.CreateDirectory(RootDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            InkProbe.Log($"AI-SETTINGS save fail {ex.Message}");
        }
    }

    /// <summary>把 Key 变成「sk-••••••abcd」给人看，不泄露中间部分。</summary>
    public static string MaskKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (key.Length <= 8) return new string('•', key.Length);

        var head = key.StartsWith("sk-", StringComparison.Ordinal) ? "sk-" : key[..3];
        return $"{head}••••••{key[^4..]}";
    }

    // ==================== DPAPI ====================

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn, string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy, IntPtr pvReserved,
        IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy, IntPtr pvReserved,
        IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] Protect(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);

        var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, inBlob.pbData, data.Length);

        var entropyBlob = new DATA_BLOB
        {
            cbData = Entropy.Length,
            pbData = Marshal.AllocHGlobal(Entropy.Length)
        };
        Marshal.Copy(Entropy, 0, entropyBlob.pbData, Entropy.Length);

        try
        {
            if (!CryptProtectData(ref inBlob, "FocusNote AI Key", ref entropyBlob,
                    IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                throw new InvalidOperationException($"加密失败（{Marshal.GetLastWin32Error()}）");

            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
            Marshal.FreeHGlobal(entropyBlob.pbData);
        }
    }

    private static string Unprotect(byte[] cipher)
    {
        var inBlob = new DATA_BLOB { cbData = cipher.Length, pbData = Marshal.AllocHGlobal(cipher.Length) };
        Marshal.Copy(cipher, 0, inBlob.pbData, cipher.Length);

        var entropyBlob = new DATA_BLOB
        {
            cbData = Entropy.Length,
            pbData = Marshal.AllocHGlobal(Entropy.Length)
        };
        Marshal.Copy(Entropy, 0, entropyBlob.pbData, Entropy.Length);

        try
        {
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob,
                    IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                throw new InvalidOperationException($"解密失败（{Marshal.GetLastWin32Error()}）");

            try
            {
                var plain = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
            Marshal.FreeHGlobal(entropyBlob.pbData);
        }
    }
}
