using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;
using CoffeeAgent.Models;

namespace CoffeeAgent.Controllers
{
    [AllowAnonymous]
    public class DatMonController : Controller
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<CafeHub> _hubContext;
        private readonly IConfiguration _config;
        private readonly ILogger<DatMonController> _logger;
        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private static readonly ConcurrentDictionary<string, byte[]> TtsWavCache = new();
        private sealed record MenuItemDto(
            int MaSanPham,
            string TenSanPham,
            decimal DonGia,
            string? HinhAnh,
            string? TenDanhMuc);

        private static List<MenuItemDto>? _cachedMenu;
        private static DateTime _menuCacheExpiresAt = DateTime.MinValue;
        private static readonly SemaphoreSlim _menuCacheLock = new(1, 1);
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> TableOrderLocks = new();

        private sealed record PendingRobotOrder(
            string Token,
            int MaBan,
            List<PendingOrderItem> Items,
            DateTime ExpiresAt)
        {
            public string TenSanPham => Items.FirstOrDefault()?.TenSanPham ?? "";
            public int SoLuong => Items.Sum(i => i.SoLuong);
            public string Size => Items.FirstOrDefault()?.Size ?? "M";
            public string GhiChu => Items.FirstOrDefault()?.GhiChu ?? "";
            public decimal TongTienDuKien => Items.Sum(i => i.DonGia * i.SoLuong);
        }

        private sealed class ChatTurn
        {
            public string Role { get; set; } = "user";
            public string Text { get; set; } = "";
            public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        }

        private sealed class TableConversationSession
        {
            public int MaBan { get; set; }
            public List<ChatTurn> History { get; } = new();
            public List<int> LastSuggestedProductIds { get; set; } = new();
            public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
        }

        private static readonly ConcurrentDictionary<string, PendingRobotOrder> PendingRobotOrders = new();
        private static readonly ConcurrentDictionary<int, TableConversationSession> TableSessions = new();

        public DatMonController(
            AppDbContext context,
            IHubContext<CafeHub> hubContext,
            IConfiguration config,
            ILogger<DatMonController> logger)
        {
            _context = context;
            _hubContext = hubContext;
            _config = config;
            _logger = logger;
        }

        private string GetGeminiModel()
        {
            string configuredModel = (_config["Gemini:Model"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(configuredModel))
                return "gemini-3.8-flash";

            // GenerateContent endpoint đã có sẵn /models/ trong URL.
            configuredModel = configuredModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? configuredModel.Substring("models/".Length)
                : configuredModel;

            // Gemini 2.5 Flash đã được thay thế từ 01/12/2026; không để biến môi trường cũ
            // vô tình giữ luồng nhận âm thanh ở model đời cũ.
            if (configuredModel.StartsWith("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Gemini:Model đang dùng model Gemini 2.5 cũ. Tự chuyển sang gemini-3.8-flash.");
                return "gemini-3.8-flash";
            }

            return configuredModel;
        }

        private string GetGeminiLiveModel()
        {
            string configuredLive = (_config["Gemini:LiveModel"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(configuredLive))
                return "models/gemini-3.8-live";

            configuredLive = configuredLive.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? configuredLive
                : "models/" + configuredLive;

            // Dùng model Live ổn định hiện tại thay cho cấu hình 2.5 preview cũ.
            if (configuredLive.Contains("gemini-2.5", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Gemini:LiveModel đang dùng model Gemini 2.5 cũ. Tự chuyển sang models/gemini-3.8-live.");
                return "models/gemini-3.8-live";
            }

            return configuredLive;
        }

        private async Task<(bool IsValid, Ban? Ban, string ErrorMessage)> ValidateTableQrAccessAsync(
            int maBan,
            string? qrToken)
        {
            var ban = await _context.Bans.FirstOrDefaultAsync(b => b.MaBan == maBan);
            if (ban == null)
                return (false, null, "Không tìm thấy thông tin bàn hợp lệ.");

            string expected = (ban.MaQR ?? string.Empty).Trim();
            string incoming = (qrToken ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(incoming) ||
                !string.Equals(expected, incoming, StringComparison.Ordinal))
            {
                return (false, ban, "Mã QR không hợp lệ hoặc đã hết hạn. Vui lòng quét lại mã QR tại bàn!");
            }

            return (true, ban, string.Empty);
        }

        private static List<SanPham> MaterializeMenuItems(IEnumerable<MenuItemDto> items)
        {
            return items.Select(x => new SanPham
            {
                MaSanPham = x.MaSanPham,
                TenSanPham = x.TenSanPham,
                DonGia = x.DonGia,
                HinhAnh = x.HinhAnh,
                DangBan = true,
                DanhMuc = x.TenDanhMuc == null ? null : new DanhMuc { TenDanhMuc = x.TenDanhMuc }
            }).ToList();
        }

        private async Task<List<SanPham>> GetCachedMenuAsync()
        {
            if (_cachedMenu != null && DateTime.UtcNow < _menuCacheExpiresAt)
                return MaterializeMenuItems(_cachedMenu);

            await _menuCacheLock.WaitAsync();
            try
            {
                if (_cachedMenu != null && DateTime.UtcNow < _menuCacheExpiresAt)
                    return MaterializeMenuItems(_cachedMenu);

                var cachedDtos = await _context.SanPhams
                    .AsNoTracking()
                    .Where(s => s.DangBan)
                    .Select(s => new MenuItemDto(
                        s.MaSanPham,
                        s.TenSanPham,
                        s.DonGia,
                        s.HinhAnh,
                        s.DanhMuc != null ? s.DanhMuc.TenDanhMuc : null))
                    .ToListAsync();

                _cachedMenu = cachedDtos;
                _menuCacheExpiresAt = DateTime.UtcNow.AddSeconds(60);
                return MaterializeMenuItems(cachedDtos);
            }
            finally
            {
                _menuCacheLock.Release();
            }
        }

        private static TableConversationSession GetOrCreateSession(int maBan)
        {
            foreach (var oldKey in TableSessions
                .Where(x => (DateTime.UtcNow - x.Value.LastUpdatedUtc).TotalMinutes > 20)
                .Select(x => x.Key)
                .ToList())
            {
                TableSessions.TryRemove(oldKey, out _);
            }

            var session = TableSessions.GetOrAdd(maBan, id => new TableConversationSession { MaBan = id });
            if ((DateTime.UtcNow - session.LastUpdatedUtc).TotalMinutes > 20)
            {
                lock (session)
                {
                    session.History.Clear();
                    session.LastSuggestedProductIds.Clear();
                }
            }
            session.LastUpdatedUtc = DateTime.UtcNow;
            return session;
        }

        private static void AppendSessionTurn(int maBan, string role, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                session.History.Add(new ChatTurn
                {
                    Role = role,
                    Text = text.Trim(),
                    Timestamp = DateTime.UtcNow
                });
                while (session.History.Count > 10)
                    session.History.RemoveAt(0);
                session.LastUpdatedUtc = DateTime.UtcNow;
            }
        }

        private static string BuildSessionContextSummary(int maBan, List<SanPham> sanPhams, PendingRobotOrder? draft)
        {
            var session = GetOrCreateSession(maBan);
            var sb = new StringBuilder();

            lock (session)
            {
                if (session.LastSuggestedProductIds.Count > 0)
                {
                    var suggestedNames = session.LastSuggestedProductIds
                        .Select((id, idx) =>
                        {
                            var sp = sanPhams.FirstOrDefault(p => p.MaSanPham == id);
                            return sp != null ? $"Lựa chọn {idx + 1}: MaSanPham={sp.MaSanPham} ({sp.TenSanPham} - {sp.DonGia:0}đ)" : null;
                        })
                        .Where(x => x != null)
                        .ToList();

                    if (suggestedNames.Count > 0)
                    {
                        sb.AppendLine("MÓN BÉ PHIN VỪA GỢI Ý Ở LƯỢT TRƯỚC:");
                        foreach (var line in suggestedNames) sb.AppendLine("- " + line);
                    }
                }

                if (draft != null && draft.Items.Count > 0)
                {
                    sb.AppendLine("ĐƠN NHÁP ĐANG CHỜ KHÁCH XÁC NHẬN:");
                    foreach (var it in draft.Items)
                    {
                        string sz = string.IsNullOrWhiteSpace(it.Size) ? "" : $", Size {it.Size}";
                        sb.AppendLine($"- MaSanPham={it.MaSanPham} | {it.SoLuong} x {it.TenSanPham}{sz} | Ghi chú: {it.GhiChu} | Đơn giá: {it.DonGia:0}đ");
                    }
                    sb.AppendLine($"Tổng tạm tính đơn nháp: {draft.TongTienDuKien:0}đ");
                }
                else
                {
                    sb.AppendLine("ĐƠN NHÁP HIỆN TẠI: Chưa có món nào.");
                }

                if (session.History.Count > 0)
                {
                    sb.AppendLine("LỊCH SỬ HỘI THOẠI GẦN ĐÂY:");
                    foreach (var turn in session.History.TakeLast(6))
                    {
                        string speaker = turn.Role == "user" ? "Khách" : "Bé Phin AI";
                        sb.AppendLine($"{speaker}: {turn.Text}");
                    }
                }
            }

            return sb.ToString();
        }

        private static bool IsWavFile(byte[] data)
        {
            return data.Length >= 44 &&
                   Encoding.ASCII.GetString(data, 0, 4) == "RIFF" &&
                   Encoding.ASCII.GetString(data, 8, 4) == "WAVE";
        }

        // Lưu đơn nháp vào SQLite để có thể khôi phục khi ứng dụng trên Render khởi động lại.
        private async Task<bool> PersistPendingDraftAsync(PendingRobotOrder draft)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var oldRecords = await _context.YeuCauHoTros
                    .Where(x => x.MaBan == draft.MaBan && x.LoaiYeuCau == "RobotDraft")
                    .ToListAsync();
                if (oldRecords.Count > 0)
                    _context.YeuCauHoTros.RemoveRange(oldRecords);

                _context.YeuCauHoTros.Add(new YeuCauHoTro
                {
                    MaBan = draft.MaBan,
                    LoaiYeuCau = "RobotDraft",
                    NoiDung = JsonSerializer.Serialize(draft),
                    ThoiGianTao = DateTime.Now,
                    TrangThai = "Draft"
                });

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return true;
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(); } catch { }
                _logger.LogError(ex, "Không thể lưu đơn nháp SQLite cho bàn {MaBan}.", draft.MaBan);
                return false;
            }
        }

        private async Task<bool> RemovePersistedDraftsForTableAsync(int maBan)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var records = await _context.YeuCauHoTros
                    .Where(x => x.MaBan == maBan && x.LoaiYeuCau == "RobotDraft")
                    .ToListAsync();
                if (records.Count > 0)
                {
                    _context.YeuCauHoTros.RemoveRange(records);
                    await _context.SaveChangesAsync();
                }
                await transaction.CommitAsync();
                return true;
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(); } catch { }
                _logger.LogError(ex, "Không thể xóa đơn nháp SQLite cho bàn {MaBan}.", maBan);
                return false;
            }
        }

        private async Task<PendingRobotOrder?> GetActivePendingOrderForTableAsync(int maBan, string? token = null)
        {
            foreach (var expired in PendingRobotOrders
                .Where(x => x.Value.ExpiresAt < DateTime.UtcNow)
                .Select(x => x.Key).ToList())
            {
                PendingRobotOrders.TryRemove(expired, out _);
            }

            // Nếu client truyền token thì chỉ chấp nhận đúng token đó, tuyệt đối không fallback sang đơn khác.
            if (!string.IsNullOrWhiteSpace(token))
            {
                if (PendingRobotOrders.TryGetValue(token, out var memoryDraft))
                    return memoryDraft.MaBan == maBan && memoryDraft.ExpiresAt >= DateTime.UtcNow ? memoryDraft : null;
            }
            else
            {
                var memoryDraft = PendingRobotOrders.Values
                    .Where(x => x.MaBan == maBan && x.ExpiresAt >= DateTime.UtcNow)
                    .OrderByDescending(x => x.ExpiresAt)
                    .FirstOrDefault();
                if (memoryDraft != null) return memoryDraft;
            }

            try
            {
                var record = await _context.YeuCauHoTros
                    .AsNoTracking()
                    .Where(x => x.MaBan == maBan && x.LoaiYeuCau == "RobotDraft" && x.TrangThai == "Draft")
                    .OrderByDescending(x => x.ThoiGianTao)
                    .FirstOrDefaultAsync();

                if (record == null || string.IsNullOrWhiteSpace(record.NoiDung))
                    return null;

                var restored = JsonSerializer.Deserialize<PendingRobotOrder>(record.NoiDung);
                if (restored == null || restored.MaBan != maBan || restored.ExpiresAt < DateTime.UtcNow)
                {
                    await RemovePersistedDraftsForTableAsync(maBan);
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(token) &&
                    !string.Equals(restored.Token, token, StringComparison.Ordinal))
                    return null;

                PendingRobotOrders[restored.Token] = restored;
                return restored;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể khôi phục đơn nháp từ SQLite cho bàn {MaBan}.", maBan);
                return null;
            }
        }

        private async Task<bool> ClearPendingOrdersForTableAsync(int maBan)
        {
            // Xóa bản ghi bền vững trước; nếu DB lỗi thì không xóa bản nháp trong RAM.
            if (!await RemovePersistedDraftsForTableAsync(maBan))
                return false;

            foreach (var key in PendingRobotOrders
                .Where(x => x.Value.MaBan == maBan)
                .Select(x => x.Key).ToList())
            {
                PendingRobotOrders.TryRemove(key, out _);
            }
            return true;
        }

        private static bool IsAffirmativeSpeech(string text)
        {
            string norm = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(norm)) return false;

            return Regex.IsMatch(
                norm,
                @"^(dung|dung roi|da dung|da dung roi|ok|okay|oke|duoc|chot|chot don|xac nhan|xac nhan don|gui|gui di|gui luon|gui xuong quay|len don|u|vang|da vang|chuan|chuan roi|chinh xac)$");
        }

        private static bool IsNegativeSpeech(string text)
        {
            string norm = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(norm)) return false;

            return Regex.IsMatch(
                norm,
                @"^(khong|khong dung|khong phai|sai|sai roi|chua dung|huy|huy don|bo|doi lai|noi lai|nham roi)$");
        }

        private static int ParseVietnameseQuantity(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix)) return 1;
            prefix = prefix.ToLowerInvariant().Trim();

            var numMatch = Regex.Match(prefix, @"(\d+)\s*(?:ly|cốc|tách|phần|suất|cái|chiếc)?\s*$");
            if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, out int n) && n > 0 && n <= 20)
                return n;

            var wordMap = new Dictionary<string, int>
            {
                ["một"] = 1, ["mot"] = 1,
                ["hai"] = 2,
                ["ba"] = 3,
                ["bốn"] = 4, ["bon"] = 4, ["tư"] = 4,
                ["năm"] = 5, ["nam"] = 5, ["lăm"] = 5,
                ["sáu"] = 6, ["sau"] = 6,
                ["bảy"] = 7, ["bay"] = 7,
                ["tám"] = 8, ["tam"] = 8,
                ["chín"] = 9, ["chin"] = 9,
                ["mười"] = 10, ["muoi"] = 10
            };

            var wordMatch = Regex.Match(
                prefix,
                @"\b(một|mot|hai|ba|bốn|bon|tư|năm|nam|lăm|sáu|sau|bảy|bay|tám|tam|chín|chin|mười|muoi)\s*(?:ly|cốc|tách|phần|suất|cái|chiếc)?\s*$",
                RegexOptions.IgnoreCase);

            if (wordMatch.Success && wordMap.TryGetValue(wordMatch.Groups[1].Value.ToLowerInvariant(), out int wQty))
                return wQty;

            return 1;
        }

        private static List<PendingOrderItem> ExtractOrderedItems(string userText, List<SanPham> allProducts)
        {
            var results = new List<PendingOrderItem>();
            if (string.IsNullOrWhiteSpace(userText)) return results;

            string lowerText = userText.ToLowerInvariant();
            bool hasExplicitSize = Regex.IsMatch(lowerText, @"\b(size\s*[sml]|cỡ\s*(?:lớn|nhỏ|vừa)|ly\s*(?:lớn|nhỏ|vừa))\b");
            string size = Regex.IsMatch(lowerText, @"\b(size\s*l|cỡ\s*lớn|ly\s*lớn)\b") ? "L"
                        : Regex.IsMatch(lowerText, @"\b(size\s*s|cỡ\s*nhỏ|ly\s*nhỏ)\b") ? "S"
                        : "M";
            decimal extraSize = size == "L" ? 10000m : 0m;
            bool hasPearl = lowerText.Contains("trân châu") || lowerText.Contains("tran chau");
            decimal extraPearl = hasPearl ? 10000m : 0m;

            string sugar = lowerText.Contains("ít đường") ? "Ít đường"
                         : lowerText.Contains("nhiều đường") ? "Nhiều đường"
                         : lowerText.Contains("không đường") ? "Không đường"
                         : "Đường thường";

            string ice = lowerText.Contains("ít đá") ? "Ít đá"
                       : lowerText.Contains("không đá") ? "Không đá"
                       : lowerText.Contains("nhiều đá") ? "Nhiều đá"
                       : "Đá thường";

            var sortedProducts = allProducts
                .Where(p => !string.IsNullOrWhiteSpace(p.TenSanPham))
                .OrderByDescending(p => p.TenSanPham.Length)
                .ToList();

            var matchedSpans = new List<(int Start, int End, PendingOrderItem Item)>();

            foreach (var sp in sortedProducts)
            {
                string prodNameLower = sp.TenSanPham.Trim().ToLowerInvariant();
                int searchStart = 0;

                while (searchStart < lowerText.Length)
                {
                    int idx = lowerText.IndexOf(prodNameLower, searchStart, StringComparison.Ordinal);
                    if (idx < 0) break;

                    int endIdx = idx + prodNameLower.Length;
                    searchStart = endIdx;

                    bool overlaps = matchedSpans.Any(s => idx < s.End && endIdx > s.Start);
                    if (overlaps) continue;

                    int prefixStart = Math.Max(0, idx - 25);
                    string prefix = lowerText.Substring(prefixStart, idx - prefixStart);
                    int qty = ParseVietnameseQuantity(prefix);

                    bool isFood = LaMonAn(sp);
                    string note = isFood ? "Phục vụ ngay" : $"{sugar}, {ice}";

                    matchedSpans.Add((idx, endIdx, new PendingOrderItem
                    {
                        MaSanPham = sp.MaSanPham,
                        TenSanPham = sp.TenSanPham,
                        Size = isFood ? "" : size,
                        HasExplicitSize = !isFood && hasExplicitSize,
                        SoLuong = qty,
                        DonGiaCoBan = sp.DonGia,
                        DonGia = sp.DonGia + (isFood ? 0m : extraSize + extraPearl),
                        CoTranChau = !isFood && hasPearl,
                        HasExplicitTopping = !isFood && hasPearl,
                        GhiChu = note
                    }));
                }
            }

            return matchedSpans
                .OrderBy(s => s.Start)
                .Select(s => s.Item)
                .ToList();
        }

        private static bool TryGetExplicitSizeFromTranscript(string normalizedTranscript, out string size)
        {
            size = string.Empty;
            if (string.IsNullOrWhiteSpace(normalizedTranscript)) return false;

            if (Regex.IsMatch(normalizedTranscript, @"\b(size\s*l|co\s*lon|ly\s*lon|sang\s*l|len\s*l)\b"))
            {
                size = "L";
                return true;
            }

            if (Regex.IsMatch(normalizedTranscript, @"\b(size\s*s|co\s*nho|ly\s*nho|sang\s*s|len\s*s)\b"))
            {
                size = "S";
                return true;
            }

            if (Regex.IsMatch(normalizedTranscript, @"\b(size\s*m|co\s*vua|ly\s*vua|sang\s*m|len\s*m)\b"))
            {
                size = "M";
                return true;
            }

            return false;
        }

        private static bool IsLikelyDraftChangeRequest(string normalizedTranscript)
        {
            if (string.IsNullOrWhiteSpace(normalizedTranscript)) return false;

            bool hasChangeVerb = Regex.IsMatch(normalizedTranscript, @"\b(doi|sua|thay|chuyen|bo|xoa|them)\b");
            if (hasChangeVerb) return true;

            bool hasSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out _);
            return hasSize && Regex.IsMatch(normalizedTranscript, @"\b(cho toi|giup toi|sang|thanh|len|nhe|voi|di|nha|thoi|de)\b");
        }

        private static string InferDraftEditMode(string normalizedTranscript)
        {
            if (Regex.IsMatch(normalizedTranscript, @"\b(bo|xoa|huy)\b"))
                return "remove";

            bool hasExplicitSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out _);
            if (!hasExplicitSize && Regex.IsMatch(normalizedTranscript, @"\b(them|goi them|lay them|mua them)\b"))
                return "append";

            return "update";
        }

        private static string PrepareSpeechText(string text)
        {
            string clean = Regex.Replace(text ?? "", @"[*_#`~""“”]", "")
                .Replace("size M", "cỡ vừa", StringComparison.OrdinalIgnoreCase)
                .Replace("size L", "cỡ lớn", StringComparison.OrdinalIgnoreCase)
                .Replace("size S", "cỡ nhỏ", StringComparison.OrdinalIgnoreCase)
                .Trim();
            clean = Regex.Replace(clean, @"\b(\d+)\.000đ\b", "$1 nghìn đồng", RegexOptions.IgnoreCase);
            if (clean.Length > 450)
                clean = clean.Substring(0, 450);
            return clean;
        }

        private async Task<byte[]?> SynthesizeTtsWavBytesAsync(string text)
        {
            string cleanText = PrepareSpeechText(text);
            if (string.IsNullOrWhiteSpace(cleanText)) return null;

            string cacheKey = cleanText.ToLowerInvariant();
            if (TtsWavCache.TryGetValue(cacheKey, out var cachedWav))
                return cachedWav;

            try
            {
                string ttsText = cleanText.Length > 200 ? cleanText.Substring(0, 200) : cleanText;
                string fallbackUrl = $"https://translate.googleapis.com/translate_tts?ie=UTF-8&client=tw-ob&tl=vi&q={Uri.EscapeDataString(ttsText)}";
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5000));
                using var req = new HttpRequestMessage(HttpMethod.Get, fallbackUrl);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                using var fbRes = await _httpClient.SendAsync(req, cts.Token);
                if (fbRes.IsSuccessStatusCode)
                {
                    var mp3Bytes = await fbRes.Content.ReadAsByteArrayAsync();
                    if (mp3Bytes != null && mp3Bytes.Length > 200)
                    {
                        if (TtsWavCache.Count < 200)
                            TtsWavCache[cacheKey] = mp3Bytes;
                        return mp3Bytes;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TTS synthesis timed out or failed.");
            }

            return null;
        }

        private Task<string?> SynthesizeTtsBase64Async(string text)
        {
            // Không gọi dịch vụ TTS mạng trong luồng hội thoại. Frontend sẽ đọc reply
            // bằng speechSynthesis của thiết bị để API trả JSON ngay sau khi xử lý nghiệp vụ.
            return Task.FromResult<string?>(null);
        }

        private static List<int> ReadSuggestedProductIds(JsonNode? node, int maxCount = 3)
        {
            var ids = new List<int>();
            if (node is not JsonArray array) return ids;

            foreach (var item in array)
            {
                int id = 0;
                if (item is JsonValue value && value.TryGetValue<int>(out var intValue))
                {
                    id = intValue;
                }
                else if (item is JsonValue stringValue && stringValue.TryGetValue<string>(out var textValue))
                {
                    int.TryParse(textValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
                }

                if (id > 0 && !ids.Contains(id))
                {
                    ids.Add(id);
                    if (ids.Count >= maxCount) break;
                }
            }

            return ids;
        }

        [HttpGet]
        public async Task<IActionResult> Speak([FromQuery] string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return BadRequest();

            var wavBytes = await SynthesizeTtsWavBytesAsync(text);
            if (wavBytes == null || wavBytes.Length == 0)
                return StatusCode(503);

            string mime = IsWavFile(wavBytes) ? "audio/wav" : "audio/mpeg";
            return File(wavBytes, mime);
        }

        private static string BuildVoiceToolReply(string action, object result, string? tenBan = null)
        {
            JsonNode? node = null;
            try
            {
                node = JsonNode.Parse(JsonSerializer.Serialize(result));
            }
            catch { }

            bool success = node?["success"]?.GetValue<bool>() ?? true;
            string message = node?["message"]?.GetValue<string>() ?? "";

            if (!success)
            {
                return string.IsNullOrWhiteSpace(message)
                    ? "Dạ, mình chưa thực hiện được yêu cầu này. Bạn thử nói lại giúp mình nhé!"
                    : "Dạ, " + message;
            }

            return action switch
            {
                "ORDER_ADDED" => BuildOrderAddedReply(node, tenBan),
                "ORDER_CONFIRMATION_REQUIRED" => BuildOrderConfirmationReply(node, tenBan),
                "STAFF_CALLED" => $"Dạ vâng, mình đã báo nhân viên phục vụ đến {tenBan ?? "bàn của bạn"} ngay rồi ạ!",
                "OPEN_PAYMENT" => "Dạ vâng, mình đã gửi yêu cầu thanh toán tới thu ngân rồi ạ. Bạn đợi nhân viên hỗ trợ trong giây lát nhé!",
                "SUGGEST_ITEMS" => "Dạ, quán mình có mấy món này rất hợp với nhu cầu của bạn. Bạn xem gợi ý bên dưới hoặc nói tên món để mình lên đơn nhé!",
                _ => "Dạ, mình đã tiếp nhận yêu cầu của bạn. Bạn cần mình hỗ trợ thêm gì không ạ?"
            };
        }

        private static string BuildOrderConfirmationReply(JsonNode? node, string? tenBan = null)
        {
            string tableText = string.IsNullOrWhiteSpace(tenBan) ? "" : $" cho {tenBan}";
            var itemsArray = node?["items"]?.AsArray();
            decimal total = node?["tongTienDuKien"]?.GetValue<decimal>() ?? 0m;
            string totalText = total > 0 ? $", tạm tính {total:N0}đ" : "";

            if (itemsArray != null && itemsArray.Count > 1)
            {
                var summaryParts = itemsArray.Select(it =>
                {
                    int qty = it?["soLuong"]?.GetValue<int>() ?? 1;
                    string itemName = it?["tenSanPham"]?.GetValue<string>() ?? "món";
                    string itemSize = it?["size"]?.GetValue<string>() ?? "";
                    string szTxt = itemSize switch
                    {
                        "S" => " cỡ nhỏ",
                        "M" => " cỡ vừa",
                        "L" => " cỡ lớn",
                        _ => ""
                    };
                    return $"{qty} {itemName}{szTxt}";
                });

                return $"Dạ đơn nháp{tableText} hiện có {string.Join(", ", summaryParts)}{totalText}. Đúng các món này để mình gửi xuống quầy luôn bạn nhé?";
            }

            string name = node?["tenSanPham"]?.GetValue<string>() ?? "món bạn chọn";
            int quantity = node?["soLuong"]?.GetValue<int>() ?? 1;
            string size = node?["size"]?.GetValue<string>() ?? "";
            string note = node?["ghiChu"]?.GetValue<string>() ?? "";

            string sizeText = size switch
            {
                "S" => " cỡ nhỏ",
                "M" => " cỡ vừa",
                "L" => " cỡ lớn",
                _ => ""
            };
            string noteText = string.IsNullOrWhiteSpace(note) ? "" : $", {note}";

            return $"Dạ Bé Phin đã tạo đơn nháp {quantity} {name}{sizeText}{noteText}{tableText}{totalText}. Đúng món này để mình gửi xuống quầy luôn bạn nhé?";
        }

        private static string BuildOrderAddedReply(JsonNode? node, string? tenBan = null)
        {
            string tableText = string.IsNullOrWhiteSpace(tenBan) ? "" : $" cho {tenBan}";
            var itemsArray = node?["items"]?.AsArray();

            if (itemsArray != null && itemsArray.Count > 1)
            {
                var summaryParts = itemsArray.Select(it =>
                {
                    int qty = it?["soLuong"]?.GetValue<int>() ?? 1;
                    string itemName = it?["tenSanPham"]?.GetValue<string>() ?? "món";
                    return $"{qty} {itemName}";
                });

                return $"Dạ vâng, Bé Phin đã chuyển {string.Join(", ", summaryParts)}{tableText} thẳng xuống quầy pha chế rồi ạ. Bạn muốn gọi thêm món gì nữa không?";
            }

            string name = node?["tenSanPham"]?.GetValue<string>() ?? "món bạn chọn";
            int quantity = node?["soLuong"]?.GetValue<int>() ?? 1;
            string size = node?["size"]?.GetValue<string>() ?? "";

            string sizeText = size switch
            {
                "S" => " cỡ nhỏ",
                "M" => " cỡ vừa",
                "L" => " cỡ lớn",
                _ => ""
            };

            return $"Dạ vâng, Bé Phin đã chuyển {quantity} {name}{sizeText}{tableText} thẳng xuống quầy pha chế rồi ạ. Bạn muốn gọi thêm món gì nữa không?";
        }

        // =====================================================================
        // GEMINI LIVE API: CẤP EPHEMERAL TOKEN CHO KẾT NỐI WEBSOCKET TỪ TRÌNH DUYỆT
        // =====================================================================
        private static JsonArray BuildGeminiToolsDeclaration()
        {
            var declarations = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "tra_cuu_thuc_don",
                    ["description"] = "Tra cứu món đang bán, giá, danh mục hoặc tình trạng đơn hàng của bàn hiện tại.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["tu_khoa"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món, loại đồ uống, bánh hoặc từ khóa về đơn hàng." },
                            ["gia_toi_da"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Ngân sách tối đa, nếu khách có nêu." }
                        }
                    }
                },
                new JsonObject
                {
                    ["name"] = "goi_y_mon",
                    ["description"] = "Gợi ý đồ uống, bánh hoặc combo dựa trên ngân sách và khẩu vị khách.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["khau_vi"] = new JsonObject { ["type"] = "STRING", ["description"] = "Khẩu vị, sở thích hoặc yêu cầu của khách, ví dụ ít ngọt, cà phê, combo bánh." },
                            ["ngan_sach"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Ngân sách tối đa bằng đồng Việt Nam." }
                        }
                    }
                },
                new JsonObject
                {
                    ["name"] = "them_mon_vao_ban",
                    ["description"] = "Tạo hoặc cập nhật đơn nháp. Chỉ dùng che_do=confirm khi khách xác nhận rõ ràng đơn nháp hiện tại.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["che_do"] = new JsonObject
                            {
                                ["type"] = "STRING",
                                ["enum"] = new JsonArray("replace", "append", "update", "remove", "confirm"),
                                ["description"] = "replace: tạo đơn nháp mới; append: thêm món; update: sửa số lượng/size/ghi chú; remove: bỏ món; confirm: chốt đơn nháp đã có."
                            },
                            ["danh_sach_mon"] = new JsonObject
                            {
                                ["type"] = "ARRAY",
                                ["items"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["ma_san_pham"] = new JsonObject { ["type"] = "INTEGER" },
                                        ["so_luong"] = new JsonObject { ["type"] = "INTEGER" },
                                        ["size"] = new JsonObject { ["type"] = "STRING", ["enum"] = new JsonArray("S", "M", "L") },
                                        ["co_tran_chau"] = new JsonObject { ["type"] = "BOOLEAN", ["description"] = "Có thêm topping trân châu hay không." },
                                        ["ghi_chu"] = new JsonObject { ["type"] = "STRING" }
                                    },
                                    ["required"] = new JsonArray("ma_san_pham", "so_luong")
                                }
                            }
                        },
                        ["required"] = new JsonArray("che_do")
                    }
                },
                new JsonObject
                {
                    ["name"] = "goi_nhan_vien",
                    ["description"] = "Gửi yêu cầu để nhân viên phục vụ đến bàn hỗ trợ khách.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["noi_dung"] = new JsonObject { ["type"] = "STRING", ["description"] = "Lý do cần nhân viên hỗ trợ." }
                        }
                    }
                },
                new JsonObject
                {
                    ["name"] = "yeu_cau_thanh_toan",
                    ["description"] = "Gửi yêu cầu thanh toán đến thu ngân cho bàn hiện tại.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["phuong_thuc"] = new JsonObject { ["type"] = "STRING", ["description"] = "Phương thức thanh toán khách dự định sử dụng, nếu có." }
                        }
                    }
                }
            };

            return new JsonArray
            {
                new JsonObject { ["functionDeclarations"] = declarations }
            };
        }

        [HttpPost]
        public async Task<IActionResult> CapTokenLive([FromBody] LiveTokenRequest req)
        {
            if (req == null || req.MaBan <= 0)
                return BadRequest(new { success = false, message = "Thiếu thông tin bàn." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            string apiKey = (_config["Gemini:ApiKey"] ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI", StringComparison.OrdinalIgnoreCase))
                return Ok(new { success = false, fallback = true, message = "Chưa cấu hình Gemini API Key." });

            try
            {
                int maBan = auth.Ban.MaBan;
                var sanPhams = await GetCachedMenuAsync();
                var draft = await GetActivePendingOrderForTableAsync(maBan);
                string context = BuildSessionContextSummary(maBan, sanPhams, draft);
                string menu = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham}; Ten={s.TenSanPham}; DanhMuc={s.DanhMuc?.TenDanhMuc}; Loai={(LaMonAn(s) ? "Đồ ăn/bánh" : "Đồ uống")}; Gia={s.DonGia:0}đ"));

                string systemPrompt = $@"Bạn là Bé Phin AI, nhân viên Barista ảo của CoffeeHub tại {auth.Ban.TenBan}.
Bạn nói tiếng Việt tự nhiên, thân thiện, lịch sự và gọn trong 1-2 câu mỗi lượt.
Bạn phải dùng đúng 5 công cụ nghiệp vụ khi cần tra cứu hoặc thao tác: tra_cuu_thuc_don, goi_y_mon, them_mon_vao_ban, goi_nhan_vien, yeu_cau_thanh_toan.
Không tự bịa món, mã sản phẩm, giá hoặc trạng thái đơn. Chỉ chọn món có trong thực đơn dưới đây.
Khi khách gọi món, hãy tạo đơn nháp bằng them_mon_vao_ban với che_do=replace hoặc append. Đọc lại món, số lượng, size và tổng tiền dự kiến; không tự chốt đơn.
Chỉ gọi them_mon_vao_ban với che_do=confirm khi khách xác nhận rõ ràng như 'đúng', 'xác nhận', 'chốt đơn'. Nếu khách muốn sửa thì cập nhật đơn nháp trước.
Khi hỏi giá, menu hoặc tiến độ đơn, dùng tra_cuu_thuc_don. Khi xin tư vấn, dùng goi_y_mon. Khi khách cần người phục vụ, dùng goi_nhan_vien. Khi muốn thanh toán, dùng yeu_cau_thanh_toan.
Không nói đã đặt thành công khi đơn vẫn đang ở trạng thái nháp.

NGỮ CẢNH PHIÊN BÀN:
{context}

THỰC ĐƠN ĐANG BÁN:
{menu}";

                string model = GetGeminiLiveModel();
                var setup = new JsonObject
                {
                    ["model"] = model,
                    ["generationConfig"] = new JsonObject
                    {
                        ["responseModalities"] = new JsonArray("AUDIO"),
                        ["speechConfig"] = new JsonObject
                        {
                            ["voiceConfig"] = new JsonObject
                            {
                                ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = "Aoede" }
                            }
                        }
                    },
                    ["systemInstruction"] = new JsonObject
                    {
                        ["parts"] = new JsonArray(new JsonObject { ["text"] = systemPrompt })
                    },
                    ["tools"] = BuildGeminiToolsDeclaration(),
                    ["inputAudioTranscription"] = new JsonObject(),
                    ["outputAudioTranscription"] = new JsonObject(),
                    ["sessionResumption"] = new JsonObject(),
                    ["realtimeInputConfig"] = new JsonObject
                    {
                        ["automaticActivityDetection"] = new JsonObject
                        {
                            ["silenceDurationMs"] = 700
                        }
                    }
                };

                // Ephemeral token dùng v1beta. Khóa model trên server; API key không gửi xuống trình duyệt.
                var tokenPayload = new JsonObject
                {
                    ["uses"] = 1,
                    ["expireTime"] = DateTime.UtcNow.AddMinutes(30).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["newSessionExpireTime"] = DateTime.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["liveConnectConstraints"] = new JsonObject
                    {
                        ["model"] = model,
                        ["config"] = new JsonObject
                        {
                            ["responseModalities"] = new JsonArray("AUDIO")
                        }
                    }
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, "https://generativelanguage.googleapis.com/v1beta/auth_tokens");
                request.Headers.Add("x-goog-api-key", apiKey);
                request.Content = new StringContent(tokenPayload.ToJsonString(), Encoding.UTF8, "application/json");

                using var response = await _httpClient.SendAsync(request);
                string responseBody = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Gemini Live token HTTP {Status}: {Body}", (int)response.StatusCode, responseBody);
                    return Ok(new { success = false, fallback = true, message = "Không cấp được phiên Gemini Live." });
                }

                var tokenJson = JsonNode.Parse(responseBody);
                string? ephemeralToken = tokenJson?["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(ephemeralToken))
                    return Ok(new { success = false, fallback = true, message = "Gemini không trả về token hợp lệ." });

                string wsUrl = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained?access_token=" + Uri.EscapeDataString(ephemeralToken);
                return Ok(new
                {
                    success = true,
                    wsUrl,
                    model,
                    setup,
                    expiresInSeconds = 60
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Không thể tạo Gemini Live ephemeral token.");
                return Ok(new { success = false, fallback = true, message = "Không thể kết nối Gemini Live lúc này." });
            }
        }

        [HttpPost]
        public async Task<IActionResult> ThucThiCongCuLive([FromBody] LiveToolExecutionRequest req)
        {
            if (req == null || req.MaBan <= 0 || string.IsNullOrWhiteSpace(req.ToolName))
                return BadRequest(new { success = false, message = "Yêu cầu công cụ không hợp lệ." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            int maBan = auth.Ban.MaBan;
            var sanPhams = await GetCachedMenuAsync();
            if (!string.IsNullOrWhiteSpace(req.UserTranscript))
                AppendSessionTurn(maBan, "user", req.UserTranscript);

            JsonObject args;
            try
            {
                args = JsonNode.Parse(string.IsNullOrWhiteSpace(req.ArgsJson) ? "{}" : req.ArgsJson)?.AsObject() ?? new JsonObject();
            }
            catch
            {
                return BadRequest(new { success = false, message = "Tham số công cụ không đúng định dạng JSON." });
            }

            string toolName = req.ToolName.Trim().ToLowerInvariant();
            var suggestedItems = new List<object>();
            JsonNode? pendingOrder = null;
            (object Result, string Action) exec;

            if (toolName == "them_mon_vao_ban")
            {
                string mode = (args["che_do"]?.GetValue<string>() ?? "replace").Trim().ToLowerInvariant();
                if (mode is not ("replace" or "append" or "update" or "remove" or "confirm"))
                    mode = "replace";

                var existingDraft = await GetActivePendingOrderForTableAsync(maBan);
                if (mode == "confirm")
                {
                    if (existingDraft == null)
                    {
                        return Ok(new
                        {
                            success = false,
                            action = "NONE",
                            toolResult = new { success = false, message = "Hiện không có đơn nháp để xác nhận." },
                            suggestedItems,
                            pendingOrder = (object?)null
                        });
                    }

                    var confirmResult = await ThucThiChotDonBanNhap(existingDraft, sanPhams, req.UserTranscript ?? string.Empty);
                    if (confirmResult is ObjectResult objectResult)
                    {
                        bool ok = objectResult.StatusCode == null || (objectResult.StatusCode >= 200 && objectResult.StatusCode < 300);
                        JsonObject? confirmationNode = objectResult.Value == null
                            ? null
                            : JsonSerializer.SerializeToNode(objectResult.Value) as JsonObject;
                        JsonNode toolResult = confirmationNode?["toolResult"]?.DeepClone()
                            ?? new JsonObject { ["success"] = ok };

                        return Ok(new
                        {
                            success = ok,
                            action = ok ? "ORDER_ADDED" : "NONE",
                            toolResult,
                            suggestedItems,
                            pendingOrder = (object?)null
                        });
                    }

                    return Ok(new { success = false, action = "NONE", toolResult = new { success = false, message = "Không thể xác nhận đơn." }, suggestedItems, pendingOrder = (object?)null });
                }

                var items = ParseAiOrderItems(args["danh_sach_mon"]?.AsArray(), sanPhams);
                exec = await CapNhatDonNhapTheoCheDoAsync(maBan, items, mode, existingDraft);
                if (exec.Action == "ORDER_CONFIRMATION_REQUIRED")
                    pendingOrder = JsonNode.Parse(JsonSerializer.Serialize(exec.Result));
            }
            else
            {
                exec = toolName switch
                {
                    "tra_cuu_thuc_don" => await ToolTraCuuThucDon(args, maBan, sanPhams, suggestedItems),
                    "goi_y_mon" => ToolGoiYMon(args, maBan, sanPhams, suggestedItems),
                    "goi_nhan_vien" => await ToolGoiNhanVien(args, maBan),
                    "yeu_cau_thanh_toan" => await ToolYeuCauThanhToan(args, maBan),
                    _ => (new { success = false, message = "Công cụ không được hỗ trợ." }, "NONE")
                };
            }

            return Ok(new
            {
                success = true,
                toolResult = exec.Result,
                action = exec.Action,
                suggestedItems,
                pendingOrder
            });
        }

        // 1. Mở trang đặt món từ QR: /DatMon?maBan=2&token=...
        public async Task<IActionResult> Index(int? id, [FromQuery] int? maBan, [FromQuery] string? token)
        {
            int? resolvedId = maBan ?? id;
            if (!resolvedId.HasValue && int.TryParse(Request.Query["maBan"], out int qMaBan))
            {
                resolvedId = qMaBan;
            }

            Ban? ban = null;
            var allBans = await _context.Bans.OrderBy(b => b.MaBan).ToListAsync();

            if (resolvedId.HasValue)
            {
                string numStr = resolvedId.Value.ToString();
                string paddedStr = numStr.PadLeft(2, '0');

                ban = allBans.FirstOrDefault(b =>
                    Regex.IsMatch(b.TenBan.Trim(), $@"(?:bàn|ban)\s*(?:số\s*)?0*{Regex.Escape(numStr)}$", RegexOptions.IgnoreCase) ||
                    b.TenBan.Trim() == paddedStr ||
                    b.TenBan.Trim() == numStr);

                if (ban == null)
                {
                    ban = allBans.FirstOrDefault(b => b.MaBan == resolvedId.Value);
                }

            }

            if (ban == null && resolvedId.HasValue)
                return NotFound("Không tìm thấy bàn tương ứng với mã QR. Vui lòng quét lại mã QR tại bàn.");

            if (ban == null)
                ban = allBans.FirstOrDefault(b => Regex.IsMatch(b.TenBan, @"0*1$")) ?? allBans.FirstOrDefault();

            if (ban == null)
            {
                return Content("Chưa có dữ liệu bàn trong hệ thống. Vui lòng tạo bàn ở trang Admin.");
            }

            // Trang đặt món và toàn bộ API dùng chung một mã QR xác thực.
            if (string.IsNullOrWhiteSpace(ban.MaQR))
            {
                ban.MaQR = Guid.NewGuid().ToString("N").Substring(0, 8);
                await _context.SaveChangesAsync();
            }

            var qrAccess = await ValidateTableQrAccessAsync(ban.MaBan, token);
            if (!qrAccess.IsValid)
            {
                return Content(qrAccess.ErrorMessage);
            }

            var danhMucs = await _context.DanhMucs.AsNoTracking().ToListAsync();
            var sanPhams = await GetCachedMenuAsync();

            var hoaDonHienTai = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons!)
                .ThenInclude(c => c.SanPham)
                .FirstOrDefaultAsync(h => h.MaBan == ban.MaBan && h.TrangThai == "DangPhucVu");

            ViewBag.Ban = ban;
            ViewBag.QrToken = ban.MaQR;
            ViewBag.DanhMucs = danhMucs;
            ViewBag.HoaDonHienTai = hoaDonHienTai;

            return View(sanPhams);
        }

        // 2. API Xác nhận đặt món từ Giỏ hàng
        [HttpPost]
        public async Task<IActionResult> XacNhanDatMon([FromBody] DatMonRequest req)
        {
            if (req == null || req.Items == null || req.Items.Count == 0)
                return BadRequest(new { success = false, message = "Giỏ hàng đang trống!" });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });
            if (req.Items.Count > 50)
                return BadRequest(new { success = false, message = "Giỏ hàng có quá nhiều dòng món." });

            if (req.Items.Any(x => x.SoLuong <= 0 || x.SoLuong > 50 || x.MaSanPham <= 0))
                return BadRequest(new { success = false, message = "Số lượng hoặc mã sản phẩm trong giỏ hàng không hợp lệ." });

            var tableLock = TableOrderLocks.GetOrAdd(req.MaBan, _ => new SemaphoreSlim(1, 1));
            await tableLock.WaitAsync();
            try
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    var ban = auth.Ban;
                    var productIds = req.Items.Select(x => x.MaSanPham).Distinct().ToList();
                    var products = await _context.SanPhams
                        .Include(x => x.DanhMuc)
                        .Where(x => productIds.Contains(x.MaSanPham) && x.DangBan)
                        .ToDictionaryAsync(x => x.MaSanPham);

                    var unavailable = req.Items
                        .Where(x => !products.ContainsKey(x.MaSanPham))
                        .Select(x => x.MaSanPham)
                        .Distinct()
                        .ToList();
                    if (unavailable.Count > 0)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { success = false, message = "Một số món trong giỏ không còn bán. Bạn tải lại thực đơn và chọn lại nhé!", unavailableProductIds = unavailable });
                    }

                    var hoaDon = await LayHoacTaoHoaDonBan(ban);
                    decimal tongCongThem = 0m;
                    int tongSoLuongHopLe = 0;

                    foreach (var item in req.Items)
                    {
                        var sp = products[item.MaSanPham];
                        bool isFood = LaMonAn(sp);
                        string size = "";
                        if (!isFood)
                        {
                            string requestedSize = (item.Size ?? "").Trim().ToUpperInvariant();
                            size = requestedSize is "S" or "M" or "L" ? requestedSize : "M";
                        }

                        bool hasPearl = !isFood && item.CoTranChau;
                        decimal donGia = sp.DonGia + (!isFood && size == "L" ? 10000m : 0m) + (hasPearl ? 10000m : 0m);

                        string note = (item.GhiChu ?? "").Trim();
                        note = Regex.Replace(note, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                        if (hasPearl && !note.Contains("trân châu", StringComparison.OrdinalIgnoreCase))
                            note = string.IsNullOrWhiteSpace(note) ? "Trân châu" : note + ", Trân châu";
                        if (!isFood)
                            note = $"Size {size}, {(string.IsNullOrWhiteSpace(note) ? "Đường thường, Đá thường" : note)}";
                        else if (string.IsNullOrWhiteSpace(note))
                            note = "Phục vụ ngay";

                        tongCongThem += donGia * item.SoLuong;
                        tongSoLuongHopLe += item.SoLuong;
                        await ThemHoacCongDonChiTietHoaDon(hoaDon.MaHoaDon, sp.MaSanPham, item.SoLuong, donGia, note);
                    }

                    hoaDon.TongTien += tongCongThem;
                    if (ban.TrangThai == "Trong") ban.TrangThai = "DangSuDung";
                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    await _hubContext.Clients.All.SendAsync("NhanDonMoi", ban.TenBan, $"{ban.TenBan} vừa đặt {tongSoLuongHopLe} món mới!");
                    await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");
                    return Ok(new { success = true, maHoaDon = hoaDon.MaHoaDon, tongTien = hoaDon.TongTien });
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi lưu giỏ hàng cho bàn {MaBan}.", req.MaBan);
                return StatusCode(500, new { success = false, message = "Chưa lưu được đơn hàng. Bạn thử gửi lại nhé!" });
            }
            finally
            {
                tableLock.Release();
            }
        }

        // 3. API AI AGENT BARISTA ĐA LƯỢT (Tin nhắn văn bản + Bộ nhớ ngữ cảnh phiên bàn)
        [HttpPost]
        public async Task<IActionResult> TuVanRobot([FromBody] RobotChatRequest req)
        {
            if (req == null)
                return BadRequest(new { success = false, reply = "Thiếu nội dung yêu cầu." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, reply = auth.ErrorMessage, action = "NONE" });

            string msg = (req.TinNhan ?? "").Trim();
            if (string.IsNullOrEmpty(msg))
            {
                string emptyReply = "Dạ chào bạn! Bạn muốn dùng đồ uống gì hôm nay để mình tư vấn hoặc lên đơn giúp bạn nhé?";
                return Ok(new
                {
                    reply = emptyReply,
                    audioBase64 = await SynthesizeTtsBase64Async(emptyReply),
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = auth.Ban;
            int maBan = ban.MaBan;
            string tenBanHienThi = ban.TenBan;

            var sanPhams = await GetCachedMenuAsync();
            var pendingDraft = await GetActivePendingOrderForTableAsync(maBan);

            if (pendingDraft != null)
            {
                if (IsAffirmativeSpeech(msg))
                {
                    AppendSessionTurn(maBan, "user", msg);
                    return await ThucThiChotDonBanNhap(pendingDraft, sanPhams, msg);
                }
                if (IsNegativeSpeech(msg))
                {
                    AppendSessionTurn(maBan, "user", msg);
                    await ClearPendingOrdersForTableAsync(maBan);
                    string cancelReply = "Dạ không sao ạ, mình đã hủy bản nháp vừa rồi. Bạn muốn đổi sang món gì thì nói hoặc nhắn lại giúp mình nhé!";
                    AppendSessionTurn(maBan, "assistant", cancelReply);
                    return Ok(new
                    {
                        transcript = msg,
                        reply = cancelReply,
                        audioBase64 = await SynthesizeTtsBase64Async(cancelReply),
                        action = "NONE",
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = (object?)null
                    });
                }
            }

            // Khớp nhanh khi khách gọi thẳng tên món mới (không phải câu sửa đơn nháp hay câu hỏi)
            string normMsg = NormalizeProductText(msg);
            bool isModificationOrContext = normMsg.Contains("doi ") || normMsg.Contains("sua ") ||
                                           normMsg.Contains("bo ") || normMsg.Contains("xoa ") ||
                                           normMsg.Contains("vua roi") || normMsg.Contains("mon do") ||
                                           normMsg.Contains("thu ") || normMsg.Contains("nua");
            bool isQuestionOrSuggest = normMsg.Contains("goi y") || normMsg.Contains("tu van") ||
                                       normMsg.Contains("co gi") || normMsg.Contains("menu") ||
                                       normMsg.Contains("bao nhieu") || normMsg.Contains("gia") ||
                                       normMsg.Contains("ngan sach") || normMsg.Contains("it ngot") ||
                                       normMsg.Contains("don hang") || normMsg.Contains("xong chua");

            if (!isQuestionOrSuggest && !isModificationOrContext && pendingDraft == null)
            {
                var extractedItems = ExtractOrderedItems(msg, sanPhams);
                if (extractedItems.Count > 0)
                {
                    AppendSessionTurn(maBan, "user", msg);
                    var fastExec = await TaoDonChoXacNhanNhieuMonAsync(extractedItems, maBan, mergeWithExisting: false);
                    string fastReply = BuildVoiceToolReply(fastExec.Action, fastExec.Result, tenBanHienThi);
                    AppendSessionTurn(maBan, "assistant", fastReply);
                    var pendingNode = JsonNode.Parse(JsonSerializer.Serialize(fastExec.Result));
                    return Ok(new
                    {
                        transcript = msg,
                        reply = fastReply,
                        audioBase64 = await SynthesizeTtsBase64Async(fastReply),
                        action = fastExec.Action,
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = pendingNode
                    });
                }
            }

            string apiKey = _config["Gemini:ApiKey"] ?? "";
            string model = GetGeminiModel();

            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI"))
            {
                return await XuLyDuPhongKhongCoKey(msg, maBan, sanPhams);
            }

            return await XuLyAiAgent(ban, maBan, sanPhams, apiKey, model, textInput: msg);
        }

        // API xác nhận bản nháp đặt món
        [HttpPost]
        public async Task<IActionResult> XacNhanDonRobot([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req == null)
                return BadRequest(new { success = false, reply = "Không tìm thấy đơn cần xác nhận.", action = "NONE" });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, reply = auth.ErrorMessage, action = "NONE" });

            var draft = await GetActivePendingOrderForTableAsync(req.MaBan, req.Token);
            if (draft == null)
                return BadRequest(new { success = false, reply = "Yêu cầu xác nhận đã hết hạn. Bạn vui lòng gọi món lại nhé!", action = "NONE" });

            var sanPhams = await GetCachedMenuAsync();

            return await ThucThiChotDonBanNhap(draft, sanPhams, "");
        }

        private async Task<IActionResult> ThucThiChotDonBanNhap(
            PendingRobotOrder draft,
            List<SanPham> sanPhams,
            string transcript)
        {
            var tableLock = TableOrderLocks.GetOrAdd(draft.MaBan, _ => new SemaphoreSlim(1, 1));
            await tableLock.WaitAsync();
            try
            {
                var currentDraft = await GetActivePendingOrderForTableAsync(draft.MaBan, draft.Token);
                if (currentDraft == null)
                    return BadRequest(new { success = false, reply = "Đơn nháp không tồn tại, đã hết hạn hoặc token không hợp lệ.", action = "NONE" });
                if (currentDraft.Items == null || currentDraft.Items.Count == 0)
                    return BadRequest(new { success = false, reply = "Bản nháp chưa có món nào. Bạn vui lòng gọi món lại nhé!", action = "NONE" });

                // Luôn đọc lại sản phẩm và giá từ DB tại thời điểm chốt đơn.
                var productIds = currentDraft.Items.Select(x => x.MaSanPham).Distinct().ToList();
                var freshProducts = await _context.SanPhams
                    .Include(x => x.DanhMuc)
                    .AsNoTracking()
                    .Where(x => productIds.Contains(x.MaSanPham) && x.DangBan)
                    .ToDictionaryAsync(x => x.MaSanPham);

                var unavailable = currentDraft.Items
                    .Where(x => !freshProducts.ContainsKey(x.MaSanPham))
                    .Select(x => x.TenSanPham)
                    .Distinct()
                    .ToList();
                if (unavailable.Count > 0)
                {
                    string unavailableText = string.Join(", ", unavailable);
                    return BadRequest(new
                    {
                        success = false,
                        reply = $"Các món {unavailableText} hiện không còn bán. Đơn nháp vẫn được giữ nguyên, bạn chỉnh sửa món giúp mình nhé!",
                        action = "NONE",
                        pendingOrder = new { token = currentDraft.Token, items = currentDraft.Items, tongTienDuKien = currentDraft.TongTienDuKien }
                    });
                }

                var ban = await _context.Bans.FirstOrDefaultAsync(x => x.MaBan == currentDraft.MaBan);
                if (ban == null)
                    return BadRequest(new { success = false, reply = "Không tìm thấy thông tin bàn. Bạn thử lại nhé!", action = "NONE" });

                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    var hoaDon = await LayHoacTaoHoaDonBan(ban);
                    decimal tongCongThem = 0m;
                    var addedItemsSummary = new List<object>();

                    foreach (var item in currentDraft.Items)
                    {
                        var sp = freshProducts[item.MaSanPham];
                        bool isFood = LaMonAn(sp);
                        string size = isFood ? "" : (string.IsNullOrWhiteSpace(item.Size) ? "M" : item.Size.Trim().ToUpperInvariant());
                        if (!isFood && size is not ("S" or "M" or "L")) size = "M";

                        bool hasPearl = !isFood && item.CoTranChau;
                        decimal donGia = sp.DonGia + (!isFood && size == "L" ? 10000m : 0m) + (hasPearl ? 10000m : 0m);

                        string note = isFood
                            ? (string.IsNullOrWhiteSpace(item.GhiChu) ? "Phục vụ ngay" : item.GhiChu.Trim())
                            : (item.GhiChu ?? "Đường thường, Đá thường").Trim();
                        note = Regex.Replace(note, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                        if (hasPearl && !note.Contains("trân châu", StringComparison.OrdinalIgnoreCase))
                            note = string.IsNullOrWhiteSpace(note) ? "Trân châu" : note + ", Trân châu";
                        string fullNote = isFood ? note : $"Size {size}, {(string.IsNullOrWhiteSpace(note) ? "Đường thường, Đá thường" : note)}";

                        await ThemHoacCongDonChiTietHoaDon(hoaDon.MaHoaDon, sp.MaSanPham, item.SoLuong, donGia, fullNote);
                        tongCongThem += donGia * item.SoLuong;
                        addedItemsSummary.Add(new
                        {
                            maSanPham = sp.MaSanPham,
                            tenSanPham = sp.TenSanPham,
                            soLuong = item.SoLuong,
                            size,
                            coTranChau = hasPearl,
                            donGia,
                            ghiChu = fullNote
                        });
                    }

                    hoaDon.TongTien += tongCongThem;
                    if (ban.TrangThai == "Trong") ban.TrangThai = "DangSuDung";

                    var draftRecords = await _context.YeuCauHoTros
                        .Where(x => x.MaBan == currentDraft.MaBan && x.LoaiYeuCau == "RobotDraft")
                        .ToListAsync();
                    if (draftRecords.Count > 0)
                        _context.YeuCauHoTros.RemoveRange(draftRecords);

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    // Chỉ xóa RAM sau khi hóa đơn và trạng thái draft đã commit thành công.
                    PendingRobotOrders.TryRemove(currentDraft.Token, out _);

                    var firstItem = currentDraft.Items.First();
                    string notifText = currentDraft.Items.Count > 1
                        ? $"[Bé Phin AI] {ban.TenBan} vừa đặt {currentDraft.Items.Sum(x => x.SoLuong)} món ({string.Join(", ", currentDraft.Items.Select(x => $"{x.SoLuong} {x.TenSanPham}"))})!"
                        : $"[Bé Phin AI] {ban.TenBan} vừa đặt {firstItem.SoLuong} {firstItem.TenSanPham}{(string.IsNullOrEmpty(firstItem.Size) ? "" : $" ({firstItem.Size})")}!";
                    await _hubContext.Clients.All.SendAsync("NhanDonMoi", ban.TenBan, notifText);
                    await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

                    var orderResult = new
                    {
                        success = true,
                        items = addedItemsSummary,
                        tenSanPham = firstItem.TenSanPham,
                        soLuong = firstItem.SoLuong,
                        size = firstItem.Size,
                        tongHoaDonBan = hoaDon.TongTien
                    };
                    string replyText = BuildVoiceToolReply("ORDER_ADDED", orderResult, ban.TenBan);
                    AppendSessionTurn(currentDraft.MaBan, "assistant", replyText);

                    return Ok(new
                    {
                        success = true,
                        transcript,
                        reply = replyText,
                        audioBase64 = await SynthesizeTtsBase64Async(replyText),
                        action = "ORDER_ADDED",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = (object?)null,
                        toolResult = orderResult
                    });
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi khi chốt đơn nháp cho bàn {MaBan}; đơn nháp vẫn được giữ.", draft.MaBan);
                return StatusCode(500, new
                {
                    success = false,
                    reply = "Dạ hệ thống chưa lưu đơn thành công. Đơn nháp vẫn được giữ, bạn thử xác nhận lại giúp mình nhé!",
                    action = "NONE"
                });
            }
            finally
            {
                tableLock.Release();
            }
        }

        [HttpPost]
        public async Task<IActionResult> HuyDonChoXacNhan([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req == null)
                return BadRequest(new { success = false, message = "Thiếu thông tin đơn nháp." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            if (string.IsNullOrWhiteSpace(req.Token))
                return BadRequest(new { success = false, message = "Thiếu mã đơn nháp cần hủy." });

            var draft = await GetActivePendingOrderForTableAsync(req.MaBan, req.Token);
            if (draft == null)
                return BadRequest(new { success = false, message = "Đơn nháp không tồn tại hoặc mã xác nhận không đúng." });

            if (!await ClearPendingOrdersForTableAsync(req.MaBan))
                return StatusCode(500, new { success = false, message = "Chưa hủy được đơn nháp do lỗi lưu dữ liệu. Bạn thử lại nhé!" });

            string replyText = "Dạ không sao ạ, mình chưa thêm món vào đơn. Bạn nói lại món muốn gọi giúp mình nhé!";
            AppendSessionTurn(req.MaBan, "assistant", replyText);

            return Ok(new
            {
                success = true,
                reply = replyText,
                audioBase64 = await SynthesizeTtsBase64Async(replyText),
                action = "NONE",
                shouldListenNext = true,
                suggestedItems = Array.Empty<object>()
            });
        }

        // XỬ LÝ GIỌNG NÓI WAV ĐA LƯỢT VỚI NGỮ CẢNH PHIÊN BÀN
        [HttpPost]
        [RequestSizeLimit(12 * 1024 * 1024)]
        public async Task<IActionResult> TuVanRobotGiongNoi(
            [FromForm] IFormFile? audio,
            [FromForm] int maBan,
            [FromForm] string? qrToken)
        {
            var auth = await ValidateTableQrAccessAsync(maBan, qrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, reply = auth.ErrorMessage, action = "NONE" });

            if (audio == null || audio.Length == 0)
            {
                string replyText = "Dạ mình chưa nhận được âm thanh. Bạn chạm vào mình và nói lại nhé!";
                return Ok(new
                {
                    transcript = "",
                    reply = replyText,
                    audioBase64 = await SynthesizeTtsBase64Async(replyText),
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = auth.Ban;
            int resolvedMaBan = ban.MaBan;
            string tenBan = ban.TenBan;

            var sanPhams = await GetCachedMenuAsync();

            string apiKey = (_config["Gemini:ApiKey"] ?? "").Trim();
            string model = GetGeminiModel();

            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI", StringComparison.OrdinalIgnoreCase))
            {
                return Ok(new
                {
                    transcript = "",
                    reply = "Hệ thống chưa được cấu hình Gemini API Key. Bạn nhập tin nhắn bên dưới giúp mình nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            try
            {
                byte[] audioBytes;
                await using (var ms = new MemoryStream())
                {
                    await audio.CopyToAsync(ms);
                    audioBytes = ms.ToArray();
                }

                if (!IsWavFile(audioBytes))
                {
                    return Ok(new
                    {
                        transcript = "",
                        reply = "Âm thanh chưa đúng định dạng. Bạn tải lại trang và thử nói lại nhé!",
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                var existingDraft = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                string sessionContext = BuildSessionContextSummary(resolvedMaBan, sanPhams, existingDraft);

                string menuCompact = string.Join("\n", sanPhams.Select(s =>
                    $"{s.MaSanPham}|{s.TenSanPham}|{s.DanhMuc?.TenDanhMuc}|{(LaMonAn(s) ? "Food" : "Drink")}|{s.DonGia:0}"));

                string singleStepPrompt = $@"Bạn là Bé Phin AI – nhân viên Barista ảo thông minh, bán hàng tinh tế tại {tenBan} (CoffeeHub).
Nghe file âm thanh của khách kết hợp NGỮ CẢNH PHIÊN BÀN và THỰC ĐƠN để trả về DUY NHẤT 1 JSON hợp lệ (không markdown):
{{
  ""transcript"": ""câu khách vừa nói bằng tiếng Việt"",
  ""tool"": ""tra_cuu_thuc_don | goi_y_mon | them_mon_vao_ban | goi_nhan_vien | yeu_cau_thanh_toan | confirm_yes | confirm_no | chat"",
  ""draft_mode"": ""replace | append | update | remove"",
  ""items"": [
    {{
      ""ma_san_pham"": 0,
      ""so_luong"": 1,
      ""size"": ""M"",
      ""ghi_chu"": """"
    }}
  ],
  ""tu_khoa"": """",
  ""ngan_sach"": 0,
  ""khau_vi"": """",
  ""noi_dung"": """",
  ""suggested_ids"": [123, 456],
  ""reply"": ""câu trả lời tự nhiên, ấm áp, ngắn gọn (1-2 câu)""
}}

NGỮ CẢNH PHIÊN BÀN HIỆN TẠI:
{sessionContext}

CÁC QUY TẮC PHÂN LOẠI YÊU CẦU:
1. `confirm_yes`: Khi ĐƠN NHÁP đang có món và khách đồng ý xác nhận (đúng, vâng, ok, chốt, gửi đi, chuẩn...).
2. `confirm_no`: Khi ĐƠN NHÁP đang có món và khách hủy toàn bộ (không, sai rồi, hủy đơn...).
3. `them_mon_vao_ban`: Khi khách đặt món mới, gọi thêm món, chọn từ danh sách vừa gợi ý (VD: 'cho mình ly thứ 2', 'lấy món đầu tiên'), hoặc chỉnh sửa đơn nháp (VD: 'thêm 1 bánh sừng bò' -> draft_mode='append'; 'đổi bạc xỉu sang size L ít đá' -> draft_mode='update'; 'bỏ trà đào đi' -> draft_mode='remove'; gọi mới hoàn toàn -> draft_mode='replace'). Nếu đang có đơn nháp và khách yêu cầu đổi size, số lượng, topping, ghi chú, thêm hoặc bỏ món thì BẮT BUỘC gọi `them_mon_vao_ban`, không được chọn `chat`. Chỉ được nói đã cập nhật sau khi công cụ trả kết quả thành công. Không bịa món ngoài thực đơn.
4. `goi_y_mon`: Khi khách hỏi gợi ý theo ngân sách (VD: 'có 60 nghìn uống gì'), khẩu vị (ít ngọt, thanh mát, đậm cà phê), hoặc combo đồ uống + bánh. Điền ngan_sach (số tiền VND nếu có) và khau_vi.
5. `tra_cuu_thuc_don`: Khi khách hỏi giá món, tình trạng đang bán, so sánh món, hoặc hỏi tiến độ đơn hàng đã đặt tại bàn ('đơn xong chưa', 'pha tới đâu rồi').
6. `goi_nhan_vien`: Khi khách gọi phục vụ, xin thêm nước lọc, khăn giấy, thìa dĩa.

QUY TẮC ĐỒNG BỘ GỢI Ý VỚI THỰC ĐƠN:
- Nếu `tool` là `goi_y_mon` hoặc khách đang tra cứu/gợi ý các món trong thực đơn (không phải hỏi tiến độ đơn), hãy chọn từ 1 đến 3 `MaSanPham` CÓ THẬT trong THỰC ĐƠN và điền vào `suggested_ids` dưới dạng mảng số nguyên.
- `reply` chỉ được nhắc đến đúng tên các món có trong `suggested_ids`; không tự nghĩ tên món, không nêu món khác.
- Nếu khách hỏi tiến độ đơn hàng thì `suggested_ids` phải là [] vì không gợi ý món.
- Nếu không có món phù hợp hoặc không chắc mã sản phẩm, trả `suggested_ids`: [] và không tự bịa món.
7. `yeu_cau_thanh_toan`: Khi khách yêu cầu tính tiền / thanh toán.
8. Nếu âm thanh không có tiếng người nói rõ: transcript="""", tool=""chat"".

THỰC ĐƠN (MaSanPham|Ten|DanhMuc|Loai|Gia):
{menuCompact}";

                string endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(apiKey)}";

                var payload = new JsonObject
                {
                    ["contents"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["parts"] = new JsonArray
                            {
                                new JsonObject { ["text"] = singleStepPrompt },
                                new JsonObject
                                {
                                    ["inline_data"] = new JsonObject
                                    {
                                        ["mime_type"] = "audio/wav",
                                        ["data"] = Convert.ToBase64String(audioBytes)
                                    }
                                }
                            }
                        }
                    },
                    ["generationConfig"] = new JsonObject
                    {
                        ["temperature"] = 0.15,
                        ["responseMimeType"] = "application/json"
                    }
                };

                using var res = await _httpClient.PostAsync(
                    endpoint,
                    new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));

                string rawBody = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    int statusCode = (int)res.StatusCode;
                    string logBody = rawBody.Length > 2500 ? rawBody.Substring(0, 2500) : rawBody;
                    _logger.LogWarning("Gemini voice request failed. HTTP={Status}; Model={Model}; Body={Body}",
                        statusCode, model, logBody);

                    string errReply = statusCode switch
                    {
                        429 => "Dạ trợ lý đang chạm giới hạn lượt xử lý. Bạn đợi một chút rồi nói lại giúp mình nhé!",
                        404 => "Dạ mô hình trợ lý đang được cấu hình chưa khả dụng. Bạn vui lòng báo nhân viên hỗ trợ giúp mình nhé!",
                        401 or 403 => "Dạ trợ lý AI đang gặp lỗi xác thực. Bạn vui lòng báo nhân viên hỗ trợ giúp mình nhé!",
                        _ => "Dạ đường truyền tới trợ lý đang gặp sự cố. Bạn thử nói lại giúp mình nhé!"
                    };

                    return Ok(new
                    {
                        transcript = "",
                        reply = errReply,
                        audioBase64 = await SynthesizeTtsBase64Async(errReply),
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                var doc = JsonNode.Parse(rawBody);
                string jsonText = doc?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "{}";
                var ai = JsonNode.Parse(jsonText);

                string transcript = (ai?["transcript"]?.GetValue<string>() ?? "").Trim();
                string toolName = (ai?["tool"]?.GetValue<string>() ?? "chat").Trim().ToLowerInvariant();
                string draftMode = (ai?["draft_mode"]?.GetValue<string>() ?? "replace").Trim().ToLowerInvariant();
                string reply = Regex.Replace((ai?["reply"]?.GetValue<string>() ?? "").Trim(), @"[*#_`]", "");
                string normalizedTranscript = NormalizeProductText(transcript);

                // Không để AI chỉ trả lời chat khi khách đang yêu cầu sửa đơn nháp.
                // Việc ép tool chỉ áp dụng khi bàn thực sự đang có đơn nháp.
                if (existingDraft != null && IsLikelyDraftChangeRequest(normalizedTranscript) &&
                    toolName != "confirm_yes" && toolName != "confirm_no" &&
                    toolName != "goi_nhan_vien" && toolName != "yeu_cau_thanh_toan")
                {
                    toolName = "them_mon_vao_ban";
                    draftMode = InferDraftEditMode(normalizedTranscript);
                    _logger.LogInformation("Ép voice intent thành sửa đơn nháp. Table={MaBan}; Mode={Mode}; Transcript={Transcript}",
                        resolvedMaBan, draftMode, transcript);
                }

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    string unclearReply = existingDraft != null
                        ? "Mình chưa nghe rõ câu trả lời. Nếu đúng đơn vừa rồi thì bạn nói Đúng giúp mình nhé!"
                        : "Dạ mình chưa nghe rõ lời bạn. Bạn nói gần micro hơn và thử lại nhé!";
                    return Ok(new
                    {
                        transcript = "",
                        reply = unclearReply,
                        audioBase64 = await SynthesizeTtsBase64Async(unclearReply),
                        action = "NONE",
                        shouldListenNext = existingDraft != null,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                AppendSessionTurn(resolvedMaBan, "user", transcript);

                // Không có đơn nháp thì không được giả vờ sửa đơn đã gửi xuống quầy.
                // Việc sửa hóa đơn/đơn đã chốt cần nhân viên xử lý ở hệ thống nghiệp vụ.
                string inferredDraftMode = InferDraftEditMode(normalizedTranscript);
                if (existingDraft == null && IsLikelyDraftChangeRequest(normalizedTranscript) &&
                    (inferredDraftMode == "update" || inferredDraftMode == "remove"))
                {
                    string noDraftEditReply = "Dạ hiện tại mình không tìm thấy đơn nháp đang chờ xác nhận. Có thể đơn đã được gửi xuống quầy rồi ạ, nên Bé Phin chưa thể tự đổi món hoặc size đã gửi. Bạn vui lòng gọi nhân viên hỗ trợ điều chỉnh giúp mình nhé!";
                    AppendSessionTurn(resolvedMaBan, "assistant", noDraftEditReply);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = noDraftEditReply,
                        audioBase64 = await SynthesizeTtsBase64Async(noDraftEditReply),
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (existingDraft != null && (toolName == "confirm_yes" || IsAffirmativeSpeech(transcript)))
                {
                    return await ThucThiChotDonBanNhap(existingDraft, sanPhams, transcript);
                }

                if (existingDraft != null && (toolName == "confirm_no" || IsNegativeSpeech(transcript)))
                {
                    await ClearPendingOrdersForTableAsync(resolvedMaBan);
                    string cancelReply = "Dạ không sao ạ, mình đã hủy đơn nháp vừa rồi. Bạn muốn gọi món gì thì nói lại giúp mình nhé!";
                    AppendSessionTurn(resolvedMaBan, "assistant", cancelReply);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = cancelReply,
                        audioBase64 = await SynthesizeTtsBase64Async(cancelReply),
                        action = "NONE",
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = (object?)null
                    });
                }

                if (toolName == "them_mon_vao_ban")
                {
                    var parsedItems = ParseAiOrderItems(ai?["items"]?.AsArray(), sanPhams);
                    if (parsedItems.Count == 0)
                        parsedItems = ExtractOrderedItems(transcript, sanPhams);

                    // Với chế độ update, chỉ coi size/topping là thay đổi khi khách thật sự nói ra.
                    // Tránh việc AI tự điền size M hoặc co_tran_chau=false rồi ghi đè lựa chọn cũ.
                    if (draftMode == "update" && parsedItems.Count > 0)
                    {
                        bool hasExplicitSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out string spokenSize);
                        bool mentionsPearl = Regex.IsMatch(normalizedTranscript, @"\btran chau\b");
                        bool rejectsPearl = Regex.IsMatch(normalizedTranscript, @"\b(khong|bo|huy)\s+tran chau\b");
                        bool hasExplicitDrinkPreference = Regex.IsMatch(normalizedTranscript,
                            @"\b(it duong|nhieu duong|khong duong|duong thuong|it da|nhieu da|khong da|da thuong)\b");

                        foreach (var updateItem in parsedItems)
                        {
                            var matchedProduct = sanPhams.FirstOrDefault(x => x.MaSanPham == updateItem.MaSanPham);
                            bool isFood = matchedProduct != null && LaMonAn(matchedProduct);
                            updateItem.HasExplicitSize = !isFood && hasExplicitSize;
                            if (updateItem.HasExplicitSize)
                                updateItem.Size = spokenSize;

                            updateItem.HasExplicitTopping = !isFood && mentionsPearl;
                            if (updateItem.HasExplicitTopping)
                                updateItem.CoTranChau = mentionsPearl && !rejectsPearl;

                            if (!isFood && !hasExplicitDrinkPreference)
                                updateItem.GhiChu = string.Empty;
                        }
                    }

                    // Nếu khách chỉ nói đổi size/topping mà không nhắc tên món,
                    // chỉ tự suy ra món khi đơn nháp có đúng một món. Không để AI đoán nhầm
                    // một món khác trong thực đơn rồi cập nhật sai đơn đang chờ.
                    if (draftMode == "update" && existingDraft != null)
                    {
                        bool hasExplicitSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out string spokenSize);
                        bool hasExplicitTopping = Regex.IsMatch(normalizedTranscript, @"\btran chau\b");

                        if (hasExplicitSize || hasExplicitTopping)
                        {
                            bool transcriptMentionsMenuProduct = sanPhams.Any(x =>
                                !string.IsNullOrWhiteSpace(x.TenSanPham) &&
                                normalizedTranscript.Contains(NormalizeProductText(x.TenSanPham), StringComparison.Ordinal));

                            var mentionedDraftItems = existingDraft.Items
                                .Where(x => !string.IsNullOrWhiteSpace(x.TenSanPham) &&
                                    normalizedTranscript.Contains(NormalizeProductText(x.TenSanPham), StringComparison.Ordinal))
                                .ToList();

                            PendingOrderItem? targetDraftItem = mentionedDraftItems.Count == 1
                                ? mentionedDraftItems[0]
                                : (!transcriptMentionsMenuProduct && existingDraft.Items.Count == 1
                                    ? existingDraft.Items[0]
                                    : null);

                            if (targetDraftItem == null && !transcriptMentionsMenuProduct && existingDraft.Items.Count > 1)
                            {
                                // Nhiều món trong đơn mà khách không nêu tên: không cập nhật theo phỏng đoán của AI.
                                parsedItems.Clear();
                            }
                            else if (targetDraftItem != null && !parsedItems.Any(x => x.MaSanPham == targetDraftItem.MaSanPham))
                            {
                                // Bỏ mã món AI tự đoán; dùng đúng món đã có trong đơn nháp.
                                parsedItems.Clear();
                                var targetProduct = sanPhams.FirstOrDefault(x => x.MaSanPham == targetDraftItem.MaSanPham);
                                bool isFood = targetProduct != null && LaMonAn(targetProduct);
                                if (!isFood)
                                {
                                    bool rejectsPearl = Regex.IsMatch(normalizedTranscript, @"\b(khong|bo|huy)\s+tran chau\b");
                                    parsedItems.Add(new PendingOrderItem
                                    {
                                        MaSanPham = targetDraftItem.MaSanPham,
                                        TenSanPham = targetDraftItem.TenSanPham,
                                        Size = hasExplicitSize ? spokenSize : targetDraftItem.Size,
                                        HasExplicitSize = hasExplicitSize,
                                        SoLuong = targetDraftItem.SoLuong,
                                        DonGiaCoBan = targetDraftItem.DonGiaCoBan,
                                        DonGia = targetDraftItem.DonGia,
                                        CoTranChau = hasExplicitTopping ? !rejectsPearl : targetDraftItem.CoTranChau,
                                        HasExplicitTopping = hasExplicitTopping,
                                        GhiChu = string.Empty
                                    });
                                }
                            }
                        }
                    }

                    if (parsedItems.Count > 0 || (draftMode == "remove" && existingDraft != null))
                    {
                        var draftExec = await CapNhatDonNhapTheoCheDoAsync(resolvedMaBan, parsedItems, draftMode, existingDraft);
                        // Câu trả lời phải phản ánh kết quả backend, không dùng câu AI tự nhận đã sửa đơn.
                        string draftReply = BuildVoiceToolReply(draftExec.Action, draftExec.Result, tenBan);
                        AppendSessionTurn(resolvedMaBan, "assistant", draftReply);

                        JsonNode? pendingNode = draftExec.Action == "ORDER_CONFIRMATION_REQUIRED"
                            ? JsonNode.Parse(JsonSerializer.Serialize(draftExec.Result))
                            : null;

                        return Ok(new
                        {
                            transcript = transcript,
                            reply = draftReply,
                            audioBase64 = await SynthesizeTtsBase64Async(draftReply),
                            action = draftExec.Action,
                            shouldListenNext = draftExec.Action == "ORDER_CONFIRMATION_REQUIRED",
                            suggestedItems = Array.Empty<object>(),
                            pendingOrder = pendingNode
                        });
                    }

                    // Không có dữ liệu backend xác nhận được thì tuyệt đối không phát lại lời AI tự nhận đã sửa.
                    string fallbackAsk;
                    if (existingDraft == null)
                    {
                        fallbackAsk = "Dạ hiện tại mình không tìm thấy đơn nháp đang chờ xác nhận ở bàn này. Có thể đơn đã được gửi xuống quầy rồi ạ. Bạn muốn gọi thêm món mới hay nhờ nhân viên hỗ trợ đổi món?";
                    }
                    else if (existingDraft.Items.Count > 1)
                    {
                        fallbackAsk = "Dạ đơn nháp đang có nhiều món. Bạn nói rõ tên món muốn đổi giúp mình nhé!";
                    }
                    else if (TryGetExplicitSizeFromTranscript(normalizedTranscript, out _))
                    {
                        fallbackAsk = "Dạ món trong đơn nháp hiện tại chưa hỗ trợ đổi size, hoặc mình chưa xác định được món cần sửa. Bạn nhờ nhân viên hỗ trợ giúp mình nhé!";
                    }
                    else
                    {
                        fallbackAsk = "Dạ mình chưa xác định được món hoặc nội dung cần sửa. Bạn nói rõ hơn giúp mình nhé!";
                    }

                    AppendSessionTurn(resolvedMaBan, "assistant", fallbackAsk);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = fallbackAsk,
                        audioBase64 = await SynthesizeTtsBase64Async(fallbackAsk),
                        action = "NONE",
                        shouldListenNext = existingDraft != null,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (toolName == "goi_y_mon" || toolName == "tra_cuu_thuc_don")
                {
                    var suggested = new List<object>();
                    string tuKhoa = ai?["tu_khoa"]?.GetValue<string>() ?? "";
                    string rawTaste = ai?["khau_vi"]?.GetValue<string>() ?? "";
                    string normalizedTaste = NormalizeProductText(rawTaste);
                    bool explicitlyWantsFood = new[] { "combo", "banh", "do an", "an vat", "snack" }
                        .Any(term => normalizedTaste.Contains(term) || normalizedTranscript.Contains(term));
                    string effectiveTaste = explicitlyWantsFood && !normalizedTaste.Contains("do an")
                        ? (rawTaste + " do an").Trim()
                        : rawTaste;
                    var toolArgs = new JsonObject
                    {
                        ["tu_khoa"] = tuKhoa,
                        ["ngan_sach"] = ai?["ngan_sach"]?.GetValue<decimal>() ?? 0m,
                        ["khau_vi"] = effectiveTaste
                    };

                    string normalizedKeyword = NormalizeProductText(tuKhoa);
                    bool isOrderStatusQuery = normalizedKeyword.Contains("don hang") ||
                                              normalizedKeyword.Contains("pha che") ||
                                              normalizedKeyword.Contains("xong chua") ||
                                              normalizedKeyword.Contains("trang thai") ||
                                              normalizedTranscript.Contains("don xong chua") ||
                                              normalizedTranscript.Contains("don hang") ||
                                              normalizedTranscript.Contains("pha toi dau");

                    // Ưu tiên MaSanPham AI chọn, nhưng luôn đối chiếu lại với danh sách sản phẩm
                    // thực tế trong CSDL. Không dùng tên món do AI tự sinh để dựng thẻ.
                    var aiSuggestedIds = isOrderStatusQuery
                        ? new List<int>()
                        : ReadSuggestedProductIds(ai?["suggested_ids"], 3);
                    decimal requestedBudget = ai?["ngan_sach"]?.GetValue<decimal>() ?? 0m;
                    var matchedProducts = aiSuggestedIds
                        .Select(id => sanPhams.FirstOrDefault(sp => sp.MaSanPham == id))
                        .Where(sp => sp != null)
                        .Cast<SanPham>()
                        .Where(sp => requestedBudget <= 0 || sp.DonGia <= requestedBudget)
                        .Where(sp => toolName != "goi_y_mon" || explicitlyWantsFood ||
                            (!LaMonAn(sp) && !NormalizeProductText(sp.TenSanPham).Contains("huong duong")))
                        .ToList();

                    string execAction = "SUGGEST_ITEMS";
                    if (matchedProducts.Count == 0)
                    {
                        var exec = toolName == "goi_y_mon"
                            ? ToolGoiYMon(toolArgs, resolvedMaBan, sanPhams, suggested)
                            : await ToolTraCuuThucDon(toolArgs, resolvedMaBan, sanPhams, suggested);
                        execAction = exec.Action;

                        // Fallback cũng lấy ID từ kết quả backend rồi truy ngược lại CSDL,
                        // bảo đảm câu trả lời và danh sách thẻ luôn dùng cùng một nguồn dữ liệu.
                        var fallbackIdsNode = JsonSerializer.SerializeToNode(suggested);
                        if (fallbackIdsNode is JsonArray fallbackArray)
                        {
                            var fallbackIds = new List<int>();
                            foreach (var item in fallbackArray)
                            {
                                if (item is JsonObject obj && obj["maSanPham"] is JsonValue idValue &&
                                    idValue.TryGetValue<int>(out int productId) && productId > 0 &&
                                    !fallbackIds.Contains(productId))
                                {
                                    fallbackIds.Add(productId);
                                    if (fallbackIds.Count >= 3) break;
                                }
                            }

                            matchedProducts = fallbackIds
                                .Select(id => sanPhams.FirstOrDefault(sp => sp.MaSanPham == id))
                                .Where(sp => sp != null)
                                .Cast<SanPham>()
                                .ToList();
                        }
                    }

                    string finalSuggestReply;
                    if (matchedProducts.Count > 0)
                    {
                        var session = GetOrCreateSession(resolvedMaBan);
                        lock (session)
                        {
                            session.LastSuggestedProductIds = matchedProducts.Select(sp => sp.MaSanPham).ToList();
                        }

                        suggested.Clear();
                        foreach (var sp in matchedProducts)
                        {
                            bool isFood = LaMonAn(sp);
                            suggested.Add(new
                            {
                                maSanPham = sp.MaSanPham,
                                tenSanPham = sp.TenSanPham,
                                giaBan = sp.DonGia,
                                hinhAnh = ResolveApiImage(sp.HinhAnh),
                                size = isFood ? "" : "M",
                                ghiChu = isFood ? "Phục vụ ngay" : "Đường thường, Đá thường"
                            });
                        }

                        // Dùng tên và giá từ CSDL để tránh trường hợp lời AI nêu món A
                        // nhưng giao diện lại hiển thị các món B, C.
                        string productSummary = string.Join(", ", matchedProducts.Select(sp =>
                            $"{sp.TenSanPham} ({sp.DonGia.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))}đ)"));
                        finalSuggestReply = matchedProducts.Count == 1
                            ? $"Dạ, món phù hợp là {productSummary}. Bạn muốn mình thêm món này vào đơn không ạ?"
                            : $"Dạ, mình gợi ý bạn thử {productSummary}. Bạn muốn chọn món nào để mình thêm vào đơn ạ?";
                        execAction = "SUGGEST_ITEMS";
                    }
                    else
                    {
                        // Truy vấn tiến độ được giữ câu trả lời nghiệp vụ; còn truy vấn món
                        // không có sản phẩm hợp lệ thì không dùng lại lời AI có thể đang nêu món bịa.
                        finalSuggestReply = isOrderStatusQuery && !string.IsNullOrWhiteSpace(reply)
                            ? reply
                            : "Dạ mình chưa tìm thấy món phù hợp trong thực đơn đang bán. Bạn cho mình biết tên món, khẩu vị hoặc mức giá mong muốn nhé!";
                    }

                    AppendSessionTurn(resolvedMaBan, "assistant", finalSuggestReply);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = finalSuggestReply,
                        audioBase64 = (string?)null,
                        action = execAction,
                        shouldListenNext = false,
                        suggestedItems = suggested
                    });
                }

                if (toolName == "goi_nhan_vien")
                {
                    var args = new JsonObject { ["noi_dung"] = ai?["noi_dung"]?.GetValue<string>() ?? transcript };
                    var exec = await ToolGoiNhanVien(args, resolvedMaBan);
                    string staffReply = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", staffReply);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = staffReply,
                        audioBase64 = await SynthesizeTtsBase64Async(staffReply),
                        action = exec.Action,
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (toolName == "yeu_cau_thanh_toan")
                {
                    var exec = await ToolYeuCauThanhToan(new JsonObject(), resolvedMaBan);
                    string payReply = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", payReply);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = payReply,
                        audioBase64 = await SynthesizeTtsBase64Async(payReply),
                        action = exec.Action,
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                string cleanReply = string.IsNullOrWhiteSpace(reply)
                    ? "Dạ Bé Phin AI nghe rõ rồi ạ. Bạn muốn gọi món hay cần mình gợi ý đồ uống theo khẩu vị nào ạ?"
                    : reply;
                AppendSessionTurn(resolvedMaBan, "assistant", cleanReply);

                return Ok(new
                {
                    transcript = transcript,
                    reply = cleanReply,
                    audioBase64 = await SynthesizeTtsBase64Async(cleanReply),
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (TaskCanceledException ex)
            {
                _logger.LogWarning(ex, "Gemini voice request timed out. Model={Model}", model);
                string timeoutReply = "Dạ trợ lý đang phản hồi chậm. Bạn đợi một chút rồi thử nói lại giúp mình nhé!";
                return Ok(new
                {
                    transcript = "",
                    reply = timeoutReply,
                    audioBase64 = await SynthesizeTtsBase64Async(timeoutReply),
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Cannot connect to Gemini voice API. Model={Model}", model);
                string connectionReply = "Dạ hiện tại mình chưa kết nối được với trợ lý AI. Bạn thử lại sau một chút nhé!";
                return Ok(new
                {
                    transcript = "",
                    reply = connectionReply,
                    audioBase64 = await SynthesizeTtsBase64Async(connectionReply),
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while processing multi-turn voice input.");
                return Ok(new
                {
                    transcript = "",
                    reply = "Có lỗi khi xử lý âm thanh. Bạn thử lại hoặc nhập tin nhắn bên dưới nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
        }

        // AI AGENT ĐA LƯỢT VỚI 5 CÔNG CỤ CHUẨN ĐỀ CƯƠNG
        private async Task<IActionResult> XuLyAiAgent(
            Ban? ban,
            int maBan,
            List<SanPham> sanPhams,
            string apiKey,
            string model,
            string textInput)
        {
            string tenBan = ban?.TenBan ?? $"Bàn {maBan:D2}";
            var existingDraft = await GetActivePendingOrderForTableAsync(maBan);
            string sessionContext = BuildSessionContextSummary(maBan, sanPhams, existingDraft);

            AppendSessionTurn(maBan, "user", textInput);

            try
            {
                var suggestedItems = new List<object>();
                string clientAction = "NONE";

                string menuContext = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham} | Ten='{s.TenSanPham}' | DanhMuc='{s.DanhMuc?.TenDanhMuc}' | Loai='{(LaMonAn(s) ? "DoAn/Banh" : "DoUong")}' | Gia={s.DonGia:0}đ"));

                string systemPrompt = $@"Bạn là Bé Phin AI – nhân viên Barista ảo thông minh, bán hàng tinh tế của quán CoffeeHub, đang phục vụ tại {tenBan}.
Bạn có đúng 5 công cụ nghiệp vụ sau để phục vụ khách từ đầu đến cuối:
1. `tra_cuu_thuc_don`: Tra cứu món theo tên/danh mục/giá tối đa, so sánh món, hoặc kiểm tra trạng thái đơn hàng đã gửi xuống quầy của bàn.
2. `goi_y_mon`: Gợi ý đồ uống/bánh ngọt hoặc combo phù hợp với ngân sách và khẩu vị của khách, kèm lý do đề xuất.
3. `them_mon_vao_ban`: Tạo mới hoặc cập nhật bản nháp đặt món (`che_do`: 'replace' tạo mới, 'append' thêm món vào nháp hiện tại, 'update' sửa size/số lượng/đường đá của món trong nháp, 'remove' xóa món khỏi nháp). Chỉ lưu đơn thật khi khách xác nhận. Món thuộc Loai='DoAn/Banh' không có size và đường/đá.
4. `goi_nhan_vien`: Gửi yêu cầu gọi nhân viên phục vụ ra bàn.
5. `yeu_cau_thanh_toan`: Gửi yêu cầu thanh toán hóa đơn tới thu ngân.

Quy tắc giao tiếp:
- Tận dụng NGỮ CẢNH PHIÊN BÀN để hiểu câu nối tiếp ('lấy món thứ 2', 'thêm 1 ly nữa', 'đổi sang size L ít đá', 'kèm thêm bánh').
- Chủ động gợi ý nhẹ bánh dùng kèm hoặc nâng size khi phù hợp, không ép buộc.
- Trả lời tiếng Việt ấm áp, súc tích (1-3 câu), không dùng ký tự markdown (*, #, `).

NGỮ CẢNH PHIÊN BÀN:
{sessionContext}

THỰC ĐƠN ĐANG BÁN:
{menuContext}";

                var toolsDeclaration = new JsonArray
                {
                    new JsonObject
                    {
                        ["functionDeclarations"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "tra_cuu_thuc_don",
                                ["description"] = "Tra cứu món theo tên, danh mục, giá tối đa hoặc kiểm tra trạng thái pha chế đơn hiện tại của bàn.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["tu_khoa"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món, danh mục hoặc từ 'don_hang' để kiểm tra tiến độ đơn tại bàn" },
                                        ["gia_toi_da"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Mức giá tối đa (VND) nếu khách hỏi theo giá" }
                                    }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "goi_y_mon",
                                ["description"] = "Tìm và đề xuất đồ uống, bánh dùng kèm hoặc combo phù hợp ngân sách và khẩu vị khách.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["khau_vi"] = new JsonObject { ["type"] = "STRING", ["description"] = "Khẩu vị hoặc nhu cầu (ít ngọt, thanh mát, cà phê sữa, bánh ngọt, combo...)" },
                                        ["ngan_sach"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Ngân sách tối đa khách muốn chi (VND)" }
                                    }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "them_mon_vao_ban",
                                ["description"] = "Tạo mới hoặc cập nhật bản nháp đặt món của bàn trước khi khách xác nhận.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["che_do"] = new JsonObject { ["type"] = "STRING", ["description"] = "replace | append | update | remove" },
                                        ["danh_sach_mon"] = new JsonObject
                                        {
                                            ["type"] = "ARRAY",
                                            ["description"] = "Danh sách món cần tạo/thêm/sửa/xóa trong bản nháp",
                                            ["items"] = new JsonObject
                                            {
                                                ["type"] = "OBJECT",
                                                ["properties"] = new JsonObject
                                                {
                                                    ["ma_san_pham"] = new JsonObject { ["type"] = "INTEGER" },
                                                    ["so_luong"] = new JsonObject { ["type"] = "INTEGER" },
                                                    ["size"] = new JsonObject { ["type"] = "STRING", ["description"] = "S, M hoặc L" },
                                                    ["co_tran_chau"] = new JsonObject { ["type"] = "BOOLEAN", ["description"] = "Có thêm topping trân châu hay không." },
                                                    ["ghi_chu"] = new JsonObject { ["type"] = "STRING", ["description"] = "Đường, đá, topping" }
                                                },
                                                ["required"] = new JsonArray { "ma_san_pham", "so_luong" }
                                            }
                                        }
                                    },
                                    ["required"] = new JsonArray { "danh_sach_mon" }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "goi_nhan_vien",
                                ["description"] = "Gửi yêu cầu gọi nhân viên phục vụ ra bàn.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["noi_dung"] = new JsonObject { ["type"] = "STRING", ["description"] = "Nội dung chi tiết khách cần hỗ trợ" }
                                    },
                                    ["required"] = new JsonArray { "noi_dung" }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "yeu_cau_thanh_toan",
                                ["description"] = "Gửi yêu cầu thanh toán hóa đơn của bàn tới thu ngân.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["phuong_thuc"] = new JsonObject { ["type"] = "STRING", ["description"] = "Phương thức thanh toán" }
                                    }
                                }
                            }
                        }
                    }
                };

                var contents = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray { new JsonObject { ["text"] = textInput } }
                    }
                };

                string endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

                string finalReply = "";
                JsonNode? pendingOrder = null;

                for (int turn = 0; turn < 3; turn++)
                {
                    var payload = new JsonObject
                    {
                        ["systemInstruction"] = new JsonObject
                        {
                            ["parts"] = new JsonArray { new JsonObject { ["text"] = systemPrompt } }
                        },
                        ["contents"] = JsonNode.Parse(contents.ToJsonString()),
                        ["tools"] = JsonNode.Parse(toolsDeclaration.ToJsonString())
                    };

                    var httpRes = await _httpClient.PostAsync(endpoint, new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
                    string rawJson = await httpRes.Content.ReadAsStringAsync();

                    if (!httpRes.IsSuccessStatusCode)
                    {
                        return await XuLyDuPhongKhongCoKey(textInput, maBan, sanPhams);
                    }

                    var doc = JsonNode.Parse(rawJson);
                    var candidateContent = doc?["candidates"]?[0]?["content"];
                    var parts = candidateContent?["parts"]?.AsArray();

                    if (parts == null || parts.Count == 0) break;

                    contents.Add(JsonNode.Parse(candidateContent!.ToJsonString()));

                    var functionCalls = parts.Where(p => p?["functionCall"] != null).ToList();
                    if (!functionCalls.Any())
                    {
                        finalReply = string.Join(" ", parts.Select(p => p?["text"]?.GetValue<string>() ?? "")).Trim();
                        break;
                    }

                    var functionResponseParts = new JsonArray();

                    foreach (var fcPart in functionCalls)
                    {
                        var fc = fcPart!["functionCall"]!;
                        string fnName = fc["name"]?.GetValue<string>() ?? "";
                        var args = fc["args"]?.AsObject() ?? new JsonObject();

                        (object Result, string Action) exec;
                        if (fnName == "them_mon_vao_ban")
                        {
                            string mode = (args["che_do"]?.GetValue<string>() ?? "replace").Trim().ToLowerInvariant();
                            var listItems = ParseAiOrderItems(args["danh_sach_mon"]?.AsArray(), sanPhams);
                            exec = await CapNhatDonNhapTheoCheDoAsync(maBan, listItems, mode, await GetActivePendingOrderForTableAsync(maBan));
                            if (exec.Action == "ORDER_CONFIRMATION_REQUIRED")
                            {
                                pendingOrder = JsonNode.Parse(JsonSerializer.Serialize(exec.Result));
                            }
                        }
                        else
                        {
                            exec = fnName switch
                            {
                                "tra_cuu_thuc_don" => await ToolTraCuuThucDon(args, maBan, sanPhams, suggestedItems),
                                "goi_y_mon" => ToolGoiYMon(args, maBan, sanPhams, suggestedItems),
                                "goi_nhan_vien" => await ToolGoiNhanVien(args, maBan),
                                "yeu_cau_thanh_toan" => await ToolYeuCauThanhToan(args, maBan),
                                _ => (new { status = "error", message = "Công cụ không tồn tại" }, clientAction)
                            };
                        }

                        if (!string.IsNullOrEmpty(exec.Action) && exec.Action != "NONE")
                        {
                            clientAction = exec.Action;
                        }

                        var functionResponse = new JsonObject
                        {
                            ["name"] = fnName,
                            ["response"] = JsonNode.Parse(JsonSerializer.Serialize(exec.Result))
                        };

                        string? functionCallId = fc["id"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(functionCallId))
                        {
                            functionResponse["id"] = functionCallId;
                        }

                        functionResponseParts.Add(new JsonObject
                        {
                            ["functionResponse"] = functionResponse
                        });
                    }

                    contents.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = functionResponseParts
                    });
                }

                if (string.IsNullOrWhiteSpace(finalReply))
                {
                    finalReply = pendingOrder != null
                        ? BuildVoiceToolReply("ORDER_CONFIRMATION_REQUIRED", JsonSerializer.Deserialize<object>(pendingOrder.ToJsonString())!, tenBan)
                        : "Dạ mình đã tiếp nhận yêu cầu cho bạn rồi ạ! Bạn cần mình hỗ trợ thêm món gì nữa không?";
                }

                finalReply = Regex.Replace(finalReply, @"[*#_`]", "");
                AppendSessionTurn(maBan, "assistant", finalReply);

                return Ok(new
                {
                    transcript = textInput,
                    reply = finalReply,
                    audioBase64 = await SynthesizeTtsBase64Async(finalReply),
                    action = clientAction,
                    shouldListenNext = clientAction == "ORDER_CONFIRMATION_REQUIRED",
                    suggestedItems = suggestedItems,
                    pendingOrder = pendingOrder
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error inside Gemini AI Barista Agent.");
                return await XuLyDuPhongKhongCoKey(textInput, maBan, sanPhams);
            }
        }

        private static List<PendingOrderItem> ParseAiOrderItems(JsonArray? itemsArray, List<SanPham> sanPhams)
        {
            var result = new List<PendingOrderItem>();
            if (itemsArray == null) return result;

            foreach (var itemNode in itemsArray)
            {
                int maSp = itemNode?["ma_san_pham"]?.GetValue<int>() ?? 0;
                int qty = Math.Clamp(itemNode?["so_luong"]?.GetValue<int>() ?? 1, 1, 20);
                var sp = sanPhams.FirstOrDefault(x => x.MaSanPham == maSp);
                if (sp == null) continue;

                bool isFood = LaMonAn(sp);
                string? rawSize = itemNode?["size"]?.GetValue<string>();
                bool hasExplicitSize = !isFood && !string.IsNullOrWhiteSpace(rawSize);
                string size = isFood ? "" : (rawSize ?? "M").Trim().ToUpperInvariant();
                if (!isFood && size is not ("S" or "M" or "L")) size = "M";

                string rawNote = (itemNode?["ghi_chu"]?.GetValue<string>() ?? "").Trim();
                JsonNode? toppingNode = itemNode?["co_tran_chau"];
                bool noteMentionsPearl = rawNote.Contains("trân châu", StringComparison.OrdinalIgnoreCase) ||
                                         rawNote.Contains("tran chau", StringComparison.OrdinalIgnoreCase);
                bool noteRejectsPearl = Regex.IsMatch(NormalizeProductText(rawNote), @"\b(khong|bo|huy)\s+tran chau\b");
                bool hasExplicitTopping = !isFood && (toppingNode != null || noteMentionsPearl);
                bool hasPearl = !isFood && (toppingNode?.GetValue<bool>() ?? (noteMentionsPearl && !noteRejectsPearl));

                string note = isFood
                    ? (string.IsNullOrWhiteSpace(rawNote) ? "Phục vụ ngay" : rawNote)
                    : (string.IsNullOrWhiteSpace(rawNote) ? "Đường thường, Đá thường" : rawNote);

                decimal basePrice = sp.DonGia;
                decimal actualPrice = basePrice + (!isFood && size == "L" ? 10000m : 0m)
                    + (!isFood && hasPearl ? 10000m : 0m);

                result.Add(new PendingOrderItem
                {
                    MaSanPham = sp.MaSanPham,
                    TenSanPham = sp.TenSanPham,
                    Size = size,
                    HasExplicitSize = hasExplicitSize,
                    SoLuong = qty,
                    DonGiaCoBan = basePrice,
                    DonGia = actualPrice,
                    CoTranChau = hasPearl,
                    HasExplicitTopping = hasExplicitTopping,
                    GhiChu = note
                });
            }

            return result;
        }

        private async Task<(object Result, string Action)> CapNhatDonNhapTheoCheDoAsync(
            int maBan,
            List<PendingOrderItem> incomingItems,
            string mode,
            PendingRobotOrder? existingDraft)
        {
            var workingItems = existingDraft != null
                ? existingDraft.Items.Select(x => new PendingOrderItem
                {
                    MaSanPham = x.MaSanPham,
                    TenSanPham = x.TenSanPham,
                    Size = x.Size,
                    HasExplicitSize = x.HasExplicitSize,
                    SoLuong = x.SoLuong,
                    DonGiaCoBan = x.DonGiaCoBan > 0m ? x.DonGiaCoBan : Math.Max(0m, x.DonGia - (x.Size == "L" ? 10000m : 0m) - (x.CoTranChau ? 10000m : 0m)),
                    DonGia = x.DonGia,
                    CoTranChau = x.CoTranChau,
                    HasExplicitTopping = false,
                    GhiChu = x.GhiChu
                }).ToList()
                : new List<PendingOrderItem>();

            mode = (mode ?? "replace").Trim().ToLowerInvariant();

            if (mode == "remove")
            {
                if (workingItems.Count == 0)
                    return (new { success = false, message = "Hiện chưa có đơn nháp nào để xóa món ạ." }, "NONE");
                if (incomingItems.Count == 0)
                    return (new { success = false, message = "Mình chưa rõ bạn muốn bỏ món nào. Bạn nói tên món giúp mình nhé!" }, "NONE");

                var removeIds = incomingItems.Select(x => x.MaSanPham).ToHashSet();
                int removed = workingItems.RemoveAll(x => removeIds.Contains(x.MaSanPham));
                if (removed == 0)
                    return (new { success = false, message = "Món bạn muốn bỏ không có trong đơn nháp hiện tại." }, "NONE");

                if (workingItems.Count == 0)
                {
                    bool cleared = await ClearPendingOrdersForTableAsync(maBan);
                    if (cleared)
                        return ((object)new { success = true, message = "Đã xóa hết món khỏi đơn nháp. Bạn muốn chọn món nào khác ạ?" }, "NONE");
                    return ((object)new { success = false, message = "Chưa xóa được đơn nháp do lỗi lưu dữ liệu. Bạn thử lại nhé!" }, "NONE");
                }
                return await TaoDonChoXacNhanNhieuMonAsync(workingItems, maBan);
            }

            if (mode == "update")
            {
                if (workingItems.Count == 0)
                    return (new { success = false, message = "Hiện chưa có đơn nháp để cập nhật. Bạn gọi món trước giúp mình nhé!" }, "NONE");
                if (incomingItems.Count == 0)
                    return (new { success = false, message = "Mình chưa xác định được món cần sửa trong đơn nháp." }, "NONE");

                foreach (var update in incomingItems)
                {
                    var target = workingItems.FirstOrDefault(x => x.MaSanPham == update.MaSanPham);
                    if (target == null)
                    {
                        string currentList = string.Join(", ", workingItems.Select(x => x.TenSanPham));
                        return (new { success = false, message = $"Không tìm thấy món '{update.TenSanPham}' trong đơn nháp hiện tại ({currentList})." }, "NONE");
                    }

                    target.SoLuong = update.SoLuong;
                    if (update.HasExplicitSize && !string.IsNullOrWhiteSpace(update.Size) && !string.IsNullOrWhiteSpace(target.Size))
                        target.Size = update.Size;
                    if (update.HasExplicitTopping)
                        target.CoTranChau = update.CoTranChau;
                    if (update.HasExplicitSize || update.HasExplicitTopping)
                        target.DonGia = target.DonGiaCoBan + (target.Size == "L" ? 10000m : 0m) + (target.CoTranChau ? 10000m : 0m);
                    if (!string.IsNullOrWhiteSpace(update.GhiChu))
                        target.GhiChu = update.GhiChu;
                }
                return await TaoDonChoXacNhanNhieuMonAsync(workingItems, maBan);
            }

            if (mode == "append" && workingItems.Count > 0)
            {
                foreach (var add in incomingItems)
                {
                    var same = workingItems.FirstOrDefault(x =>
                        x.MaSanPham == add.MaSanPham && x.Size == add.Size &&
                        x.CoTranChau == add.CoTranChau &&
                        string.Equals(x.GhiChu, add.GhiChu, StringComparison.OrdinalIgnoreCase));
                    if (same != null) same.SoLuong += add.SoLuong;
                    else workingItems.Add(add);
                }
                return await TaoDonChoXacNhanNhieuMonAsync(workingItems, maBan);
            }

            if (incomingItems.Count == 0)
                return (new { success = false, message = "Mình chưa tìm thấy món hợp lệ trong thực đơn. Bạn chọn lại giúp mình nhé!" }, "NONE");

            return await TaoDonChoXacNhanNhieuMonAsync(incomingItems, maBan);
        }

        // CÔNG CỤ 1: tra_cuu_thuc_don (Tra cứu giá, món đang bán, so sánh & kiểm tra tiến độ đơn tại bàn)
        private async Task<(object Result, string Action)> ToolTraCuuThucDon(
            JsonObject args,
            int maBan,
            List<SanPham> sanPhams,
            List<object> suggestedItems)
        {
            string kw = NormalizeProductText(args["tu_khoa"]?.GetValue<string>() ?? "");
            decimal maxPrice = args["gia_toi_da"]?.GetValue<decimal>() ?? 0m;

            if (kw.Contains("don hang") || kw.Contains("pha che") || kw.Contains("xong chua") || kw.Contains("trang thai"))
            {
                var hoaDon = await _context.HoaDons
                    .AsNoTracking()
                    .Include(h => h.ChiTietHoaDons!)
                    .ThenInclude(c => c.SanPham)
                    .FirstOrDefaultAsync(h => h.MaBan == maBan && h.TrangThai == "DangPhucVu");

                if (hoaDon == null || hoaDon.ChiTietHoaDons == null || !hoaDon.ChiTietHoaDons.Any())
                {
                    return (new
                    {
                        hasActiveOrder = false,
                        message = "Bàn hiện chưa có đơn nào được gửi xuống quầy pha chế."
                    }, "NONE");
                }

                var orderItems = hoaDon.ChiTietHoaDons.Select(c => new
                {
                    tenSanPham = c.SanPham?.TenSanPham ?? "Món",
                    soLuong = c.SoLuong,
                    trangThai = c.TrangThaiMon == "DaLenMon" ? "Đã hoàn thành & lên món" : "Đang pha chế"
                }).ToList();

                return (new
                {
                    hasActiveOrder = true,
                    tongTien = hoaDon.TongTien,
                    items = orderItems
                }, "NONE");
            }

            var matched = sanPhams
                .Where(s =>
                {
                    bool matchPrice = maxPrice <= 0 || s.DonGia <= maxPrice;
                    if (!matchPrice) return false;
                    if (string.IsNullOrWhiteSpace(kw)) return true;
                    string normName = NormalizeProductText(s.TenSanPham);
                    string normCat = NormalizeProductText(s.DanhMuc?.TenDanhMuc ?? "");
                    return normName.Contains(kw) || normCat.Contains(kw) ||
                           kw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(t => t.Length >= 2 && (normName.Contains(t) || normCat.Contains(t)));
                })
                .Take(4)
                .ToList();

            if (!matched.Any())
            {
                return (new { found = 0, message = "Không tìm thấy món phù hợp trong thực đơn đang bán." }, "NONE");
            }

            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                session.LastSuggestedProductIds = matched.Select(m => m.MaSanPham).ToList();
            }

            foreach (var sp in matched.Take(3))
            {
                bool isFood = LaMonAn(sp);
                suggestedItems.Add(new
                {
                    maSanPham = sp.MaSanPham,
                    tenSanPham = sp.TenSanPham,
                    giaBan = sp.DonGia,
                    hinhAnh = ResolveApiImage(sp.HinhAnh),
                    size = isFood ? "" : "M",
                    ghiChu = isFood ? "Phục vụ ngay" : "Đường thường, Đá thường"
                });
            }

            return (new
            {
                found = matched.Count,
                items = matched.Select(s => new
                {
                    s.MaSanPham,
                    s.TenSanPham,
                    DanhMuc = s.DanhMuc?.TenDanhMuc ?? "",
                    Gia = s.DonGia,
                    Loai = LaMonAn(s) ? "Bánh / Đồ ăn kèm" : "Đồ uống"
                })
            }, "SUGGEST_ITEMS");
        }

        // CÔNG CỤ 2: goi_y_mon (Gợi ý theo ngân sách, khẩu vị, combo đồ uống + bánh ngọt)
        private (object Result, string Action) ToolGoiYMon(
            JsonObject args,
            int maBan,
            List<SanPham> sanPhams,
            List<object> suggestedItems)
        {
            string khauVi = NormalizeProductText(args["khau_vi"]?.GetValue<string>() ?? "");
            decimal budget = args["ngan_sach"]?.GetValue<decimal>() ?? 0m;

            IEnumerable<SanPham> query = sanPhams;
            if (budget > 0)
            {
                query = query.Where(s => s.DonGia <= budget);
            }

            bool wantCombo = khauVi.Contains("combo") || khauVi.Contains("banh") || khauVi.Contains("an kem") ||
                             khauVi.Contains("do an") || khauVi.Contains("an vat") || khauVi.Contains("snack");
            bool wantLightSweet = khauVi.Contains("it ngot") || khauVi.Contains("thanh") || khauVi.Contains("tra");
            bool wantCoffee = khauVi.Contains("ca phe") || khauVi.Contains("tinh tao") || khauVi.Contains("sua");

            // Mặc định chỉ gợi ý đồ uống. Đồ ăn vặt như hướng dương chỉ xuất hiện
            // khi khách chủ động hỏi bánh, đồ ăn, ăn vặt hoặc combo.
            if (!wantCombo)
            {
                query = query.Where(s => !LaMonAn(s) &&
                    !NormalizeProductText(s.TenSanPham).Contains("huong duong"));
            }

            var ranked = query
                .OrderByDescending(s =>
                {
                    int score = 0;
                    string n = NormalizeProductText($"{s.TenSanPham} {s.DanhMuc?.TenDanhMuc}");
                    if (wantLightSweet && (n.Contains("tra") || n.Contains("dao") || n.Contains("vai") || n.Contains("sen"))) score += 3;
                    if (wantCoffee && (n.Contains("ca phe") || n.Contains("bac xiu") || n.Contains("latte") || n.Contains("phin"))) score += 3;
                    if (wantCombo && LaMonAn(s)) score += 2;
                    return score;
                })
                .ThenByDescending(s => s.DonGia)
                .Take(3)
                .ToList();

            if (!ranked.Any())
            {
                IEnumerable<SanPham> fallbackQuery = sanPhams;
                if (!wantCombo)
                {
                    fallbackQuery = fallbackQuery.Where(s => !LaMonAn(s) &&
                        !NormalizeProductText(s.TenSanPham).Contains("huong duong"));
                }
                if (budget > 0)
                    fallbackQuery = fallbackQuery.Where(s => s.DonGia <= budget);

                ranked = fallbackQuery.OrderByDescending(s => s.DonGia).Take(3).ToList();
            }

            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                session.LastSuggestedProductIds = ranked.Select(r => r.MaSanPham).ToList();
            }

            foreach (var sp in ranked)
            {
                bool isFood = LaMonAn(sp);
                suggestedItems.Add(new
                {
                    maSanPham = sp.MaSanPham,
                    tenSanPham = sp.TenSanPham,
                    giaBan = sp.DonGia,
                    hinhAnh = ResolveApiImage(sp.HinhAnh),
                    size = isFood ? "" : "M",
                    ghiChu = isFood ? "Phục vụ ngay" : (wantLightSweet ? "Ít đường, Đá thường" : "Đường thường, Đá thường")
                });
            }

            return (new
            {
                found = ranked.Count,
                budgetApplied = budget,
                items = ranked.Select(s => new
                {
                    s.MaSanPham,
                    s.TenSanPham,
                    Gia = s.DonGia,
                    Loai = LaMonAn(s) ? "Bánh / Đồ ăn kèm" : "Đồ uống"
                })
            }, "SUGGEST_ITEMS");
        }

        private static string NormalizeProductText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string decomposed = value.Trim()
                .ToLowerInvariant()
                .Replace('đ', 'd')
                .Normalize(NormalizationForm.FormD);

            var builder = new StringBuilder(decomposed.Length);

            foreach (char ch in decomposed)
            {
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (category == UnicodeCategory.NonSpacingMark)
                    continue;

                builder.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
            }

            return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
        }

        private async Task<(object Result, string Action)> TaoDonChoXacNhanNhieuMonAsync(
            List<PendingOrderItem> items,
            int maBan,
            bool mergeWithExisting = false)
        {
            if (items == null || items.Count == 0)
                return (new { success = false, message = "Đơn nháp chưa có món hợp lệ." }, "NONE");

            foreach (var item in items)
            {
                item.SoLuong = Math.Clamp(item.SoLuong, 1, 20);
                if (item.DonGiaCoBan <= 0m)
                    return (new { success = false, message = "Không xác định được giá gốc của một món trong đơn." }, "NONE");
                item.DonGia = item.DonGiaCoBan + (item.Size == "L" ? 10000m : 0m) + (item.CoTranChau ? 10000m : 0m);
            }

            string token = Guid.NewGuid().ToString("N");
            var draft = new PendingRobotOrder(token, maBan, items, DateTime.UtcNow.AddMinutes(15));

            // Ghi bản nháp xuống SQLite trước khi báo thành công cho giao diện.
            if (!await PersistPendingDraftAsync(draft))
                return (new { success = false, message = "Chưa lưu được đơn nháp. Bạn thử lại giúp mình nhé!" }, "NONE");

            foreach (var oldKey in PendingRobotOrders.Where(x => x.Value.MaBan == maBan).Select(x => x.Key).ToList())
                PendingRobotOrders.TryRemove(oldKey, out _);
            PendingRobotOrders[token] = draft;

            var first = items.First();
            var result = new
            {
                success = true,
                confirmationRequired = true,
                token,
                items = items.Select(i => new
                {
                    maSanPham = i.MaSanPham,
                    tenSanPham = i.TenSanPham,
                    soLuong = i.SoLuong,
                    size = i.Size,
                    coTranChau = i.CoTranChau,
                    ghiChu = i.GhiChu,
                    donGia = i.DonGia
                }).ToList(),
                maSanPham = first.MaSanPham,
                tenSanPham = first.TenSanPham,
                soLuong = draft.SoLuong,
                size = first.Size,
                ghiChu = first.GhiChu,
                donGiaDuKien = first.DonGia,
                tongTienDuKien = draft.TongTienDuKien,
                expiresInSeconds = 900
            };

            return (result, "ORDER_CONFIRMATION_REQUIRED");
        }

        private async Task<(object Result, string Action)> ToolGoiNhanVien(JsonObject args, int maBan)
        {
            string noiDung = args["noi_dung"]?.GetValue<string>() ?? "Khách yêu cầu hỗ trợ tại bàn";
            var ban = await _context.Bans.FindAsync(maBan);
            if (ban == null) return (new { success = false }, "NONE");

            _context.YeuCauHoTros.Add(new YeuCauHoTro
            {
                MaBan = ban.MaBan,
                LoaiYeuCau = "GoiNhanVien",
                NoiDung = $"[Bé Phin AI] {ban.TenBan}: {noiDung}",
                ThoiGianTao = DateTime.Now,
                TrangThai = "ChoXuLy"
            });
            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync("NhanYeuCauHoTro", ban.TenBan, "GoiNhanVien", noiDung);
            return (new { success = true, ban = ban.TenBan, noiDung }, "STAFF_CALLED");
        }

        private async Task<(object Result, string Action)> ToolYeuCauThanhToan(JsonObject args, int maBan)
        {
            string phuongThuc = args["phuong_thuc"]?.GetValue<string>() ?? "Tại bàn";
            var ban = await _context.Bans.FindAsync(maBan);
            if (ban == null) return (new { success = false }, "NONE");

            var hoaDon = await _context.HoaDons
                .FirstOrDefaultAsync(h => h.MaBan == maBan && h.TrangThai == "DangPhucVu");

            string noiDung = $"[Bé Phin AI] {ban.TenBan} yêu cầu thanh toán ({phuongThuc}) - Tổng: {(hoaDon?.TongTien ?? 0):N0}đ";

            _context.YeuCauHoTros.Add(new YeuCauHoTro
            {
                MaBan = ban.MaBan,
                LoaiYeuCau = "ThanhToan",
                NoiDung = noiDung,
                ThoiGianTao = DateTime.Now,
                TrangThai = "ChoXuLy"
            });

            ban.TrangThai = "ChoThanhToan";
            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync("NhanYeuCauHoTro", ban.TenBan, "ThanhToan", noiDung);
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return (new { success = true, tongTien = hoaDon?.TongTien ?? 0 }, "OPEN_PAYMENT");
        }

        private static bool LaMonAn(SanPham sp)
        {
            string check = $"{sp.TenSanPham} {sp.DanhMuc?.TenDanhMuc}".ToLower();
            return check.Contains("bánh") || check.Contains("đồ ăn") || check.Contains("snack")
                   || check.Contains("croissant") || check.Contains("tiramisu") || check.Contains("cheesecake");
        }

        private async Task<HoaDon> LayHoacTaoHoaDonBan(Ban ban)
        {
            var hoaDon = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons)
                .FirstOrDefaultAsync(h => h.MaBan == ban.MaBan && h.TrangThai == "DangPhucVu");

            if (hoaDon == null)
            {
                hoaDon = new HoaDon
                {
                    MaBan = ban.MaBan,
                    NgayTao = DateTime.Now,
                    TrangThai = "DangPhucVu",
                    TongTien = 0
                };
                _context.HoaDons.Add(hoaDon);
                await _context.SaveChangesAsync();
            }
            return hoaDon;
        }

        private async Task ThemHoacCongDonChiTietHoaDon(int maHoaDon, int maSanPham, int soLuong, decimal donGia, string? ghiChu)
        {
            var existing = await _context.ChiTietHoaDons.FirstOrDefaultAsync(c =>
                c.MaHoaDon == maHoaDon &&
                c.MaSanPham == maSanPham &&
                c.GhiChu == ghiChu &&
                c.DonGiaLucDat == donGia &&
                c.TrangThaiMon == "ChoPhaChe");

            if (existing != null)
            {
                existing.SoLuong += soLuong;
            }
            else
            {
                _context.ChiTietHoaDons.Add(new ChiTietHoaDon
                {
                    MaHoaDon = maHoaDon,
                    MaSanPham = maSanPham,
                    SoLuong = soLuong,
                    DonGiaLucDat = donGia,
                    GhiChu = ghiChu,
                    TrangThaiMon = "ChoPhaChe"
                });
            }
        }

        private static string ResolveApiImage(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return "https://images.unsplash.com/photo-1509042239860-f550ce710b93?w=300";

            string clean = rawPath.Trim().Replace("\\", "/");
            if (clean.StartsWith("http://") || clean.StartsWith("https://")) return clean;
            if (clean.StartsWith("wwwroot/")) clean = clean.Substring("wwwroot".Length);
            if (!clean.StartsWith("/"))
                clean = clean.Contains("/") ? "/" + clean : "/images/sanpham/" + clean;
            return clean;
        }

        private async Task<IActionResult> XuLyDuPhongKhongCoKey(string msg, int maBan, List<SanPham> sanPhams)
        {
            string msgLower = msg.ToLower();

            if (msgLower.Contains("thanh toán") || msgLower.Contains("tính tiền"))
            {
                await ToolYeuCauThanhToan(new JsonObject(), maBan);
                return Ok(new
                {
                    transcript = msg,
                    reply = "Dạ vâng! Mình đã gửi yêu cầu thanh toán tới thu ngân và mở hóa đơn để bạn kiểm tra ngay nhé.",
                    action = "OPEN_PAYMENT",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            if (msgLower.Contains("gọi nhân viên") || msgLower.Contains("hỗ trợ") || msgLower.Contains("thêm nước") || msgLower.Contains("khăn"))
            {
                await ToolGoiNhanVien(new JsonObject { ["noi_dung"] = msg }, maBan);
                return Ok(new
                {
                    transcript = msg,
                    reply = "Dạ mình đã báo nhân viên phục vụ ra hỗ trợ bàn mình ngay rồi ạ!",
                    action = "STAFF_CALLED",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var monKhop = sanPhams
                .Where(sp => msgLower.Contains(sp.TenSanPham.ToLower()) ||
                             sp.TenSanPham.ToLower().Split(' ').Any(w => w.Length > 3 && msgLower.Contains(w)))
                .Take(3)
                .Select(sp =>
                {
                    bool isFood = LaMonAn(sp);
                    return new
                    {
                        maSanPham = sp.MaSanPham,
                        tenSanPham = sp.TenSanPham,
                        giaBan = sp.DonGia,
                        hinhAnh = ResolveApiImage(sp.HinhAnh),
                        size = isFood ? "" : (msgLower.Contains("size l") ? "L" : "M"),
                        ghiChu = isFood ? "Phục vụ ngay" : "Đường thường, Đá thường"
                    };
                })
                .ToList();

            if (monKhop.Any())
            {
                return Ok(new
                {
                    transcript = msg,
                    reply = $"Dạ, mình tìm thấy {string.Join(", ", monKhop.Select(m => m.tenSanPham))} phù hợp với bạn. Bạn bấm nút bên dưới để thêm vào giỏ nhé!",
                    action = "SUGGEST_ITEMS",
                    shouldListenNext = false,
                    suggestedItems = monKhop
                });
            }

            var goiY = sanPhams.Take(3).Select(sp =>
            {
                bool isFood = LaMonAn(sp);
                return new
                {
                    maSanPham = sp.MaSanPham,
                    tenSanPham = sp.TenSanPham,
                    giaBan = sp.DonGia,
                    hinhAnh = ResolveApiImage(sp.HinhAnh),
                    size = isFood ? "" : "M",
                    ghiChu = isFood ? "Phục vụ ngay" : "Đường thường, Đá thường"
                };
            });

            return Ok(new
            {
                transcript = msg,
                reply = "Dạ, dưới đây là những món được yêu thích nhất tại CoffeeHub hôm nay. Bạn muốn thử món nào ạ?",
                action = "SUGGEST_ITEMS",
                shouldListenNext = false,
                suggestedItems = goiY
            });
        }

        // 4. API Gọi nhân viên / Thêm đồ / Yêu cầu thanh toán (từ nút bấm thủ công)
        [HttpPost]
        public async Task<IActionResult> GuiYeuCauHoTro([FromBody] YeuCauHoTroRequest req)
        {
            if (req == null) return BadRequest(new { success = false });
            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });
            var ban = auth.Ban;

            _context.YeuCauHoTros.Add(new YeuCauHoTro
            {
                MaBan = ban.MaBan,
                LoaiYeuCau = req.LoaiYeuCau,
                NoiDung = req.NoiDung,
                ThoiGianTao = DateTime.Now,
                TrangThai = "ChoXuLy"
            });

            if (req.LoaiYeuCau == "ThanhToan")
            {
                ban.TrangThai = "ChoThanhToan";
            }

            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync("NhanYeuCauHoTro", ban.TenBan, req.LoaiYeuCau, req.NoiDung);
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return Ok(new { success = true });
        }

        // 5. API Lấy trạng thái đơn hàng hiện tại của bàn
        [HttpGet]
        public async Task<IActionResult> LayTrangThaiDon(int maBan, [FromQuery] string? qrToken)
        {
            var auth = await ValidateTableQrAccessAsync(maBan, qrToken);
            if (!auth.IsValid)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            var hoaDon = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons!)
                .ThenInclude(c => c.SanPham)
                .FirstOrDefaultAsync(h => h.MaBan == maBan && h.TrangThai == "DangPhucVu");

            if (hoaDon == null)
                return Ok(new { hasOrder = false, tongTien = 0, items = Array.Empty<object>() });

            var items = (hoaDon.ChiTietHoaDons ?? new List<ChiTietHoaDon>()).Select(c => new
            {
                tenSanPham = c.SanPham?.TenSanPham ?? "Đồ uống",
                hinhAnh = ResolveApiImage(c.SanPham?.HinhAnh),
                soLuong = c.SoLuong,
                donGia = c.DonGiaLucDat,
                thanhTien = c.SoLuong * c.DonGiaLucDat,
                ghiChu = c.GhiChu,
                trangThaiMon = c.TrangThaiMon
            });

            return Ok(new
            {
                hasOrder = true,
                maHoaDon = hoaDon.MaHoaDon,
                gioTao = hoaDon.NgayTao.ToString("HH:mm"),
                tongTien = hoaDon.TongTien,
                items
            });
        }
    }

    public class PendingOrderItem
    {
        public int MaSanPham { get; set; }
        public string TenSanPham { get; set; } = "";
        public string Size { get; set; } = "M";
        public bool HasExplicitSize { get; set; }
        public int SoLuong { get; set; } = 1;
        public decimal DonGiaCoBan { get; set; }
        public decimal DonGia { get; set; }
        public bool CoTranChau { get; set; }
        public bool HasExplicitTopping { get; set; }
        public string GhiChu { get; set; } = "";
    }

    public class DatMonRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public List<DatMonItemDto> Items { get; set; } = new();
    }

    public class DatMonItemDto
    {
        public int MaSanPham { get; set; }
        public int SoLuong { get; set; }
        public string? Size { get; set; }
        public bool CoTranChau { get; set; }
        public string? GhiChu { get; set; }
    }

    public class RobotChatRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public string TinNhan { get; set; } = string.Empty;
    }

    public class RobotOrderConfirmationRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public string Token { get; set; } = string.Empty;
    }

    public class YeuCauHoTroRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public string LoaiYeuCau { get; set; } = string.Empty;
        public string NoiDung { get; set; } = string.Empty;
    }

    public class LiveTokenRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
    }

    public class LiveToolExecutionRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public string ToolName { get; set; } = string.Empty;
        public string ArgsJson { get; set; } = "{}";
        public string? UserTranscript { get; set; }
        public string? AssistantTranscript { get; set; }
    }
}