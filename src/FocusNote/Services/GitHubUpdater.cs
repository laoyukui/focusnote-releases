using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FocusNote.Services;

/// <summary>从更新源读到的一次可升级信息。</summary>
public sealed record UpdateInfo(
    string Version, string Tag, string Notes,
    string AssetName, string DownloadUrl, long Size, string Sha256 = "");

/// <summary>
/// 在线更新（1.2.0 起，1.2.1 加静态清单）：软件启动时静默读一次更新源，发现新版本就提示。
///
/// <para>支持两种源，先命中先用：
/// ① **静态清单**（国内推荐）：update-config.json 的 manifestUrl 指向一个 JSON 文件，
///    可以放在腾讯云 COS / 阿里云 OSS / 任意能直链的静态空间。清单格式见
///    <see cref="ParseManifest"/>。换托管只改这一个网址，不用重新编译。
/// ② **GitHub Releases**：填 repo（owner/repo），走 GitHub 官方 API。</para>
///
/// <para>两者都没配时直接返回「没有更新」，不联网、不弹窗、不影响离线使用。</para>
/// </summary>
public static class GitHubUpdater
{
    /// <summary>默认更新仓库；安装目录里的 update-config.json 可以覆盖它。</summary>
    public const string DefaultRepo = "laoyukui/focusnote-releases";

    private const string ConfigFile = "update-config.json";
    private static readonly HttpClient ApiClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private const int DownloadConnections = 4;
    private const int DownloadBlockSize = 2 * 1024 * 1024;

    private static (string Manifest, string Repo) ReadConfig()
    {
        var manifest = Environment.GetEnvironmentVariable("FOCUSNOTE_UPDATE_URL") ?? "";
        var repo = Environment.GetEnvironmentVariable("FOCUSNOTE_UPDATE_REPO") ?? "";

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, ConfigFile);
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (string.IsNullOrWhiteSpace(manifest)
                    && doc.RootElement.TryGetProperty("manifestUrl", out var m)
                    && m.ValueKind == JsonValueKind.String)
                    manifest = m.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(repo)
                    && doc.RootElement.TryGetProperty("repo", out var r)
                    && r.ValueKind == JsonValueKind.String)
                    repo = r.GetString() ?? "";
            }
        }
        catch { /* 配置文件坏了就退回编译期常量，绝不让设置文件挡住启动 */ }

        return (manifest.Trim(), repo.Trim());
    }

    /// <summary>静态清单地址（腾讯云 COS / 阿里云 OSS / 任意直链），空表示没配。</summary>
    public static string ManifestUrl => ReadConfig().Manifest;

    /// <summary>当前生效的 owner/repo（静态清单没配时才会用到）。</summary>
    public static string Repo
    {
        get
        {
            var repo = ReadConfig().Repo;
            return string.IsNullOrWhiteSpace(repo) ? DefaultRepo : repo;
        }
    }

    /// <summary>至少要配一种源才去联网。</summary>
    public static bool IsConfigured =>
        !Packaging.IsPackaged
        && (IsHttpsUrl(ManifestUrl)
            || (Regex.IsMatch(Repo, @"^[^/\s]+/[^/\s]+$")
                && !Repo.Contains("YOUR_GITHUB_NAME", StringComparison.OrdinalIgnoreCase)));

    /// <summary>当前用的是哪种源，给自检和设置页说明用。</summary>
    public static string SourceName =>
        IsHttpsUrl(ManifestUrl) ? "静态清单" : "GitHub";

    /// <summary>更新源只接受 HTTPS：http 清单/下载地址可被中间人替换安装包。</summary>
    private static bool IsHttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static bool IsSha256(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Regex.IsMatch(value.Trim(), "^[0-9A-Fa-f]{64}$");

    /// <summary>本程序集的版本，和设置页「关于」显示的是同一个。</summary>
    public static Version CurrentVersion =>
        typeof(FocusNote.App).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>
    /// 查一次最新版。没配仓库 / 没有比本机新的 Release / 网络失败，都返回 null
    /// —— 调用方不需要区分这些情况，静默失败就是正确行为。
    /// <paramref name="apiUrl"/> 仅给自检注入本地地址用。</summary>
    public static async Task<UpdateInfo?> CheckAsync(
        string? apiUrl = null, CancellationToken ct = default)
    {
        // 商店版由 Microsoft Store 负责更新，绝不从 GitHub / 自建清单拉安装包
        if (Packaging.IsPackaged) return null;

        var manifest = apiUrl ?? ManifestUrl;
        var github = string.IsNullOrWhiteSpace(manifest);
        if (github && !IsConfigured) return null;

        var url = manifest.Length > 0
            ? manifest
            : $"https://api.github.com/repos/{Repo}/releases/latest";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("FocusNote-Updater/1.2");
            req.Headers.Accept.ParseAdd("application/json");

            using var resp = await ApiClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            return github ? ParseLatest(json, CurrentVersion) : ParseManifest(json, CurrentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解析静态更新清单。格式（所有字段都是字符串，size 是数字）：
    /// <code>
    /// { "version": "1.2.1",
    ///   "url": "https://xxx.cos.myqcloud.com/焦点笔记-Setup-1.2.1.exe",
    ///   "notes": "这版改了什么",
    ///   "size": 91000000,
    ///   "sha256": "必填，下载完必须校验通过才会启动安装包" }
    /// </code>
    /// 拆成纯函数，自检喂本地 JSON 就能验证，不用真联网。
    /// </summary>
    internal static UpdateInfo? ParseManifest(string json, Version current)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";

            var versionText = Str("version");
            var incoming = ExtractVersion(versionText);
            if (incoming is null || incoming <= current) return null;

            var url = Str("url");
            if (!IsHttpsUrl(url)) return null;

            var size = root.TryGetProperty("size", out var s) && s.TryGetInt64(out var l) ? l : 0;
            var notes = Str("notes").Replace("\\n", "\n").Replace("\r\n", "\n").Trim();
            if (notes.Length > 1200) notes = notes[..1200] + "\n…";

            var name = Str("name");
            if (name.Length == 0) name = url.Split('/').Last();

            return new UpdateInfo(incoming.ToString(), versionText, notes, name, url, size, Str("sha256"));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// 解析 GitHub 的 release JSON。拆成纯函数是为了自检不用真联网：
    /// 喂一段本地 JSON 就能验证版本比较、安装包挑选和说明截断。
    /// </summary>
    internal static UpdateInfo? ParseLatest(string json, Version current)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? "" : "";
            var incoming = ExtractVersion(tag);
            if (incoming is null || incoming <= current) return null;

            string url = "", name = "";
            string sha256 = "";
            long size = 0;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // 优先带 setup 的安装包，其次随便一个 .exe；.msix / .zip 不碰（这套更新只装 Inno 包）
                (int Rank, UpdateInfo Info)? best = null;
                foreach (var a in assets.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var n = a.TryGetProperty("name", out var nv) && nv.ValueKind == JsonValueKind.String
                        ? nv.GetString() ?? "" : "";
                    if (!n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    var u = a.TryGetProperty("browser_download_url", out var uv) && uv.ValueKind == JsonValueKind.String
                        ? uv.GetString() ?? "" : "";
                    if (!IsHttpsUrl(u)) continue;

                    var sz = a.TryGetProperty("size", out var sv) && sv.TryGetInt64(out var l) ? l : 0;
                    var rank = n.Contains("setup", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                    if (best is null || rank > best.Value.Rank)
                        best = (rank, new UpdateInfo(incoming.ToString(), tag, "", n, u, sz,
                            DigestSha256(a)));
                }

                if (best is not null)
                {
                    name = best.Value.Info.AssetName;
                    url = best.Value.Info.DownloadUrl;
                    size = best.Value.Info.Size;
                    sha256 = best.Value.Info.Sha256;
                }
            }

            // 没有 .exe 附件的 Release 不能装，当成没更新
            if (url.Length == 0) return null;

            var body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
                ? b.GetString() ?? "" : "";
            body = body.Replace("\r\n", "\n").Trim();
            if (body.Length > 1200) body = body[..1200] + "\n…（更多说明见 GitHub Release 页面）";

            return new UpdateInfo(incoming.ToString(), tag, body, name, url, size,
                sha256);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>从 tag 里抠出三段版本号，支持 v1.2.0 / 1.2 / release-1.2.0 这些写法。</summary>
    private static Version? ExtractVersion(string tag)
    {
        var m = Regex.Match(tag ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        var build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        return new Version(major, minor, build);
    }

    /// <summary>下载安装包到临时目录，边下边报进度；大小不符直接判失败，不拿半截文件去装。</summary>
    public static async Task<string> DownloadAsync(
        UpdateInfo info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (Packaging.IsPackaged)
            throw new InvalidOperationException("商店版由 Microsoft Store 自动更新，不能使用内置更新器。");

        // 自动执行下载到的 exe 之前必须先确认来源与完整性：
        // 旧逻辑只查 "http" 前缀、sha256 为空就跳过校验，等于服务端/中间人给什么就装什么。
        if (!IsHttpsUrl(info.DownloadUrl))
            throw new InvalidOperationException("更新包地址不是 HTTPS，已拒绝下载。");
        if (!IsSha256(info.Sha256))
            throw new InvalidOperationException("更新清单缺少有效的 SHA256，已拒绝自动安装。");

        var safe = Regex.Replace(info.Version, @"[^\d.]", "_");
        var target = Path.Combine(Path.GetTempPath(), $"FocusNote-Update-{safe}.exe");
        if (File.Exists(target)) File.Delete(target);

        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        // GitHub 的单连接在部分地区很慢；Release 资产支持 Range，先用 4 个分段
        // 并行下载，下载速度通常能提升几倍。服务器不支持 Range 时自动退回单连接。
        var total = info.Size;
        var parallel = false;
        if (total >= DownloadBlockSize)
        {
            try
            {
                var probed = await ProbeRangeAsync(client, info.DownloadUrl, ct);
                if (probed is > 0)
                {
                    total = probed.Value;
                    parallel = total >= DownloadBlockSize;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                parallel = false;
            }
        }

        if (parallel)
        {
            try
            {
                await DownloadParallelAsync(client, info.DownloadUrl, target, total, progress, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                InkProbe.Log($"UPDATE-DOWNLOAD 并行失败，改单连接：{ex.GetType().Name} {ex.Message}");
                try { if (File.Exists(target)) File.Delete(target); } catch { }
                await DownloadSingleAsync(client, info.DownloadUrl, target, info.Size, progress, ct);
            }
        }
        else
        {
            await DownloadSingleAsync(client, info.DownloadUrl, target, info.Size, progress, ct);
        }

        var actual = new FileInfo(target).Length;
        if (info.Size > 0 && actual != info.Size)
            throw new IOException($"下载不完整：期望 {info.Size} 字节，实际 {actual} 字节");

        using var sha = SHA256.Create();
        await using var fs = File.OpenRead(target);
        var hash = Convert.ToHexString(await sha.ComputeHashAsync(fs));
        if (!string.Equals(hash, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new IOException($"安装包校验失败（SHA256 不符），已放弃安装。文件保留在 {target} 供排查。");

        return target;
    }

    private static async Task<long?> ProbeRangeAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(0, 0);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode != HttpStatusCode.PartialContent) return null;
        return resp.Content.Headers.ContentRange?.Length;
    }

    private static async Task DownloadSingleAsync(
        HttpClient client, string url, string target, long expectedSize,
        IProgress<double>? progress, CancellationToken ct)
    {
        using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? expectedSize;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(
            target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);

        var buf = new byte[81920];
        long done = 0;
        while (true)
        {
            var n = await src.ReadAsync(buf, ct);
            if (n == 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (total > 0) progress?.Report(Math.Clamp((double)done / total, 0, 1));
        }
    }

    private static async Task DownloadParallelAsync(
        HttpClient client, string url, string target, long total,
        IProgress<double>? progress, CancellationToken ct)
    {
        var blockCount = (int)((total + DownloadBlockSize - 1) / DownloadBlockSize);
        var workerCount = Math.Min(DownloadConnections, blockCount);

        using (var seed = new FileStream(
                   target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            seed.SetLength(total);

        using var handle = File.OpenHandle(
            target, FileMode.Open, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        var nextBlock = -1;
        long doneBytes = 0;

        async Task WorkerAsync()
        {
            while (true)
            {
                var index = Interlocked.Increment(ref nextBlock);
                if (index >= blockCount) return;

                var start = (long)index * DownloadBlockSize;
                var length = (int)Math.Min(DownloadBlockSize, total - start);
                var end = start + length - 1;

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var resp = await client.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, token);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"更新服务器不支持分段下载（HTTP {(int)resp.StatusCode}）。");

                var range = resp.Content.Headers.ContentRange;
                if (range?.From != start || range.To != end
                    || (range.Length is { } len && len != total))
                    throw new IOException("更新服务器返回的分段范围不正确。");

                var buffer = new byte[length];
                var offset = 0;
                await using var stream = await resp.Content.ReadAsStreamAsync(token);
                while (offset < length)
                {
                    var n = await stream.ReadAsync(
                        buffer.AsMemory(offset, length - offset), token);
                    if (n == 0) throw new IOException("更新下载中断，请重试。");
                    offset += n;
                }

                await RandomAccess.WriteAsync(
                    handle, buffer.AsMemory(0, length), start, token);
                var done = Interlocked.Add(ref doneBytes, length);
                if (total > 0) progress?.Report(Math.Clamp((double)done / total, 0, 1));
            }
        }

        var workers = Enumerable.Range(0, workerCount).Select(_ => WorkerAsync()).ToArray();
        try
        {
            await Task.WhenAll(workers);
        }
        catch
        {
            linked.Cancel();
            try { await Task.WhenAll(workers); } catch { }
            throw;
        }
    }

    /// <summary>GitHub Release 资产里的 sha256 digest（"sha256:..."）。没有就返回空串。</summary>
    private static string DigestSha256(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String)
            return "";

        var value = digest.GetString() ?? "";
        const string prefix = "sha256:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            value = value[prefix.Length..];

        return IsSha256(value) ? value : "";
    }

    /// <summary>拉起 Inno Setup 安装包。AppId 不变 → 覆盖升级；笔记在 LOCALAPPDATA 不受影响。</summary>
    public static void LaunchInstaller(string path)
    {
        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Arguments = "/CLOSEAPPLICATIONS /RESTARTAPPLICATIONS"
        });
    }
}
