using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace ScheduleCore.Seat;

/// <summary>OCR 识别候选（只含文本与坐标，绝不含成绩 / 名单全文上传）。</summary>
public class SeatOcrCandidate
{
    public string Text { get; set; } = "";
    /// <summary>文本框中心 X（像素，原点左上）。</summary>
    public double X { get; set; }
    /// <summary>文本框中心 Y（像素，原点左上）。</summary>
    public double Y { get; set; }
    /// <summary>文本框宽（像素；旧缓存 / 其它来源可为 0）。</summary>
    public double W { get; set; }
    /// <summary>文本框高（像素；用于估计同一排 / 同一列的容差与纠偏）。</summary>
    public double H { get; set; }
    public double Confidence { get; set; }
    public SeatStudent? Student { get; set; }
    /// <summary>high | mid | low | none</summary>
    public string Level { get; set; } = "none";
}

/// <summary>可插拔 OCR 供应商接口；默认不启用，仅应急预填时显式调用。</summary>
public interface ISeatOcrProvider
{
    string Name { get; }
    Task<List<SeatOcrCandidate>> RecognizeAsync(string imagePath, string secretId, string secretKey, string region);
}

/// <summary>管理员按校本地配置的低配额子账号密钥；绝不硬编码进分发包、不随座位包下发。</summary>
public class SeatOcrConfig
{
    public string Provider { get; set; } = "tencent";
    public string SecretId { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public string Region { get; set; } = "ap-guangzhou";
    public bool ConsentAccepted { get; set; }
    public DateTime? ConsentAt { get; set; }
    public int TotalCalls { get; set; }
}

/// <summary>
/// 腾讯云 OCR 应急预填（GeneralBasicOCR）。
/// <para>合规边界：只上传座位表图片，不传名单全文 / 成绩；临时图用完即删；
/// OCR 不自动新建学生，结果按名单做一对一模糊匹配并三档置信度强制人工核对；手写体降级候选提示。</para>
/// </summary>
public class TencentSeatOcrProvider : ISeatOcrProvider
{
    public string Name => "tencent";

    static readonly HttpClient Http = new();

    public async Task<List<SeatOcrCandidate>> RecognizeAsync(string imagePath, string secretId, string secretKey, string region)
    {
        if (!File.Exists(imagePath)) throw new FileNotFoundException("座位表图片不存在", imagePath);
        byte[] image = await File.ReadAllBytesAsync(imagePath);
        var (ok, err, _, items) = await RequestAsync(image, secretId, secretKey, region);
        if (!ok) throw new InvalidOperationException(err);
        return items;
    }

    /// <summary>最小连通 / 鉴权测试：上传 1×1 空白测试图（不含任何学生信息），会消耗 1 次低配额调用。</summary>
    public async Task<(bool Ok, string Message)> TestConnectionAsync(string secretId, string secretKey, string region)
    {
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey))
            return (false, "请先填写 SecretId 和 SecretKey");
        try
        {
            var (ok, err, code, items) = await RequestAsync(BlankPng, secretId, secretKey, region);
            if (ok)
                return (true, $"连接成功：腾讯云 OCR 已响应（返回 {items.Count} 条文本；消耗 1 次低配额调用）");
            // 测试图是 1×1 空白图：鉴权/版本通过后接口通常会返回「图内无文字 / 图片过小」等业务错误，
            // 只要错误码不是鉴权/版本类，就说明密钥与签名已通过，连接成功（仍消耗 1 次调用）。
            if (!string.IsNullOrEmpty(code) && !IsAuthErrorCode(code))
                return (true, $"连接成功：腾讯云 OCR 已通过鉴权（空白测试图返回 {code}，属正常提示；消耗 1 次低配额调用）");
            return (false, err);
        }
        catch (Exception ex) { return (false, "连接失败：" + ex.Message); }
    }

    static bool IsAuthErrorCode(string code) =>
        code.StartsWith("AuthFailure", StringComparison.OrdinalIgnoreCase)
        || code.Equals("InvalidAction", StringComparison.OrdinalIgnoreCase)
        || code.Equals("InvalidVersion", StringComparison.OrdinalIgnoreCase);

    static readonly byte[] BlankPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    async Task<(bool Ok, string Error, string Code, List<SeatOcrCandidate> Items)> RequestAsync(
        byte[] image, string secretId, string secretKey, string region)
    {
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey))
            return (false, "尚未配置腾讯云低配额子账号密钥，请改用「名单点选落位」。", "", new());
        if (string.IsNullOrWhiteSpace(region)) region = "ap-guangzhou";

        string payload = JsonSerializer.Serialize(new { ImageBase64 = Convert.ToBase64String(image) });
        string host = "ocr.tencentcloudapi.com";
        const string service = "ocr";   // TC3 CredentialScope 用产品服务名（不是 tencentcloudapi 主域段）
        string action = "GeneralBasicOCR";
        string version = "2018-11-19";   // 腾讯云 OCR 产品版本（写 2018-08-19 会报 action invalid / not found）
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string date = DateTime.UtcNow.ToString("yyyy-MM-dd");

        string hashedPayload = Sha256Hex(payload);
        string canonicalRequest = $"POST\n/\n\ncontent-type:application/json; charset=utf-8\nhost:{host}\n\ncontent-type;host\n{hashedPayload}";
        string credentialScope = $"{date}/{service}/tc3_request";
        string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{credentialScope}\n{Sha256Hex(canonicalRequest)}";
        byte[] secretDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + secretKey), date);
        byte[] secretService = HmacSha256(secretDate, service);
        byte[] secretSigning = HmacSha256(secretService, "tc3_request");
        string signature = ToHex(HmacSha256(secretSigning, stringToSign));
        string auth = $"TC3-HMAC-SHA256 Credential={secretId}/{credentialScope}, SignedHeaders=content-type;host, Signature={signature}";

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{host}")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        // ⚠ 不能用 Headers.Add("Authorization", ...)：.NET 的 AuthenticationHeaderValue 校验会把
        // Credential=AKID.../date/ocr/tc3_request 里的 "/" 当非法 token，直接抛 FormatException（未发出请求）。
        req.Headers.TryAddWithoutValidation("Authorization", auth);
        req.Headers.Add("X-TC-Action", action);
        req.Headers.Add("X-TC-Version", version);
        req.Headers.Add("X-TC-Timestamp", timestamp);
        req.Headers.Add("X-TC-Region", region);
        using var resp = await Http.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            return (false, $"云端识别失败（HTTP {(int)resp.StatusCode}），请改用「名单点选落位」。", "", new());

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("Response", out var r) && r.TryGetProperty("Error", out var err))
        {
            string code = err.TryGetProperty("Code", out var ec) ? ec.GetString() ?? "" : "";
            string msg = err.TryGetProperty("Message", out var em) ? em.GetString() ?? "未知错误" : "未知错误";
            return (false, $"云端识别失败：{msg}" + (code.Length > 0 ? $"（{code}）" : "") + "，请改用「名单点选落位」。", code, new());
        }
        var result = new List<SeatOcrCandidate>();
        if (root.TryGetProperty("Response", out var respObj) && respObj.TryGetProperty("TextDetections", out var arr))
            foreach (var item in arr.EnumerateArray())
            {
                string text = item.TryGetProperty("DetectedText", out var t) ? t.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                double x = 0, y = 0, w = 0, h = 0, conf = 0;
                bool hasCenter = false;
                if (item.TryGetProperty("Polygon", out var poly) && poly.ValueKind == JsonValueKind.Array && poly.GetArrayLength() > 0)
                {
                    // 取多边形包围盒的中心 + 宽高：只取左上角会把长姓名 / 短姓名错开成不同列
                    double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
                    foreach (var pt in poly.EnumerateArray())
                    {
                        if (!pt.TryGetProperty("X", out var px) || !pt.TryGetProperty("Y", out var py)) continue;
                        double vx = px.GetDouble(), vy = py.GetDouble();
                        if (vx < minX) minX = vx; if (vx > maxX) maxX = vx;
                        if (vy < minY) minY = vy; if (vy > maxY) maxY = vy;
                        hasCenter = true;
                    }
                    if (hasCenter)
                    {
                        x = (minX + maxX) / 2; y = (minY + maxY) / 2;
                        w = Math.Max(0, maxX - minX); h = Math.Max(0, maxY - minY);
                    }
                }
                if (!hasCenter && item.TryGetProperty("ItemPolygon", out var ip) && ip.ValueKind == JsonValueKind.Object)
                {
                    double ix = ip.TryGetProperty("X", out var ivx) ? ivx.GetDouble() : 0;
                    double iy = ip.TryGetProperty("Y", out var ivy) ? ivy.GetDouble() : 0;
                    double iw = ip.TryGetProperty("Width", out var ivw) ? ivw.GetDouble() : 0;
                    double ih = ip.TryGetProperty("Height", out var ivh) ? ivh.GetDouble() : 0;
                    x = ix + iw / 2; y = iy + ih / 2;
                    w = Math.Max(0, iw); h = Math.Max(0, ih);
                }
                if (item.TryGetProperty("Confidence", out var cf)) conf = cf.GetDouble();
                result.Add(new SeatOcrCandidate { Text = text.Trim(), X = x, Y = y, W = w, H = h, Confidence = conf / 100.0 });
            }
        return (true, "", "", result);
    }

    static string Sha256Hex(string s) => ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static byte[] HmacSha256(byte[] key, string msg) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(msg));
    static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}

public static class SeatOcrConfigStore
{
    /// <summary>OCR 密钥配置是整机共用的（不随班级分库）：固定在 seat 根目录。</summary>
    public static string Path => System.IO.Path.Combine(SeatStore.RootDir, "ocr_config.json");

    public static SeatOcrConfig Load() => SeatStore.Read<SeatOcrConfig>(Path) ?? new SeatOcrConfig();

    public static bool Save(SeatOcrConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(SeatStore.RootDir);
            File.WriteAllText(Path, JsonSerializer.Serialize(cfg,
                new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch { return false; }
    }

    /// <summary>把 OCR 识别文本按名单做一对一模糊匹配；高置信自动提示、中低置信候选、未匹配留空。</summary>
    public static List<SeatOcrCandidate> MatchToRoster(IEnumerable<SeatOcrCandidate> detected, SeatRoster roster)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var res = new List<SeatOcrCandidate>();
        foreach (var c in detected.OrderByDescending(x => x.Confidence).ThenBy(x => x.Y).ThenBy(x => x.X))
        {
            var match = SeatImporter.MatchStudent(c.Text, roster.ActiveStudents);
            if (match.Student != null && match.Level != "none" && used.Add(match.Student.StudentId))
            {
                c.Student = match.Student;
                c.Level = match.Level;
                c.Confidence = match.Score;
                res.Add(c);
            }
            else
            {
                c.Student = null;
                c.Level = "none";
                res.Add(c);
            }
        }
        return res;
    }

    /// <summary>
    /// 把人工勾选采纳的 OCR 候选按相对坐标估算落位格（主阵列 rows×cols），用于「预填候选层」。
    /// 只输出候选（不写 seating.json），同名/同格冲突自动取最近空槽；最终仍须人工核对确认。
    /// </summary>
    public static List<SeatOcrPrefillItem> BuildPrefill(IEnumerable<SeatOcrCandidate> candidates, int rows, int cols)
    {
        rows = Math.Max(1, rows);
        cols = Math.Max(1, cols);
        var picked = candidates
            .Where(c => c.Student != null && !string.IsNullOrWhiteSpace(c.Student.StudentId))
            .GroupBy(c => c.Student!.StudentId).Select(g => g.First()).ToList();
        var result = new List<SeatOcrPrefillItem>();
        if (picked.Count == 0) return result;

        double minX = picked.Min(c => c.X), maxX = picked.Max(c => c.X);
        double minY = picked.Min(c => c.Y), maxY = picked.Max(c => c.Y);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in picked.OrderBy(x => x.Y).ThenBy(x => x.X))
        {
            int row = maxY - minY < 1e-6 ? rows / 2 : (int)Math.Round((c.Y - minY) / (maxY - minY) * (rows - 1));
            int col = maxX - minX < 1e-6 ? cols / 2 : (int)Math.Round((c.X - minX) / (maxX - minX) * (cols - 1));
            row = Math.Clamp(row, 0, rows - 1);
            col = Math.Clamp(col, 0, cols - 1);
            var (rr, cc) = NearestFree(row, col, rows, cols, used);
            string idx = SeatService.MainCellIndex(rr, cc);
            used.Add(idx);
            result.Add(new SeatOcrPrefillItem
            {
                CellIndex = idx,
                StudentId = c.Student!.StudentId,
                Text = c.Text,
                Level = c.Level,
                Confidence = c.Confidence
            });
        }
        return result;
    }

    static (int Row, int Col) NearestFree(int row, int col, int rows, int cols, HashSet<string> used)
    {
        var best = (row, col);
        int bestD = int.MaxValue;
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                if (used.Contains(SeatService.MainCellIndex(r, c))) continue;
                int d = Math.Abs(r - row) * 4 + Math.Abs(c - col);
                if (d < bestD || (d == bestD && (r < best.row || (r == best.row && c < best.col))))
                { bestD = d; best = (r, c); }
            }
        return best;
    }
}

/// <summary>OCR 预填候选（候选层，尚未写入 seating.json）：人工确认后才落正式座位。</summary>
public class SeatOcrPrefillItem
{
    public string CellIndex { get; set; } = "";
    public string StudentId { get; set; } = "";
    public string Text { get; set; } = "";
    public string Level { get; set; } = "mid";
    public double Confidence { get; set; }
}

public class SeatOcrPrefillFile
{
    public int Schema { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string ImageFile { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public List<SeatOcrPrefillItem> Items { get; set; } = new();
}

/// <summary>预填候选层存储：seat\classes\&lt;班级&gt;\ocr_prefill.json（随班级分库，与 7 份正式数据分文件，不随座位包同步）。</summary>
public static class SeatOcrPrefillStore
{
    public static string Path => System.IO.Path.Combine(SeatStore.Dir, "ocr_prefill.json");

    public static SeatOcrPrefillFile Load()
    {
        var f = SeatStore.Read<SeatOcrPrefillFile>(Path) ?? new SeatOcrPrefillFile();
        f.Items ??= new();
        return f;
    }

    public static bool Save(SeatOcrPrefillFile file)
    {
        file.Items ??= new();
        return SeatStore.Write(Path, file);
    }

    public static void Clear()
    {
        if (!ScheduleCore.Services.Store.EnablePersistence || ScheduleCore.Services.Store.SuppressWrites) return;
        try { if (File.Exists(Path)) File.Delete(Path); } catch { }
    }
}
