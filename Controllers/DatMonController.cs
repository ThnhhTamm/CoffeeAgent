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
        private static List<SanPham>? _cachedMenu;
        private static DateTime _menuCacheExpiresAt = DateTime.MinValue;
        private static readonly SemaphoreSlim _menuCacheLock = new(1, 1);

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
            return string.IsNullOrWhiteSpace(configuredModel) ? "gemini-3.5-flash-lite" : configuredModel;
        }

        private async Task<List<SanPham>> GetCachedMenuAsync()
        {
            if (_cachedMenu != null && DateTime.UtcNow < _menuCacheExpiresAt)
                return _cachedMenu;

            await _menuCacheLock.WaitAsync();
            try
            {
                if (_cachedMenu != null && DateTime.UtcNow < _menuCacheExpiresAt)
                    return _cachedMenu;

                var list = await _context.SanPhams
                    .AsNoTracking()
                    .Include(s => s.DanhMuc)
                    .Where(s => s.DangBan)
                    .ToListAsync();

                _cachedMenu = list;
                _menuCacheExpiresAt = DateTime.UtcNow.AddSeconds(60);
                return list;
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

        private static PendingRobotOrder? GetActivePendingOrderForTable(int maBan, string? token = null)
        {
            foreach (var expired in PendingRobotOrders.Where(x => x.Value.ExpiresAt < DateTime.UtcNow).Select(x => x.Key).ToList())
            {
                PendingRobotOrders.TryRemove(expired, out _);
            }

            if (!string.IsNullOrWhiteSpace(token) && PendingRobotOrders.TryGetValue(token, out var byToken))
            {
                return byToken.MaBan == maBan && byToken.ExpiresAt >= DateTime.UtcNow ? byToken : null;
            }

            return PendingRobotOrders.Values
                .Where(x => x.MaBan == maBan && x.ExpiresAt >= DateTime.UtcNow)
                .OrderByDescending(x => x.ExpiresAt)
                .FirstOrDefault();
        }

        private static void ClearPendingOrdersForTable(int maBan)
        {
            foreach (var key in PendingRobotOrders.Where(x => x.Value.MaBan == maBan).Select(x => x.Key).ToList())
            {
                PendingRobotOrders.TryRemove(key, out _);
            }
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
            string size = Regex.IsMatch(lowerText, @"\b(size\s*l|cỡ\s*lớn|ly\s*lớn)\b") ? "L"
                        : Regex.IsMatch(lowerText, @"\b(size\s*s|cỡ\s*nhỏ|ly\s*nhỏ)\b") ? "S"
                        : "M";
            decimal extraSize = size == "L" ? 10000m : 0m;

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
                        SoLuong = qty,
                        DonGia = sp.DonGia + (isFood ? 0m : extraSize),
                        GhiChu = note
                    }));
                }
            }

            return matchedSpans
                .OrderBy(s => s.Start)
                .Select(s => s.Item)
                .ToList();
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
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2200));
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

        private async Task<string?> SynthesizeTtsBase64Async(string text)
        {
            var bytes = await SynthesizeTtsWavBytesAsync(text);
            return bytes != null ? Convert.ToBase64String(bytes) : null;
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

                if (ban == null && resolvedId.Value > 0 && resolvedId.Value <= 50)
                {
                    ban = new Ban
                    {
                        TenBan = "Bàn " + paddedStr,
                        TrangThai = "Trong",
                        MaQR = Guid.NewGuid().ToString("N").Substring(0, 8)
                    };
                    _context.Bans.Add(ban);
                    await _context.SaveChangesAsync();
                }
            }

            if (ban == null)
            {
                ban = allBans.FirstOrDefault(b => Regex.IsMatch(b.TenBan, @"0*1$")) ?? allBans.FirstOrDefault();
            }

            if (ban == null)
            {
                return Content("Chưa có dữ liệu bàn trong hệ thống. Vui lòng tạo bàn ở trang Admin.");
            }

            bool hopLeToken = string.IsNullOrEmpty(token) || string.IsNullOrEmpty(ban.MaQR) || ban.MaQR == token || ban.MaBan.ToString() == token;
            if (!hopLeToken)
            {
                return Content("Mã QR này đã hết hiệu lực hoặc đã được làm mới. Vui lòng quét lại mã QR mới tại bàn!");
            }

            var danhMucs = await _context.DanhMucs.AsNoTracking().ToListAsync();
            var sanPhams = await GetCachedMenuAsync();

            var hoaDonHienTai = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons!)
                .ThenInclude(c => c.SanPham)
                .FirstOrDefaultAsync(h => h.MaBan == ban.MaBan && h.TrangThai == "DangPhucVu");

            ViewBag.Ban = ban;
            ViewBag.DanhMucs = danhMucs;
            ViewBag.HoaDonHienTai = hoaDonHienTai;

            return View(sanPhams);
        }

        // 2. API Xác nhận đặt món từ Giỏ hàng
        [HttpPost]
        public async Task<IActionResult> XacNhanDatMon([FromBody] DatMonRequest req)
        {
            if (req == null || req.Items == null || !req.Items.Any())
                return BadRequest(new { success = false, message = "Giỏ hàng đang trống!" });

            var ban = await _context.Bans.FindAsync(req.MaBan);
            if (ban == null)
                return NotFound(new { success = false, message = "Không tìm thấy thông tin bàn!" });

            var hoaDon = await LayHoacTaoHoaDonBan(ban);

            decimal tongCongThem = 0;
            foreach (var item in req.Items)
            {
                var sp = await _context.SanPhams.FindAsync(item.MaSanPham);
                if (sp == null || !sp.DangBan) continue;

                decimal donGiaThucTe = item.DonGia > 0 ? item.DonGia : sp.DonGia;
                tongCongThem += donGiaThucTe * item.SoLuong;

                await ThemHoacCongDonChiTietHoaDon(hoaDon.MaHoaDon, sp.MaSanPham, item.SoLuong, donGiaThucTe, item.GhiChu);
            }

            hoaDon.TongTien += tongCongThem;
            if (ban.TrangThai == "Trong")
            {
                ban.TrangThai = "DangSuDung";
            }

            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync("NhanDonMoi", ban.TenBan, $"{ban.TenBan} vừa đặt {req.Items.Sum(x => x.SoLuong)} món mới!");
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return Ok(new { success = true, maHoaDon = hoaDon.MaHoaDon, tongTien = hoaDon.TongTien });
        }

        // 3. API AI AGENT BARISTA ĐA LƯỢT (Tin nhắn văn bản + Bộ nhớ ngữ cảnh phiên bàn)
        [HttpPost]
        public async Task<IActionResult> TuVanRobot([FromBody] RobotChatRequest req)
        {
            string msg = (req?.TinNhan ?? "").Trim();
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

            var ban = await _context.Bans.FindAsync(req!.MaBan)
                      ?? await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
            int maBan = ban?.MaBan ?? 1;
            string tenBanHienThi = ban?.TenBan ?? $"Bàn {maBan:D2}";

            var sanPhams = await GetCachedMenuAsync();
            var pendingDraft = GetActivePendingOrderForTable(maBan);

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
                    ClearPendingOrdersForTable(maBan);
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
                    var fastExec = TaoDonChoXacNhanNhieuMon(extractedItems, maBan, mergeWithExisting: false);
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

            var draft = GetActivePendingOrderForTable(req.MaBan, req.Token);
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
            if (!PendingRobotOrders.TryRemove(draft.Token, out var removedDraft))
            {
                string dupReply = "Đơn này đã được xử lý trước đó rồi ạ.";
                return BadRequest(new
                {
                    success = false,
                    reply = dupReply,
                    audioBase64 = await SynthesizeTtsBase64Async(dupReply),
                    action = "NONE"
                });
            }

            if (removedDraft.Items == null || removedDraft.Items.Count == 0)
            {
                string emptyReply = "Bản nháp chưa có món nào. Bạn vui lòng gọi món lại giúp mình nhé!";
                return BadRequest(new
                {
                    success = false,
                    reply = emptyReply,
                    audioBase64 = await SynthesizeTtsBase64Async(emptyReply),
                    action = "NONE"
                });
            }

            var ban = await _context.Bans.FindAsync(removedDraft.MaBan);
            if (ban == null)
            {
                string noTableReply = "Không tìm thấy thông tin bàn. Bạn thử lại giúp mình nhé!";
                return BadRequest(new
                {
                    success = false,
                    reply = noTableReply,
                    audioBase64 = await SynthesizeTtsBase64Async(noTableReply),
                    action = "NONE"
                });
            }

            string tenBan = ban.TenBan;
            var hoaDon = await LayHoacTaoHoaDonBan(ban);

            decimal tongCongThem = 0;
            var addedItemsSummary = new List<object>();

            foreach (var item in removedDraft.Items)
            {
                var sp = sanPhams.FirstOrDefault(s => s.MaSanPham == item.MaSanPham);
                if (sp == null) continue;

                bool isFood = LaMonAn(sp);
                string size = isFood ? "" : (string.IsNullOrWhiteSpace(item.Size) ? "M" : item.Size.ToUpperInvariant());
                decimal phuThuSize = (!isFood && size == "L") ? 10000 : 0;
                decimal donGia = sp.DonGia + phuThuSize;
                string fullNote = isFood
                    ? (string.IsNullOrWhiteSpace(item.GhiChu) ? "Phục vụ ngay" : item.GhiChu)
                    : $"Size {size}, {(string.IsNullOrWhiteSpace(item.GhiChu) ? "Đường thường, Đá thường" : item.GhiChu)}";

                await ThemHoacCongDonChiTietHoaDon(hoaDon.MaHoaDon, sp.MaSanPham, item.SoLuong, donGia, fullNote);
                tongCongThem += donGia * item.SoLuong;

                addedItemsSummary.Add(new
                {
                    maSanPham = sp.MaSanPham,
                    tenSanPham = sp.TenSanPham,
                    soLuong = item.SoLuong,
                    size,
                    ghiChu = fullNote
                });
            }

            if (addedItemsSummary.Count == 0)
            {
                string oosReply = "Các món bạn chọn hiện tạm hết hàng. Bạn chọn món khác giúp mình nhé!";
                return BadRequest(new
                {
                    success = false,
                    reply = oosReply,
                    audioBase64 = await SynthesizeTtsBase64Async(oosReply),
                    action = "NONE"
                });
            }

            hoaDon.TongTien += tongCongThem;
            if (ban.TrangThai == "Trong") ban.TrangThai = "DangSuDung";
            await _context.SaveChangesAsync();

            var firstItem = removedDraft.Items.First();
            string notifText = removedDraft.Items.Count > 1
                ? $"[Bé Phin AI] {ban.TenBan} vừa đặt {removedDraft.Items.Sum(x => x.SoLuong)} món ({string.Join(", ", removedDraft.Items.Select(x => $"{x.SoLuong} {x.TenSanPham}"))})!"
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

            string replyText = BuildVoiceToolReply("ORDER_ADDED", orderResult, tenBan);
            AppendSessionTurn(removedDraft.MaBan, "assistant", replyText);

            return Ok(new
            {
                success = true,
                transcript = transcript,
                reply = replyText,
                audioBase64 = await SynthesizeTtsBase64Async(replyText),
                action = "ORDER_ADDED",
                shouldListenNext = false,
                suggestedItems = Array.Empty<object>(),
                pendingOrder = (object?)null
            });
        }

        [HttpPost]
        public async Task<IActionResult> HuyDonChoXacNhan([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req != null)
            {
                if (!string.IsNullOrWhiteSpace(req.Token))
                    PendingRobotOrders.TryRemove(req.Token, out _);
                ClearPendingOrdersForTable(req.MaBan);
            }

            string replyText = "Dạ không sao ạ, mình chưa thêm món vào đơn. Bạn nói lại món muốn gọi giúp mình nhé!";
            if (req != null) AppendSessionTurn(req.MaBan, "assistant", replyText);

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
            [FromForm] int maBan)
        {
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

            var ban = await _context.Bans.FindAsync(maBan)
                      ?? await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
            int resolvedMaBan = ban?.MaBan ?? 1;
            string tenBan = ban?.TenBan ?? $"Bàn {resolvedMaBan:D2}";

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

                var existingDraft = GetActivePendingOrderForTable(resolvedMaBan);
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
  ""reply"": ""câu trả lời tự nhiên, ấm áp, ngắn gọn (1-2 câu)""
}}

NGỮ CẢNH PHIÊN BÀN HIỆN TẠI:
{sessionContext}

QUY TẮC 5 CÔNG CỤ NGHIỆP VỤ:
1. `confirm_yes`: Khi ĐƠN NHÁP đang có món và khách đồng ý xác nhận (đúng, vâng, ok, chốt, gửi đi, chuẩn...).
2. `confirm_no`: Khi ĐƠN NHÁP đang có món và khách hủy toàn bộ (không, sai rồi, hủy đơn...).
3. `them_mon_vao_ban`: Khi khách đặt món mới, gọi thêm món, chọn từ danh sách vừa gợi ý (VD: 'cho mình ly thứ 2', 'lấy món đầu tiên'), hoặc chỉnh sửa đơn nháp (VD: 'thêm 1 bánh sừng bò' -> draft_mode='append'; 'đổi bạc xỉu sang size L ít đá' -> draft_mode='update'; 'bỏ trà đào đi' -> draft_mode='remove'; gọi mới hoàn toàn -> draft_mode='replace'). Không bịa món ngoài thực đơn.
4. `goi_y_mon`: Khi khách hỏi gợi ý theo ngân sách (VD: 'có 60 nghìn uống gì'), khẩu vị (ít ngọt, thanh mát, đậm cà phê), hoặc combo đồ uống + bánh. Điền ngan_sach (số tiền VND nếu có) và khau_vi.
5. `tra_cuu_thuc_don`: Khi khách hỏi giá món, tình trạng đang bán, so sánh món, hoặc hỏi tiến độ đơn hàng đã đặt tại bàn ('đơn xong chưa', 'pha tới đâu rồi').
6. `goi_nhan_vien`: Khi khách gọi phục vụ, xin thêm nước lọc, khăn giấy, thìa dĩa.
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
                    _logger.LogWarning("Gemini voice HTTP {Status}: {Body}", (int)res.StatusCode, rawBody);
                    string errReply = "Dạ đường truyền tới trợ lý đang hơi chậm. Bạn thử nói lại giúp mình nhé!";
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

                if (existingDraft != null && (toolName == "confirm_yes" || IsAffirmativeSpeech(transcript)))
                {
                    return await ThucThiChotDonBanNhap(existingDraft, sanPhams, transcript);
                }

                if (existingDraft != null && (toolName == "confirm_no" || IsNegativeSpeech(transcript)))
                {
                    ClearPendingOrdersForTable(resolvedMaBan);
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
                    if (parsedItems.Count == 0 && draftMode != "remove")
                    {
                        parsedItems = ExtractOrderedItems(transcript, sanPhams);
                    }

                    if (parsedItems.Count > 0 || (draftMode == "remove" && existingDraft != null))
                    {
                        var draftExec = CapNhatDonNhapTheoCheDo(resolvedMaBan, parsedItems, draftMode, existingDraft);
                        string draftReply = !string.IsNullOrWhiteSpace(reply)
                            ? reply
                            : BuildVoiceToolReply(draftExec.Action, draftExec.Result, tenBan);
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
                }

                if (toolName == "goi_y_mon" || toolName == "tra_cuu_thuc_don")
                {
                    var suggested = new List<object>();
                    var toolArgs = new JsonObject
                    {
                        ["tu_khoa"] = ai?["tu_khoa"]?.GetValue<string>() ?? "",
                        ["ngan_sach"] = ai?["ngan_sach"]?.GetValue<decimal>() ?? 0m,
                        ["khau_vi"] = ai?["khau_vi"]?.GetValue<string>() ?? ""
                    };

                    var exec = toolName == "goi_y_mon"
                        ? ToolGoiYMon(toolArgs, resolvedMaBan, sanPhams, suggested)
                        : await ToolTraCuuThucDon(toolArgs, resolvedMaBan, sanPhams, suggested);

                    string finalSuggestReply = !string.IsNullOrWhiteSpace(reply)
                        ? reply
                        : BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", finalSuggestReply);

                    return Ok(new
                    {
                        transcript = transcript,
                        reply = finalSuggestReply,
                        audioBase64 = await SynthesizeTtsBase64Async(finalSuggestReply),
                        action = exec.Action,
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
            var existingDraft = GetActivePendingOrderForTable(maBan);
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
                            exec = CapNhatDonNhapTheoCheDo(maBan, listItems, mode, GetActivePendingOrderForTable(maBan));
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
                var sp = sanPhams.FirstOrDefault(s => s.MaSanPham == maSp);
                if (sp == null) continue;

                bool isFood = LaMonAn(sp);
                string sz = isFood ? "" : (itemNode?["size"]?.GetValue<string>() ?? "M").Trim().ToUpperInvariant();
                if (!isFood && sz is not ("S" or "M" or "L")) sz = "M";

                string rawNt = (itemNode?["ghi_chu"]?.GetValue<string>() ?? "").Trim();
                string note = isFood
                    ? (string.IsNullOrWhiteSpace(rawNt) ? "Phục vụ ngay" : rawNt)
                    : (string.IsNullOrWhiteSpace(rawNt) ? "Đường thường, Đá thường" : rawNt);

                result.Add(new PendingOrderItem
                {
                    MaSanPham = sp.MaSanPham,
                    TenSanPham = sp.TenSanPham,
                    Size = sz,
                    SoLuong = qty,
                    DonGia = sp.DonGia + ((!isFood && sz == "L") ? 10000m : 0m),
                    GhiChu = note
                });
            }

            return result;
        }

        private (object Result, string Action) CapNhatDonNhapTheoCheDo(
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
                    SoLuong = x.SoLuong,
                    DonGia = x.DonGia,
                    GhiChu = x.GhiChu
                }).ToList()
                : new List<PendingOrderItem>();

            if (mode == "remove")
            {
                if (incomingItems.Count == 0 && workingItems.Count > 0)
                {
                    workingItems.RemoveAt(workingItems.Count - 1);
                }
                else
                {
                    var removeIds = incomingItems.Select(i => i.MaSanPham).ToHashSet();
                    workingItems.RemoveAll(w => removeIds.Contains(w.MaSanPham));
                }

                if (workingItems.Count == 0)
                {
                    ClearPendingOrdersForTable(maBan);
                    return (new { success = true, message = "Đã xóa hết món khỏi đơn nháp. Bạn muốn chọn món nào khác ạ?" }, "NONE");
                }

                return TaoDonChoXacNhanNhieuMon(workingItems, maBan, mergeWithExisting: false);
            }

            if (mode == "update" && workingItems.Count > 0)
            {
                foreach (var upd in incomingItems)
                {
                    var target = workingItems.FirstOrDefault(w => w.MaSanPham == upd.MaSanPham)
                                 ?? workingItems.Last();
                    target.SoLuong = upd.SoLuong;
                    if (!string.IsNullOrWhiteSpace(upd.Size))
                    {
                        decimal basePrice = target.DonGia - (target.Size == "L" ? 10000m : 0m);
                        target.Size = upd.Size;
                        target.DonGia = basePrice + (upd.Size == "L" ? 10000m : 0m);
                    }
                    if (!string.IsNullOrWhiteSpace(upd.GhiChu))
                    {
                        target.GhiChu = upd.GhiChu;
                    }
                }
                return TaoDonChoXacNhanNhieuMon(workingItems, maBan, mergeWithExisting: false);
            }

            if (mode == "append" && workingItems.Count > 0)
            {
                foreach (var add in incomingItems)
                {
                    var same = workingItems.FirstOrDefault(w =>
                        w.MaSanPham == add.MaSanPham &&
                        w.Size == add.Size &&
                        string.Equals(w.GhiChu, add.GhiChu, StringComparison.OrdinalIgnoreCase));

                    if (same != null)
                        same.SoLuong += add.SoLuong;
                    else
                        workingItems.Add(add);
                }
                return TaoDonChoXacNhanNhieuMon(workingItems, maBan, mergeWithExisting: false);
            }

            return TaoDonChoXacNhanNhieuMon(incomingItems, maBan, mergeWithExisting: false);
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

            bool wantCombo = khauVi.Contains("combo") || khauVi.Contains("banh") || khauVi.Contains("an kem");
            bool wantLightSweet = khauVi.Contains("it ngot") || khauVi.Contains("thanh") || khauVi.Contains("tra");
            bool wantCoffee = khauVi.Contains("ca phe") || khauVi.Contains("tinh tao") || khauVi.Contains("sua");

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
                .ThenBy(s => s.DonGia)
                .Take(3)
                .ToList();

            if (!ranked.Any())
            {
                ranked = sanPhams.OrderBy(s => s.DonGia).Take(3).ToList();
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

        private (object Result, string Action) TaoDonChoXacNhanNhieuMon(
            List<PendingOrderItem> items,
            int maBan,
            bool mergeWithExisting = false)
        {
            if (!mergeWithExisting)
                ClearPendingOrdersForTable(maBan);

            string token = Guid.NewGuid().ToString("N");
            var draft = new PendingRobotOrder(token, maBan, items, DateTime.UtcNow.AddMinutes(15));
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
                    ghiChu = i.GhiChu,
                    donGia = i.DonGia
                }),
                maSanPham = first.MaSanPham,
                tenSanPham = first.TenSanPham,
                soLuong = draft.SoLuong,
                size = first.Size,
                ghiChu = first.GhiChu,
                donGiaDuKien = first.DonGia,
                tongTienDuKien = draft.TongTienDuKien,
                expiresInSeconds = 180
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
            var ban = await _context.Bans.FindAsync(req.MaBan);
            if (ban == null) return NotFound();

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
        public async Task<IActionResult> LayTrangThaiDon(int maBan)
        {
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
        public int SoLuong { get; set; } = 1;
        public decimal DonGia { get; set; }
        public string GhiChu { get; set; } = "";
    }

    public class DatMonRequest
    {
        public int MaBan { get; set; }
        public List<DatMonItemDto> Items { get; set; } = new();
    }

    public class DatMonItemDto
    {
        public int MaSanPham { get; set; }
        public int SoLuong { get; set; }
        public decimal DonGia { get; set; }
        public string? GhiChu { get; set; }
    }

    public class RobotChatRequest
    {
        public int MaBan { get; set; }
        public string TinNhan { get; set; } = string.Empty;
    }

    public class RobotOrderConfirmationRequest
    {
        public int MaBan { get; set; }
        public string Token { get; set; } = string.Empty;
    }

    public class YeuCauHoTroRequest
    {
        public int MaBan { get; set; }
        public string LoaiYeuCau { get; set; } = string.Empty;
        public string NoiDung { get; set; } = string.Empty;
    }
}