using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ClassBulletinApp;

/// <summary>一次下载进度的快照（给界面显示真百分比，不是转圈）。</summary>
public sealed class UpdateDownloadProgress
{
    /// <summary>已下载字节数。</summary>
    public long BytesRead { get; init; }

    /// <summary>文件总字节数；服务器没给 Content-Length 时为 null。</summary>
    public long? TotalBytes { get; init; }

    /// <summary>百分比 0~100；拿不到总长度时固定为 0。</summary>
    public double Percent => TotalBytes.HasValue && TotalBytes.Value > 0
        ? Math.Min(100.0, BytesRead * 100.0 / TotalBytes.Value)
        : 0;
}

/// <summary>下载结果。一期只下载到本地，不执行安装包。</summary>
public sealed class UpdateDownloadResult
{
    /// <summary>文件是否完整落盘（校验不匹配时为 false）。</summary>
    public bool Ok;

    /// <summary>是否被用户取消。</summary>
    public bool Cancelled;

    /// <summary>SHA256 是否与 Release 里的 SHA256SUMS.txt 一致。</summary>
    public bool Verified;

    /// <summary>给人看的结果说明。</summary>
    public string Message = "";

    /// <summary>落盘后的完整路径（Ok=true 时有效）。</summary>
    public string FilePath = "";
}

/// <summary>
/// 「软件更新」一期的下载器：把 Release 里的安装包流式下载到临时目录，
/// 提供节流后的进度回调，并用同一个 Release 里的 SHA256SUMS.txt 校验。
///
/// <para>★ 不启动安装包、不替换自身文件 —— 那属于二期。正在运行的 exe 不能被覆盖，
/// 免安装版尤其如此；一期只负责"下好 + 告诉用户文件在哪"。</para>
///
/// <para>★ 下载目录刻意放在 %TEMP%，不放 %AppData%\ClassBulletinApp：
/// 后者是数据目录，会被备份 / 导出 / 台账扫描卷进去。</para>
/// </summary>
public static class UpdateDownloader
{
    // HttpClient.Timeout 是"整个请求"的总时限，不是连接超时。57MB 在教室网可能要几分钟，
    // 所以这里放宽；用户主动取消走 CancellationToken。
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd("ClassBulletinApp/" + AppInfo.VersionText); } catch { }
        return c;
    }

    /// <summary>校验清单在同一条 Release 里的下载地址。</summary>
    public static string BuildChecksumUrl(string tag)
        => $"https://gitee.com/{UpdateChecker.RepoOwner}/{UpdateChecker.RepoName}/releases/download/{Uri.EscapeDataString(tag)}/SHA256SUMS.txt";

    /// <summary>下载文件所在目录：%TEMP%\cbapp-update\&lt;tag&gt;。</summary>
    public static string TargetDirectory(string tag)
        => Path.Combine(Path.GetTempPath(), "cbapp-update", SafeName(tag));

    private static string SafeName(string raw)
    {
        string s = (raw ?? "").Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return string.IsNullOrWhiteSpace(s) ? "unknown" : s;
    }

    /// <summary>
    /// 流式下载 + 校验。进度回调约每 250ms 一次（不是每 8KB 一次，避免刷爆 UI 线程）。
    /// </summary>
    public static async Task<UpdateDownloadResult> DownloadAsync(
        string url, string assetName, string tag,
        IProgress<UpdateDownloadProgress> progress, CancellationToken ct)
    {
        string dir = TargetDirectory(tag);
        string target = Path.Combine(dir, SafeName(assetName));
        string part = target + ".part";

        try
        {
            Directory.CreateDirectory(dir);
            TryDelete(part);
            TryDelete(target); // 同名旧文件不再复用：Gitee 不支持断点续传，复核一次最稳
        }
        catch (Exception ex)
        {
            return new UpdateDownloadResult { Message = "无法准备下载目录：" + ex.Message };
        }

        long? total = null;
        try
        {
            progress.Report(new UpdateDownloadProgress { BytesRead = 0, TotalBytes = null });

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            total = resp.Content.Headers.ContentLength;

            using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            // ★ 写入流必须在 File.Move 之前释放：FileShare.None 独占打开的文件在
            // Windows 上无法被 Move（会抛 "文件被另一个进程占用"）。WritePartAsync
            // 内部用显式 using 块，返回时流已释放，之后 .part 才可安全提升为 target。
            // 过去用 using var（方法末才释放），导致进度条走完后 File.Move 必失败。
            long read = await WritePartAsync(src, part, progress, total, ct).ConfigureAwait(false);

            // 目录列表里的大小与实际响应可能不一致（附件被换过），以实际响应为准；
            // 但只要声明了长度，就必须一致，否则视为截断。
            if (total.HasValue && read != total.Value)
            {
                TryDelete(part);
                return new UpdateDownloadResult
                {
                    Message = $"下载不完整（{FormatSize(read)} / {FormatSize(total.Value)}），已删除残件，请重试。"
                };
            }

            File.Move(part, target, true);

            var (found, expected) = await ReadExpectedHashAsync(tag, SafeName(assetName), ct).ConfigureAwait(false);
            if (!found)
            {
                // 校验清单拿不到不代表文件坏了：一期不执行它，保留文件并明确告知"未校验"。
                return new UpdateDownloadResult
                {
                    Ok = true,
                    Verified = false,
                    FilePath = target,
                    Message = $"已下载到 {target}。但未能取得 SHA256SUMS.txt，无法自动校验，请自行核对后再运行安装包。"
                };
            }

            string actual = await ComputeSha256Async(target, ct).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(target);
                return new UpdateDownloadResult
                {
                    Message = "SHA256 校验不通过，文件可能已损坏或被替换，已删除。请重新下载。"
                };
            }

            return new UpdateDownloadResult
            {
                Ok = true,
                Verified = true,
                FilePath = target,
                Message = $"已下载并校验通过：{target}。请点「打开所在文件夹」，退出程序后手动运行安装包。"
            };
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            TryDelete(target);
            return new UpdateDownloadResult { Cancelled = true, Message = "已取消下载。" };
        }
        catch (Exception ex)
        {
            TryDelete(part);
            string why = ex is TaskCanceledException ? "连接超时或下载过慢" : ex.Message;
            return new UpdateDownloadResult { Message = "下载失败：" + why + "。可点「打开发布页」用浏览器下载。" };
        }
    }

    /// <summary>
    /// 把响应流写入 .part 文件，返回实际写入字节数。
    /// <para>★ 关键契约（诊断 r180 离线断言）：方法返回时文件流<b>必须已释放</b>。
    /// 用显式 using 块而非 using var —— 后者要到所在方法结束才释放，调用方的
    /// <c>File.Move(part, target)</c> 会因文件仍被独占而报"文件被另一个进程占用"，
    /// 表现就是进度条走完却提示下载失败。改这里时务必保持"返回前释放"的语义。</para>
    /// </summary>
    internal static async Task<long> WritePartAsync(
        Stream src, string part, IProgress<UpdateDownloadProgress> progress,
        long? total, CancellationToken ct)
    {
        long read = 0;
        using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            var buf = new byte[81920];
            DateTime last = DateTime.UtcNow;
            while (true)
            {
                int n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                if (n == 0) break;
                await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                read += n;

                DateTime now = DateTime.UtcNow;
                if ((now - last).TotalMilliseconds >= 250)
                {
                    progress.Report(new UpdateDownloadProgress { BytesRead = read, TotalBytes = total });
                    last = now;
                }
            }
            await dst.FlushAsync(ct).ConfigureAwait(false);
        } // dst 在此释放，.part 不再被占用
        progress.Report(new UpdateDownloadProgress { BytesRead = read, TotalBytes = total });
        return read;
    }

    /// <summary>取校验清单里对应文件名的哈希。找不到 / 网络失败时 found=false。</summary>
    private static async Task<(bool found, string hash)> ReadExpectedHashAsync(string tag, string fileName, CancellationToken ct)
    {
        try
        {
            string text = await Http.GetStringAsync(BuildChecksumUrl(tag), ct).ConfigureAwait(false);
            string? h = ParseChecksum(text, fileName);
            return (!string.IsNullOrWhiteSpace(h), h ?? "");
        }
        catch
        {
            return (false, "");
        }
    }

    /// <summary>
    /// 解析 SHA256SUMS.txt 的一行（标准格式 "hash *文件名"，也兼容两个空格）。
    /// 公开出来是为了能离线断言，不必真的联网下载 57MB。
    /// </summary>
    public static string? ParseChecksum(string text, string fileName)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(fileName)) return null;

        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length < 66) continue;

            string hash = line.Substring(0, 64);
            if (!IsHex64(hash)) continue;

            // 从第 65 位起是分隔符（' *' 或 '  '）加文件名
            string name = line.Substring(64).Trim().TrimStart('*').Trim();
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase)) return hash;
        }
        return null;
    }

    private static bool IsHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (char c in s)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        return true;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        using var sha = SHA256.Create();
        byte[] hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>给人看的体积：不足 1MB 显示 KB，否则显示 MB。</summary>
    public static string FormatSize(long bytes)
        => bytes >= 1048576 ? (bytes / 1048576.0).ToString("0.0") + " MB"
                            : Math.Max(1, bytes / 1024.0).ToString("0") + " KB";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
