using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;
using CoffeeAgent.Models;

namespace CoffeeAgent.Controllers
{
    [AllowAnonymous]
    public class DatMonController : Controller, IAsyncActionFilter
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<CafeHub> _hubContext;
        private readonly IConfiguration _config;
        private readonly ILogger<DatMonController> _logger;
        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private const string ProductNotFoundReply = "Rất tiếc quán em hiện tại không có món đấy ạ, Anh chị thông cảm vui lòng gọi món khác giúp em với nhé!";

        private static readonly ConcurrentDictionary<string, byte[]> TtsWavCache = new();
        public sealed class SpeakRequest
        {
            public int MaBan { get; set; }
            public string? QrToken { get; set; }
            public string? Text { get; set; }
        }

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

        private sealed class PendingRobotOrder
        {
            // Constructor public để System.Text.Json có thể khôi phục đơn nháp từ DB.
            public PendingRobotOrder() { }

            public PendingRobotOrder(string token, int maBan, List<PendingOrderItem> items, DateTime expiresAt)
            {
                Token = token;
                MaBan = maBan;
                Items = items ?? new List<PendingOrderItem>();
                ExpiresAt = expiresAt;
            }

            public string Token { get; set; } = string.Empty;
            public int MaBan { get; set; }
            public List<PendingOrderItem> Items { get; set; } = new();
            public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(15);
            public string TenSanPham => Items?.FirstOrDefault()?.TenSanPham ?? "";
            public int SoLuong => Items?.Sum(i => i.SoLuong) ?? 0;
            public string Size => Items?.FirstOrDefault()?.Size ?? "M";
            public string GhiChu => Items?.FirstOrDefault()?.GhiChu ?? "";
            public decimal TongTienDuKien => Items?.Sum(i => i.DonGia * i.SoLuong) ?? 0m;
        }

        private sealed class ChatTurn
        {
            public ChatTurn() { }
            public string Role { get; set; } = "user";
            public string Text { get; set; } = "";
            public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        }

        private sealed class TableConversationSession
        {
            public TableConversationSession() { }
            public int MaBan { get; set; }
            public List<ChatTurn> History { get; set; } = new();
            public List<int> LastSuggestedProductIds { get; set; } = new();
            public string PreferredDrinkType { get; set; } = "";
            public string PreferredTaste { get; set; } = "";
            public string PendingRecommendationQuery { get; set; } = "";
            public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
        }

        private static readonly ConcurrentDictionary<string, PendingRobotOrder> PendingRobotOrders = new();
        private static readonly ConcurrentDictionary<int, TableConversationSession> TableSessions = new();
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> TableSessionPersistenceLocks = new();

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

        // Nạp/lưu ngữ cảnh hội thoại theo bàn qua bảng YeuCauHoTro hiện có.
        // Cách này không yêu cầu thêm bảng hoặc migration và giúp khôi phục ngữ cảnh sau restart.
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            int maBan = ResolveTableIdFromAction(context);
            if (maBan > 0)
                await RestoreTableSessionAsync(maBan);

            var executed = await next();
            bool unauthorized = executed.Result is UnauthorizedResult ||
                                executed.Result is UnauthorizedObjectResult ||
                                executed.Result is ObjectResult objectResult && objectResult.StatusCode == StatusCodes.Status401Unauthorized;
            if (maBan > 0 && !unauthorized && executed.Exception == null)
                await PersistTableSessionAsync(maBan);
        }

        private static int ResolveTableIdFromAction(ActionExecutingContext context)
        {
            foreach (var entry in context.ActionArguments)
            {
                if (string.Equals(entry.Key, "maBan", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(Convert.ToString(entry.Value, CultureInfo.InvariantCulture), out int directId) && directId > 0)
                    return directId;

                if (entry.Value == null) continue;
                var property = entry.Value.GetType().GetProperty("MaBan");
                if (property == null) continue;
                if (int.TryParse(Convert.ToString(property.GetValue(entry.Value), CultureInfo.InvariantCulture), out int nestedId) && nestedId > 0)
                    return nestedId;
            }

            if (context.RouteData.Values.TryGetValue("maBan", out var routeValue) &&
                int.TryParse(Convert.ToString(routeValue, CultureInfo.InvariantCulture), out int routeId) && routeId > 0)
                return routeId;

            return 0;
        }

        private async Task RestoreTableSessionAsync(int maBan)
        {
            if (maBan <= 0) return;
            TableSessions.TryGetValue(maBan, out var cached);

            try
            {
                // Đọc lại bản lưu mỗi request để các worker/instance Render nhìn thấy
                // lựa chọn và lịch sử mới nhất, thay vì giữ cache cục bộ suốt 20 phút.
                var record = await _context.YeuCauHoTros.AsNoTracking()
                    .Where(x => x.MaBan == maBan && x.LoaiYeuCau == "RobotSession" && x.TrangThai == "Active")
                    .OrderByDescending(x => x.ThoiGianTao)
                    .FirstOrDefaultAsync();

                TableConversationSession? restored = null;
                if (record != null && !string.IsNullOrWhiteSpace(record.NoiDung))
                    restored = JsonSerializer.Deserialize<TableConversationSession>(record.NoiDung);

                if (restored != null && restored.MaBan == maBan &&
                    (DateTime.UtcNow - restored.LastUpdatedUtc).TotalMinutes <= 20)
                {
                    restored.History ??= new List<ChatTurn>();
                    restored.LastSuggestedProductIds ??= new List<int>();
                    restored.PreferredDrinkType ??= string.Empty;
                    restored.PreferredTaste ??= string.Empty;
                    restored.PendingRecommendationQuery ??= string.Empty;
                    if (cached == null || restored.LastUpdatedUtc >= cached.LastUpdatedUtc)
                        TableSessions[maBan] = restored;
                    return;
                }

                if (cached == null || (DateTime.UtcNow - cached.LastUpdatedUtc).TotalMinutes > 20)
                    TableSessions[maBan] = new TableConversationSession { MaBan = maBan };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể khôi phục ngữ cảnh AI cho bàn {MaBan}; tiếp tục dùng phiên RAM.", maBan);
                TableSessions.GetOrAdd(maBan, id => new TableConversationSession { MaBan = id });
            }
        }

        private async Task PersistTableSessionAsync(int maBan)
        {
            if (maBan <= 0 || !TableSessions.TryGetValue(maBan, out var session)) return;
            bool hasSessionState;
            lock (session)
            {
                hasSessionState = session.History.Count > 0 || session.LastSuggestedProductIds.Count > 0 ||
                    !string.IsNullOrWhiteSpace(session.PreferredDrinkType) ||
                    !string.IsNullOrWhiteSpace(session.PreferredTaste) ||
                    !string.IsNullOrWhiteSpace(session.PendingRecommendationQuery);
            }
            if (!hasSessionState) return;

            var gate = TableSessionPersistenceLocks.GetOrAdd(maBan, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                string json;
                lock (session)
                {
                    session.LastUpdatedUtc = DateTime.UtcNow;
                    json = JsonSerializer.Serialize(session);
                }

                var record = await _context.YeuCauHoTros
                    .Where(x => x.MaBan == maBan && x.LoaiYeuCau == "RobotSession" && x.TrangThai == "Active")
                    .OrderByDescending(x => x.ThoiGianTao)
                    .FirstOrDefaultAsync();

                if (record == null)
                {
                    _context.YeuCauHoTros.Add(new YeuCauHoTro
                    {
                        MaBan = maBan,
                        LoaiYeuCau = "RobotSession",
                        NoiDung = json,
                        ThoiGianTao = DateTime.UtcNow,
                        TrangThai = "Active"
                    });
                }
                else
                {
                    record.NoiDung = json;
                    record.ThoiGianTao = DateTime.UtcNow;
                }

                await _context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể lưu ngữ cảnh AI cho bàn {MaBan}.", maBan);
            }
            finally
            {
                gate.Release();
            }
        }

        private string GetGeminiModel()
        {
            string configuredModel = (_config["Gemini:Model"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(configuredModel))
                return "gemini-3.8-flash";

            configuredModel = configuredModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? configuredModel.Substring("models/".Length)
                : configuredModel;

            if (configuredModel.Contains("live", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Gemini:Model đang trỏ tới model Live ({Model}); tự chuyển sang gemini-3.8-flash cho xử lý WAV.", configuredModel);
                return "gemini-3.8-flash";
            }

            if (configuredModel.StartsWith("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Gemini:Model đang dùng model Gemini 2.5 cũ. Tự chuyển sang gemini-3.8-flash.");
                return "gemini-3.8-flash";
            }

            return configuredModel;
        }

        private string GetGeminiLiveModel()
        {
            // gemini-live-1 hiện được tài liệu Gemini hỗ trợ với ephemeral auth tokens
            // trên BidiGenerateContent. Không tự chọn các model Live khác khi chưa xác minh.
            string configuredLive = (_config["Gemini:LiveModel"] ?? "").Trim();
            configuredLive = configuredLive.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? configuredLive.Substring("models/".Length)
                : configuredLive;

            if (string.IsNullOrWhiteSpace(configuredLive))
                return "models/gemini-live-1";

            if (string.Equals(configuredLive, "gemini-live-1", StringComparison.OrdinalIgnoreCase))
                return "models/gemini-live-1";

            if (string.Equals(configuredLive, "gemini-4-live", StringComparison.OrdinalIgnoreCase))
                return "models/gemini-4-live";

            _logger.LogWarning(
                "Gemini:LiveModel {Model} chưa được bật trong cấu hình ephemeral-token của ứng dụng. Sử dụng models/gemini-live-1.",
                configuredLive);
            return "models/gemini-live-1";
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
                    session.PreferredDrinkType = "";
                    session.PreferredTaste = "";
                    session.PendingRecommendationQuery = "";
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
                if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                    UpdateSessionPreferences(session, text);
                while (session.History.Count > 12)
                    session.History.RemoveAt(0);
                session.LastUpdatedUtc = DateTime.UtcNow;
            }
        }

        private static object? BuildPendingOrderPayload(PendingRobotOrder? draft)
        {
            if (draft == null || draft.Items == null || draft.Items.Count == 0) return null;
            return new
            {
                token = draft.Token,
                items = draft.Items.Select(i => new
                {
                    maSanPham = i.MaSanPham,
                    tenSanPham = i.TenSanPham,
                    soLuong = i.SoLuong,
                    size = GetPendingItemSize(i),
                    coTranChau = i.CoTranChau,
                    ghiChu = CleanOrderNoteSizePrefix(i.GhiChu),
                    donGia = i.DonGia
                }).ToList(),
                tongTienDuKien = draft.TongTienDuKien,
                tongSoLuong = draft.SoLuong,
                soLoaiMon = draft.Items.Count
            };
        }

        private bool TryResolveShortOrderItem(
            string transcript,
            List<SanPham> products,
            int maBan,
            out PendingOrderItem? orderItem)
        {
            orderItem = null;
            if (string.IsNullOrWhiteSpace(transcript) || products == null || products.Count == 0) return false;

            string normalized = NormalizeProductText(transcript);
            var match = Regex.Match(normalized,
                @"^(?:(?:cho toi|cho minh|minh muon|toi muon|lay|them|goi)\s+)*(?<quantity>\d+|mot|hai|ba|bon|tu|nam|lam|sau|bay|tam|chin|muoi)\s+(?:ly\s+)?(?<name>.+)$",
                RegexOptions.IgnoreCase);
            if (!match.Success) return false;

            string spokenName = match.Groups["name"].Value.Trim();
            var specificTerms = GetSpecificMenuSearchTerms(spokenName);
            if (specificTerms.Count == 0) return false;

            var session = GetOrCreateSession(maBan);
            List<int> lastSuggestedIds;
            lock (session) lastSuggestedIds = session.LastSuggestedProductIds.ToList();

            IEnumerable<SanPham> candidatePool = products;
            if (lastSuggestedIds.Count > 0)
            {
                var suggestedPool = products.Where(x => lastSuggestedIds.Contains(x.MaSanPham)).ToList();
                if (suggestedPool.Count > 0) candidatePool = suggestedPool;
            }

            bool MatchesName(SanPham product)
            {
                string name = NormalizeProductText(product.TenSanPham);
                return specificTerms.All(term => name.Contains(term, StringComparison.Ordinal));
            }

            var candidates = candidatePool.Where(MatchesName).ToList();
            if (candidates.Count != 1 && lastSuggestedIds.Count > 0)
                candidates = products.Where(MatchesName).ToList();
            if (candidates.Count > 1 && spokenName.Contains("ca phe den", StringComparison.Ordinal))
            {
                if (spokenName.Contains("nong", StringComparison.Ordinal))
                    candidates = candidates.Where(p => NormalizeProductText(p.TenSanPham).Contains("nong", StringComparison.Ordinal)).ToList();
                else if (spokenName.Contains("da", StringComparison.Ordinal))
                    candidates = candidates.Where(p => NormalizeProductText(p.TenSanPham).Contains("da", StringComparison.Ordinal)).ToList();
                else
                    candidates = candidates.Where(p => NormalizeProductText(p.TenSanPham).Contains("da", StringComparison.Ordinal)).ToList();
            }
            if (candidates.Count != 1) return false;

            int quantity = ParseVietnameseQuantity(match.Groups["quantity"].Value);
            var product = candidates[0];
            bool isFood = LaMonAn(product);
            bool hasExplicitSize = Regex.IsMatch(normalized, @"\b(size\s*[sml]|co\s*(?:lon|nho|vua)|ly\s*(?:lon|nho|vua))\b");
            string size = isFood ? "" : (TryGetExplicitSizeFromTranscript(normalized, out var requestedSize) ? requestedSize : GetDefaultSize(product));
            bool hasPearl = normalized.Contains("tran chau", StringComparison.Ordinal);
            string note = BuildDefaultSuggestionNote(product, normalized.Contains("it ngot", StringComparison.Ordinal));
            string? optionError = ValidateProductOptions(product, size, hasExplicitSize, hasPearl, hasPearl, note + " " + normalized);
            orderItem = new PendingOrderItem
            {
                MaSanPham = product.MaSanPham,
                TenSanPham = product.TenSanPham,
                Size = size,
                HasExplicitSize = !isFood && hasExplicitSize,
                SoLuong = Math.Clamp(quantity, 1, 20),
                DonGiaCoBan = product.DonGia,
                DonGia = product.DonGia + (!isFood ? GetSizeSurcharge(product.MaSanPham, size) : 0m) + (hasPearl ? GetPearlSurcharge(product.MaSanPham) : 0m),
                CoTranChau = hasPearl,
                HasExplicitTopping = hasPearl,
                GhiChu = note,
                ValidationError = optionError
            };
            return true;
        }

        private static void UpdateSessionPreferences(TableConversationSession session, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string norm = NormalizeProductText(text);
            // Tránh xem câu hỏi về menu/giá là sở thích của khách.
            if (Regex.IsMatch(norm, @"\b(co gi|co nhung|co mon|co loai|gia bao nhieu|bao nhieu tien|menu|thuc don)\b"))
                return;

            string drink = ExtractDrinkPreference(text);
            string taste = ExtractTastePreference(text);
            bool directShortChoice = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 4;
            bool explicitPreferenceLanguage = Regex.IsMatch(norm,
                @"\b(thich|muon uong|muon chon|chon|lay|uu tien|thien ve|ca hai|ket hop|so thich)\b");
            if (!directShortChoice && !explicitPreferenceLanguage)
                return;

            if (!string.IsNullOrWhiteSpace(drink)) session.PreferredDrinkType = drink;
            if (!string.IsNullOrWhiteSpace(taste)) session.PreferredTaste = taste;
        }

        private static string ExtractDrinkPreference(string text)
        {
            string norm = NormalizeProductText(text);
            bool saysCoffee = Regex.IsMatch(norm, @"\b(ca phe|cafe|bac xiu|espresso|americano|latte|cold brew)\b");
            bool saysTea = Regex.IsMatch(norm, @"\b(tra|matcha|hong tra|tra trai cay)\b");
            if (Regex.IsMatch(norm, @"\b(ca hai|ca 2|ket hop|moi loai mot)\b") || (saysCoffee && saysTea))
                return "Kết hợp cà phê và trà";
            if (saysCoffee) return "Cà phê";
            if (saysTea) return "Trà";
            return string.Empty;
        }

        private static string ExtractTastePreference(string text)
        {
            string norm = NormalizeProductText(text);
            if (Regex.IsMatch(norm, @"\b(khong thich ngot|khong muon ngot|it ngot|it duong|giam ngot|khong qua ngot|duong it|bot ngot)\b"))
                return "Ít ngọt";
            if (Regex.IsMatch(norm, @"\b(khong duong|khong ngot|khong them duong)\b"))
                return "Không đường";
            if (Regex.IsMatch(norm, @"\b(thich ngot|vi ngot|ngot beo|beo|dam vi)\b"))
                return "Vị ngọt/béo";
            return string.Empty;
        }

        private static (string DrinkType, string Taste) GetEffectivePreferences(int maBan, string text)
        {
            string drink = ExtractDrinkPreference(text);
            string taste = ExtractTastePreference(text);
            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                if (string.IsNullOrWhiteSpace(drink)) drink = session.PreferredDrinkType ?? string.Empty;
                if (string.IsNullOrWhiteSpace(taste)) taste = session.PreferredTaste ?? string.Empty;
            }
            return (drink, taste);
        }

        private static bool ShouldAskRecommendationPreference(string text, int maBan)
        {
            if (!IsRecommendationRequest(text)) return false;
            string norm = NormalizeProductText(text);
            bool hasExplicitDrink = !string.IsNullOrWhiteSpace(ExtractDrinkPreference(text));
            bool hasExplicitTaste = !string.IsNullOrWhiteSpace(ExtractTastePreference(text));

            // Chỉ lọc theo ngân sách đã đủ thông tin; không hỏi lại nếu khách đã nêu giới hạn giá.
            bool hasBudget = ExtractBudgetFromText(text) > 0m;
            bool isComboOrGroup = norm.Contains("combo") || ExtractPeopleCountOptions(text).Count > 0 || norm.Contains("nhom");
            if (hasBudget && !isComboOrGroup) return false;
            if (hasExplicitDrink || hasExplicitTaste) return false;

            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                bool missingDrink = string.IsNullOrWhiteSpace(session.PreferredDrinkType);
                bool missingTaste = string.IsNullOrWhiteSpace(session.PreferredTaste);
                // Với combo nhóm, trước tiên cần biết nhóm thích cà phê hay trà.
                if (isComboOrGroup) return missingDrink;
                return missingDrink || missingTaste;
            }
        }

        private static string BuildPreferenceQuestion(string text, int maBan)
        {
            string norm = NormalizeProductText(text);
            bool group = norm.Contains("combo") || ExtractPeopleCountOptions(text).Count > 0 || norm.Contains("nhom");
            var preferences = GetEffectivePreferences(maBan, text);

            if (group)
                return "Dạ, anh chị thích combo thiên về cà phê, trà hay kết hợp cả hai ạ?";

            bool missingDrink = string.IsNullOrWhiteSpace(preferences.DrinkType);
            bool missingTaste = string.IsNullOrWhiteSpace(preferences.Taste);
            if (missingDrink && missingTaste)
                return "Dạ, anh chị thích cà phê hay trà, và muốn vị ngọt nhiều hay ít ạ?";
            if (missingDrink)
                return "Dạ, anh chị muốn uống cà phê hay trà ạ?";
            if (missingTaste)
                return "Dạ, anh chị thích vị ngọt vừa, ít ngọt hay không đường ạ?";
            return "Dạ, em sẽ dựa theo sở thích anh chị đã chọn để gợi ý món phù hợp ạ.";
        }

        private static void SetPendingRecommendationQuery(int maBan, string query)
        {
            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                session.PendingRecommendationQuery = (query ?? string.Empty).Trim();
                session.LastUpdatedUtc = DateTime.UtcNow;
            }
        }

        private static bool TryConsumePendingRecommendationAnswer(int maBan, string answer, out string combinedQuery)
        {
            combinedQuery = answer ?? string.Empty;
            var session = GetOrCreateSession(maBan);
            string pending;
            lock (session) pending = session.PendingRecommendationQuery;
            if (string.IsNullOrWhiteSpace(pending) || string.IsNullOrWhiteSpace(answer)) return false;

            string normalized = NormalizeProductText(answer);
            if (Regex.IsMatch(normalized, @"^(thoi|thoi a|khong can|bo qua|khong tu van nua|de khi khac)$"))
            {
                lock (session)
                {
                    session.PendingRecommendationQuery = "";
                    session.LastUpdatedUtc = DateTime.UtcNow;
                }
                return false;
            }

            bool givesPreference = Regex.IsMatch(normalized,
                @"\b(ca phe|cafe|bac xiu|espresso|americano|latte|tra|matcha|ca hai|ca 2|ket hop|it ngot|it duong|khong duong|ngot|thanh mat|beo|dam vi)\b");
            if (!givesPreference) return false;

            lock (session)
            {
                session.PendingRecommendationQuery = "";
                session.LastUpdatedUtc = DateTime.UtcNow;
            }
            combinedQuery = pending + " . Sở thích khách vừa chọn: " + answer.Trim();
            return true;
        }

        private string BuildSessionContextSummary(int maBan, List<SanPham> sanPhams, PendingRobotOrder? draft)
        {
            var session = GetOrCreateSession(maBan);
            var sb = new StringBuilder();

            lock (session)
            {
                if (!string.IsNullOrWhiteSpace(session.PreferredDrinkType) || !string.IsNullOrWhiteSpace(session.PreferredTaste))
                {
                    sb.AppendLine($"SỞ THÍCH KHÁCH ĐÃ CUNG CẤP: Đồ uống={session.PreferredDrinkType}; Khẩu vị={session.PreferredTaste}.");
                }
                if (!string.IsNullOrWhiteSpace(session.PendingRecommendationQuery))
                    sb.AppendLine($"ĐANG CHỜ KHÁCH BỔ SUNG SỞ THÍCH CHO YÊU CẦU TƯ VẤN: {session.PendingRecommendationQuery}");

                if (session.LastSuggestedProductIds.Count > 0)
                {
                    var suggestedNames = session.LastSuggestedProductIds
                        .Select((id, idx) =>
                        {
                            var sp = sanPhams.FirstOrDefault(p => p.MaSanPham == id);
                            return sp != null ? $"Lựa chọn {idx + 1}: MaSanPham={sp.MaSanPham} ({sp.TenSanPham} - {GetSuggestedUnitPrice(sp):0}đ)" : null;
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

        // Lưu đơn nháp vào YeuCauHoTro để khôi phục được sau khi Render restart.
        // Không thay đổi schema; dùng LoaiYeuCau=RobotDraft và TrangThai=Draft.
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
                    ThoiGianTao = DateTime.UtcNow,
                    TrangThai = "Draft"
                });

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                foreach (var oldKey in PendingRobotOrders.Where(x => x.Value.MaBan == draft.MaBan).Select(x => x.Key).ToList())
                    PendingRobotOrders.TryRemove(oldKey, out _);
                PendingRobotOrders[draft.Token] = draft;
                return true;
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(); } catch { }
                _logger.LogError(ex, "Không thể lưu đơn nháp bền vững cho bàn {MaBan}.", draft.MaBan);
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
                    _context.YeuCauHoTros.RemoveRange(records);

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                foreach (var key in PendingRobotOrders.Where(x => x.Value.MaBan == maBan).Select(x => x.Key).ToList())
                    PendingRobotOrders.TryRemove(key, out _);
                return true;
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(); } catch { }
                _logger.LogError(ex, "Không thể xóa đơn nháp bền vững cho bàn {MaBan}.", maBan);
                return false;
            }
        }

        private async Task<PendingRobotOrder?> GetActivePendingOrderForTableAsync(int maBan, string? token = null)
        {
            try
            {
                var query = _context.YeuCauHoTros.AsNoTracking()
                    .Where(x => x.MaBan == maBan && x.LoaiYeuCau == "RobotDraft" && x.TrangThai == "Draft")
                    .OrderByDescending(x => x.ThoiGianTao);

                var record = await query.FirstOrDefaultAsync();
                if (record == null || string.IsNullOrWhiteSpace(record.NoiDung))
                {
                    foreach (var key in PendingRobotOrders.Where(x => x.Value.MaBan == maBan).Select(x => x.Key).ToList())
                        PendingRobotOrders.TryRemove(key, out _);
                    return null;
                }

                var restored = JsonSerializer.Deserialize<PendingRobotOrder>(record.NoiDung);
                if (restored == null || restored.MaBan != maBan || restored.Items == null ||
                    restored.Items.Count == 0 || restored.ExpiresAt < DateTime.UtcNow ||
                    (!string.IsNullOrWhiteSpace(token) && !string.Equals(restored.Token, token, StringComparison.Ordinal)))
                {
                    if (restored == null || restored.ExpiresAt < DateTime.UtcNow)
                        await RemovePersistedDraftsForTableAsync(maBan);
                    foreach (var key in PendingRobotOrders.Where(x => x.Value.MaBan == maBan).Select(x => x.Key).ToList())
                        PendingRobotOrders.TryRemove(key, out _);
                    return null;
                }

                PendingRobotOrders[restored.Token] = restored;
                return restored;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể đọc đơn nháp từ DB cho bàn {MaBan}; thử dùng cache RAM.", maBan);
                var memoryDraft = PendingRobotOrders.Values
                    .Where(x => x.MaBan == maBan && x.ExpiresAt >= DateTime.UtcNow &&
                                (string.IsNullOrWhiteSpace(token) || string.Equals(x.Token, token, StringComparison.Ordinal)))
                    .OrderByDescending(x => x.ExpiresAt)
                    .FirstOrDefault();
                return memoryDraft;
            }
        }

        private async Task<bool> ClearPendingOrdersForTableAsync(int maBan)
        {
            return await RemovePersistedDraftsForTableAsync(maBan);
        }

        private static bool IsAffirmativeSpeech(string text)
        {
            string norm = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(norm)) return false;

            return Regex.IsMatch(
                norm,
                @"^(?:(?:da|vang|em|anh chi|minh|toi)\s+)*(?:(?:ok|okay|oke|o ke|o k)(?:\s+(?:roi|nhe|nha))?\s+)?(?:dung(?: roi)?|chot(?: don)?|xac nhan(?: don)?|dong y|gui(?: di| don| luon| xuong quay)?|duoc(?: roi)?|chuan(?: roi)?|chinh xac|u|uh|vang)(?:\s+(?:roi|nhe|nha|a|luon|di))?$|^(?:ok|okay|oke|o ke|o k)(?:\s+(?:roi|chot(?: don)?|xac nhan(?: don)?|dong y))?$");
        }

        private static bool IsNegativeSpeech(string text)
        {
            string norm = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(norm)) return false;

            return Regex.IsMatch(
                norm,
                @"^(khong|khong dung|khong phai|sai|sai roi|chua dung|huy|huy don|bo|doi lai|noi lai|nham roi)$");
        }

        private static bool IsExplicitDraftCancellation(string text)
        {
            string norm = NormalizeProductText(text);
            return Regex.IsMatch(norm,
                @"^(huy don|huy don nhap|bo don|xoa don nhap|khong dat nua|khong mua nua|khong lay nua|dung don nay|cancel don)$");
        }

        private static bool WasAwaitingOrderConfirmation(int maBan)
        {
            var session = GetOrCreateSession(maBan);
            string lastAssistant;
            lock (session)
                lastAssistant = session.History.LastOrDefault(x => x.Role == "assistant")?.Text ?? "";

            string norm = NormalizeProductText(lastAssistant);
            if (string.IsNullOrWhiteSpace(norm)) return false;
            bool asksAddon = Regex.IsMatch(norm, @"(them tran chau|kem banh|goi kem|muon them|mon an kem|banh nao)");
            bool asksConfirm = Regex.IsMatch(norm, @"(xac nhan don|chot don|gui xuong quay|kiem tra don|don nhap.*dung khong|neu dung.*xac nhan)");
            return asksConfirm && !asksAddon;
        }

        private static bool IsNegativeConfirmationForPendingOrder(int maBan, string text)
        {
            if (IsExplicitDraftCancellation(text)) return true;
            if (!IsNegativeSpeech(text)) return false;
            return WasAwaitingOrderConfirmation(maBan);
        }

        private static bool WasAwaitingAddonChoice(int maBan)
        {
            var session = GetOrCreateSession(maBan);
            string lastAssistant;
            lock (session)
                lastAssistant = session.History.LastOrDefault(x => x.Role == "assistant")?.Text ?? "";
            string norm = NormalizeProductText(lastAssistant);
            if (string.IsNullOrWhiteSpace(norm)) return false;
            return Regex.IsMatch(norm, @"(them tran chau|kem banh|goi kem|muon them banh|topping|mon an kem)");
        }

        private static bool IsExplicitOrderConfirmation(string text)
        {
            string norm = NormalizeProductText(text);
            return Regex.IsMatch(norm,
                @"\b(chot don|xac nhan don|gui don|gui xuong quay|chot giup|xac nhan giup)\b|\b(ok|okay|oke)\s+(chot|gui|xac nhan)\b");
        }

        private static bool IsAffirmativeOrderConfirmation(int maBan, string text)
        {
            if (IsExplicitOrderConfirmation(text)) return true;
            if (!IsAffirmativeSpeech(text)) return false;
            return WasAwaitingOrderConfirmation(maBan);
        }

        private static int ParseVietnameseQuantity(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix)) return 1;
            prefix = prefix.ToLowerInvariant().Trim();

            var numMatch = Regex.Match(prefix, @"(\d+)\s*(?:ly|coc|cốc|tach|tách|phan|phần|suat|suất|cai|cái|chiec|chiếc|goi|gói|hop|hộp|chai|lon|bich|bịch)?\s*$");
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
                @"\b(một|mot|hai|ba|bốn|bon|tư|năm|nam|lăm|sáu|sau|bảy|bay|tám|tam|chín|chin|mười|muoi)\s*(?:ly|coc|cốc|tach|tách|phan|phần|suat|suất|cai|cái|chiec|chiếc|goi|gói|hop|hộp|chai|lon|bich|bịch)?\s*$",
                RegexOptions.IgnoreCase);

            if (wordMatch.Success && wordMap.TryGetValue(wordMatch.Groups[1].Value.ToLowerInvariant(), out int wQty))
                return wQty;

            return 1;
        }

        private static bool IsExplicitOrderIntent(string normalizedText)
        {
            if (string.IsNullOrWhiteSpace(normalizedText)) return false;
            // Chỉ coi là gọi món khi có động từ/yêu cầu đặt món rõ ràng; tránh biến câu hỏi
            // tư vấn/tra cứu như "có bạc xỉu không" thành đơn hàng.
            bool hasOrderVerb = Regex.IsMatch(normalizedText,
                @"\b(dat|lay|cho minh|cho toi|minh muon|toi muon|goi (?!y)|them|mua|order)\b");
            bool startsWithQuantity = Regex.IsMatch(normalizedText,
                @"^(?:(?:cho toi|cho minh|minh muon|toi muon|lay|them|goi)\s+)*(?:\d+|mot|hai|ba|bon|tu|nam|lam|sau|bay|tam|chin|muoi)\s+(?:(?:ly|goi|hop|chai|lon|bich|phan|suat|coc|tach)\s+)?\S+");
            return hasOrderVerb || startsWithQuantity;
        }

        private List<PendingOrderItem> ExtractOrderedItems(string userText, List<SanPham> allProducts)
        {
            var results = new List<PendingOrderItem>();
            if (string.IsNullOrWhiteSpace(userText)) return results;

            string normText = NormalizeProductText(userText);
            var sortedProducts = allProducts
                .Where(p => !string.IsNullOrWhiteSpace(p.TenSanPham))
                .OrderByDescending(p => NormalizeProductText(p.TenSanPham).Length)
                .ToList();

            var matches = new List<(int Start, int End, SanPham Product)>();
            foreach (var product in sortedProducts)
            {
                string productName = NormalizeProductText(product.TenSanPham);
                if (string.IsNullOrWhiteSpace(productName)) continue;

                int searchStart = 0;
                while (searchStart < normText.Length)
                {
                    int index = normText.IndexOf(productName, searchStart, StringComparison.Ordinal);
                    if (index < 0) break;
                    int end = index + productName.Length;
                    searchStart = end;

                    if (matches.Any(m => index < m.End && end > m.Start)) continue;
                    matches.Add((index, end, product));
                }
            }

            matches = matches.OrderBy(m => m.Start).ToList();
            for (int i = 0; i < matches.Count; i++)
            {
                var match = matches[i];
                bool isFood = LaMonAn(match.Product);

                // Tùy chọn được lấy trong đoạn gắn với từng món, không áp một tùy chọn
                // chung cho toàn bộ câu có nhiều món.
                int segmentEnd = i + 1 < matches.Count ? matches[i + 1].Start : normText.Length;
                int segmentStart = match.Start;
                string optionSegment = normText.Substring(segmentStart, Math.Max(0, segmentEnd - segmentStart));
                string quantityPrefix = normText.Substring(Math.Max(0, match.Start - 28), match.Start - Math.Max(0, match.Start - 28));
                int quantity = ParseVietnameseQuantity(quantityPrefix);

                bool hasExplicitSize = Regex.IsMatch(optionSegment, @"\b(size\s*[sml]|co\s*(?:lon|nho|vua)|ly\s*(?:lon|nho|vua))\b");
                string size = isFood ? "" : (TryGetExplicitSizeFromTranscript(optionSegment, out var parsedSize) ? parsedSize : GetDefaultSize(match.Product));

                bool hasPearl = optionSegment.Contains("tran chau");
                string sugar = optionSegment.Contains("it duong") ? "Ít đường"
                             : optionSegment.Contains("nhieu duong") ? "Nhiều đường"
                             : optionSegment.Contains("khong duong") ? "Không đường"
                             : "Đường thường";
                string ice = optionSegment.Contains("it da") ? "Ít đá"
                           : optionSegment.Contains("khong da") ? "Không đá"
                           : optionSegment.Contains("nhieu da") ? "Nhiều đá"
                           : "Đá thường";

                string note = isFood ? "Phục vụ ngay" : NormalizeDrinkNoteForProduct(match.Product, $"{sugar}, {ice}");
                string? optionError = ValidateProductOptions(match.Product, size, hasExplicitSize,
                    !isFood && hasPearl, !isFood && hasPearl, note + " " + optionSegment);
                results.Add(new PendingOrderItem
                {
                    MaSanPham = match.Product.MaSanPham,
                    TenSanPham = match.Product.TenSanPham,
                    Size = size,
                    HasExplicitSize = !isFood && hasExplicitSize,
                    SoLuong = quantity,
                    DonGiaCoBan = match.Product.DonGia,
                    DonGia = match.Product.DonGia + (!isFood ? GetSizeSurcharge(match.Product.MaSanPham, size) : 0m) + (!isFood && hasPearl ? GetPearlSurcharge(match.Product.MaSanPham) : 0m),
                    CoTranChau = !isFood && hasPearl,
                    HasExplicitTopping = !isFood && hasPearl,
                    GhiChu = note,
                    ValidationError = isFood && hasExplicitSize
                        ? $"{match.Product.TenSanPham} không hỗ trợ chọn size ạ."
                        : optionError
                });
            }

            return results;
        }

        private List<PendingOrderItem> ExtractOrderedItemsWithAliases(string userText, List<SanPham> allProducts)
        {
            var exactItems = ExtractOrderedItems(userText, allProducts);
            if (string.IsNullOrWhiteSpace(userText) || allProducts == null || allProducts.Count == 0)
                return exactItems;

            string normalized = NormalizeProductText(userText);
            var combined = new List<(int Start, PendingOrderItem Item)>();
            var exactSearchOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in exactItems)
            {
                string fullName = NormalizeProductText(item.TenSanPham);
                int searchFrom = exactSearchOffsets.TryGetValue(fullName, out int previousEnd) ? previousEnd : 0;
                int pos = normalized.IndexOf(fullName, searchFrom, StringComparison.Ordinal);
                if (pos < 0) pos = normalized.IndexOf(fullName, StringComparison.Ordinal);
                if (pos >= 0) exactSearchOffsets[fullName] = pos + fullName.Length;
                combined.Add((pos < 0 ? int.MaxValue : pos, item));
            }

            // Các cách gọi tắt phổ biến mà ASR thường nhận được nhưng không trùng hoàn toàn tên menu.
            string[] aliases = { "ca phe den", "ca phe sua", "bac xiu", "tra vai", "tra dao" };
            foreach (string alias in aliases)
            {
                int searchAt = 0;
                while (searchAt < normalized.Length)
                {
                    int index = normalized.IndexOf(alias, searchAt, StringComparison.Ordinal);
                    if (index < 0) break;
                    searchAt = index + alias.Length;

                    // Bỏ qua đúng vị trí đã được parser tên đầy đủ nhận diện; vẫn cho phép
                    // cùng một món xuất hiện lần nữa dưới dạng gọi tắt ở phần sau câu nói.
                    bool overlapsExactProduct = combined.Any(existing =>
                    {
                        string existingName = NormalizeProductText(existing.Item.TenSanPham);
                        return existing.Start >= 0 && index >= existing.Start &&
                               index < existing.Start + existingName.Length;
                    });
                    if (overlapsExactProduct) continue;

                    var candidates = allProducts
                        .Where(p => !string.IsNullOrWhiteSpace(p.TenSanPham) &&
                                    NormalizeProductText(p.TenSanPham).Contains(alias, StringComparison.Ordinal))
                        .ToList();
                    if (candidates.Count == 0) continue;

                    int segmentEnd = normalized.Length;
                    foreach (string separator in new[] { ",", ";", " va ", " roi ", " sau do " })
                    {
                        int next = normalized.IndexOf(separator, index + alias.Length, StringComparison.Ordinal);
                        if (next >= 0 && next < segmentEnd) segmentEnd = next;
                    }
                    foreach (string possibleAlias in aliases)
                    {
                        int nextAlias = normalized.IndexOf(possibleAlias, index + alias.Length, StringComparison.Ordinal);
                        if (nextAlias >= 0 && nextAlias < segmentEnd) segmentEnd = nextAlias;
                    }
                    foreach (var menuProduct in allProducts)
                    {
                        string nextProductName = NormalizeProductText(menuProduct.TenSanPham);
                        if (nextProductName.Length < 3) continue;
                        int nextProduct = normalized.IndexOf(nextProductName, index + alias.Length, StringComparison.Ordinal);
                        if (nextProduct >= 0 && nextProduct < segmentEnd) segmentEnd = nextProduct;
                    }
                    string segment = normalized.Substring(index, Math.Max(0, segmentEnd - index));

                    SanPham? chosen = null;
                    if (candidates.Count == 1)
                    {
                        chosen = candidates[0];
                    }
                    else if (alias == "ca phe den")
                    {
                        if (Regex.IsMatch(segment, @"\bnong\b"))
                            chosen = candidates.FirstOrDefault(p => NormalizeProductText(p.TenSanPham).Contains("nong", StringComparison.Ordinal));
                        else if (Regex.IsMatch(segment, @"\bda\b"))
                            chosen = candidates.FirstOrDefault(p => NormalizeProductText(p.TenSanPham).Contains("da", StringComparison.Ordinal));
                        else
                            chosen = candidates.FirstOrDefault(p => NormalizeProductText(p.TenSanPham).Contains("da", StringComparison.Ordinal));
                    }
                    if (chosen == null) continue;

                    string prefix = normalized.Substring(Math.Max(0, index - 28), index - Math.Max(0, index - 28));
                    int quantity = Math.Clamp(ParseVietnameseQuantity(prefix), 1, 20);
                    bool isFood = LaMonAn(chosen);
                    bool hasExplicitSize = Regex.IsMatch(segment, @"\b(size\s*[sml]|co\s*(?:lon|nho|vua)|ly\s*(?:lon|nho|vua))\b");
                    string size = isFood ? "" : (TryGetExplicitSizeFromTranscript(segment, out var parsedAliasSize) ? parsedAliasSize : GetDefaultSize(chosen));
                    bool hasPearl = !isFood && segment.Contains("tran chau", StringComparison.Ordinal);
                    string sugar = segment.Contains("it duong", StringComparison.Ordinal) ? "Ít đường"
                                 : segment.Contains("khong duong", StringComparison.Ordinal) ? "Không đường"
                                 : "Đường thường";
                    string ice = segment.Contains("it da", StringComparison.Ordinal) ? "Ít đá"
                               : segment.Contains("khong da", StringComparison.Ordinal) ? "Không đá"
                               : "Đá thường";

                    decimal basePrice = chosen.DonGia;
                    string note = isFood ? "Phục vụ ngay" : NormalizeDrinkNoteForProduct(chosen, $"{sugar}, {ice}");
                    string? optionError = ValidateProductOptions(chosen, size, hasExplicitSize,
                        hasPearl, hasPearl, note + " " + segment);
                    combined.Add((index, new PendingOrderItem
                    {
                        MaSanPham = chosen.MaSanPham,
                        TenSanPham = chosen.TenSanPham,
                        Size = size,
                        HasExplicitSize = !isFood && hasExplicitSize,
                        SoLuong = quantity,
                        DonGiaCoBan = basePrice,
                        DonGia = basePrice + (!isFood ? GetSizeSurcharge(chosen.MaSanPham, size) : 0m) + (hasPearl ? GetPearlSurcharge(chosen.MaSanPham) : 0m),
                        CoTranChau = hasPearl,
                        HasExplicitTopping = !isFood && hasPearl,
                        GhiChu = note,
                        ValidationError = optionError
                    }));
                }
            }

            return combined
                .OrderBy(x => x.Start)
                .Select(x => x.Item)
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
            if (TryParseMenuReplacement(normalizedTranscript, out _, out _)) return true;

            bool hasSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out _);
            return hasSize && Regex.IsMatch(normalizedTranscript, @"\b(cho toi|giup toi|sang|thanh|len|nhe|voi|di|nha|thoi|de)\b");
        }

        private static string InferDraftEditMode(string normalizedTranscript)
        {
            if (LooksLikeSizeDistributionChange(normalizedTranscript))
                return "split_size";

            if (Regex.IsMatch(normalizedTranscript, @"\b(bo|xoa|huy)\b"))
                return "remove";

            bool hasExplicitSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out _);
            if (!hasExplicitSize && Regex.IsMatch(normalizedTranscript, @"\b(them|goi them|lay them|mua them)\b"))
                return "append";

            return "update";
        }

        private static string GetPendingItemSize(PendingOrderItem item)
        {
            if (item == null) return string.Empty;
            string size = (item.Size ?? string.Empty).Trim().ToUpperInvariant();

            // Trường Size là dữ liệu chuẩn khi khách đã chọn size rõ ràng.
            // Chỉ đọc Size trong GhiChu để tương thích các bản nháp cũ chưa có HasExplicitSize.
            if (item.HasExplicitSize && (size is "S" or "M" or "L")) return size;

            string sizeFromNote = ExtractSizeFromOrderNote(item.GhiChu);
            if (sizeFromNote is "S" or "M" or "L") return sizeFromNote;
            return size is "S" or "M" or "L" ? size : string.Empty;
        }

        private static bool DraftItemMatchesTranscript(PendingOrderItem item, string normalizedTranscript)
        {
            string name = NormalizeProductText(item?.TenSanPham ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(normalizedTranscript)) return false;
            if (normalizedTranscript.Contains(name, StringComparison.Ordinal) || name.Contains(normalizedTranscript, StringComparison.Ordinal))
                return true;

            if (name.Contains("ca phe den", StringComparison.Ordinal))
            {
                if (normalizedTranscript.Contains("ca phe den nong", StringComparison.Ordinal))
                    return name.Contains("ca phe den nong", StringComparison.Ordinal);
                if (normalizedTranscript.Contains("ca phe den da", StringComparison.Ordinal))
                    return name.Contains("ca phe den da", StringComparison.Ordinal);
                return normalizedTranscript.Contains("ca phe den", StringComparison.Ordinal);
            }

            string[] aliases = { "tra vai", "tra dao", "bac xiu", "ca phe sua", "tra sua" };
            return aliases.Any(alias => normalizedTranscript.Contains(alias, StringComparison.Ordinal) &&
                                        name.Contains(alias, StringComparison.Ordinal));
        }

        private static string NormalizeReplacementDrinkNote(
            string note,
            string oldProductName,
            string newProductName,
            bool newIsFood)
        {
            if (newIsFood) return "Phục vụ ngay";

            var parts = (note ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part => !Regex.IsMatch(part, @"^Size\s*[SML]$", RegexOptions.IgnoreCase))
                .Where(part => !string.Equals(part, "Phục vụ ngay", StringComparison.OrdinalIgnoreCase))
                .ToList();

            bool IsIceOption(string value)
            {
                string normalized = NormalizeProductText(value);
                return normalized is "da thuong" or "it da" or "nhieu da" or "khong da";
            }

            string oldNormalized = NormalizeProductText(oldProductName);
            string newNormalized = NormalizeProductText(newProductName);
            bool oldWasHot = Regex.IsMatch(oldNormalized, @"\b(nong|hot)\b");
            bool newIsHot = Regex.IsMatch(newNormalized, @"\b(nong|hot)\b");

            string? existingIce = parts.FirstOrDefault(IsIceOption);
            parts.RemoveAll(IsIceOption);
            if (newIsHot)
                parts.Add("Không đá");
            else if (oldWasHot)
                parts.Add("Đá thường");
            else
                parts.Add(string.IsNullOrWhiteSpace(existingIce) ? "Đá thường" : existingIce);

            if (!parts.Any(part => Regex.IsMatch(NormalizeProductText(part), @"\b(duong|it duong|nhieu duong|khong duong)\b")))
                parts.Insert(0, "Đường thường");

            return string.Join(", ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        private static string GetSizeDisplayName(string? size)
        {
            return (size ?? string.Empty).Trim().ToUpperInvariant() switch
            {
                "S" => "size S",
                "M" => "size M",
                "L" => "size L",
                _ => string.Empty
            };
        }

        private static string ExtractSizeFromOrderNote(string? note)
        {
            if (string.IsNullOrWhiteSpace(note)) return string.Empty;

            var codeMatch = Regex.Match(note, @"(?:^|,\s*)(?:Size|Cỡ|Co)\s*([SML])\b", RegexOptions.IgnoreCase);
            if (codeMatch.Success) return codeMatch.Groups[1].Value.ToUpperInvariant();

            var wordMatch = Regex.Match(note, @"(?:^|,\s*)(?:Size|Cỡ|Co)\s*(nhỏ|vừa|lớn)\b", RegexOptions.IgnoreCase);
            if (!wordMatch.Success) return string.Empty;
            return NormalizeProductText(wordMatch.Groups[1].Value) switch
            {
                "nho" => "S",
                "vua" => "M",
                "lon" => "L",
                _ => string.Empty
            };
        }

        private static string CleanOrderNoteSizePrefix(string? note)
        {
            if (string.IsNullOrWhiteSpace(note)) return string.Empty;
            return Regex.Replace(note,
                @"(^|,\s*)(?:Size\s*[SML]|(?:Cỡ|Co|Size)\s*(?:[SML]|nhỏ|vừa|lớn))\s*(,\s*)?",
                "$1", RegexOptions.IgnoreCase).Trim(' ', ',');
        }

        private static string GetCustomOrderNoteForDisplay(string? note)
        {
            string clean = CleanOrderNoteSizePrefix(note);
            if (string.IsNullOrWhiteSpace(clean)) return string.Empty;

            var customParts = clean
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part =>
                {
                    string normalized = NormalizeProductText(part);
                    return normalized.Length > 0 && normalized is not ("duong thuong" or "da thuong" or "phuc vu ngay") &&
                           !Regex.IsMatch(normalized, @"^size\s*[sml]$");
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return string.Join(", ", customParts);
        }

        private static string FormatVietnamLocalTime(DateTime storedTime)
        {
            // Các mốc tạo hóa đơn trong hệ thống được ghi bằng DateTime.UtcNow.
            DateTime utc = storedTime.Kind == DateTimeKind.Local
                ? storedTime.ToUniversalTime()
                : DateTime.SpecifyKind(storedTime, DateTimeKind.Utc);
            try
            {
                TimeZoneInfo vietnamZone;
                try { vietnamZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
                catch { vietnamZone = TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
                return TimeZoneInfo.ConvertTimeFromUtc(utc, vietnamZone).ToString("HH:mm", CultureInfo.GetCultureInfo("vi-VN"));
            }
            catch
            {
                return utc.AddHours(7).ToString("HH:mm", CultureInfo.GetCultureInfo("vi-VN"));
            }
        }

        private static string PrepareSpeechText(string text)
{
    string clean = Regex.Replace(text ?? "", @"[*_#`~""“”]", "").Trim();
    // Bắt cả dấu phẩy (39,000đ) và dấu chấm (39.000đ)
    clean = Regex.Replace(clean, @"\b(\d+)[.,]000\s*đ\b", "$1 nghìn đồng", RegexOptions.IgnoreCase);
    // Đọc các mức giá lẻ khác (ví dụ 39,500đ -> 39 nghìn 500 đồng)
    clean = Regex.Replace(clean, @"\b(\d+)[.,](\d{3})\s*đ\b", "$1 nghìn $2 đồng", RegexOptions.IgnoreCase);
    // Đổi các chữ "đ" còn sót thành "đồng"
    clean = Regex.Replace(clean, @"\b(\d+)\s*đ\b", "$1 đồng", RegexOptions.IgnoreCase);
    return clean;
}

        private async Task<byte[]?> SynthesizeTtsWavBytesAsync(string text, CancellationToken requestAborted = default)
        {
            string cleanText = PrepareSpeechText(text);
            if (string.IsNullOrWhiteSpace(cleanText)) return null;
            if (cleanText.Length > 1400)
            {
                _logger.LogWarning("Bỏ qua TTS quá dài ({Length} ký tự).", cleanText.Length);
                return null;
            }

            string cacheKey = cleanText.ToLowerInvariant();
            if (TtsWavCache.TryGetValue(cacheKey, out var cachedWav))
                return cachedWav;

            string apiKey = (_config["Gemini:ApiKey"] ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _logger.LogWarning("Thiếu Gemini:ApiKey; không thể tạo audio TTS phía máy chủ.");
                return null;
            }

            string model = (_config["Gemini:TtsModel"] ?? "gemini-3.8-flash-lite-tts").Trim();
            model = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? model.Substring("models/".Length)
                : model;
            if (string.IsNullOrWhiteSpace(model)) model = "gemini-3.8-flash-lite-tts";

            // Dùng cùng preset giọng nữ Sulafat cho cấu hình âm thanh của Bé Phin.
            string voice = (_config["Gemini:TtsVoice"] ?? "Sulafat").Trim();
            if (string.IsNullOrWhiteSpace(voice)) voice = "Sulafat";

            try
            {
                // Gemini 3.8 TTS qua Gemini API Interactions API (v1beta).
            // Dùng đúng nguyên văn transcript để audio không tự thêm/lược câu.
            var body = new JsonObject
            {
                ["model"] = model,
                ["input"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "user_input",
                        ["content"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = cleanText,
                                ["annotations"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["type"] = "speech_metadata",
                                        ["style"] = "Vietnamese café barista, warm, friendly, clear pronunciation, natural and slightly brisk pace. Read the supplied Vietnamese transcript exactly once. Do not add, omit, paraphrase, or repeat any words."
                                    }
                                }
                            }
                        }
                    }
                },
                ["response_format"] = new JsonObject { ["type"] = "audio" },
                ["generation_config"] = new JsonObject
                {
                    ["speech_config"] = new JsonArray
                    {
                        new JsonObject { ["voice"] = voice }
                    }
                }
            };

            const string url = "https://generativelanguage.googleapis.com/v1beta/interactions";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            request.Headers.Accept.ParseAdd("application/json");
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(22));
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            string json = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Gemini TTS Interactions API trả HTTP {Status}: {Body}",
                    (int)response.StatusCode, json.Length > 500 ? json[..500] : json);
                return null;
            }

            JsonNode? root = JsonNode.Parse(json);
            string? audioBase64 = null;
            if (root?["steps"] is JsonArray steps)
            {
                // Chọn block audio cuối cùng thuộc model_output.
                foreach (var step in steps.Reverse())
                {
                    if (!string.Equals(step?["type"]?.GetValue<string>(), "model_output", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (step?["content"] is not JsonArray content) continue;
                    foreach (var part in content.Reverse())
                    {
                        if (!string.Equals(part?["type"]?.GetValue<string>(), "audio", StringComparison.OrdinalIgnoreCase))
                            continue;
                        audioBase64 = part?["data"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(audioBase64)) break;
                    }
                    if (!string.IsNullOrWhiteSpace(audioBase64)) break;
                }
            }

            if (string.IsNullOrWhiteSpace(audioBase64))
            {
                _logger.LogWarning("Gemini TTS Interactions API không trả block audio.");
                return null;
            }

            byte[] audio;
            try { audio = Convert.FromBase64String(audioBase64); }
            catch (FormatException ex)
            {
                _logger.LogWarning(ex, "Gemini TTS trả base64 không hợp lệ.");
                return null;
            }

            // Unary Interactions TTS trả WAV hoàn chỉnh, phát trực tiếp được trên trình duyệt.
            if (audio.Length < 1000 || !IsWavFile(audio))
            {
                _logger.LogWarning("Gemini TTS trả audio không phải WAV hợp lệ ({Length} bytes).", audio.Length);
                return null;
            }

                if (TtsWavCache.Count >= 250)
                {
                    foreach (var oldKey in TtsWavCache.Keys.Take(50))
                        TtsWavCache.TryRemove(oldKey, out _);
                }
                TtsWavCache[cacheKey] = audio;
                return audio;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Gemini TTS quá thời gian chờ 22 giây.");
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gemini TTS synthesis failed.");
                return null;
            }
        }

        private Task<string?> SynthesizeTtsBase64Async(string text)
        {
            // Không gọi dịch vụ TTS bên ngoài trong request hội thoại: dịch vụ này có thể
            // làm mỗi lượt trả lời chậm thêm vài giây. Giao diện đã có speechSynthesis
            // của trình duyệt để đọc câu trả lời. Endpoint Speak vẫn được giữ riêng.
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
        public async Task<IActionResult> Speak([FromQuery] string text, [FromQuery] int maBan, [FromQuery] string? qrToken)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 1400)
                return BadRequest();

            var access = await ValidateTableQrAccessAsync(maBan, qrToken);
            if (!access.IsValid)
                return Unauthorized(new { message = access.ErrorMessage });

            var audio = await SynthesizeTtsWavBytesAsync(text, HttpContext.RequestAborted);
            if (audio == null || audio.Length == 0)
                return StatusCode(StatusCodes.Status503ServiceUnavailable);

            return File(audio, "audio/wav");
        }

        [HttpPost]
        [RequestSizeLimit(64 * 1024)]
        public async Task<IActionResult> Speak([FromBody] SpeakRequest? request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 1400)
                return BadRequest(new { success = false, message = "Nội dung cần đọc không hợp lệ." });

            var access = await ValidateTableQrAccessAsync(request.MaBan, request.QrToken);
            if (!access.IsValid)
                return Unauthorized(new { success = false, message = access.ErrorMessage });

            var audio = await SynthesizeTtsWavBytesAsync(request.Text, HttpContext.RequestAborted);
            if (audio == null || audio.Length == 0)
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { success = false, message = "Dịch vụ giọng đọc hiện chưa sẵn sàng." });

            return File(audio, "audio/wav");
        }

        private static string BuildVoiceToolReply(string action, object result, string? tenBan = null, bool includeOrderUpsell = true)
        {
            tenBan = NormalizeTableDisplayName(tenBan);
            JsonNode? node = null;
            try { node = JsonNode.Parse(JsonSerializer.Serialize(result)); }
            catch { }

            bool success = node?["success"]?.GetValue<bool>() ?? true;
            string message = node?["message"]?.GetValue<string>() ?? "";
            if (!success)
            {
                string errorReply = string.IsNullOrWhiteSpace(message)
                    ? "Dạ, em chưa thực hiện được yêu cầu này. Anh chị thử lại giúp em ạ."
                    : "Dạ, " + message;
                return NormalizeRobotAddress(errorReply);
            }

            // Giữ nguyên câu từ chối món không có trong thực đơn theo đúng nội dung đã chốt.
            if (string.Equals(message, ProductNotFoundReply, StringComparison.Ordinal))
                return ProductNotFoundReply;

            // Xử lý thanh toán trước message chung để không làm mất số tiền đơn nháp/hóa đơn.
            if (action == "PAYMENT_CONFIRMATION_REQUIRED")
                return NormalizeRobotAddress(BuildPaymentConfirmationRequiredReply(node));
            if (action == "OPEN_PAYMENT")
                return NormalizeRobotAddress(BuildPaymentRequestReply(node));
            if (action == "NO_ACTIVE_INVOICE")
                return NormalizeRobotAddress("Dạ, bàn anh chị hiện chưa có hóa đơn nào được gửi xuống quầy để thanh toán. Nếu đang có đơn nháp thì đơn đó cần được xác nhận trước ạ.");

            // Kết quả tra cứu đơn luôn trả cả hóa đơn đã gửi và đơn nháp chưa xác nhận.
            if (node?["hasActiveOrder"] != null || node?["hasPendingDraft"] != null)
                return NormalizeRobotAddress(BuildCurrentOrderLookupReply(node));

            // Với thao tác đơn hàng, ưu tiên câu trả lời ngắn đã được dựng từ kết quả
            // thực tế; không để message tổng quát ghi đè changeSummary hoặc câu xác nhận.
            if (!string.IsNullOrWhiteSpace(message) &&
                action is not ("ORDER_ADDED" or "ORDER_UPDATED" or "ORDER_CONFIRMATION_REQUIRED" or "SUGGEST_ITEMS"))
                return NormalizeRobotAddress("Dạ, " + message);

            string reply = action switch
            {
                "ORDER_ADDED" => BuildOrderAddedReply(node, tenBan),
                "ORDER_UPDATED" => BuildOrderUpdatedReply(node),
                "ORDER_CONFIRMATION_REQUIRED" => BuildOrderConfirmationReply(node, tenBan, includeOrderUpsell),
                "OPEN_MENU" => "Dạ, em đã mở thực đơn trên màn hình để anh chị xem các món đang bán ạ.",
                "STAFF_CALLED" => $"Dạ vâng, em đã báo nhân viên phục vụ đến {tenBan ?? "bàn của anh chị"} ngay rồi ạ!",
                "OPEN_PAYMENT" => BuildPaymentRequestReply(node),
                "PAYMENT_CONFIRMATION_REQUIRED" => BuildPaymentConfirmationRequiredReply(node),
                "NO_ACTIVE_INVOICE" => "Dạ, bàn mình hiện chưa có hóa đơn nào được gửi xuống quầy để thanh toán. Đơn nháp nếu có vẫn cần xác nhận trước ạ.",
                "SUGGEST_ITEMS" => BuildLiveSuggestedItemsReplyFromResult(result),
                _ => "Dạ, em đã tiếp nhận yêu cầu. Anh chị cần em hỗ trợ thêm gì không ạ?"
            };
            return NormalizeRobotAddress(reply);
        }

        private static string? NormalizeTableDisplayName(string? tableName)
        {
            if (string.IsNullOrWhiteSpace(tableName)) return null;
            string value = tableName.Trim();
            value = Regex.Replace(value,
                @"^(?:sẵn sàng|đang pha chế|đang sử dụng|đang phục vụ|trống|chờ thanh toán)\s*[-–—:]\s*",
                "", RegexOptions.IgnoreCase);
            value = Regex.Replace(value,
                @"\s*[-–—:]\s*(?:sẵn sàng|đang pha chế|đang sử dụng|đang phục vụ|trống|chờ thanh toán)$",
                "", RegexOptions.IgnoreCase).Trim();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string NormalizeRobotAddress(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            // Thống nhất giọng nhân viên: em xưng em, gọi khách là anh chị.
            string value = Regex.Replace(text, @"\bnhà mình\b", "anh chị", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"\bcủa mình\b", "của anh chị", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"\b[Mm]ình\b", m => char.IsUpper(m.Value[0]) ? "Anh chị" : "anh chị");
            value = Regex.Replace(value, @"\b[Bb]ạn\b", m => char.IsUpper(m.Value[0]) ? "Anh chị" : "anh chị");
            value = Regex.Replace(value, @"\banh/chị\b", "anh chị", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"\bchia\s+sai\b", "chia size", RegexOptions.IgnoreCase);
            // Chuẩn hóa cách mở đầu, viết hoa và xưng hô trong tất cả phản hồi.
            value = Regex.Replace(value, @"^\s*Dạ\s+(?!,)", "Dạ, ", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"^Dạ,\s*Dạ,\s*", "Dạ, ", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"(?<=Dạ, )([A-ZÀ-Ỵ])", m => m.Value.ToLowerInvariant());
            value = Regex.Replace(value, @"\bnhé(?=[.!?]|$)", "ạ", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"\s+", " ").Trim();
            if (!Regex.IsMatch(value, @"^Dạ\b", RegexOptions.IgnoreCase))
            {
                if (value.Length > 0)
                    value = "Dạ, " + char.ToLowerInvariant(value[0]) + value.Substring(1);
                else
                    value = "Dạ, em sẵn sàng hỗ trợ anh chị ạ.";
            }
            return value;
        }

        private static string BuildCurrentOrderLookupReply(JsonNode? node)
        {
            bool hasInvoice = node?["hasActiveOrder"]?.GetValue<bool>() ?? false;
            bool rawHasPendingDraft = node?["hasPendingDraft"]?.GetValue<bool>() ?? false;
            bool includePendingDraft = node?["includePendingDraft"]?.GetValue<bool>() ?? false;
            bool hasDraft = includePendingDraft && rawHasPendingDraft;
            decimal invoiceTotal = node?["tongTien"]?.GetValue<decimal>() ?? 0m;
            decimal draftTotal = node?["pendingDraftTongTien"]?.GetValue<decimal>() ?? 0m;
            var culture = CultureInfo.GetCultureInfo("vi-VN");
            var parts = new List<string>();

            if (node?["onlyTotal"]?.GetValue<bool>() == true)
            {
                if (hasInvoice && hasDraft)
                    return $"Dạ, hóa đơn là {invoiceTotal.ToString("N0", culture)} đồng; đơn nháp là {draftTotal.ToString("N0", culture)} đồng ạ.";
                if (hasInvoice)
                    return $"Dạ, tổng hóa đơn hiện tại là {invoiceTotal.ToString("N0", culture)} đồng ạ.";
                if (hasDraft)
                    return $"Dạ, đơn nháp hiện là {draftTotal.ToString("N0", culture)} đồng ạ.";
                return rawHasPendingDraft
                    ? "Dạ, bàn mình hiện chưa có hóa đơn nào được gửi xuống quầy ạ."
                    : "Dạ, bàn hiện chưa có hóa đơn hoặc đơn nháp ạ.";
            }

            if (node?["briefSummary"]?.GetValue<bool>() == true)
            {
                if (hasInvoice && hasDraft)
                    return $"Dạ, hóa đơn {invoiceTotal.ToString("N0", culture)} đồng đang được xử lý; đơn nháp chưa xác nhận là {draftTotal.ToString("N0", culture)} đồng ạ.";
                if (hasInvoice)
                {
                    var invoiceItems = node?["items"] as JsonArray;
                    bool completed = invoiceItems != null && invoiceItems.Count > 0 && invoiceItems.All(item =>
                        string.Equals(item?["trangThai"]?.GetValue<string>(), "Đã hoàn thành & lên món", StringComparison.OrdinalIgnoreCase));
                    return completed
                        ? $"Dạ, hóa đơn {invoiceTotal.ToString("N0", culture)} đồng đã hoàn thành ạ."
                        : $"Dạ, hóa đơn {invoiceTotal.ToString("N0", culture)} đồng đang được quầy pha chế xử lý ạ.";
                }
                if (hasDraft)
                    return $"Dạ, đơn nháp hiện là {draftTotal.ToString("N0", culture)} đồng và chưa gửi xuống quầy ạ.";
                return rawHasPendingDraft
                    ? "Dạ, bàn mình hiện chưa có hóa đơn nào được gửi xuống quầy ạ."
                    : "Dạ, bàn hiện chưa có hóa đơn hoặc đơn nháp nào ạ.";
            }

            if (hasInvoice)
            {
                var items = node?["items"] as JsonArray;
                var itemLines = items?.Select(item =>
                {
                    string name = item?["tenSanPham"]?.GetValue<string>() ?? "món";
                    int qty = item?["soLuong"]?.GetValue<int>() ?? 1;
                    string note = item?["ghiChu"]?.GetValue<string>() ?? "";
                    string sizeCode = ExtractSizeFromOrderNote(note);
                    string sizeText = string.IsNullOrWhiteSpace(sizeCode) ? "" : $" ({sizeCode})";
                    decimal unitPrice = item?["donGia"]?.GetValue<decimal>() ?? 0m;
                    decimal lineTotal = item?["thanhTien"]?.GetValue<decimal>() ?? (unitPrice * qty);
                    string noteText = GetCustomOrderNoteForDisplay(note);
                    string customText = string.IsNullOrWhiteSpace(noteText) ? "" : $" (ghi chú: {noteText})";
                    return $"{qty} x {name}{sizeText}: {lineTotal.ToString("N0", culture)} đồng{customText}";
                }).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
                string status = items != null && items.Count > 0 && items.All(item =>
                    string.Equals(item?["trangThai"]?.GetValue<string>(), "Đã hoàn thành & lên món", StringComparison.OrdinalIgnoreCase))
                    ? "đã hoàn thành và lên món" : "đang được quầy pha chế xử lý";
                parts.Add($"Hóa đơn đã gửi xuống quầy là {invoiceTotal.ToString("N0", culture)} đồng");
                if (itemLines.Count > 0) parts.Add($"gồm {string.Join(", ", itemLines)}");
                parts.Add($"hiện {status}");
            }
            else
            {
                parts.Add("Bàn hiện chưa có hóa đơn nào được gửi xuống quầy pha chế");
            }

            if (hasDraft)
            {
                int qty = node?["pendingDraftTongSoLuong"]?.GetValue<int>() ?? 0;
                int types = node?["pendingDraftSoLoaiMon"]?.GetValue<int>() ?? 0;
                var draftItems = node?["pendingDraftItems"] as JsonArray;
                var draftNames = draftItems?.Select(item =>
                {
                    string name = item?["tenSanPham"]?.GetValue<string>() ?? "món";
                    int count = item?["soLuong"]?.GetValue<int>() ?? 1;
                    string size = (item?["size"]?.GetValue<string>() ?? "").Trim().ToUpperInvariant();
                    string note = item?["ghiChu"]?.GetValue<string>() ?? "";
                    decimal unitPrice = item?["donGia"]?.GetValue<decimal>() ?? 0m;
                    decimal lineTotal = item?["thanhTien"]?.GetValue<decimal>() ?? unitPrice * count;
                    string sizeCode = size is "S" or "M" or "L" ? size : ExtractSizeFromOrderNote(note);
                    string sizeText = string.IsNullOrWhiteSpace(sizeCode) ? "" : $" ({sizeCode})";
                    string customNote = GetCustomOrderNoteForDisplay(note);
                    string noteText = string.IsNullOrWhiteSpace(customNote) ? "" : $" (ghi chú: {customNote})";
                    return $"{count} x {name}{sizeText}: {lineTotal.ToString("N0", culture)} đồng{noteText}";
                }).ToList() ?? new List<string>();
                string quantityText = qty > 0 ? $" ({qty} phần, {types} loại)" : "";
                string namesText = draftNames.Count > 0 ? $" gồm {string.Join("; ", draftNames)}" : "";
                parts.Add($"Đơn nháp chưa xác nhận là {draftTotal.ToString("N0", culture)} đồng{quantityText}{namesText}; đơn này chưa được gửi xuống quầy");
            }

            return "Dạ, " + string.Join(". ", parts) + (hasDraft ? ". Anh chị muốn xác nhận đơn nháp để gửi xuống quầy không ạ?" : ".");
        }

        private static string BuildPaymentConfirmationRequiredReply(JsonNode? node)
        {
            decimal draftTotal = node?["pendingDraftTongTien"]?.GetValue<decimal>() ?? 0m;
            string amount = draftTotal.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
            return $"Dạ, bàn anh chị chưa có hóa đơn đang phục vụ. Đơn nháp {amount} đồng vẫn chưa được xác nhận nên em chưa gửi yêu cầu thanh toán. Anh chị có muốn xác nhận đơn nháp trước không ạ?";
        }

        private static string BuildPaymentRequestReply(JsonNode? node)
        {
            decimal invoiceTotal = node?["tongTien"]?.GetValue<decimal>() ?? 0m;
            decimal draftTotal = node?["pendingDraftTongTien"]?.GetValue<decimal>() ?? 0m;
            string invoiceAmount = invoiceTotal.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
            string reply = $"Dạ, em đã gửi yêu cầu thanh toán hóa đơn hiện tại {invoiceAmount} đồng đến thu ngân.";
            if (draftTotal > 0m)
            {
                string draftAmount = draftTotal.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
                reply += $" Đơn nháp {draftAmount} đồng vẫn chưa được xác nhận và chưa gửi xuống quầy, nên chưa nằm trong hóa đơn này.";
            }
            reply += " Anh chị chờ nhân viên hỗ trợ nhé!";
            return reply;
        }

        private static JsonArray ExtractComboOptionsNode(object? result)
        {
            try
            {
                var node = result == null ? null : JsonSerializer.SerializeToNode(result);
                return node?["comboOptions"] is JsonArray combos
                    ? (JsonArray)combos.DeepClone()
                    : new JsonArray();
            }
            catch
            {
                return new JsonArray();
            }
        }

        private static string BuildLiveSuggestedItemsReplyFromResult(object result)
        {
            JsonNode? node = null;
            try { node = JsonSerializer.SerializeToNode(result); } catch { }
            return BuildLiveSuggestedItemsReplyFromNode(node);
        }

        private static string BuildLiveSuggestedItemsReplyFromNode(JsonNode? node)
        {
            var combos = node?["comboOptions"] as JsonArray;
            if (combos != null && combos.Count > 0)
            {
                int peopleCount = combos
                    .Select(x => x?["peopleCount"]?.GetValue<int>() ?? 0)
                    .FirstOrDefault(x => x > 0);
                if (peopleCount <= 0)
                    peopleCount = node?["peopleCount"]?.GetValue<int>() ?? 0;

                string comboLabel = peopleCount > 0
                    ? $"combo {peopleCount} người siêu tiết kiệm"
                    : "combo siêu tiết kiệm";
                return NormalizeRobotAddress(
                    $"Dạ, em đã lên sẵn {comboLabel} ở ngay bên dưới rồi ạ. Anh chị chạm chọn giúp em hoặc cần đổi món nào cứ bảo em nha!");
            }

            var items = node?["items"] as JsonArray;
            string reportType = node?["reportType"]?.GetValue<string>() ?? string.Empty;
            if (items != null && items.Count > 0 &&
                (string.Equals(reportType, "best_seller", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(reportType, "most_ordered", StringComparison.OrdinalIgnoreCase)))
            {
                string FormatSalesItem(JsonNode? item, int rank)
                {
                    string name = item?["tenSanPham"]?.GetValue<string>() ?? "món";
                    int sold = item?["luotBan"]?.GetValue<int>() ?? 0;
                    int invoices = item?["soHoaDon"]?.GetValue<int>() ?? 0;
                    return rank > 0
                        ? $"{rank}. {name} ({sold} phần, {invoices} hóa đơn)"
                        : $"{name}, đã bán {sold} phần qua {invoices} hóa đơn";
                }

                if (string.Equals(reportType, "best_seller", StringComparison.OrdinalIgnoreCase))
                    return NormalizeRobotAddress("Dạ, món bán chạy nhất của quán là " + FormatSalesItem(items[0], 0) + " ạ. Anh chị xem thẻ món bên dưới giúp em ạ.");

                string topItems = string.Join("; ", items.Take(3).Select((item, index) => FormatSalesItem(item, index + 1)));
                return NormalizeRobotAddress("Dạ, ba món khách gọi nhiều nhất là " + topItems + ". Anh chị xem thẻ món bên dưới giúp em ạ.");
            }

            string backendMessage = node?["message"]?.GetValue<string>() ?? string.Empty;
            if ((items == null || items.Count == 0) && !string.IsNullOrWhiteSpace(backendMessage))
                return NormalizeRobotAddress(backendMessage);

            var values = items?.Select(item =>
            {
                string name = item?["tenSanPham"]?.GetValue<string>() ?? "";
                decimal price = item?["giaBan"]?.GetValue<decimal>() ??
                                item?["donGia"]?.GetValue<decimal>() ??
                                item?["gia"]?.GetValue<decimal>() ??
                                item?["Gia"]?.GetValue<decimal>() ?? 0m;
                return string.IsNullOrWhiteSpace(name) ? "" :
                    $"{name}{(price > 0m ? $" - {price.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đồng" : "")}";
            }).Where(x => !string.IsNullOrWhiteSpace(x))
              .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList() ?? new List<string>();

            if (values.Count == 0)
                return "Dạ, em chưa tìm thấy món phù hợp trong thực đơn đang bán ạ.";
            return NormalizeRobotAddress("Dạ, em đã để gợi ý món ở ngay bên dưới rồi ạ. Anh chị chạm chọn giúp em nha!");
        }

        private static string BuildOrderUpdatedReply(JsonNode? node)
        {
            string name = node?["tenSanPham"]?.GetValue<string>() ?? "món của anh chị";
            string oldName = node?["tenSanPhamCu"]?.GetValue<string>() ?? "";
            string size = node?["size"]?.GetValue<string>() ?? "";
            decimal total = node?["tongTienHoaDon"]?.GetValue<decimal>() ?? 0m;

            string sizeText = size switch
            {
                "S" => " sang size S",
                "M" => " sang size M",
                "L" => " sang size L",
                _ => ""
            };
            var viCulture = CultureInfo.GetCultureInfo("vi-VN");
            string totalText = total > 0
                ? $", tổng hóa đơn hiện tại là {total.ToString("N0", viCulture)} đồng"
                : "";
            string changeText = !string.IsNullOrWhiteSpace(oldName) &&
                                !string.Equals(oldName, name, StringComparison.OrdinalIgnoreCase)
                ? $"em đã đổi {oldName} thành {name}"
                : $"em đã cập nhật {name}{sizeText}";
            return $"Dạ {changeText} và báo lại quầy pha chế rồi ạ{totalText}.";
        }

        private static object AddDraftChangeSummary(
            object result,
            string changeMode,
            IEnumerable<PendingOrderItem> affectedItems,
            string? oldProductName = null,
            int removedQuantity = 0)
        {
            var node = JsonSerializer.SerializeToNode(result) as JsonObject;
            if (node == null) return result;

            var affected = affectedItems?.ToList() ?? new List<PendingOrderItem>();
            node["changeSummary"] = new JsonObject
            {
                ["mode"] = changeMode,
                ["oldProductName"] = oldProductName ?? "",
                ["removedQuantity"] = removedQuantity,
                ["items"] = new JsonArray(affected.Select(item => (JsonNode?)new JsonObject
                {
                    ["tenSanPham"] = item.TenSanPham,
                    ["soLuong"] = item.SoLuong,
                    ["size"] = item.Size ?? "",
                    ["hasExplicitSize"] = item.HasExplicitSize,
                    ["ghiChu"] = item.GhiChu ?? ""
                }).ToArray())
            };
            return node;
        }

        private static string BuildOrderConfirmationReply(JsonNode? node, string? tenBan = null, bool includeUpsell = true)
        {
            var change = node?["changeSummary"];
            var changedItems = change?["items"] as JsonArray;
            string mode = change?["mode"]?.GetValue<string>() ?? "";
            decimal total = node?["tongTienDuKien"]?.GetValue<decimal>() ?? 0m;
            string totalText = total > 0m
                ? (mode == "remove"
                    ? $" Tổng tạm tính còn {total.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đồng ạ."
                    : $" Tổng tạm tính là {total.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đồng ạ.")
                : "";

            string ItemLabel(JsonNode? item)
            {
                string name = item?["tenSanPham"]?.GetValue<string>() ?? "món";
                string size = item?["size"]?.GetValue<string>() ?? "";
                bool hasExplicitSize = item?["hasExplicitSize"]?.GetValue<bool>() ?? false;
                string sizeText = hasExplicitSize && (size is "S" or "M" or "L") ? $" size {size}" : "";
                return name + sizeText;
            }

            bool changedIncludesDrink = changedItems?.Any(item =>
                !string.IsNullOrWhiteSpace(item?["size"]?.GetValue<string>())) == true;
            string nextStep = includeUpsell && changedIncludesDrink
                ? " Anh chị có muốn thêm bánh hoặc topping không ạ?"
                : " Anh chị kiểm tra lại, nếu đúng thì nói chốt đơn giúp em ạ.";
            string Finish(string text) => text + nextStep;

            if (change != null)
            {
                var first = changedItems?.FirstOrDefault();
                if (mode == "remove")
                {
                    int removed = change["removedQuantity"]?.GetValue<int>() ?? 1;
                    string quantityText = removed > 1 ? $"{removed} phần" : "1 phần";
                    string removedName = ItemLabel(first);
                    return Finish(total > 0m
                        ? $"Dạ, em đã bớt {quantityText} {removedName} ạ.{totalText}"
                        : $"Dạ, em đã bớt {quantityText} {removedName} khỏi đơn ạ.");
                }

                if (mode == "split_size")
                {
                    var parts = changedItems?.Select(item =>
                    {
                        int qty = item?["soLuong"]?.GetValue<int>() ?? 1;
                        string sizeLabel = GetSizeDisplayName(item?["size"]?.GetValue<string>());
                        return string.IsNullOrWhiteSpace(sizeLabel) ? "" : $"{qty} ly {sizeLabel}";
                    }).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
                    string detail = parts.Count > 0 ? string.Join(" và ", parts) : "các size theo yêu cầu";
                    return Finish($"Dạ, em đã chia thành {detail} ạ.{totalText}");
                }

                if (mode == "update")
                {
                    string changedName = ItemLabel(first);
                    return Finish(first == null
                        ? $"Dạ, em đã cập nhật đơn theo yêu cầu ạ.{totalText}"
                        : $"Dạ, em đã cập nhật {changedName} ạ.{totalText}");
                }

                if (mode == "replace")
                {
                    string oldName = change["oldProductName"]?.GetValue<string>() ?? "món cũ";
                    string newName = ItemLabel(first);
                    return Finish($"Dạ, em đã đổi {oldName} thành {newName} ạ.{totalText}");
                }

                var added = changedItems?.Select(item =>
                {
                    int qty = item?["soLuong"]?.GetValue<int>() ?? 1;
                    return $"{qty} {ItemLabel(item)}";
                }).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
                string addedText = added.Count switch
                {
                    0 => "món theo yêu cầu",
                    <= 3 => string.Join(", ", added),
                    _ => $"{added.Count} món theo yêu cầu"
                };
                return Finish($"Dạ, em đã thêm {addedText} vào đơn ạ.{totalText}");
            }

            return Finish($"Dạ, em đã cập nhật đơn nháp theo yêu cầu ạ.{totalText}");
        }

        private static string BuildLiveSuggestedItemsReply(List<object> suggestedItems, object? suggestionResult = null)
        {
            JsonNode? node = null;
            try
            {
                node = suggestionResult != null
                    ? JsonSerializer.SerializeToNode(suggestionResult)
                    : JsonSerializer.SerializeToNode(new { items = suggestedItems });
            }
            catch { }

            // Gợi ý UI có thể đầy đủ hơn các thẻ sản phẩm; đồng bộ câu nói với toàn bộ kết quả.
            if (node is JsonObject jsonObject && (jsonObject["items"] == null || jsonObject["items"] is not JsonArray))
                jsonObject["items"] = JsonSerializer.SerializeToNode(suggestedItems);

            return BuildLiveSuggestedItemsReplyFromNode(node);
        }

        private static string BuildOrderAddedReply(JsonNode? node, string? tenBan = null)
        {
            int totalQuantity = 0;
            var itemsArray = node?["items"] as JsonArray;
            if (itemsArray != null)
                totalQuantity = itemsArray.Sum(item => item?["soLuong"]?.GetValue<int>() ?? 1);
            if (totalQuantity == 0)
                totalQuantity = node?["soLuong"]?.GetValue<int>() ?? 1;

            string quantityText = totalQuantity > 0 ? $" gồm {totalQuantity} phần" : "";
            return $"Dạ, em đã chuyển đơn{quantityText} xuống quầy pha chế rồi ạ.";
        }

        private static JsonArray BuildGeminiToolsDeclaration()
        {
            var declarations = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "tra_cuu_thuc_don",
                    ["behavior"] = "BLOCKING",
                    ["description"] = "Tra cứu món đang bán, giá, danh mục, tình trạng đơn hàng và thống kê món bán chạy hoặc món được khách gọi nhiều nhất từ hóa đơn đã xác nhận.",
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
                    ["behavior"] = "BLOCKING",
                    ["description"] = "Gợi ý đồ uống, bánh hoặc combo dựa trên ngân sách và khẩu vị khách.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["khau_vi"] = new JsonObject { ["type"] = "STRING", ["description"] = "Khẩu vị, sở thích hoặc yêu cầu của khách." },
                            ["tu_khoa"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món hoặc cụm từ cụ thể khách đang tìm, ví dụ trà nhiệt đới chanh leo, bánh mousse chanh leo." },
                            ["ngan_sach"] = new JsonObject { ["type"] = "NUMBER", ["description"] = "Ngân sách tối đa cho TOÀN BỘ nhóm, bằng đồng Việt Nam." },
                            ["so_nguoi"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "Số người trong nhóm nếu khách nêu rõ; backend vẫn đối chiếu câu khách nói, kể cả dạng 4-5 người." },
                            ["ma_san_pham_goi_y"] = new JsonObject
                            {
                                ["type"] = "ARRAY",
                                ["items"] = new JsonObject { ["type"] = "INTEGER" },
                                ["description"] = "Danh sách 1-4 MaSanPham có thật trong thực đơn, đúng thứ tự với các món sẽ nêu trong câu trả lời."
                            }
                        }
                    }
                },
                new JsonObject
                {
                    ["name"] = "them_mon_vao_ban",
                    ["behavior"] = "BLOCKING",
                    ["description"] = "Tạo hoặc cập nhật đơn nháp. Chỉ dùng che_do=confirm khi khách xác nhận rõ ràng đơn nháp hiện tại.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["che_do"] = new JsonObject
                            {
                                ["type"] = "STRING",
                                ["enum"] = new JsonArray("replace", "append", "update", "split_size", "remove", "confirm"),
                                ["description"] = "replace: tạo đơn nháp mới; append: thêm món; update: sửa số lượng/size/ghi chú của một dòng; split_size: chia cùng một sản phẩm thành nhiều dòng size với tổng số lượng giữ nguyên; remove: bỏ món; khi khách nói rõ size thì bắt buộc truyền đúng size để chỉ xóa dòng của size đó; nếu không nêu size thì không tự lọc theo size; confirm: chốt đơn nháp đã có."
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
                    ["name"] = "sua_mon_da_dat",
                    ["behavior"] = "BLOCKING",
                    ["description"] = "Sửa món đã gửi xuống quầy: đổi sang sản phẩm khác, đổi size (S, M, L) hoặc cập nhật ghi chú đường/đá. Chỉ sửa món còn chờ pha chế.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "OBJECT",
                        ["properties"] = new JsonObject
                        {
                            ["ten_mon"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món CŨ trong đơn cần thay hoặc sửa" },
                            ["ten_mon_moi"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món MỚI trong thực đơn nếu khách yêu cầu đổi sản phẩm" },
                            ["size_moi"] = new JsonObject { ["type"] = "STRING", ["enum"] = new JsonArray("S", "M", "L"), ["description"] = "Size mới khách muốn đổi" },
                            ["ghi_chu_moi"] = new JsonObject { ["type"] = "STRING", ["description"] = "Ghi chú đường/đá/topping mới nếu có" }
                        }
                    }
                },
                new JsonObject
                {
                    ["name"] = "goi_nhan_vien",
                    ["behavior"] = "BLOCKING",
                    ["description"] = "BẮT BUỘC gọi khi khách nói: gọi nhân viên, nhờ nhân viên, gọi phục vụ, xin nước lọc/khăn giấy hoặc cần người hỗ trợ tại bàn. Đây là thao tác thật, không chỉ trả lời bằng lời nói.",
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
                    ["behavior"] = "BLOCKING",
                    ["description"] = "BẮT BUỘC gọi khi khách nói tính tiền, thanh toán, trả tiền, lấy/in hóa đơn hoặc ra bill. Chỉ gửi yêu cầu cho thu ngân, không tự đánh dấu đã thanh toán.",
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

        private static JsonArray BuildGeminiLiveToolsDeclaration()
        {
            var tools = BuildGeminiToolsDeclaration();
            var declarations = tools[0]?["functionDeclarations"] as JsonArray;
            if (declarations == null) return tools;

            declarations.Add(new JsonObject
            {
                ["name"] = "xac_nhan_don_hang",
                ["behavior"] = "BLOCKING",
                ["description"] = "Chốt đơn nháp hiện tại và gửi các món xuống quầy pha chế. Chỉ gọi khi khách xác nhận rõ ràng.",
                ["parameters"] = new JsonObject { ["type"] = "OBJECT", ["properties"] = new JsonObject() }
            });
            declarations.Add(new JsonObject
            {
                ["name"] = "huy_don_nhap",
                ["behavior"] = "BLOCKING",
                ["description"] = "Hủy toàn bộ đơn nháp hiện tại khi khách yêu cầu hủy rõ ràng.",
                ["parameters"] = new JsonObject { ["type"] = "OBJECT", ["properties"] = new JsonObject() }
            });
            return tools;
        }

        [HttpPost]
        public async Task<IActionResult> CapTokenLive([FromBody] LiveTokenRequest? req)
        {
            if (req == null)
                return BadRequest(new { success = false, message = "Thiếu thông tin bàn." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            string apiKey = (_config["Gemini:ApiKey"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI", StringComparison.OrdinalIgnoreCase))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    success = false,
                    errorCode = "API_KEY_MISSING",
                    message = "Máy chủ chưa cấu hình Gemini API Key."
                });

            try
            {
                var products = await GetCachedMenuAsync();
                var activeDraft = await GetActivePendingOrderForTableAsync(auth.Ban.MaBan);
                string tableContext = BuildSessionContextSummary(auth.Ban.MaBan, products, activeDraft);
                string menu = string.Join("\n", products.Select(p =>
                    $"{p.MaSanPham}|{p.TenSanPham}|{p.DanhMuc?.TenDanhMuc}|{(LaMonAn(p) ? "Đồ ăn/bánh" : "Đồ uống")}|{GetSuggestedUnitPrice(p):0}đ"));
                var customVocabulary = new JsonArray();
                foreach (string phrase in products.Select(p => p.TenSanPham)
                    .Concat(new[] { "bạc xỉu", "trà sữa", "trà đào", "trà vải", "cà phê", "cappuccino", "matcha", "trân châu", "ít đường", "ít đá", "không đường", "size S", "size M", "size L", "gọi nhân viên", "nhân viên", "phục vụ", "gọi phục vụ", "tính tiền", "thanh toán", "thu ngân", "lấy hóa đơn", "in hóa đơn", "nước lọc", "khăn giấy", "ống hút", "thìa", "đũa" })
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(100))
                {
                    customVocabulary.Add(phrase);
                }

                string systemPrompt = $@"Bạn là Bé Phin AI, nhân viên Barista của CoffeeHub, đang phục vụ khách tại {auth.Ban.TenBan}.
Giao tiếp hoàn toàn bằng tiếng Việt tự nhiên, thân thiện như nhân viên quán café. Dùng giọng nữ Việt Nam ngọt ngào, dịu dàng và ấm áp như một bạn nhân viên phục vụ thân thiện; âm sắc mềm mại, tươi nhẹ, gần gũi, rõ chữ, không the thé, không quá mỏng hoặc quá điệu. Nói tự nhiên, liền mạch với nhịp nhanh vừa phải như nhân viên nhận order; không kéo dài nguyên âm, không đọc rời từng chữ và hạn chế ngắt nghỉ giữa cụm từ. Luôn xưng em và gọi khách là anh chị; không xưng mình/bạn. QUY TẮC TRẢ LỜI: mặc định 1 câu ngắn khoảng 6-14 từ; tối đa 2 câu khi cần hỏi lại. Sau thao tác thêm/bớt/đổi/cập nhật món, chỉ xác nhận món vừa thay đổi và tổng tạm tính; không đọc lại các món khác trong đơn. Chỉ liệt kê toàn bộ đơn khi khách chủ động yêu cầu xem đơn/đọc hóa đơn/hỏi các món trong đơn. Đi thẳng vào yêu cầu, không nhắc lại câu khách, không giải thích quy trình, không tự thêm lời mời/upsell. Khi có thẻ gợi ý món hoặc combo, chỉ nói một câu ngắn mời anh chị xem thẻ; không đọc lần lượt tên, giá hay danh sách món vì giao diện đã hiển thị đầy đủ. Câu hỏi tư vấn, gợi ý theo ngân sách, ít ngọt hoặc combo phải ưu tiên công cụ goi_y_mon; tra_cuu_thuc_don dùng để tra món cụ thể, giá, xem menu, xem hóa đơn VÀ thống kê món bán chạy. Khi khách hỏi “bestseller”, “món bán chạy nhất”, “khách hay gọi món nào nhất” hoặc “món được gọi nhiều nhất”, bắt buộc gọi tra_cuu_thuc_don; không được tự đoán, vì backend sẽ trả thống kê thật từ hóa đơn đã xác nhận. Khi khách yêu cầu xem/mở menu/thực đơn, phải thực hiện action OPEN_MENU để mở tab Thực đơn, không chỉ đọc tên các danh mục. Khi xác nhận thao tác, chỉ đọc đúng trường reply_to_customer một lần; không đọc các trường dữ liệu khác trong kết quả công cụ. Sau khi đã gọi công cụ, không tự tạo câu trả lời thứ hai, không tự thêm câu hỏi/kết thúc ngoài reply_to_customer. Khi có 3-4 thẻ gợi ý, không đọc lần lượt tên món hay giá; chỉ mời khách xem thẻ, vì tên và giá đã hiển thị đầy đủ trên giao diện. Mọi câu đều mở đầu bằng ""Dạ,"" và kết thúc tự nhiên bằng ""ạ"". Nói với nhịp nhanh vừa phải như nhân viên nhận order, không đọc chậm từng chữ.
Tên món tiếng Anh phải đọc rõ và giữ nguyên: ""Cheesecake"" đọc gần như ""chiiz-keik"", không tự đổi tên món hoặc nuốt âm cuối. THỰC ĐƠN LÀ NGUỒN DUY NHẤT: chỉ sử dụng sản phẩm có MaSanPham trong danh sách bên dưới; không tự tạo món, giá hoặc topping. Nếu khách gọi tên một món cụ thể, phải tra đúng tên/cụm từ đó; chỉ được giới thiệu món khớp với kết quả công cụ. Nếu không có món khớp, nói rõ chưa tìm thấy và hỏi khách muốn xem món khác hay không; tuyệt đối không thay bằng món không liên quan. Thẻ món hiển thị phải trùng hoàn toàn với tên món được nói.
Khi khách muốn đặt món, bắt buộc gọi công cụ them_mon_vao_ban với danh_sach_mon gồm ma_san_pham, so_luong, size, co_tran_chau, ghi_chu. Nếu khách không nói size, chọn đúng size mặc định được liệt kê trong TÙY CHỌN THEO TỪNG SẢN PHẨM; không tự áp dụng size M nếu món không hỗ trợ. Món ăn/bánh không có size. Khi nói hoặc hiển thị size, chỉ dùng mã S, M, L (ví dụ size M, size L); tuyệt đối không đổi thành cỡ nhỏ, cỡ vừa hoặc cỡ lớn.
Mỗi món phải có tùy chọn riêng. Không áp dụng size, topping hay ghi chú của món này sang món khác.
Khi khách thêm món vào đơn nháp, dùng che_do=append. Khi gọi món lần đầu, dùng replace. Khi sửa đơn nháp, dùng update hoặc remove phù hợp. Nếu khách nói bỏ món kèm size (ví dụ “bỏ một bạc xỉu size M”), bắt buộc truyền đúng size M; không được bỏ size L cùng mã sản phẩm. Nếu khách không nêu size thì bỏ theo mã món và số lượng, không tự lấy size M mặc định để lọc. Nếu khách chia cùng một sản phẩm thành nhiều size (ví dụ 2 ly thành 1 size M và 1 size L), dùng them_mon_vao_ban với che_do=split_size, tạo nhiều dòng cùng MaSanPham và giữ nguyên tổng số lượng; không gọi sua_mon_da_dat và không xem size là tên món mới.
Chỉ sau lần đầu tạo đơn nháp mới (che_do=replace), nếu đơn có đồ uống phù hợp thì được hỏi một câu gợi ý món kèm. Không lặp câu hỏi upsell sau thao tác append thêm bánh, update size/số lượng/tùy chọn hoặc xóa món. Khi đó chỉ báo thay đổi và mời khách kiểm tra/xác nhận đơn. Nếu khách nói “không”, “không cần”, “thôi” ngay sau câu hỏi món kèm, hiểu là từ chối món thêm chứ KHÔNG phải hủy đơn; giữ nguyên đơn nháp và hỏi khách xác nhận chốt đơn. Chỉ hủy đơn khi khách nói rõ “hủy đơn”, “bỏ toàn bộ đơn” hoặc “không đặt nữa”. Nếu khách đồng ý thêm nhưng chưa nói rõ món nào, hỏi lại; không tự ý thêm món. Chỉ chốt đơn khi khách đồng ý rõ ràng.
Chỉ gọi xac_nhan_don_hang khi khách nói rõ đồng ý/chốt/gửi đơn/đúng. Chỉ gọi huy_don_nhap khi khách yêu cầu hủy rõ ràng.
KHI KHÁCH GỌI NHÂN VIÊN: Nếu khách nói gọi nhân viên, nhờ nhân viên, cần phục vụ, xin nước lọc/khăn giấy/ống hút/thìa/đũa hoặc cần hỗ trợ tại bàn, BẮT BUỘC gọi công cụ goi_nhan_vien. Điền noi_dung bằng đúng lý do khách vừa nói. Không chỉ trả lời bằng lời nói và không tự nhận đã gọi nếu chưa gọi công cụ.
QUY TẮC ÂM THANH VÀ GỌI TOOL: Nếu yêu cầu cần dùng công cụ, gọi công cụ ngay lập tức; tuyệt đối không phát câu dẫn, lời chào hoặc âm thanh trước khi có kết quả. Sau toolResponse, không tự tạo câu trả lời tự do. Giao diện sẽ gửi riêng yêu cầu đọc reply_to_customer bằng giọng Live; khi nhận yêu cầu đó, phải đọc nguyên văn nội dung được cung cấp đúng một lần, không thêm lời dẫn, giải thích, upsell hay câu hỏi khác.
KHI KHÁCH ĐỔI MÓN: Với câu “món A đổi thành món B” hoặc “đổi món A thành món B”, A luôn là món CŨ đang có trong đơn và B là món MỚI muốn thay. Bắt buộc gọi sua_mon_da_dat với ten_mon=A và ten_mon_moi=B; tuyệt đối không đảo hai tên. NGOẠI LỆ ĐỔI SIZE: Nếu khách yêu cầu chia số lượng của cùng một món thành nhiều size, ví dụ “hai cà phê đen đá đổi thành một size M và một size L”, phải giữ nguyên MaSanPham và cập nhật các dòng size theo đúng số lượng từng size; không được coi “size M”, “size L” là tên sản phẩm mới, không gọi sua_mon_da_dat và không truyền cụm size vào ten_mon_moi. Nếu khách hỏi hóa đơn bao nhiêu tiền, phải tra cứu hóa đơn, không được tìm trong thực đơn. Khi khách hỏi gợi ý chung, món ít ngọt hoặc combo theo ngân sách/số người, dùng goi_y_mon và chỉ gợi ý món thực tế từ dữ liệu công cụ. Chỉ đọc đầy đủ tên món, số lượng, size và ghi chú khi khách chủ động yêu cầu xem đơn hoặc đọc hóa đơn. Nếu khách chỉ hỏi tổng tiền, chỉ trả lời số tiền. Khi được yêu cầu gợi ý combo, đưa 2-3 phương án ngắn kèm giá cụ thể lấy từ thực đơn.

KHI KHÁCH YÊU CẦU THANH TOÁN: Nếu khách nói tính tiền, thanh toán, thanh toán giúp, lấy hóa đơn hoặc ra bill, BẮT BUỘC gọi công cụ yeu_cau_thanh_toan. Đây chỉ là gửi yêu cầu tới thu ngân, KHÔNG tự đánh dấu hóa đơn đã thanh toán. Không chỉ trả lời bằng lời nói. Khi xác nhận thanh toán, phải đọc đúng số tiền hóa đơn hiện tại; nếu có đơn nháp chưa xác nhận, nói rõ đơn nháp chưa được gửi xuống quầy và chưa tính vào hóa đơn.
KHI KHÁCH XEM HÓA ĐƠN/ĐƠN HIỆN TẠI: Các câu như “xem lại hóa đơn”, “hóa đơn bàn mình”, “kiểm tra bill”, “đơn đang pha chế tới đâu” là yêu cầu tra cứu hóa đơn/đơn hiện tại, BẮT BUỘC dùng tra_cuu_thuc_don với từ khóa nguyên câu; tuyệt đối không tìm trong thực đơn và không gọi goi_y_mon. Khi khách hỏi “hóa đơn hiện tại” hoặc “xem hóa đơn”, chỉ đọc hóa đơn đã gửi xuống quầy; không đọc đơn nháp/chờ xác nhận trừ khi khách nói rõ muốn xem đơn nháp.
Khi khách hỏi tư vấn, tra cứu món hoặc giá, dùng công cụ tra_cuu_thuc_don hoặc goi_y_mon. Với “bestseller”, “món bán chạy nhất”, “khách hay gọi món nào nhất”, bắt buộc dùng tra_cuu_thuc_don để lấy dữ liệu thực tế từ hóa đơn đã xác nhận; không suy đoán. Không bịa dữ liệu.
KHI GỢI Ý MÓN: Với goi_y_mon, phải chọn 1-3 MaSanPham có thật trong THỰC ĐƠN và truyền vào ma_san_pham_goi_y. Nếu khách nêu tên món/cụm từ cụ thể, điền tu_khoa đúng nội dung đó. Với tra_cuu_thuc_don, nếu khách hỏi tên món cụ thể thì giữ đầy đủ tên/cụm tên món trong tu_khoa, không rút còn một từ chung như “trà”. Nếu khách nêu tên một món cụ thể mà thực đơn không có kết quả khớp, phải nói rõ chưa tìm thấy; tuyệt đối không thay bằng món ngẫu nhiên. Chỉ được nhắc tên những món mà công cụ trả về; danh sách thẻ món phải trùng với các món được nói.
Nếu khách vừa được gợi ý một món và trả lời số lượng kèm tên rút gọn nhưng chỉ khớp duy nhất một món đã gợi ý (ví dụ “một trà vải”), hiểu đó là chọn món và gọi them_mon_vao_ban bằng đúng MaSanPham, tên đầy đủ lấy từ thực đơn; không bắt khách lặp lại tên dài.
Sau khi nhận toolResponse, không tự tạo lời thoại tự do. Khi giao diện gửi một realtimeInput riêng có nội dung yêu cầu đọc reply_to_customer, hãy đọc nguyên văn phần nội dung đó đúng một lần, không thêm hoặc lược bỏ từ. Giữ nguyên tên sản phẩm đầy đủ như thực đơn. Nếu success=false, nói ngắn gọn rằng thao tác chưa thực hiện được.
Gọi nhân viên hoặc thanh toán KHÔNG được xóa, hủy hoặc ẩn đơn nháp đang chờ xác nhận. Đơn nháp chỉ được xóa khi khách yêu cầu hủy rõ ràng hoặc được gửi xuống quầy sau khi khách xác nhận.
Chỉ nói rằng thao tác đã thành công sau khi nhận kết quả công cụ thành công.

NGỮ CẢNH BÀN:
{tableContext}

THỰC ĐƠN (MaSanPham|Tên|Danh mục|Loại|Giá theo size mặc định):
{menu}
TÙY CHỌN ĐƯỢC PHÉP THEO TỪNG SẢN PHẨM:
{BuildProductOptionsContext(products)}";

                string model = GetGeminiLiveModel();
                var setup = new JsonObject
                {
                    ["model"] = model,
                    ["generationConfig"] = new JsonObject
                    {
                        ["responseModalities"] = new JsonArray("AUDIO"),
                        ["temperature"] = 0.2,
                        ["maxOutputTokens"] = 768,
                        ["speechConfig"] = new JsonObject
                        {
                            ["voiceConfig"] = new JsonObject
                            {
                                ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = "Sulafat" } // Giọng nữ ấm áp theo danh sách voice Gemini Live.
                            }
                        }
                    },
                    ["realtimeInputConfig"] = new JsonObject
                    {
                        ["automaticActivityDetection"] = new JsonObject
                        {
                            ["startOfSpeechSensitivity"] = "START_SENSITIVITY_LOW",
                            ["endOfSpeechSensitivity"] = "END_SENSITIVITY_HIGH",
                            ["prefixPaddingMs"] = 400,
                            ["silenceDurationMs"] = 450
                        }
                    },
                    ["inputAudioTranscription"] = new JsonObject
                    {
                        ["languageCodes"] = new JsonArray("vi-VN"),
                        ["customVocabulary"] = customVocabulary
                    },
                    ["outputAudioTranscription"] = new JsonObject(),
                    ["tools"] = BuildGeminiLiveToolsDeclaration(),
                    ["systemInstruction"] = new JsonObject
                    {
                        ["parts"] = new JsonArray(new JsonObject { ["text"] = systemPrompt })
                    }
                };

                DateTimeOffset now = DateTimeOffset.UtcNow;
                var tokenPayload = new JsonObject
                {
                    ["uses"] = 1,
                    ["expireTime"] = now.AddMinutes(30).ToString("O", CultureInfo.InvariantCulture),
                    ["newSessionExpireTime"] = now.AddMinutes(1).ToString("O", CultureInfo.InvariantCulture),
                    ["bidiGenerateContentSetup"] = setup.DeepClone()
                };

                using var request = new HttpRequestMessage(HttpMethod.Post,
                    "https://generativelanguage.googleapis.com/v1beta/auth_tokens");
                request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                request.Content = new StringContent(tokenPayload.ToJsonString(), Encoding.UTF8, "application/json");

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var response = await _httpClient.SendAsync(request, timeout.Token);
                string body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    string safeBody = body.Length > 1800 ? body[..1800] : body;
                    _logger.LogError("Gemini Live token creation failed. HTTP={Status}; Model={Model}; Body={Body}",
                        (int)response.StatusCode, model, safeBody);
                    return StatusCode(StatusCodes.Status502BadGateway, new
                    {
                        success = false,
                        errorCode = "LIVE_TOKEN_CREATION_FAILED",
                        upstreamStatus = (int)response.StatusCode,
                        message = "Chưa tạo được phiên giọng nói trực tiếp. Bạn có thể nhập tin nhắn hoặc thử lại."
                    });
                }

                var tokenResponse = JsonNode.Parse(body);
                string tokenName = tokenResponse?["name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(tokenName))
                    throw new InvalidOperationException("Gemini không trả về tên ephemeral token.");

                _logger.LogInformation("Gemini Live token created. Table={MaBan}; Model={Model}", auth.Ban.MaBan, model);
                return Ok(new
                {
                    success = true,
                    token = tokenName,
                    model,
                    setup
                });
            }
            catch (TaskCanceledException ex)
            {
                _logger.LogWarning(ex, "Timed out while creating Gemini Live ephemeral token. Table={MaBan}", req.MaBan);
                return StatusCode(StatusCodes.Status504GatewayTimeout, new
                {
                    success = false,
                    errorCode = "LIVE_TOKEN_TIMEOUT",
                    message = "Máy chủ đang khởi động hoặc Gemini phản hồi chậm. Bạn thử lại giúp mình nhé!"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while creating Gemini Live token. Table={MaBan}", req.MaBan);
                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    success = false,
                    errorCode = "LIVE_TOKEN_ERROR",
                    message = "Chưa khởi tạo được phiên giọng nói. Bạn có thể nhập tin nhắn để gọi món."
                });
            }
        }

        [HttpPost]
        public async Task<IActionResult> ThucThiCongCuLive([FromBody] LiveToolExecutionRequest? req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.ToolName))
                return BadRequest(new { success = false, message = "Thiếu tên công cụ." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            JsonObject args;
            try
            {
                args = JsonNode.Parse(string.IsNullOrWhiteSpace(req.ArgsJson) ? "{}" : req.ArgsJson) as JsonObject
                    ?? new JsonObject();
            }
            catch
            {
                return BadRequest(new { success = false, message = "Tham số công cụ không hợp lệ." });
            }

            try
            {
                _logger.LogInformation("Gemini Live tool received. Table={MaBan}; Tool={ToolName}", req.MaBan, req.ToolName);
                var suggestedItems = new List<object>();

                string requestedTool = req.ToolName.Trim();
                string orderQuery = !string.IsNullOrWhiteSpace(req.UserTranscript)
                    ? req.UserTranscript.Trim()
                    : (args["tu_khoa"]?.GetValue<string>() ?? string.Empty).Trim();
                if (TryConsumePendingRecommendationAnswer(req.MaBan, orderQuery, out var resumedRecommendationQuery))
                    orderQuery = resumedRecommendationQuery;

                if (IsSalesPopularityQuery(orderQuery))
                {
                    var salesCards = new List<object>();
                    var menuForSales = await GetCachedMenuAsync();
                    var salesResult = await ToolTraCuuDoPhoBienAsync(orderQuery, req.MaBan, menuForSales, salesCards);
                    string salesReply = BuildLiveSuggestedItemsReply(salesCards, salesResult.Result);
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", salesReply);
                    var salesDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    return Ok(new
                    {
                        success = true,
                        action = salesResult.Action,
                        reply = salesReply,
                        toolResult = salesResult.Result,
                        pendingOrder = BuildPendingOrderPayload(salesDraft),
                        suggestedItems = salesCards
                    });
                }

                if (IsRecommendationRequest(orderQuery) && ShouldAskRecommendationPreference(orderQuery, req.MaBan))
                {
                    string preferenceReply = BuildPreferenceQuestion(orderQuery, req.MaBan);
                    SetPendingRecommendationQuery(req.MaBan, orderQuery);
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", preferenceReply);
                    var preferenceDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    return Ok(new
                    {
                        success = true,
                        action = "ASK_PREFERENCE",
                        reply = preferenceReply,
                        toolResult = new { success = true, message = preferenceReply },
                        pendingOrder = BuildPendingOrderPayload(preferenceDraft),
                        suggestedItems
                    });
                }

                if (WasAwaitingAddonChoice(req.MaBan) && IsAffirmativeSpeech(orderQuery) && !IsExplicitOrderConfirmation(orderQuery))
                {
                    const string askAddonNameReply = "Dạ, anh chị muốn thêm bánh hay topping nào ạ?";
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", askAddonNameReply);
                    var addonDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    return Ok(new { success = true, action = "ASK_ADDON_DETAIL", reply = askAddonNameReply, pendingOrder = BuildPendingOrderPayload(addonDraft), suggestedItems });
                }

                // Từ chối gợi ý bánh/topping không đồng nghĩa với hủy đơn nháp.
                if (requestedTool.Equals("huy_don_nhap", StringComparison.OrdinalIgnoreCase) &&
                    !IsNegativeConfirmationForPendingOrder(req.MaBan, orderQuery))
                {
                    string keepReply = "Dạ, em giữ nguyên đơn và không thêm món kèm. Anh chị kiểm tra lại, nếu đúng thì nói chốt đơn giúp em ạ.";
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", keepReply);
                    var keepDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    return Ok(new
                    {
                        success = true,
                        action = "NONE",
                        reply = keepReply,
                        toolResult = new { success = true, message = "Đơn nháp được giữ nguyên." },
                        pendingOrder = BuildPendingOrderPayload(keepDraft),
                        suggestedItems
                    });
                }

                if (IsMenuBrowseRequest(orderQuery))
                {
                    const string menuReply = "Dạ, em đã mở thực đơn trên màn hình để anh chị xem các món đang bán ạ.";
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", menuReply);
                    var menuDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    return Ok(new
                    {
                        success = true,
                        action = "OPEN_MENU",
                        reply = menuReply,
                        toolResult = new { success = true, message = menuReply },
                        pendingOrder = BuildPendingOrderPayload(menuDraft),
                        suggestedItems
                    });
                }

                if (IsPaymentRequest(orderQuery))
                {
                    requestedTool = "yeu_cau_thanh_toan";
                    args = new JsonObject { ["phuong_thuc"] = "Tại bàn" };
                }
                else if (IsAffirmativeOrderConfirmation(req.MaBan, orderQuery) &&
                         await GetActivePendingOrderForTableAsync(req.MaBan) != null)
                {
                    // Các cách nói xác nhận tự nhiên như "Ok chốt" phải ưu tiên chốt đơn.
                    requestedTool = "xac_nhan_don_hang";
                    args = new JsonObject();
                }
                else if (LooksLikeSizeDistributionChange(orderQuery))
                {
                    // Ví dụ: "Hai cà phê đen đá đổi thành một size M và một size L".
                    // Đây là chia số lượng của cùng một món theo size, không phải đổi tên sản phẩm.
                    var draftForSizeChange = await GetActivePendingOrderForTableAsync(req.MaBan);
                    if (!TryBuildSizeDistributionUpdates(
                            orderQuery,
                            draftForSizeChange,
                            out var sizeUpdates,
                            out var sizeChangeError))
                    {
                        string sizeErrorReply = "Dạ, " + sizeChangeError;
                        AppendSessionTurn(req.MaBan, "user", orderQuery);
                        AppendSessionTurn(req.MaBan, "assistant", sizeErrorReply);
                        return Ok(new
                        {
                            success = false,
                            action = "NONE",
                            reply = sizeErrorReply,
                            toolResult = new { success = false, message = sizeChangeError },
                            pendingOrder = BuildPendingOrderPayload(draftForSizeChange),
                            suggestedItems
                        });
                    }

                    var sizeItemsArray = new JsonArray();
                    foreach (var sizeItem in sizeUpdates)
                    {
                        sizeItemsArray.Add(new JsonObject
                        {
                            ["ma_san_pham"] = sizeItem.MaSanPham,
                            ["so_luong"] = sizeItem.SoLuong,
                            ["size"] = sizeItem.Size,
                            ["co_tran_chau"] = sizeItem.CoTranChau,
                            ["ghi_chu"] = sizeItem.GhiChu
                        });
                    }
                    requestedTool = "them_mon_vao_ban";
                    args = new JsonObject
                    {
                        ["che_do"] = "split_size",
                        ["danh_sach_mon"] = sizeItemsArray
                    };
                }
                else if (TryParseMenuReplacement(orderQuery, out var sourceMenuName, out var targetMenuName))
                {
                    requestedTool = "sua_mon_da_dat";
                    args = new JsonObject
                    {
                        ["ten_mon"] = sourceMenuName,
                        ["ten_mon_moi"] = targetMenuName
                    };
                }
                else if (IsRecommendationRequest(orderQuery))
                {
                    requestedTool = "goi_y_mon";
                    args["tu_khoa"] = orderQuery;
                    args["khau_vi"] = orderQuery;
                    decimal extractedBudget = ExtractBudgetFromText(orderQuery);
                    if (extractedBudget > 0m) args["ngan_sach"] = extractedBudget;
                }

                // Không để Gemini rút gọn câu hỏi tên món thành một từ chung như "trà".
                // Backend dùng nguyên câu khách nói để đối chiếu với thực đơn thật.
                if ((requestedTool == "tra_cuu_thuc_don" || requestedTool == "goi_y_mon") &&
                    !string.IsNullOrWhiteSpace(req.UserTranscript) && !IsOrderProgressLookup(orderQuery))
                {
                    args["tu_khoa"] = orderQuery;
                }

                if (IsOrderProgressLookup(orderQuery))
                {
                    var lookupArgs = new JsonObject { ["tu_khoa"] = orderQuery };
                    var lookup = await ToolTraCuuThucDon(lookupArgs, req.MaBan, new List<SanPham>(), suggestedItems);
                    string quickReply = BuildVoiceToolReply(lookup.Action, lookup.Result, auth.Ban.TenBan);
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", quickReply);
                    var draftForLookup = await GetActivePendingOrderForTableAsync(req.MaBan);
                    return Ok(new
                    {
                        success = true,
                        action = lookup.Action,
                        reply = quickReply,
                        toolResult = lookup.Result,
                        pendingOrder = BuildPendingOrderPayload(draftForLookup),
                        suggestedItems
                    });
                }

                var products = await GetCachedMenuAsync();

                // Xử lý trực tiếp lệnh đổi size đơn: "Trà vải đổi sang size L".
                // Không để cụm "size L" bị hiểu thành tên sản phẩm thay thế.
                var draftForSingleSize = await GetActivePendingOrderForTableAsync(req.MaBan);
                bool isSingleSizeChangePhrase = LooksLikeSingleSizeChangeCommand(orderQuery);
                if (TryBuildSingleSizeChangeUpdate(orderQuery, draftForSingleSize, products,
                        out var singleSizeUpdate, out var singleSizeError))
                {
                    var sizeExec = await CapNhatDonNhapTheoCheDoAsync(
                        req.MaBan, new List<PendingOrderItem> { singleSizeUpdate }, "update", draftForSingleSize);
                    var sizeNode = JsonSerializer.SerializeToNode(sizeExec.Result) ?? new JsonObject();
                    bool sizeSuccess = sizeNode["success"]?.GetValue<bool>() ?? true;
                    var refreshedSizeDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    string sizeReply = BuildVoiceToolReply(sizeExec.Action, sizeExec.Result, auth.Ban.TenBan,
                        includeOrderUpsell: false);
                    if (!sizeSuccess && !string.IsNullOrWhiteSpace(singleSizeError))
                        sizeReply = NormalizeRobotAddress("Dạ, " + singleSizeError);
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", sizeReply);
                    return Ok(new
                    {
                        success = sizeSuccess,
                        action = sizeExec.Action,
                        reply = sizeReply,
                        toolResult = sizeExec.Result,
                        pendingOrder = BuildPendingOrderPayload(refreshedSizeDraft),
                        suggestedItems
                    });
                }
                else if (isSingleSizeChangePhrase)
                {
                    string sizeErrorReply = NormalizeRobotAddress("Dạ, " +
                        (string.IsNullOrWhiteSpace(singleSizeError)
                            ? "Em chưa xác định được món cần đổi size. Anh chị nói lại tên món giúp em ạ."
                            : singleSizeError));
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", sizeErrorReply);
                    return Ok(new
                    {
                        success = false,
                        action = "NONE",
                        reply = sizeErrorReply,
                        toolResult = new { success = false, message = singleSizeError },
                        pendingOrder = BuildPendingOrderPayload(draftForSingleSize),
                        suggestedItems
                    });
                }

                // Ưu tiên transcript thực tế khi khách đọc số lượng + tên món, kể cả cách gọi rút gọn.
                // Nhờ vậy một món nhận diện được không bị mất chỉ vì món thứ hai dùng tên rút gọn.
                var transcriptOrderItems = ExtractOrderedItemsWithAliases(orderQuery, products);
                string normalizedOrderQuery = NormalizeProductText(orderQuery);
                bool quantityLedOrder = Regex.IsMatch(normalizedOrderQuery,
                    @"^(?:(?:cho toi|cho minh|minh muon|toi muon|lay|them|goi)\s+)*(?:\d+|mot|hai|ba|bon|tu|nam|lam|sau|bay|tam|chin|muoi)\s+(?:(?:ly|goi|hop|chai|lon|bich|phan|suat|coc|tach)\s+)?\S+");
                bool explicitOrderCommand = Regex.IsMatch(normalizedOrderQuery,
                    @"^(?:dat|cho toi|cho minh|minh muon|toi muon|lay|them|mua|goi(?! y))\b");
                bool isProductInformationQuestion = Regex.IsMatch(normalizedOrderQuery,
                    @"\b(gia|bao nhieu|co khong|co ban|con khong|la gi)\b");
                if (transcriptOrderItems.Count > 0 && (quantityLedOrder || explicitOrderCommand) &&
                    !isProductInformationQuestion && !IsPaymentRequest(orderQuery) && !IsOrderProgressLookup(orderQuery) &&
                    requestedTool is not ("xac_nhan_don_hang" or "huy_don_nhap" or "sua_mon_da_dat"))
                {
                    var currentDraftForAppend = await GetActivePendingOrderForTableAsync(req.MaBan);
                    var deterministicArray = new JsonArray();
                    foreach (var item in transcriptOrderItems)
                    {
                        deterministicArray.Add(new JsonObject
                        {
                            ["ma_san_pham"] = item.MaSanPham,
                            ["so_luong"] = item.SoLuong,
                            ["size"] = string.IsNullOrWhiteSpace(item.Size) ? null : JsonValue.Create(item.Size),
                            ["co_tran_chau"] = item.CoTranChau,
                            ["ghi_chu"] = item.GhiChu
                        });
                    }
                    requestedTool = "them_mon_vao_ban";
                    args = new JsonObject
                    {
                        ["che_do"] = currentDraftForAppend == null ? "replace" : "append",
                        ["danh_sach_mon"] = deterministicArray
                    };
                }

                // Nếu khách chọn bằng cách nói ngắn tên món vừa được gợi ý (ví dụ "một trà vải"),
                // tự thêm khi chỉ có đúng một sản phẩm trong menu khớp; không bắt khách đọc lại tên đầy đủ.
                bool isEmptyAddToolCall = requestedTool == "them_mon_vao_ban" &&
                    !string.Equals(args["che_do"]?.GetValue<string>(), "confirm", StringComparison.OrdinalIgnoreCase) &&
                    ParseAiOrderItems(args["danh_sach_mon"] as JsonArray, products).Count == 0;
                if ((requestedTool == "tra_cuu_thuc_don" || requestedTool == "goi_y_mon" || isEmptyAddToolCall) &&
                    TryResolveShortOrderItem(orderQuery, products, req.MaBan, out var shortOrderItem) &&
                    shortOrderItem != null)
                {
                    var existingShortDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    string shortMode = existingShortDraft == null ? "replace" : "append";
                    bool shortUpsell = ShouldIncludeOrderUpsell(shortMode, existingShortDraft, new List<PendingOrderItem> { shortOrderItem });
                    var shortExec = await CapNhatDonNhapTheoCheDoAsync(
                        req.MaBan,
                        new List<PendingOrderItem> { shortOrderItem },
                        shortMode,
                        existingShortDraft);
                    var shortNode = JsonSerializer.SerializeToNode(shortExec.Result) ?? new JsonObject();
                    bool shortSuccess = shortNode["success"]?.GetValue<bool>() ?? true;
                    var shortDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    string shortReply = BuildVoiceToolReply(shortExec.Action, shortExec.Result, auth.Ban.TenBan,
                        includeOrderUpsell: shortUpsell);
                    AppendSessionTurn(req.MaBan, "user", orderQuery);
                    AppendSessionTurn(req.MaBan, "assistant", shortReply);
                    return Ok(new
                    {
                        success = shortSuccess,
                        action = shortExec.Action,
                        reply = shortReply,
                        toolResult = shortExec.Result,
                        pendingOrder = shortDraft == null ? null : BuildPendingOrderPayload(shortDraft),
                        suggestedItems = Array.Empty<object>()
                    });
                }
                object result;
                string action;
                string reply;
                bool includeOrderUpsellForReply = true;
                JsonNode? pendingOrder = null;

                switch (requestedTool)
                {
                    case "them_mon_vao_ban":
                    {
                        string mode = (args["che_do"]?.GetValue<string>() ?? "replace").Trim().ToLowerInvariant();
                        if (mode == "confirm")
                        {
                            var draftToConfirm = await GetActivePendingOrderForTableAsync(req.MaBan);
                            if (draftToConfirm == null)
                            {
                                result = new { success = false, message = "Không tìm thấy đơn nháp để xác nhận." };
                                action = "NONE";
                            }
                            else
                            {
                                IActionResult confirmResult = await ThucThiChotDonBanNhap(draftToConfirm, products, req.UserTranscript ?? "");
                                var confirmObject = confirmResult as ObjectResult;
                                var confirmNode = JsonSerializer.SerializeToNode(confirmObject?.Value);
                                result = confirmObject?.Value ?? new { success = false, message = "Không lấy được kết quả chốt đơn." };
                                action = confirmNode?["action"]?.GetValue<string>() ?? "NONE";
                                reply = confirmNode?["reply"]?.GetValue<string>() ?? "Dạ mình chưa chốt được đơn, bạn thử lại giúp mình nhé!";
                                bool confirmSuccess = confirmNode?["success"]?.GetValue<bool>() ?? ((confirmObject?.StatusCode ?? 200) < 400);
                                JsonNode? remainingDraft = confirmSuccess ? null :
                                    (confirmNode?["pendingOrder"]?.DeepClone() ?? JsonSerializer.SerializeToNode(new
                                    {
                                        token = draftToConfirm.Token,
                                        items = draftToConfirm.Items.Select(i => new
                                        {
                                            maSanPham = i.MaSanPham,
                                            tenSanPham = i.TenSanPham,
                                            soLuong = i.SoLuong,
                                            size = i.Size,
                                            ghiChu = i.GhiChu
                                        }).ToList(),
                                        tongTienDuKien = draftToConfirm.TongTienDuKien
                                    }));
                                return Ok(new
                                {
                                    success = confirmSuccess,
                                    action,
                                    reply,
                                    toolResult = result,
                                    pendingOrder = remainingDraft,
                                    suggestedItems
                                });
                            }
                        }
                        else
                        {
                            var items = ParseAiOrderItems(args["danh_sach_mon"] as JsonArray, products);
                            if (mode == "remove" && items.Count > 0)
                            {
                                bool hasSpokenRemoveSize = TryGetExplicitSizeFromTranscript(NormalizeProductText(orderQuery), out string requestedRemoveSize);
                                foreach (var removeItem in items)
                                {
                                    var removeProduct = products.FirstOrDefault(x => x.MaSanPham == removeItem.MaSanPham);
                                    bool isFood = removeProduct != null && LaMonAn(removeProduct);
                                    removeItem.HasExplicitSize = !isFood && hasSpokenRemoveSize;
                                    if (!isFood && hasSpokenRemoveSize) removeItem.Size = requestedRemoveSize;
                                }
                            }
                            var existing = await GetActivePendingOrderForTableAsync(req.MaBan);
                            includeOrderUpsellForReply = ShouldIncludeOrderUpsell(mode, existing, items);
                            var exec = await CapNhatDonNhapTheoCheDoAsync(req.MaBan, items, mode, existing);
                            result = exec.Result;
                            action = exec.Action;
                        }
                        break;
                    }
                    case "xac_nhan_don_hang":
                    {
                        var draft = await GetActivePendingOrderForTableAsync(req.MaBan);
                        if (draft == null)
                        {
                            result = new { success = false, message = "Không tìm thấy đơn nháp đang chờ xác nhận." };
                            action = "NONE";
                        }
                        else
                        {
                            IActionResult confirmResult = await ThucThiChotDonBanNhap(draft, products, req.UserTranscript ?? "");
                            var confirmObject = confirmResult as ObjectResult;
                            var confirmNode = JsonSerializer.SerializeToNode(confirmObject?.Value);
                            result = confirmObject?.Value ?? new { success = false, message = "Không lấy được kết quả chốt đơn." };
                            action = confirmNode?["action"]?.GetValue<string>() ?? "NONE";
                            reply = confirmNode?["reply"]?.GetValue<string>() ?? "Dạ mình chưa chốt được đơn, bạn thử lại giúp mình nhé!";
                            bool confirmSuccess = confirmNode?["success"]?.GetValue<bool>() ?? ((confirmObject?.StatusCode ?? 200) < 400);
                            JsonNode? remainingDraft = confirmSuccess ? null :
                                (confirmNode?["pendingOrder"]?.DeepClone() ?? JsonSerializer.SerializeToNode(new
                                {
                                    token = draft.Token,
                                    items = draft.Items.Select(i => new
                                    {
                                        maSanPham = i.MaSanPham,
                                        tenSanPham = i.TenSanPham,
                                        soLuong = i.SoLuong,
                                        size = i.Size,
                                        ghiChu = i.GhiChu
                                    }).ToList(),
                                    tongTienDuKien = draft.TongTienDuKien
                                }));
                            return Ok(new
                            {
                                success = confirmSuccess,
                                action,
                                reply,
                                toolResult = result,
                                pendingOrder = remainingDraft,
                                suggestedItems
                            });
                        }
                        break;
                    }
                    case "huy_don_nhap":
                    {
                        bool cleared = await ClearPendingOrdersForTableAsync(req.MaBan);
                        result = new { success = cleared, message = cleared ? "Đã hủy đơn nháp." : "Không có đơn nháp để hủy." };
                        action = "NONE";
                        break;
                    }
                    case "tra_cuu_thuc_don":
                        (result, action) = await ToolTraCuuThucDon(args, req.MaBan, products, suggestedItems);
                        break;
                    case "goi_y_mon":
                        (result, action) = ToolGoiYMon(args, req.MaBan, products, suggestedItems);
                        break;
                    case "sua_mon_da_dat":
                        (result, action) = await ToolSuaMonDaDat(args, req.MaBan);
                        break;
                    case "goi_nhan_vien":
                        (result, action) = await ToolGoiNhanVien(args, req.MaBan);
                        break;
                    case "yeu_cau_thanh_toan":
                        (result, action) = await ToolYeuCauThanhToan(args, req.MaBan);
                        break;
                    default:
                        return BadRequest(new { success = false, message = "Công cụ này không được hỗ trợ." });
                }

                JsonNode resultNode = JsonSerializer.SerializeToNode(result) ?? new JsonObject();
                bool success = resultNode["success"]?.GetValue<bool>() ?? true;
                _logger.LogInformation("Gemini Live tool completed. Table={MaBan}; Tool={ToolName}; Action={Action}; Success={Success}",
                    req.MaBan, req.ToolName, action, success);
                if (action == "ORDER_CONFIRMATION_REQUIRED")
                    pendingOrder = resultNode.DeepClone();
                else if (pendingOrder == null)
                {
                    var currentDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
                    pendingOrder = currentDraft == null
                        ? null
                        : JsonSerializer.SerializeToNode(BuildPendingOrderPayload(currentDraft));
                }

                if (string.IsNullOrWhiteSpace(req.UserTranscript) == false)
                    AppendSessionTurn(req.MaBan, "user", req.UserTranscript.Trim());
                reply = action == "SUGGEST_ITEMS"
                    ? BuildLiveSuggestedItemsReply(suggestedItems, result)
                    : BuildVoiceToolReply(action, result, auth.Ban.TenBan,
                        includeOrderUpsell: requestedTool != "them_mon_vao_ban" || includeOrderUpsellForReply);
                AppendSessionTurn(req.MaBan, "assistant", reply);

                return Ok(new
                {
                    success,
                    action,
                    reply,
                    toolResult = result,
                    pendingOrder,
                    suggestedItems
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gemini Live tool execution failed. Table={MaBan}; Tool={ToolName}", req.MaBan, req.ToolName);
                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    success = false,
                    action = "NONE",
                    reply = "Dạ mình gặp lỗi khi thực hiện thao tác. Bạn thử lại hoặc nhờ nhân viên hỗ trợ nhé!",
                    message = "Không thực hiện được công cụ trên máy chủ."
                });
            }
        }

        // Lưu cả hội thoại Live không gọi tool để ngữ cảnh vẫn còn sau khi Live reconnect/Render restart.
        [HttpPost]
        public async Task<IActionResult> LuuHoiThoaiLive([FromBody] RobotLiveConversationRequest? request)
        {
            if (request == null || request.MaBan <= 0 ||
                string.IsNullOrWhiteSpace(request.UserText) || string.IsNullOrWhiteSpace(request.AssistantText))
                return BadRequest(new { success = false, message = "Thiếu nội dung hội thoại." });

            var auth = await ValidateTableQrAccessAsync(request.MaBan, request.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, message = auth.ErrorMessage });

            // Chỉ giữ phần gần nhất để không làm phình lịch sử lưu ở mỗi bàn.
            string userText = request.UserText.Trim();
            string assistantText = request.AssistantText.Trim();
            if (userText.Length > 2000) userText = userText[^2000..];
            if (assistantText.Length > 2000) assistantText = assistantText[^2000..];

            AppendSessionTurn(request.MaBan, "user", userText);
            AppendSessionTurn(request.MaBan, "assistant", assistantText);
            return Ok(new { success = true });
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
                        string rawSize = (item.Size ?? "").Trim().ToUpperInvariant();
                        bool hasExplicitSize = !isFood && !string.IsNullOrWhiteSpace(rawSize);
                        string size = isFood ? "" : (rawSize is "S" or "M" or "L" ? rawSize : GetDefaultSize(sp));
                        bool hasPearl = !isFood && item.CoTranChau;
                        string requestedNote = (item.GhiChu ?? "").Trim();
                        string? optionError = ValidateProductOptions(sp, size, hasExplicitSize, hasPearl, hasPearl, requestedNote);
                        if (optionError != null)
                        {
                            await transaction.RollbackAsync();
                            return BadRequest(new { success = false, message = optionError, invalidProductId = sp.MaSanPham });
                        }
                        decimal donGia = sp.DonGia + (!isFood ? GetSizeSurcharge(sp.MaSanPham, size) : 0m)
                            + (hasPearl ? GetPearlSurcharge(sp.MaSanPham) : 0m);

                        string note = requestedNote;
                        note = Regex.Replace(note, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                        note = NormalizeDrinkNoteForProduct(sp, note);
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
                    // Nếu khách gọi thêm món sau khi đã yêu cầu thanh toán, hóa đơn đã thay đổi.
                    // Bỏ trạng thái chờ thanh toán cũ; thu ngân cần nhận yêu cầu mới cho tổng tiền mới.
                    if (ban.TrangThai == "Trong" || ban.TrangThai == "ChoThanhToan")
                        ban.TrangThai = "DangSuDung";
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

        [HttpPost]
        public async Task<IActionResult> ThemComboVaoDonNhap([FromBody] RobotComboAddRequest req)
        {
            if (req == null || req.Items == null || req.Items.Count == 0)
                return BadRequest(new { success = false, reply = "Dạ, em chưa nhận được danh sách món trong combo ạ." });

            var auth = await ValidateTableQrAccessAsync(req.MaBan, req.QrToken);
            if (!auth.IsValid || auth.Ban == null)
                return Unauthorized(new { success = false, reply = auth.ErrorMessage, action = "NONE" });

            if (req.Items.Count > 20 || req.Items.Any(x => x.SoLuong < 1 || x.SoLuong > 20))
                return BadRequest(new { success = false, reply = "Dạ, số lượng món trong combo chưa hợp lệ ạ." });

            var menu = await GetCachedMenuAsync();
            var pendingItems = new List<PendingOrderItem>();
            foreach (var requested in req.Items)
            {
                var product = menu.FirstOrDefault(x => x.MaSanPham == requested.MaSanPham && x.DangBan);
                if (product == null)
                    return BadRequest(new { success = false, reply = "Dạ, có món trong combo hiện không còn bán nên em chưa thêm combo ạ." });

                bool isFood = LaMonAn(product);
                string requestedSize = (requested.Size ?? "").Trim().ToUpperInvariant();
                bool hasExplicitSize = !isFood && !string.IsNullOrWhiteSpace(requestedSize);
                string size = isFood ? "" : (requestedSize is "S" or "M" or "L" ? requestedSize : GetDefaultSize(product));
                string note = isFood
                    ? (string.IsNullOrWhiteSpace(requested.GhiChu) ? "Phục vụ ngay" : requested.GhiChu.Trim())
                    : NormalizeDrinkNoteForProduct(product,
                        string.IsNullOrWhiteSpace(requested.GhiChu) ? BuildDefaultSuggestionNote(product) : requested.GhiChu);
                string? optionError = ValidateProductOptions(product, size, hasExplicitSize, false, false, note);
                if (optionError != null)
                    return BadRequest(new { success = false, reply = "Dạ, " + optionError });
                decimal actualPrice = product.DonGia + (!isFood ? GetSizeSurcharge(product.MaSanPham, size) : 0m);

                pendingItems.Add(new PendingOrderItem
                {
                    MaSanPham = product.MaSanPham,
                    TenSanPham = product.TenSanPham,
                    Size = size,
                    HasExplicitSize = hasExplicitSize,
                    SoLuong = requested.SoLuong,
                    DonGiaCoBan = product.DonGia,
                    DonGia = actualPrice,
                    CoTranChau = false,
                    HasExplicitTopping = false,
                    GhiChu = note
                });
            }

            var existingDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
            string mode = existingDraft == null ? "replace" : "append";
            var execution = await CapNhatDonNhapTheoCheDoAsync(req.MaBan, pendingItems, mode, existingDraft);
            var executionNode = JsonSerializer.SerializeToNode(execution.Result);
            bool success = executionNode?["success"]?.GetValue<bool>() ?? true;
            if (!success || execution.Action != "ORDER_CONFIRMATION_REQUIRED")
            {
                string failMessage = executionNode?["message"]?.GetValue<string>() ?? "Dạ, em chưa thêm được combo vào đơn nháp ạ.";
                return BadRequest(new { success = false, reply = NormalizeRobotAddress(failMessage), action = "NONE" });
            }

            var updatedDraft = await GetActivePendingOrderForTableAsync(req.MaBan);
            decimal total = updatedDraft?.TongTienDuKien ?? 0m;
            string amount = total.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
            string shortReply = $"Dạ, em đã thêm combo gồm {pendingItems.Sum(x => x.SoLuong)} phần vào đơn. Tổng tạm tính là {amount} đồng ạ.";
            return Ok(new
            {
                success = true,
                action = "ORDER_CONFIRMATION_REQUIRED",
                reply = shortReply,
                pendingOrder = BuildPendingOrderPayload(updatedDraft),
                suggestedItems = Array.Empty<object>()
            });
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
                string emptyReply = "Dạ chào anh chị! Anh chị muốn dùng đồ uống gì hôm nay để em tư vấn hoặc lên đơn ạ?";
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
            if (TryConsumePendingRecommendationAnswer(maBan, msg, out var resumedRecommendationMessage))
                msg = resumedRecommendationMessage;

            if (IsPaymentRequest(msg))
            {
                var paymentExec = await ToolYeuCauThanhToan(new JsonObject(), maBan);
                string paymentReply = BuildVoiceToolReply(paymentExec.Action, paymentExec.Result, tenBanHienThi);
                var currentDraft = await GetActivePendingOrderForTableAsync(maBan);
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", paymentReply);
                return Ok(new
                {
                    transcript = msg,
                    reply = paymentReply,
                    audioBase64 = await SynthesizeTtsBase64Async(paymentReply),
                    action = paymentExec.Action,
                    shouldListenNext = paymentExec.Action == "PAYMENT_CONFIRMATION_REQUIRED",
                    suggestedItems = Array.Empty<object>(),
                    pendingOrder = BuildPendingOrderPayload(currentDraft)
                });
            }

            if (IsOrderProgressLookup(msg))
            {
                var lookup = await ToolTraCuuThucDon(
                    new JsonObject { ["tu_khoa"] = msg },
                    maBan,
                    new List<SanPham>(),
                    new List<object>());
                string quickReply = BuildVoiceToolReply(lookup.Action, lookup.Result, tenBanHienThi);
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", quickReply);
                var draftForLookup = await GetActivePendingOrderForTableAsync(maBan);
                return Ok(new
                {
                    transcript = msg,
                    reply = quickReply,
                    audioBase64 = (string?)null,
                    action = lookup.Action,
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>(),
                    pendingOrder = BuildPendingOrderPayload(draftForLookup)
                });
            }

            var sanPhams = await GetCachedMenuAsync();
            var pendingDraft = await GetActivePendingOrderForTableAsync(maBan);

            if (IsSalesPopularityQuery(msg))
            {
                var salesCards = new List<object>();
                var salesResult = await ToolTraCuuDoPhoBienAsync(msg, maBan, sanPhams, salesCards);
                string salesReply = BuildLiveSuggestedItemsReply(salesCards, salesResult.Result);
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", salesReply);
                return Ok(new
                {
                    success = true,
                    transcript = msg,
                    reply = salesReply,
                    audioBase64 = await SynthesizeTtsBase64Async(salesReply),
                    action = salesResult.Action,
                    suggestedItems = salesCards,
                    toolResult = salesResult.Result,
                    pendingOrder = BuildPendingOrderPayload(pendingDraft)
                });
            }

            if (IsMenuBrowseRequest(msg))
            {
                const string menuReply = "Dạ, em đã mở thực đơn trên màn hình để anh chị xem các món đang bán ạ.";
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", menuReply);
                return Ok(new
                {
                    success = true,
                    transcript = msg,
                    reply = menuReply,
                    action = "OPEN_MENU",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>(),
                    pendingOrder = BuildPendingOrderPayload(pendingDraft)
                });
            }

            if (IsRecommendationRequest(msg) && ShouldAskRecommendationPreference(msg, maBan))
            {
                string preferenceReply = BuildPreferenceQuestion(msg, maBan);
                SetPendingRecommendationQuery(maBan, msg);
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", preferenceReply);
                return Ok(new
                {
                    transcript = msg,
                    reply = preferenceReply,
                    audioBase64 = await SynthesizeTtsBase64Async(preferenceReply),
                    action = "ASK_PREFERENCE",
                    shouldListenNext = true,
                    suggestedItems = Array.Empty<object>(),
                    pendingOrder = BuildPendingOrderPayload(pendingDraft)
                });
            }

            if (IsRecommendationRequest(msg))
            {
                var suggestionItems = new List<object>();
                decimal budget = ExtractBudgetFromText(msg);
                var suggestionArgs = new JsonObject
                {
                    ["tu_khoa"] = msg,
                    ["khau_vi"] = msg,
                    ["ngan_sach"] = budget
                };
                var suggestionResult = ToolGoiYMon(suggestionArgs, maBan, sanPhams, suggestionItems);
                string suggestionReply = BuildLiveSuggestedItemsReply(suggestionItems, suggestionResult.Result);
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", suggestionReply);
                return Ok(new
                {
                    transcript = msg,
                    reply = suggestionReply,
                    audioBase64 = await SynthesizeTtsBase64Async(suggestionReply),
                    action = suggestionItems.Count > 0 ? "SUGGEST_ITEMS" : "NONE",
                    shouldListenNext = false,
                    suggestedItems = suggestionItems,
                    comboOptions = ExtractComboOptionsNode(suggestionResult.Result),
                    pendingOrder = BuildPendingOrderPayload(pendingDraft)
                });
            }

            if (pendingDraft != null)
            {
                if (WasAwaitingAddonChoice(maBan) && IsAffirmativeSpeech(msg) && !IsExplicitOrderConfirmation(msg))
                {
                    const string askAddonNameReply = "Dạ, anh chị muốn thêm bánh hay topping nào ạ?";
                    AppendSessionTurn(maBan, "user", msg);
                    AppendSessionTurn(maBan, "assistant", askAddonNameReply);
                    return Ok(new { transcript = msg, reply = askAddonNameReply, audioBase64 = await SynthesizeTtsBase64Async(askAddonNameReply), action = "ASK_ADDON_DETAIL", shouldListenNext = true, suggestedItems = Array.Empty<object>(), pendingOrder = BuildPendingOrderPayload(pendingDraft) });
                }

                if (IsAffirmativeOrderConfirmation(maBan, msg))
                {
                    AppendSessionTurn(maBan, "user", msg);
                    return await ThucThiChotDonBanNhap(pendingDraft, sanPhams, msg);
                }
                if (IsNegativeConfirmationForPendingOrder(maBan, msg))
                {
                    AppendSessionTurn(maBan, "user", msg);
                    if (!await ClearPendingOrdersForTableAsync(maBan))
                    {
                        const string clearError = "Dạ, em chưa thể hủy đơn do lỗi lưu dữ liệu. Đơn nháp vẫn được giữ nguyên ạ.";
                        return Ok(new { transcript = msg, reply = clearError, audioBase64 = await SynthesizeTtsBase64Async(clearError), action = "NONE", shouldListenNext = true, pendingOrder = BuildPendingOrderPayload(pendingDraft) });
                    }
                    string cancelReply = "Dạ không sao ạ, em đã hủy đơn nháp vừa rồi. Anh chị muốn đổi sang món gì thì nói hoặc nhắn lại giúp em nhé!";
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

            if (pendingDraft != null && IsNegativeSpeech(msg) && !IsNegativeConfirmationForPendingOrder(maBan, msg))
            {
                const string keepDraftReply = "Dạ, em giữ nguyên đơn và không thêm món kèm. Anh chị kiểm tra lại, nếu đúng thì nói chốt đơn giúp em ạ.";
                AppendSessionTurn(maBan, "user", msg);
                AppendSessionTurn(maBan, "assistant", keepDraftReply);
                return Ok(new
                {
                    transcript = msg,
                    reply = keepDraftReply,
                    audioBase64 = await SynthesizeTtsBase64Async(keepDraftReply),
                    action = "NONE",
                    shouldListenNext = true,
                    suggestedItems = Array.Empty<object>(),
                    pendingOrder = BuildPendingOrderPayload(pendingDraft)
                });
            }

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
                if (extractedItems.Count > 0 && IsExplicitOrderIntent(normMsg))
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
                        string? optionError = ValidateProductOptions(sp, size, item.HasExplicitSize, hasPearl, item.HasExplicitTopping, item.GhiChu);
                        if (optionError != null)
                        {
                            await transaction.RollbackAsync();
                            return BadRequest(new { success = false, reply = "Dạ, " + optionError + " Đơn nháp vẫn được giữ nguyên ạ.", action = "NONE", pendingOrder = BuildPendingOrderPayload(currentDraft) });
                        }
                        decimal donGia = sp.DonGia + (!isFood ? GetSizeSurcharge(sp.MaSanPham, size) : 0m)
                            + (hasPearl ? GetPearlSurcharge(sp.MaSanPham) : 0m);

                        string note = isFood
                            ? (string.IsNullOrWhiteSpace(item.GhiChu) ? "Phục vụ ngay" : item.GhiChu.Trim())
                            : (item.GhiChu ?? "Đường thường, Đá thường").Trim();
                        note = Regex.Replace(note, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                        note = NormalizeDrinkNoteForProduct(sp, note);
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
                    if (ban.TrangThai == "Trong" ||
                        string.Equals(ban.TrangThai, "ChoThanhToan", StringComparison.OrdinalIgnoreCase))
                    {
                        // Hóa đơn thay đổi sau yêu cầu thanh toán cũ: thu ngân cần nhận tổng tiền mới.
                        ban.TrangThai = "DangSuDung";
                    }

                    // Xóa mọi bản ghi RobotDraft của bàn trong CÙNG giao dịch chốt hóa đơn.
                    // Nếu chỉ xóa cache RAM, GetActivePendingOrderForTableAsync sẽ đọc lại bản nháp cũ từ DB.
                    var persistedDrafts = await _context.YeuCauHoTros
                        .Where(x => x.MaBan == currentDraft.MaBan && x.LoaiYeuCau == "RobotDraft")
                        .ToListAsync();
                    if (persistedDrafts.Count > 0)
                        _context.YeuCauHoTros.RemoveRange(persistedDrafts);

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    // Dọn toàn bộ cache nháp của bàn sau khi giao dịch đã commit thành công.
                    foreach (var cachedToken in PendingRobotOrders
                        .Where(x => x.Value.MaBan == currentDraft.MaBan)
                        .Select(x => x.Key)
                        .ToList())
                    {
                        PendingRobotOrders.TryRemove(cachedToken, out _);
                    }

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
                action = "NONE",
                shouldListenNext = true,
                suggestedItems = Array.Empty<object>()
            });
        }

        private async Task<(bool Success, int StatusCode, string Body)> PostGeminiVoiceRequestAsync(
            string model,
            string apiKey,
            JsonObject payload)
        {
            string endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            return (response.IsSuccessStatusCode, (int)response.StatusCode, body);
        }

        private static string ReadGeminiErrorMessage(string body)
        {
            try
            {
                var root = JsonNode.Parse(body);
                return (root?["error"]?["message"]?.GetValue<string>() ?? string.Empty).Trim();
            }
            catch
            {
                return string.Empty;
            }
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
                    success = false,
                    errorCode = "API_KEY_MISSING",
                    transcript = "",
                    reply = "Hệ thống chưa được cấu hình Gemini API Key. Nhân viên cần kiểm tra cấu hình trên máy chủ nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var voiceRequestTimer = System.Diagnostics.Stopwatch.StartNew();
            int uploadedAudioBytes = 0;
            try
            {
                byte[] audioBytes;
                await using (var ms = new MemoryStream())
                {
                    await audio.CopyToAsync(ms);
                    audioBytes = ms.ToArray();
                    uploadedAudioBytes = audioBytes.Length;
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
                    $"{s.MaSanPham}|{s.TenSanPham}|{s.DanhMuc?.TenDanhMuc}|{(LaMonAn(s) ? "Food" : "Drink")}|{GetSuggestedUnitPrice(s):0}"));

                string singleStepPrompt = $@"Bạn là Bé Phin AI – nhân viên Barista ảo thông minh, bán hàng tinh tế tại {tenBan} (CoffeeHub). Luôn xưng em, gọi khách là anh chị; không xưng mình/bạn.
Nghe file âm thanh của khách kết hợp NGỮ CẢNH PHIÊN BÀN và THỰC ĐƠN để trả về DUY NHẤT 1 JSON hợp lệ (không markdown):
{{
  ""transcript"": ""câu khách vừa nói bằng tiếng Việt"",
  ""tool"": ""tra_cuu_thuc_don | goi_y_mon | them_mon_vao_ban | sua_mon_da_dat | goi_nhan_vien | yeu_cau_thanh_toan | confirm_yes | confirm_no | chat"",
  ""draft_mode"": ""replace | append | update | split_size | remove"",
  ""items"": [
    {{
      ""ma_san_pham"": 0,
      ""so_luong"": 1,
      ""size"": ""M"",
      ""ghi_chu"": """"
    }}
  ],
  ""ten_mon"": """",
  ""size_moi"": """",
  ""ghi_chu_moi"": """",
  ""tu_khoa"": """",
  ""ngan_sach"": 0,
  ""khau_vi"": """",
  ""noi_dung"": """",
  ""suggested_ids"": [123, 456],
  ""reply"": ""một câu ngắn đúng trọng tâm; không đọc lại toàn bộ đơn trừ khi khách yêu cầu""
}}

NGỮ CẢNH PHIÊN BÀN HIỆN TẠI:
{sessionContext}

CÁC QUY TẮC PHÂN LOẠI YÊU CẦU:
1. `confirm_yes`: Khi ĐƠN NHÁP đang có món và khách đồng ý xác nhận (đúng, vâng, ok, “ok chốt”, “oke chốt”, chốt, gửi đi, chuẩn...).
2. `confirm_no`: Chỉ khi khách nói rõ hủy đơn hoặc phủ định ngay sau câu hỏi xác nhận đơn. Nếu khách nói “không” để từ chối bánh/topping, giữ nguyên đơn.
3. `them_mon_vao_ban`: Khi khách đặt món mới, gọi thêm món, chọn từ danh sách vừa gợi ý (VD: 'cho mình ly thứ 2', 'lấy món đầu tiên'), hoặc chỉnh sửa đơn nháp (VD: 'thêm 1 bánh sừng bò' -> draft_mode='append'; 'đổi bạc xỉu sang size L ít đá' -> draft_mode='update'; 'hai cà phê đổi thành một size M và một size L' -> draft_mode='split_size'; 'bỏ trà đào đi' -> draft_mode='remove'; gọi mới hoàn toàn -> draft_mode='replace'). Nếu đang có đơn nháp và khách yêu cầu đổi size, chia size, số lượng, topping, ghi chú, thêm hoặc bỏ món thì BẮT BUỘC gọi `them_mon_vao_ban`, không được chọn `chat`. Khi split_size, các dòng mới phải cùng ma_san_pham và tổng số lượng không đổi; không coi size là tên sản phẩm. Chỉ được nói đã cập nhật sau khi công cụ trả kết quả thành công. Không bịa món ngoài thực đơn.
4. `sua_mon_da_dat`: Khi ĐƠN NHÁP đang TRỐNG nhưng khách yêu cầu đổi size (S, M, L) hoặc đường/đá của món ĐÃ ĐẶT xuống quầy (VD: 'đổi sang size L cho tôi', 'đổi trà đào sang size L'). Điền `ten_mon` (nếu có), `size_moi` (S/M/L), `ghi_chu_moi` (nếu có).
5. `goi_y_mon`: Khi khách hỏi gợi ý theo ngân sách, khẩu vị hoặc combo cho nhóm. Điền ngan_sach là ngân sách TỔNG cho cả nhóm, so_nguoi là số người nếu khách nêu (hỗ trợ 1-10 và khoảng như 4-5 người), khau_vi theo yêu cầu. Với combo nhóm, backend bắt buộc ghép tối thiểu một đồ uống cho mỗi người; bánh/đồ ăn chỉ là món dùng chung nếu còn ngân sách. Nếu khách nói khoảng 4-5 người, tạo phương án cho cả nhóm 4 và nhóm 5 khi ngân sách đáp ứng; không tự đổi thành combo 2 người. Không đủ ngân sách thì nói rõ mức tối thiểu, không trả các món lẻ như combo. Backend sẽ kiểm tra lại số người trong transcript.
6. `tra_cuu_thuc_don`: Khi khách hỏi giá món, tình trạng đang bán, so sánh món, tiến độ đơn hàng đã đặt tại bàn ('đơn xong chưa', 'pha tới đâu rồi') HOẶC hỏi bestseller / món bán chạy / khách thường gọi món nào nhất. Với câu hỏi độ phổ biến, backend sẽ thống kê từ hóa đơn đã xác nhận và trả thẻ sản phẩm; tuyệt đối không tự đoán.
7. `goi_nhan_vien`: Khi khách gọi phục vụ, xin thêm nước lọc, khăn giấy, thìa dĩa.

QUY TẮC ĐỒNG BỘ GỢI Ý VỚI THỰC ĐƠN:
- Nếu `tool` là `goi_y_mon` hoặc khách đang tra cứu/gợi ý các món trong thực đơn (không phải hỏi tiến độ đơn), hãy chọn từ 1 đến 3 `MaSanPham` CÓ THẬT trong THỰC ĐƠN và điền vào `suggested_ids` dưới dạng mảng số nguyên.
- `reply` chỉ được nhắc đến đúng tên các món có trong `suggested_ids`; không tự nghĩ tên món, không nêu món khác.
- Nếu khách hỏi tiến độ đơn hàng thì `suggested_ids` phải là [] vì không gợi ý món.
- Nếu không có món phù hợp hoặc không chắc mã sản phẩm, trả `suggested_ids`: [] và không tự bịa món.
8. `yeu_cau_thanh_toan`: Khi khách yêu cầu tính tiền / thanh toán.
9. Nếu âm thanh không có tiếng người nói rõ: transcript="""", tool=""chat"".

THỰC ĐƠN (giá theo size mặc định):
{menuCompact}
TÙY CHỌN ĐƯỢC PHÉP THEO TỪNG SẢN PHẨM:
{BuildProductOptionsContext(sanPhams)}";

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

                var geminiResponse = await PostGeminiVoiceRequestAsync(model, apiKey, payload);
                _logger.LogInformation(
                    "Gemini WAV request completed. Table={MaBan}; Model={Model}; HttpStatus={HttpStatus}; AudioBytes={AudioBytes}; ElapsedMs={ElapsedMs}",
                    resolvedMaBan, model, geminiResponse.StatusCode, uploadedAudioBytes, voiceRequestTimer.ElapsedMilliseconds);
                string rawBody = geminiResponse.Body;

                if (!geminiResponse.Success)
                {
                    string upstreamMessage = ReadGeminiErrorMessage(rawBody);
                    bool isInvalidKeyError = upstreamMessage.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase) ||
                        upstreamMessage.Contains("API key not valid", StringComparison.OrdinalIgnoreCase);
                   bool isRetryableOrModelError =
    geminiResponse.StatusCode == 404 ||
    geminiResponse.StatusCode == 503 ||
    geminiResponse.StatusCode == 429 ||
    geminiResponse.StatusCode == 500 ||
    (geminiResponse.StatusCode == 400 && !isInvalidKeyError &&
     !upstreamMessage.Contains("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase));

                    if (isRetryableOrModelError && !string.Equals(model, "gemini-3.8-flash", StringComparison.OrdinalIgnoreCase))
{
    _logger.LogWarning("Gemini voice model {Model} failed with HTTP {Status}. Retrying once with gemini-3.8-flash.",
        model, geminiResponse.StatusCode);
    var fallbackResponse = await PostGeminiVoiceRequestAsync("gemini-3.8-flash", apiKey, payload);
    
    if (fallbackResponse.Success)
    {
        model = "gemini-3.8-flash";
        geminiResponse = fallbackResponse;
        rawBody = fallbackResponse.Body;
        _logger.LogInformation("Gemini voice fallback succeeded with gemini-3.8-flash.");
    }
    else
    {
        geminiResponse = fallbackResponse;
        rawBody = fallbackResponse.Body;
        upstreamMessage = ReadGeminiErrorMessage(rawBody);
    }
}
                }

                if (!geminiResponse.Success)
                {
                    int statusCode = geminiResponse.StatusCode;
                    string logBody = rawBody.Length > 2500 ? rawBody.Substring(0, 2500) : rawBody;
                    string logId = Guid.NewGuid().ToString("N").Substring(0, 8);
                    _logger.LogError(
                        "Gemini voice request failed. RequestId={RequestId}; HTTP={Status}; Model={Model}; UpstreamMessage={Message}; Body={Body}",
                        logId, statusCode, model, ReadGeminiErrorMessage(rawBody), logBody);

                    string upstreamError = ReadGeminiErrorMessage(rawBody);
                    bool invalidApiKey = upstreamError.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase) ||
                        upstreamError.Contains("API key not valid", StringComparison.OrdinalIgnoreCase);
                    bool permissionDenied = statusCode == 401 || statusCode == 403 ||
                        upstreamError.Contains("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase);

                    string errorCode;
                    string errReply;
                    if (invalidApiKey)
                    {
                        errorCode = "API_KEY_INVALID";
                        errReply = "Dạ khóa kết nối Gemini trên máy chủ chưa hợp lệ. Bạn vui lòng báo nhân viên kiểm tra cấu hình trợ lý nhé!";
                    }
                    else if (permissionDenied)
                    {
                        errorCode = "API_PERMISSION_DENIED";
                        errReply = "Dạ khóa Gemini chưa có quyền sử dụng dịch vụ. Bạn vui lòng báo nhân viên hỗ trợ nhé!";
                    }
                    else if (statusCode == 429)
                    {
                        errorCode = "GEMINI_QUOTA_EXCEEDED";
                        errReply = "Dạ trợ lý đang chạm giới hạn lượt xử lý. Bạn đợi một chút rồi nói lại giúp mình nhé!";
                    }
                    else if (statusCode == 404)
                    {
                        errorCode = "GEMINI_MODEL_NOT_FOUND";
                        errReply = "Dạ mô hình trợ lý chưa khả dụng. Nhân viên cần kiểm tra cấu hình model Gemini nhé!";
                    }
                    else if (statusCode == 400)
                    {
                        errorCode = "GEMINI_BAD_REQUEST";
                        errReply = "Dạ Gemini chưa chấp nhận dữ liệu âm thanh vừa gửi. Bạn thử nói một câu ngắn hơn giúp mình nhé!";
                    }
                    else
                    {
                        errorCode = "GEMINI_UPSTREAM_ERROR";
                        errReply = "Dạ dịch vụ trợ lý AI đang tạm thời gặp sự cố. Bạn thử lại sau một chút nhé!";
                    }

                    return Ok(new
                    {
                        success = false,
                        errorCode,
                        requestId = logId,
                        upstreamStatus = statusCode,
                        model,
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
                if (TryConsumePendingRecommendationAnswer(resolvedMaBan, transcript, out var resumedRecommendationTranscript))
                    transcript = resumedRecommendationTranscript;
                string toolName = (ai?["tool"]?.GetValue<string>() ?? "chat").Trim().ToLowerInvariant();
                string draftMode = (ai?["draft_mode"]?.GetValue<string>() ?? "replace").Trim().ToLowerInvariant();
                string reply = NormalizeRobotAddress(Regex.Replace((ai?["reply"]?.GetValue<string>() ?? "").Trim(), @"[*#_`]", ""));
                string normalizedTranscript = NormalizeProductText(transcript);
                if (IsSalesPopularityQuery(transcript))
                {
                    var salesCards = new List<object>();
                    var salesResult = await ToolTraCuuDoPhoBienAsync(transcript, resolvedMaBan, sanPhams, salesCards);
                    string salesReply = BuildLiveSuggestedItemsReply(salesCards, salesResult.Result);
                    AppendSessionTurn(resolvedMaBan, "user", transcript);
                    AppendSessionTurn(resolvedMaBan, "assistant", salesReply);
                    var salesDraft = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                    return Ok(new
                    {
                        success = true,
                        transcript,
                        reply = salesReply,
                        audioBase64 = await SynthesizeTtsBase64Async(salesReply),
                        action = salesResult.Action,
                        suggestedItems = salesCards,
                        toolResult = salesResult.Result,
                        pendingOrder = BuildPendingOrderPayload(salesDraft)
                    });
                }
                if (IsRecommendationRequest(transcript) && ShouldAskRecommendationPreference(transcript, resolvedMaBan))
                {
                    string preferenceReply = BuildPreferenceQuestion(transcript, resolvedMaBan);
                    SetPendingRecommendationQuery(resolvedMaBan, transcript);
                    AppendSessionTurn(resolvedMaBan, "user", transcript);
                    AppendSessionTurn(resolvedMaBan, "assistant", preferenceReply);
                    return Ok(new { transcript, reply = preferenceReply, audioBase64 = await SynthesizeTtsBase64Async(preferenceReply), action = "ASK_PREFERENCE", shouldListenNext = true, suggestedItems = Array.Empty<object>(), pendingOrder = BuildPendingOrderPayload(existingDraft) });
                }
                if (IsPaymentRequest(transcript)) toolName = "yeu_cau_thanh_toan";
                else if (IsRecommendationRequest(transcript)) toolName = "goi_y_mon";

                if (existingDraft != null && IsLikelyDraftChangeRequest(normalizedTranscript) &&
                    toolName != "confirm_yes" && toolName != "confirm_no" &&
                    toolName != "goi_nhan_vien" && toolName != "yeu_cau_thanh_toan")
                {
                    bool isProductReplacement = TryParseMenuReplacement(transcript, out string replacementSource, out string replacementTarget) &&
                        !Regex.IsMatch(NormalizeProductText(replacementTarget), @"^(?:size\s*[sml]|co\s*(?:nho|vua|lon)|ly\s*(?:nho|vua|lon))$");
                    if (isProductReplacement)
                    {
                        // Giữ đúng nguồn/đích của câu đổi sản phẩm; ToolSuaMonDaDat sẽ thay
                        // món cũ trong đơn nháp và chuẩn hóa lại ghi chú đá/nóng/lạnh.
                        toolName = "sua_mon_da_dat";
                        ai!["ten_mon"] = replacementSource;
                        ai["ten_mon_moi"] = replacementTarget;
                    }
                    else
                    {
                        // Đổi size, thêm/bớt số lượng và chia size vẫn cập nhật đơn nháp,
                        // không được gọi luồng tìm sản phẩm thay thế.
                        toolName = "them_mon_vao_ban";
                        draftMode = InferDraftEditMode(normalizedTranscript);
                    }
                    _logger.LogInformation("Ép voice intent thành sửa đơn nháp. Table={MaBan}; Tool={Tool}; Mode={Mode}; Transcript={Transcript}",
                        resolvedMaBan, toolName, draftMode, transcript);
                }

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    string unclearReply = existingDraft != null
                        ? "Dạ em chưa nghe rõ câu trả lời. Nếu đúng đơn vừa rồi, anh chị nói Đúng giúp em ạ."
                        : "Dạ em chưa nghe rõ lời anh chị. Anh chị nói gần micro hơn và thử lại giúp em ạ.";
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

                if (IsMenuBrowseRequest(transcript))
                {
                    const string menuReply = "Dạ, em đã mở thực đơn trên màn hình để anh chị xem các món đang bán ạ.";
                    AppendSessionTurn(resolvedMaBan, "user", transcript);
                    AppendSessionTurn(resolvedMaBan, "assistant", menuReply);
                    return Ok(new
                    {
                        success = true,
                        transcript,
                        reply = menuReply,
                        audioBase64 = await SynthesizeTtsBase64Async(menuReply),
                        action = "OPEN_MENU",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = BuildPendingOrderPayload(existingDraft)
                    });
                }

                // Tra cứu hóa đơn/đơn hiện tại được ưu tiên bằng luật xác định, không để
                // Gemini phân loại nhầm thành tìm món hoặc gợi ý thực đơn.
                if (IsOrderProgressLookup(transcript))
                {
                    var lookupExec = await ToolTraCuuThucDon(
                        new JsonObject { ["tu_khoa"] = transcript },
                        resolvedMaBan,
                        new List<SanPham>(),
                        new List<object>());
                    string lookupReply = BuildVoiceToolReply(lookupExec.Action, lookupExec.Result, tenBan);
                    var latestDraft = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                    AppendSessionTurn(resolvedMaBan, "user", transcript);
                    AppendSessionTurn(resolvedMaBan, "assistant", lookupReply);
                    return Ok(new
                    {
                        transcript,
                        reply = lookupReply,
                        audioBase64 = await SynthesizeTtsBase64Async(lookupReply),
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = BuildPendingOrderPayload(latestDraft)
                    });
                }

                // Ưu tiên xử lý gọi món theo thực đơn khi transcript đã có món khớp và
                // khách dùng câu lệnh đặt món rõ ràng. Không phụ thuộc hoàn toàn vào nhãn
                // tool do mô hình trả về (đôi khi mô hình trả chat dù khách đang gọi món).
                var deterministicOrderItems = ExtractOrderedItems(transcript, sanPhams);
                bool isExplicitEditOfExistingDraft = existingDraft != null &&
                    Regex.IsMatch(normalizedTranscript, @"\b(doi|sua|thay|chuyen|bo|xoa|huy)\b");
                if (deterministicOrderItems.Count > 0 && IsExplicitOrderIntent(normalizedTranscript) &&
                    !isExplicitEditOfExistingDraft &&
                    (toolName == "them_mon_vao_ban" || toolName == "chat" || toolName == "goi_y_mon" || toolName == "tra_cuu_thuc_don"))
                {
                    AppendSessionTurn(resolvedMaBan, "user", transcript);
                    string deterministicMode = existingDraft == null ? "replace" : "append";
                    var deterministicExec = await CapNhatDonNhapTheoCheDoAsync(
                        resolvedMaBan, deterministicOrderItems, deterministicMode, existingDraft);
                    string deterministicReply = BuildVoiceToolReply(deterministicExec.Action, deterministicExec.Result, tenBan,
                        includeOrderUpsell: ShouldIncludeOrderUpsell(deterministicMode, existingDraft, deterministicOrderItems));
                    AppendSessionTurn(resolvedMaBan, "assistant", deterministicReply);
                    JsonNode? deterministicPending = deterministicExec.Action == "ORDER_CONFIRMATION_REQUIRED"
                        ? JsonNode.Parse(JsonSerializer.Serialize(deterministicExec.Result))
                        : null;
                    return Ok(new
                    {
                        transcript,
                        reply = deterministicReply,
                        audioBase64 = await SynthesizeTtsBase64Async(deterministicReply),
                        action = deterministicExec.Action,
                        shouldListenNext = deterministicExec.Action == "ORDER_CONFIRMATION_REQUIRED",
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = deterministicPending
                    });
                }

                AppendSessionTurn(resolvedMaBan, "user", transcript);

                string inferredDraftMode = InferDraftEditMode(normalizedTranscript);
                if (toolName == "sua_mon_da_dat" ||
                    (existingDraft == null && IsLikelyDraftChangeRequest(normalizedTranscript) && inferredDraftMode == "update"))
                {
                    string tenMon = ai?["ten_mon"]?.GetValue<string>() ?? "";
                    string sizeMoi = ai?["size_moi"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(sizeMoi) && TryGetExplicitSizeFromTranscript(normalizedTranscript, out string spokenSz))
                    {
                        sizeMoi = spokenSz;
                    }
                    string ghiChuMoi = ai?["ghi_chu_moi"]?.GetValue<string>() ?? "";

                    var updateArgs = new JsonObject
                    {
                        ["ten_mon"] = tenMon,
                        ["size_moi"] = sizeMoi,
                        ["ghi_chu_moi"] = ghiChuMoi
                    };
                    var updateExec = await ToolSuaMonDaDat(updateArgs, resolvedMaBan);
                    string updateReply = BuildVoiceToolReply(updateExec.Action, updateExec.Result, tenBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", updateReply);

                    return Ok(new
                    {
                        transcript = transcript,
                        reply = updateReply,
                        audioBase64 = await SynthesizeTtsBase64Async(updateReply),
                        action = updateExec.Action,
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (existingDraft == null && IsLikelyDraftChangeRequest(normalizedTranscript) && inferredDraftMode == "remove")
                {
                    string noDraftRemoveReply = "Dạ hiện tại em không tìm thấy đơn nháp đang chờ xác nhận. Món đã gửi xuống quầy rồi nên nếu cần hủy món, anh chị vui lòng gọi nhân viên hỗ trợ giúp em nhé!";
                    AppendSessionTurn(resolvedMaBan, "assistant", noDraftRemoveReply);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = noDraftRemoveReply,
                        audioBase64 = await SynthesizeTtsBase64Async(noDraftRemoveReply),
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (existingDraft != null && WasAwaitingAddonChoice(resolvedMaBan) && IsAffirmativeSpeech(transcript) && !IsExplicitOrderConfirmation(transcript))
                {
                    const string askAddonNameReply = "Dạ, anh chị muốn thêm bánh hay topping nào ạ?";
                    AppendSessionTurn(resolvedMaBan, "assistant", askAddonNameReply);
                    return Ok(new { transcript, reply = askAddonNameReply, audioBase64 = await SynthesizeTtsBase64Async(askAddonNameReply), action = "ASK_ADDON_DETAIL", shouldListenNext = true, pendingOrder = BuildPendingOrderPayload(existingDraft), suggestedItems = Array.Empty<object>() });
                }

                if (existingDraft != null && (IsAffirmativeOrderConfirmation(resolvedMaBan, transcript) ||
                    (toolName == "confirm_yes" && (IsExplicitOrderConfirmation(transcript) || WasAwaitingOrderConfirmation(resolvedMaBan)))))
                {
                    return await ThucThiChotDonBanNhap(existingDraft, sanPhams, transcript);
                }

                if (existingDraft != null && IsNegativeConfirmationForPendingOrder(resolvedMaBan, transcript))
                {
                    if (!await ClearPendingOrdersForTableAsync(resolvedMaBan))
                    {
                        string keepReply = "Dạ, em chưa thể hủy đơn do lỗi lưu dữ liệu. Đơn nháp vẫn được giữ nguyên ạ.";
                        AppendSessionTurn(resolvedMaBan, "assistant", keepReply);
                        return Ok(new { transcript, reply = keepReply, audioBase64 = await SynthesizeTtsBase64Async(keepReply), action = "NONE", shouldListenNext = true, pendingOrder = BuildPendingOrderPayload(existingDraft) });
                    }
                    string cancelReply = "Dạ không sao ạ, em đã hủy đơn nháp vừa rồi. Anh chị muốn gọi món gì thì nói lại giúp em nhé!";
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

                if (existingDraft != null && IsNegativeSpeech(transcript) && !IsNegativeConfirmationForPendingOrder(resolvedMaBan, transcript))
                {
                    const string keepDraftReply = "Dạ, em giữ nguyên đơn và không thêm món kèm. Anh chị kiểm tra lại, nếu đúng thì nói chốt đơn giúp em ạ.";
                    AppendSessionTurn(resolvedMaBan, "assistant", keepDraftReply);
                    return Ok(new { transcript, reply = keepDraftReply, audioBase64 = await SynthesizeTtsBase64Async(keepDraftReply), action = "NONE", shouldListenNext = true, pendingOrder = BuildPendingOrderPayload(existingDraft), suggestedItems = Array.Empty<object>() });
                }

                if (toolName == "confirm_no" && !IsNegativeConfirmationForPendingOrder(resolvedMaBan, transcript))
                    toolName = "chat";

                if (toolName == "them_mon_vao_ban")
                {
                    var parsedItems = ParseAiOrderItems(ai?["items"]?.AsArray(), sanPhams);
                    if (parsedItems.Count == 0)
                        parsedItems = ExtractOrderedItems(transcript, sanPhams);

                    if (draftMode == "split_size" && existingDraft != null)
                    {
                        if (!TryBuildSizeDistributionUpdates(transcript, existingDraft, out var splitItems, out var splitError))
                        {
                            string splitReply = "Dạ, " + splitError;
                            AppendSessionTurn(resolvedMaBan, "assistant", splitReply);
                            return Ok(new
                            {
                                transcript,
                                reply = splitReply,
                                audioBase64 = await SynthesizeTtsBase64Async(splitReply),
                                action = "NONE",
                                shouldListenNext = true,
                                suggestedItems = Array.Empty<object>(),
                                pendingOrder = BuildPendingOrderPayload(existingDraft)
                            });
                        }
                        parsedItems = splitItems;
                    }

                    if (draftMode == "remove" && parsedItems.Count > 0)
                    {
                        bool hasSpokenRemoveSize = TryGetExplicitSizeFromTranscript(normalizedTranscript, out string removeSize);
                        if (existingDraft != null)
                        {
                            var matchedDraftRows = existingDraft.Items
                                .Where(item => DraftItemMatchesTranscript(item, normalizedTranscript))
                                .GroupBy(item => item.MaSanPham)
                                .Select(group => group.First())
                                .ToList();

                            if (matchedDraftRows.Count == 1)
                            {
                                var targetDraftItem = matchedDraftRows[0];
                                var targetProduct = sanPhams.FirstOrDefault(x => x.MaSanPham == targetDraftItem.MaSanPham);
                                bool isFood = targetProduct != null && LaMonAn(targetProduct);
                                if (!isFood && !hasSpokenRemoveSize)
                                {
                                    var availableSizes = existingDraft.Items
                                        .Where(x => x.MaSanPham == targetDraftItem.MaSanPham)
                                        .Select(GetPendingItemSize)
                                        .Where(x => !string.IsNullOrWhiteSpace(x))
                                        .Distinct(StringComparer.OrdinalIgnoreCase)
                                        .ToList();
                                    if (availableSizes.Count > 1)
                                    {
                                        string askSizeReply = $"Dạ, {targetDraftItem.TenSanPham} đang có nhiều size. Anh chị muốn bớt size nào ạ?";
                                        AppendSessionTurn(resolvedMaBan, "assistant", askSizeReply);
                                        return Ok(new
                                        {
                                            transcript,
                                            reply = askSizeReply,
                                            audioBase64 = await SynthesizeTtsBase64Async(askSizeReply),
                                            action = "NONE",
                                            shouldListenNext = true,
                                            suggestedItems = Array.Empty<object>(),
                                            pendingOrder = BuildPendingOrderPayload(existingDraft)
                                        });
                                    }
                                }

                                var parsedQuantity = parsedItems.FirstOrDefault()?.SoLuong ?? 1;
                                parsedItems.Clear();
                                parsedItems.Add(new PendingOrderItem
                                {
                                    MaSanPham = targetDraftItem.MaSanPham,
                                    TenSanPham = targetDraftItem.TenSanPham,
                                    Size = !isFood && hasSpokenRemoveSize ? removeSize : GetPendingItemSize(targetDraftItem),
                                    HasExplicitSize = !isFood && hasSpokenRemoveSize,
                                    SoLuong = Math.Clamp(parsedQuantity, 1, 20),
                                    DonGiaCoBan = targetDraftItem.DonGiaCoBan,
                                    DonGia = targetDraftItem.DonGia,
                                    CoTranChau = targetDraftItem.CoTranChau,
                                    GhiChu = targetDraftItem.GhiChu
                                });
                            }
                        }

                        foreach (var removeItem in parsedItems)
                        {
                            var matchedProduct = sanPhams.FirstOrDefault(x => x.MaSanPham == removeItem.MaSanPham);
                            bool isFood = matchedProduct != null && LaMonAn(matchedProduct);
                            removeItem.HasExplicitSize = !isFood && hasSpokenRemoveSize;
                            if (!isFood && hasSpokenRemoveSize) removeItem.Size = removeSize;
                        }
                    }

                    // Nếu khách chỉ đổi size một món đang có, xác định trực tiếp từ đơn nháp
                    // thay vì phụ thuộc Gemini có trả đúng ma_san_pham hay không.
                    if (draftMode == "update" && existingDraft != null &&
                        TryGetExplicitSizeFromTranscript(normalizedTranscript, out string directSize))
                    {
                        var matchedDraftRows = existingDraft.Items
                            .Where(item => DraftItemMatchesTranscript(item, normalizedTranscript))
                            .GroupBy(item => item.MaSanPham)
                            .Select(group => group.First())
                            .ToList();
                        if (matchedDraftRows.Count == 1)
                        {
                            var targetDraftItem = matchedDraftRows[0];
                            var targetProduct = sanPhams.FirstOrDefault(x => x.MaSanPham == targetDraftItem.MaSanPham);
                            if (targetProduct != null && !LaMonAn(targetProduct))
                            {
                                string note = Regex.Replace(targetDraftItem.GhiChu ?? "", @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                                parsedItems.Clear();
                                parsedItems.Add(new PendingOrderItem
                                {
                                    MaSanPham = targetDraftItem.MaSanPham,
                                    TenSanPham = targetDraftItem.TenSanPham,
                                    Size = directSize,
                                    HasExplicitSize = true,
                                    SoLuong = existingDraft.Items.Where(x => x.MaSanPham == targetDraftItem.MaSanPham).Sum(x => x.SoLuong),
                                    DonGiaCoBan = targetDraftItem.DonGiaCoBan,
                                    DonGia = targetProduct.DonGia + GetSizeSurcharge(targetProduct.MaSanPham, directSize) + (targetDraftItem.CoTranChau ? GetPearlSurcharge(targetProduct.MaSanPham) : 0m),
                                    CoTranChau = targetDraftItem.CoTranChau,
                                    HasExplicitTopping = false,
                                    GhiChu = note
                                });
                            }
                        }
                    }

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
                                .Where(x => DraftItemMatchesTranscript(x, normalizedTranscript))
                                .GroupBy(x => x.MaSanPham)
                                .Select(g => g.First())
                                .ToList();

                            PendingOrderItem? targetDraftItem = mentionedDraftItems.Count == 1
                                ? mentionedDraftItems[0]
                                : (!transcriptMentionsMenuProduct && existingDraft.Items.Count == 1
                                    ? existingDraft.Items[0]
                                    : null);

                            if (targetDraftItem == null && !transcriptMentionsMenuProduct && existingDraft.Items.Count > 1)
                            {
                                parsedItems.Clear();
                            }
                            else if (targetDraftItem != null && !parsedItems.Any(x => x.MaSanPham == targetDraftItem.MaSanPham))
                            {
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
                        string draftReply = BuildVoiceToolReply(draftExec.Action, draftExec.Result, tenBan,
                            includeOrderUpsell: ShouldIncludeOrderUpsell(draftMode, existingDraft, parsedItems));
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

                    string fallbackAsk;
                    if (existingDraft == null)
                    {
                        fallbackAsk = "Dạ hiện tại mình không tìm thấy đơn nháp đang chờ xác nhận ở bàn này. Bạn muốn gọi thêm món mới hay nhờ nhân viên hỗ trợ đổi món?";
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

                if (toolName == "goi_y_mon")
                {
                    var suggestionCards = new List<object>();
                    decimal extractedBudget = ExtractBudgetFromText(transcript);
                    if (extractedBudget <= 0m) extractedBudget = ai?["ngan_sach"]?.GetValue<decimal>() ?? 0m;
                    string liveTaste = ai?["khau_vi"]?.GetValue<string>() ?? string.Empty;
                    var suggestionArgs = new JsonObject
                    {
                        ["tu_khoa"] = transcript,
                        ["khau_vi"] = string.IsNullOrWhiteSpace(liveTaste) ? transcript : liveTaste,
                        ["ngan_sach"] = extractedBudget
                    };
                    var suggestionExec = ToolGoiYMon(suggestionArgs, resolvedMaBan, sanPhams, suggestionCards);
                    string suggestionReply = BuildLiveSuggestedItemsReply(suggestionCards, suggestionExec.Result);
                    var currentDraftForSuggestions = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", suggestionReply);
                    return Ok(new
                    {
                        transcript,
                        reply = suggestionReply,
                        audioBase64 = await SynthesizeTtsBase64Async(suggestionReply),
                        action = suggestionCards.Count > 0 ? "SUGGEST_ITEMS" : "NONE",
                        shouldListenNext = false,
                        suggestedItems = suggestionCards,
                        comboOptions = ExtractComboOptionsNode(suggestionExec.Result),
                        pendingOrder = BuildPendingOrderPayload(currentDraftForSuggestions)
                    });
                }

                if (toolName == "tra_cuu_thuc_don")
                {
                    var suggested = new List<object>();
                    string tuKhoa = !string.IsNullOrWhiteSpace(transcript)
                        ? transcript
                        : (ai?["tu_khoa"]?.GetValue<string>() ?? "");
                    string rawTaste = ai?["khau_vi"]?.GetValue<string>() ?? "";
                    string normalizedTaste = NormalizeProductText(rawTaste);
                    bool explicitlyWantsFood = new[] { "combo", "banh", "mousse", "croissant", "cheesecake", "tiramisu", "do an", "an vat", "snack" }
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

                    var aiSuggestedIds = isOrderStatusQuery
                        ? new List<int>()
                        : ReadSuggestedProductIds(ai?["suggested_ids"], 3);
                    decimal requestedBudget = ai?["ngan_sach"]?.GetValue<decimal>() ?? 0m;
                    var specificQueryTerms = GetSpecificMenuSearchTerms(tuKhoa);
                    var matchedProducts = specificQueryTerms.Count > 0
                        ? sanPhams
                            .Where(sp => requestedBudget <= 0 || sp.DonGia <= requestedBudget)
                            .Where(sp => toolName != "goi_y_mon" || explicitlyWantsFood ||
                                (!LaMonAn(sp) && !NormalizeProductText(sp.TenSanPham).Contains("huong duong")))
                            .Select(sp => new
                            {
                                Product = sp,
                                MatchCount = specificQueryTerms.Count(term =>
                                {
                                    string searchable = NormalizeProductText(sp.TenSanPham) + " " +
                                        NormalizeProductText(sp.DanhMuc?.TenDanhMuc ?? "");
                                    return searchable.Contains(term, StringComparison.Ordinal);
                                })
                            })
                            .Where(x => x.MatchCount >= (specificQueryTerms.Count <= 1 ? specificQueryTerms.Count : 2))
                            .OrderByDescending(x => x.MatchCount)
                            .ThenBy(x => x.Product.DonGia)
                            .Select(x => x.Product)
                            .Take(3)
                            .ToList()
                        : aiSuggestedIds
                            .Select(id => sanPhams.FirstOrDefault(sp => sp.MaSanPham == id))
                            .Where(sp => sp != null)
                            .Cast<SanPham>()
                            .Where(sp => requestedBudget <= 0 || sp.DonGia <= requestedBudget)
                            .Where(sp => toolName != "goi_y_mon" || explicitlyWantsFood ||
                                (!LaMonAn(sp) && !NormalizeProductText(sp.TenSanPham).Contains("huong duong")))
                            .DistinctBy(sp => sp.MaSanPham)
                            .Take(3)
                            .ToList();

                    if (specificQueryTerms.Count == 0)
                    {
                        var previousSession = GetOrCreateSession(resolvedMaBan);
                        HashSet<int> previousIds;
                        lock (previousSession)
                            previousIds = previousSession.LastSuggestedProductIds.ToHashSet();
                        if (previousIds.Count > 0)
                            matchedProducts = matchedProducts.Where(p => !previousIds.Contains(p.MaSanPham)).ToList();
                    }

                    string execAction = "SUGGEST_ITEMS";
                    if (matchedProducts.Count == 0 && specificQueryTerms.Count == 0)
                    {
                        // Chỉ dùng gợi ý dự phòng khi khách chưa nêu tên món cụ thể.
                        // Nếu khách hỏi đúng một món mà không khớp thực đơn, không thay bằng món ngẫu nhiên.
                        var exec = toolName == "goi_y_mon"
                            ? ToolGoiYMon(toolArgs, resolvedMaBan, sanPhams, suggested)
                            : await ToolTraCuuThucDon(toolArgs, resolvedMaBan, sanPhams, suggested);
                        execAction = exec.Action;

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
                                .DistinctBy(sp => sp.MaSanPham)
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
                                size = isFood ? "" : GetDefaultSize(sp),
                                ghiChu = BuildDefaultSuggestionNote(sp)
                            });
                        }

                        string productSummary = string.Join(", ", matchedProducts.Select(sp =>
                            $"{sp.TenSanPham} ({sp.DonGia.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))}đ)"));
                        finalSuggestReply = matchedProducts.Count == 1
                            ? $"Dạ, món phù hợp là {productSummary}. Bạn muốn mình thêm món này vào đơn không ạ?"
                            : $"Dạ, mình gợi ý bạn thử {productSummary}. Bạn muốn chọn món nào để mình thêm vào đơn ạ?";
                        execAction = "SUGGEST_ITEMS";
                    }
                    else
                    {
                        finalSuggestReply = isOrderStatusQuery && !string.IsNullOrWhiteSpace(reply)
                            ? reply
                            : "Dạ mình chưa tìm thấy món phù hợp trong thực đơn đang bán. Bạn cho mình biết tên món, khẩu vị hoặc mức giá mong muốn nhé!";
                    }

                    AppendSessionTurn(resolvedMaBan, "assistant", finalSuggestReply);
                    var draftForMenuSuggestions = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = NormalizeRobotAddress(finalSuggestReply),
                        audioBase64 = await SynthesizeTtsBase64Async(NormalizeRobotAddress(finalSuggestReply)),
                        action = execAction,
                        shouldListenNext = false,
                        suggestedItems = suggested,
                        pendingOrder = BuildPendingOrderPayload(draftForMenuSuggestions)
                    });
                }

                if (toolName == "goi_nhan_vien")
                {
                    var args = new JsonObject { ["noi_dung"] = ai?["noi_dung"]?.GetValue<string>() ?? transcript };
                    var exec = await ToolGoiNhanVien(args, resolvedMaBan);
                    string staffReply = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", staffReply);
                    var draftAfterStaffRequest = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = staffReply,
                        audioBase64 = await SynthesizeTtsBase64Async(staffReply),
                        action = exec.Action,
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = BuildPendingOrderPayload(draftAfterStaffRequest)
                    });
                }

                if (toolName == "yeu_cau_thanh_toan")
                {
                    var exec = await ToolYeuCauThanhToan(new JsonObject(), resolvedMaBan);
                    string payReply = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    AppendSessionTurn(resolvedMaBan, "assistant", payReply);
                    var draftAfterPaymentRequest = await GetActivePendingOrderForTableAsync(resolvedMaBan);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = payReply,
                        audioBase64 = await SynthesizeTtsBase64Async(payReply),
                        action = exec.Action,
                        shouldListenNext = exec.Action == "PAYMENT_CONFIRMATION_REQUIRED",
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = BuildPendingOrderPayload(draftAfterPaymentRequest)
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
                _logger.LogWarning(
                    ex,
                    "Gemini voice request timed out. Table={MaBan}; Model={Model}; AudioBytes={AudioBytes}; ElapsedMs={ElapsedMs}; HttpClientTimeoutSeconds={TimeoutSeconds}",
                    resolvedMaBan, model, uploadedAudioBytes, voiceRequestTimer.ElapsedMilliseconds, _httpClient.Timeout.TotalSeconds);
                string timeoutReply = "Dạ trợ lý đang phản hồi chậm. Anh chị thử nói lại sau ít phút giúp em ạ.";
                return Ok(new
                {
                    success = false,
                    errorCode = "GEMINI_TIMEOUT",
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
                string connectionReply = "Dạ hiện tại em chưa kết nối được với trợ lý AI. Anh chị thử lại sau ít phút giúp em ạ.";
                return Ok(new
                {
                    success = false,
                    errorCode = "GEMINI_CONNECTION_ERROR",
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
                    success = false,
                    errorCode = "VOICE_PROCESSING_ERROR",
                    transcript = "",
                    reply = "Có lỗi khi xử lý âm thanh. Bạn thử lại hoặc nhập tin nhắn bên dưới nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
        }

        // AI AGENT ĐA LƯỢT VỚI CÁC CÔNG CỤ NGHIỆP VỤ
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
                JsonArray comboOptionsForResponse = new();
                string exactSuggestionReplyForResponse = string.Empty;
                string exactProductNotFoundReplyForResponse = string.Empty;
                string clientAction = "NONE";

                string menuContext = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham} | Ten='{s.TenSanPham}' | DanhMuc='{s.DanhMuc?.TenDanhMuc}' | Loai='{(LaMonAn(s) ? "DoAn/Banh" : "DoUong")}' | GiaTheoSizeMacDinh={GetSuggestedUnitPrice(s):0}đ"));
                string productOptionsContext = BuildProductOptionsContext(sanPhams);

                string systemPrompt = $@"Bạn là Bé Phin AI – nhân viên Barista ảo thông minh, bán hàng tinh tế của quán CoffeeHub, đang phục vụ tại {tenBan}.
Bạn có các công cụ nghiệp vụ sau để phục vụ khách từ đầu đến cuối:
1. `tra_cuu_thuc_don`: Tra cứu món theo tên/danh mục/giá tối đa, so sánh món, kiểm tra trạng thái đơn hàng đã gửi xuống quầy và thống kê món bán chạy hoặc món khách gọi nhiều nhất từ hóa đơn đã xác nhận.
2. `goi_y_mon`: Gợi ý đồ uống/bánh ngọt hoặc combo phù hợp với ngân sách và khẩu vị của khách, kèm lý do đề xuất.
3. `them_mon_vao_ban`: Tạo mới hoặc cập nhật bản nháp đặt món (`che_do`: 'replace' tạo mới, 'append' thêm món vào nháp hiện tại, 'update' sửa size/số lượng/đường đá của một dòng, 'split_size' chia cùng một sản phẩm thành nhiều dòng size và giữ nguyên tổng số lượng, 'remove' xóa món khỏi nháp). Chỉ lưu đơn thật khi khách xác nhận. Món thuộc Loai='DoAn/Banh' không có size và đường/đá.
4. `sua_mon_da_dat`: Dùng khi ĐƠN NHÁP trống nhưng khách yêu cầu đổi size (S, M, L) hoặc đường/đá của món ĐÃ ĐẶT xuống quầy.
5. `goi_nhan_vien`: Gửi yêu cầu gọi nhân viên phục vụ ra bàn.
6. `yeu_cau_thanh_toan`: Gửi yêu cầu thanh toán hóa đơn tới thu ngân.

Quy tắc giao tiếp:
- Tận dụng NGỮ CẢNH PHIÊN BÀN để hiểu câu nối tiếp ('lấy món thứ 2', 'thêm 1 ly nữa', 'đổi sang size L ít đá', 'kèm thêm bánh').
- Chỉ hỏi gợi ý topping/bánh một lần sau lần đầu tạo đơn nháp có đồ uống. Không hỏi upsell sau khi thêm bánh hoặc đổi size/số lượng/tùy chọn. Sau các thao tác đó chỉ xác nhận đúng thay đổi và mời khách kiểm tra đơn. Nếu khách từ chối món kèm, giữ đơn nháp; chỉ hủy khi khách yêu cầu hủy rõ ràng.
- Trả lời tiếng Việt tự nhiên, đi thẳng trọng tâm: mặc định 1 câu ngắn (khoảng 6-14 từ), tối đa 2 câu khi cần hỏi thêm thông tin. Không chào lại, không nhắc lại câu khách, không lặp món, không tự thêm gợi ý ngoài yêu cầu và không giải thích quy trình.
- Khi khách hỏi tên món cụ thể, chỉ nêu món khớp với thực đơn; nếu không có kết quả khớp thì nói rõ chưa tìm thấy, không thay bằng món ngẫu nhiên. Tên món trong câu trả lời và thẻ gợi ý phải giống nhau.
- Không nhắc lại cùng một món trong hai lượt liên tiếp, trừ khi khách hỏi lại chính món đó.
- Sau mọi thao tác thêm/bớt/đổi/cập nhật món, chỉ xác nhận ngắn thao tác vừa thực hiện và tổng tạm tính nếu cần. Không đọc lại danh sách món, số lượng, size hoặc ghi chú của cả đơn sau mỗi thao tác. Chỉ liệt kê đầy đủ món, số lượng, size và ghi chú khi khách chủ động hỏi “đơn có gì”, “xem đơn”, “đọc hóa đơn”. Hỏi tổng tiền thì chỉ trả lời tổng tiền. Gợi ý combo chỉ đưa 2-3 phương án ngắn có giá cụ thể.
- Khi khách nói chia một món đang có thành nhiều size (ví dụ “hai cà phê đổi thành một size M và một size L”), giữ nguyên mã sản phẩm và dùng `che_do='split_size'` với nhiều dòng cùng `ma_san_pham`; tổng số lượng các dòng mới phải bằng số lượng cũ. Không coi cụm “size M/L” là tên sản phẩm mới và không gọi `sua_mon_da_dat`.
- Khi kết quả công cụ có trường reply_to_customer, phải dùng nguyên văn trường đó đúng một lần; không tự viết lại, không thêm câu upsell và không nhắc lại câu trả lời trước đó.
- Luôn xưng “em”, gọi khách là “anh chị”; không đổi sang “mình/bạn”. Khi chia size, chỉ dùng cụm “chia size” hoặc “tách theo size”, tuyệt đối không nói “chia sai”. Không dùng ký tự markdown (*, #, `).

NGỮ CẢNH PHIÊN BÀN:
{sessionContext}

THỰC ĐƠN ĐANG BÁN (giá theo size mặc định):
{menuContext}
TÙY CHỌN HỢP LỆ THEO TỪNG SẢN PHẨM:
{productOptionsContext}
NGỮ CẢNH BÀN:
";;
                var toolsDeclaration = BuildGeminiToolsDeclaration();

                var contents = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray { new JsonObject { ["text"] = textInput } }
                    }
                };

                // Không đưa API key vào URL để tránh lộ key trong access log/proxy log.
                string endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";

                string finalReply = "";
                JsonNode? pendingOrder = null;
                bool includeOrderUpsellForPendingReply = true;
                string? exactDraftReplyForResponse = null;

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

                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                    request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                    using var httpRes = await _httpClient.SendAsync(request);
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
                            var currentDraftForTool = await GetActivePendingOrderForTableAsync(maBan);
                            includeOrderUpsellForPendingReply = ShouldIncludeOrderUpsell(mode, currentDraftForTool, listItems);
                            exec = await CapNhatDonNhapTheoCheDoAsync(maBan, listItems, mode, currentDraftForTool);
                            if (exec.Action == "ORDER_CONFIRMATION_REQUIRED")
                            {
                                pendingOrder = JsonNode.Parse(JsonSerializer.Serialize(exec.Result));
                            }
                        }
                        else
                        {
                            if ((fnName == "tra_cuu_thuc_don" || fnName == "goi_y_mon") &&
                                !string.IsNullOrWhiteSpace(textInput) && !IsOrderProgressLookup(textInput))
                            {
                                args["tu_khoa"] = textInput;
                            }

                            exec = fnName switch
                            {
                                "tra_cuu_thuc_don" => await ToolTraCuuThucDon(args, maBan, sanPhams, suggestedItems),
                                "goi_y_mon" => ToolGoiYMon(args, maBan, sanPhams, suggestedItems),
                                "sua_mon_da_dat" => await ToolSuaMonDaDat(args, maBan),
                                "goi_nhan_vien" => await ToolGoiNhanVien(args, maBan),
                                "yeu_cau_thanh_toan" => await ToolYeuCauThanhToan(args, maBan),
                                _ => (new { status = "error", message = "Công cụ không tồn tại" }, clientAction)
                            };
                        }

                        if (!string.IsNullOrEmpty(exec.Action) && exec.Action != "NONE")
                        {
                            clientAction = exec.Action;
                        }

                        JsonNode functionResultNode = JsonSerializer.SerializeToNode(exec.Result) ?? new JsonObject();
                        if (fnName == "tra_cuu_thuc_don" &&
                            string.Equals(functionResultNode["reply_to_customer"]?.GetValue<string>(), ProductNotFoundReply, StringComparison.Ordinal))
                        {
                            exactProductNotFoundReplyForResponse = ProductNotFoundReply;
                        }
                        if (fnName == "goi_y_mon")
                        {
                            if (functionResultNode["comboOptions"] is JsonArray returnedCombos)
                                comboOptionsForResponse = (JsonArray)returnedCombos.DeepClone();
                            exactSuggestionReplyForResponse = BuildLiveSuggestedItemsReply(suggestedItems, exec.Result);
                        }
                        else if (fnName == "tra_cuu_thuc_don" &&
                                 (string.Equals(functionResultNode["reportType"]?.GetValue<string>(), "best_seller", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(functionResultNode["reportType"]?.GetValue<string>(), "most_ordered", StringComparison.OrdinalIgnoreCase)))
                        {
                            // Giữ nguyên câu thống kê do backend tạo, không để Gemini thay bằng câu trả lời chung.
                            exactSuggestionReplyForResponse = BuildLiveSuggestedItemsReply(suggestedItems, exec.Result);
                        }
                        if (exec.Action == "ORDER_CONFIRMATION_REQUIRED")
                        {
                            exactDraftReplyForResponse = BuildVoiceToolReply(exec.Action, exec.Result, tenBan,
                                includeOrderUpsell: includeOrderUpsellForPendingReply);
                            if (functionResultNode is JsonObject functionResultObject)
                                functionResultObject["reply_to_customer"] = exactDraftReplyForResponse;
                        }

                        var functionResponse = new JsonObject
                        {
                            ["name"] = fnName,
                            ["response"] = functionResultNode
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

                // Ưu tiên câu trả lời cố định khi món khách hỏi không có trong thực đơn.
                // Với thao tác thay đổi đơn nháp, ưu tiên câu trả lời do backend dựng sẵn.
                if (!string.IsNullOrWhiteSpace(exactProductNotFoundReplyForResponse))
                    finalReply = exactProductNotFoundReplyForResponse;
                else if (!string.IsNullOrWhiteSpace(exactDraftReplyForResponse))
                    finalReply = exactDraftReplyForResponse;
                else if (!string.IsNullOrWhiteSpace(exactSuggestionReplyForResponse))
                    finalReply = exactSuggestionReplyForResponse;

                if (string.IsNullOrWhiteSpace(finalReply))
                {
                    finalReply = pendingOrder != null
                        ? BuildVoiceToolReply("ORDER_CONFIRMATION_REQUIRED", JsonSerializer.Deserialize<object>(pendingOrder.ToJsonString())!, tenBan,
                            includeOrderUpsell: includeOrderUpsellForPendingReply)
                        : "Dạ em đã tiếp nhận yêu cầu rồi ạ. Anh chị cần em hỗ trợ thêm gì không?";
                }

                finalReply = !string.IsNullOrWhiteSpace(exactProductNotFoundReplyForResponse)
                    ? ProductNotFoundReply
                    : NormalizeRobotAddress(Regex.Replace(finalReply, @"[*#_`]", ""));
                if (pendingOrder == null)
                {
                    var currentDraftForResponse = await GetActivePendingOrderForTableAsync(maBan);
                    if (currentDraftForResponse != null)
                        pendingOrder = JsonSerializer.SerializeToNode(BuildPendingOrderPayload(currentDraftForResponse));
                }
                AppendSessionTurn(maBan, "assistant", finalReply);

                return Ok(new
                {
                    transcript = textInput,
                    reply = finalReply,
                    audioBase64 = await SynthesizeTtsBase64Async(finalReply),
                    action = clientAction,
                    shouldListenNext = clientAction == "ORDER_CONFIRMATION_REQUIRED",
                    suggestedItems = suggestedItems,
                    comboOptions = comboOptionsForResponse,
                    pendingOrder = pendingOrder
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error inside Gemini AI Barista Agent.");
                return await XuLyDuPhongKhongCoKey(textInput, maBan, sanPhams);
            }
        }

        private List<PendingOrderItem> ParseAiOrderItems(JsonArray? itemsArray, List<SanPham> sanPhams)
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
                bool aiRequestedSizeForFood = isFood && !string.IsNullOrWhiteSpace(rawSize);
                string size = isFood ? "" : (rawSize ?? GetDefaultSize(sp)).Trim().ToUpperInvariant();
                if (!isFood && size is not ("S" or "M" or "L")) size = GetDefaultSize(sp);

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
                if (!isFood) note = NormalizeDrinkNoteForProduct(sp, note);

                decimal basePrice = sp.DonGia;
                decimal actualPrice = basePrice + (!isFood ? GetSizeSurcharge(sp.MaSanPham, size) : 0m)
                    + (!isFood && hasPearl ? GetPearlSurcharge(sp.MaSanPham) : 0m);
                string? optionError = aiRequestedSizeForFood
                    ? $"{sp.TenSanPham} không hỗ trợ chọn size ạ."
                    : ValidateProductOptions(sp, size, hasExplicitSize, hasPearl, hasExplicitTopping, rawNote);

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
                    GhiChu = note,
                    ValidationError = optionError
                });
            }

            // Gộp các dòng trùng sản phẩm/size/topping/ghi chú để tránh cùng một món
            // bị nhân thành nhiều dòng khi Gemini trả về các item trùng nhau.
            result = result
                .GroupBy(x => new { x.MaSanPham, x.Size, x.CoTranChau, x.GhiChu })
                .Select(g =>
                {
                    var first = g.First();
                    first.SoLuong = Math.Clamp(g.Sum(x => x.SoLuong), 1, 20);
                    return first;
                })
                .ToList();

            return result;
        }

        private static bool ShouldIncludeOrderUpsell(
            string mode,
            PendingRobotOrder? existingDraft,
            List<PendingOrderItem> incomingItems)
        {
            mode = (mode ?? "replace").Trim().ToLowerInvariant();
            if (mode == "replace") return existingDraft == null || existingDraft.Items.Count == 0;
            if (mode != "append") return false;

            bool existingHasDrink = existingDraft?.Items.Any(item => !string.IsNullOrWhiteSpace(item.Size)) == true;
            bool incomingHasDrink = incomingItems?.Any(item => !string.IsNullOrWhiteSpace(item.Size)) == true;
            // Chỉ hỏi khi đơn trước chưa có đồ uống và lượt append này bổ sung đồ uống đầu tiên.
            // Thêm bánh hoặc thêm một đồ uống nữa không lặp lại câu hỏi topping/bánh.
            return incomingHasDrink && !existingHasDrink;
        }

        private async Task<(object Result, string Action)> CapNhatDonNhapTheoCheDoAsync(
            int maBan,
            List<PendingOrderItem> incomingItems,
            string mode,
            PendingRobotOrder? existingDraft)
        {
            var invalidOption = incomingItems?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.ValidationError));
            if (invalidOption != null)
                return (new { success = false, message = invalidOption.ValidationError }, "NONE");

            var workingItems = existingDraft != null
                ? existingDraft.Items.Select(x => new PendingOrderItem
                {
                    MaSanPham = x.MaSanPham,
                    TenSanPham = x.TenSanPham,
                    Size = GetPendingItemSize(x),
                    HasExplicitSize = x.HasExplicitSize || (ExtractSizeFromOrderNote(x.GhiChu) is "S" or "M" or "L"),
                    SoLuong = x.SoLuong,
                    DonGiaCoBan = x.DonGiaCoBan > 0m ? x.DonGiaCoBan : Math.Max(0m, x.DonGia - GetSizeSurcharge(x.MaSanPham, GetPendingItemSize(x)) - (x.CoTranChau ? GetPearlSurcharge(x.MaSanPham) : 0m)),
                    DonGia = x.DonGia,
                    CoTranChau = x.CoTranChau,
                    HasExplicitTopping = false,
                    GhiChu = CleanOrderNoteSizePrefix(x.GhiChu),
                    ValidationError = x.ValidationError
                }).ToList()
                : new List<PendingOrderItem>();

            mode = (mode ?? "replace").Trim().ToLowerInvariant();

            if (mode == "remove")
            {
                if (workingItems.Count == 0)
                    return (new { success = false, message = "Hiện chưa có đơn nháp nào để xóa món ạ." }, "NONE");
                if (incomingItems.Count == 0)
                    return (new { success = false, message = "Mình chưa rõ bạn muốn bỏ món nào. Bạn nói tên món giúp mình nhé!" }, "NONE");

                // Trừ đúng số lượng khách yêu cầu; không xóa toàn bộ dòng món khi khách nói
                // "bớt một ..." nếu trong đơn đang có nhiều phần.
                int removed = 0;
                foreach (var remove in incomingItems)
                {
                    int remaining = Math.Max(1, remove.SoLuong);
                    for (int i = workingItems.Count - 1; i >= 0 && remaining > 0; i--)
                    {
                        var current = workingItems[i];
                        if (current.MaSanPham != remove.MaSanPham) continue;
                        if (remove.HasExplicitSize && !string.IsNullOrWhiteSpace(remove.Size) &&
                            !string.Equals(GetPendingItemSize(current), remove.Size, StringComparison.OrdinalIgnoreCase))
                            continue;
                        int take = Math.Min(current.SoLuong, remaining);
                        current.SoLuong -= take;
                        remaining -= take;
                        removed += take;
                        if (current.SoLuong <= 0) workingItems.RemoveAt(i);
                    }
                }
                if (removed == 0)
                {
                    var requested = incomingItems.FirstOrDefault();
                    string requestedName = requested?.TenSanPham ?? "Món này";
                    string requestedSize = requested?.HasExplicitSize == true && !string.IsNullOrWhiteSpace(requested.Size)
                        ? $" size {requested.Size}" : "";
                    return (new { success = false, message = $"Em không tìm thấy {requestedName}{requestedSize} trong đơn nháp nên chưa xóa món nào ạ." }, "NONE");
                }

                if (workingItems.Count == 0)
                {
                    bool cleared = await ClearPendingOrdersForTableAsync(maBan);
                    if (cleared)
                        return ((object)new { success = true, message = "Đã xóa hết món khỏi đơn nháp. Bạn muốn chọn món nào khác ạ?" }, "NONE");
                    return ((object)new { success = false, message = "Chưa xóa được đơn nháp do lỗi lưu dữ liệu. Bạn thử lại nhé!" }, "NONE");
                }
                var removeResult = await TaoDonChoXacNhanNhieuMonAsync(workingItems, maBan);
                if (removeResult.Action == "ORDER_CONFIRMATION_REQUIRED")
                {
                    var removedItem = incomingItems.FirstOrDefault();
                    removeResult = (AddDraftChangeSummary(removeResult.Result, "remove",
                        removedItem == null ? Array.Empty<PendingOrderItem>() : new[] { removedItem },
                        removedQuantity: removed), removeResult.Action);
                }
                return removeResult;
            }

            if (mode is "update" or "split_size")
            {
                if (workingItems.Count == 0)
                    return (new { success = false, message = "Hiện chưa có đơn nháp để cập nhật. Bạn gọi món trước giúp mình nhé!" }, "NONE");
                if (incomingItems.Count == 0)
                    return (new { success = false, message = "Mình chưa xác định được món cần sửa trong đơn nháp." }, "NONE");

                var recentlyUpdatedItems = new List<PendingOrderItem>();
                string splitProductName = "";
                int splitOriginalQuantity = 0;

                foreach (var updateGroup in incomingItems.GroupBy(x => x.MaSanPham))
                {
                    var updatesForProduct = updateGroup.ToList();
                    var currentRows = workingItems.Where(x => x.MaSanPham == updateGroup.Key).ToList();
                    if (currentRows.Count == 0)
                    {
                        string currentList = string.Join(", ", workingItems.Select(x => x.TenSanPham));
                        return (new { success = false, message = $"Không tìm thấy món '{updatesForProduct[0].TenSanPham}' trong đơn nháp hiện tại ({currentList})." }, "NONE");
                    }

                    // Khi khách chia cùng một món thành nhiều size, thay các dòng cũ của
                    // sản phẩm bằng các dòng size mới; tổng số phần phải được giữ nguyên.
                    if (mode == "split_size" && updatesForProduct.Count > 1)
                    {
                        int oldQuantity = currentRows.Sum(x => x.SoLuong);
                        int requestedQuantity = updatesForProduct.Sum(x => x.SoLuong);
                        if (oldQuantity != requestedQuantity)
                        {
                            return (new
                            {
                                success = false,
                                message = $"Món {currentRows[0].TenSanPham} đang có {oldQuantity} phần, nhưng số lượng size mới là {requestedQuantity} phần. Em chưa thay đổi đơn để tránh sai số lượng ạ."
                            }, "NONE");
                        }

                        splitProductName = currentRows[0].TenSanPham;
                        splitOriginalQuantity = oldQuantity;
                        int insertAt = workingItems.FindIndex(x => x.MaSanPham == updateGroup.Key);
                        workingItems.RemoveAll(x => x.MaSanPham == updateGroup.Key);
                        foreach (var splitItem in updatesForProduct)
                        {
                            splitItem.HasExplicitSize = true;
                            workingItems.Insert(insertAt++, splitItem);
                            recentlyUpdatedItems.Add(splitItem);
                        }
                        continue;
                    }

                    foreach (var update in updatesForProduct)
                    {
                        if (update.HasExplicitSize && !string.IsNullOrWhiteSpace(update.Size))
                        {
                            // Đổi size cho toàn bộ món cùng mã sản phẩm: gộp các dòng cũ,
                            // giữ nguyên tổng số lượng và dùng đúng giá của size mới.
                            int totalQuantity = currentRows.Sum(x => x.SoLuong);
                            var target = currentRows.FirstOrDefault(x =>
                                string.Equals(GetPendingItemSize(x), update.Size, StringComparison.OrdinalIgnoreCase)) ?? currentRows.First();
                            string note = !string.IsNullOrWhiteSpace(update.GhiChu)
                                ? update.GhiChu
                                : target.GhiChu ?? "Đường thường, Đá thường";
                            note = Regex.Replace(note, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                            bool pearl = update.HasExplicitTopping ? update.CoTranChau : target.CoTranChau;
                            int insertAt = workingItems.FindIndex(x => x.MaSanPham == update.MaSanPham);
                            var updated = new PendingOrderItem
                            {
                                MaSanPham = update.MaSanPham,
                                TenSanPham = target.TenSanPham,
                                Size = update.Size,
                                HasExplicitSize = true,
                                SoLuong = totalQuantity,
                                DonGiaCoBan = target.DonGiaCoBan,
                                DonGia = target.DonGiaCoBan + GetSizeSurcharge(update.MaSanPham, update.Size) + (pearl ? GetPearlSurcharge(update.MaSanPham) : 0m),
                                CoTranChau = pearl,
                                HasExplicitTopping = update.HasExplicitTopping,
                                GhiChu = note
                            };
                            workingItems.RemoveAll(x => x.MaSanPham == update.MaSanPham);
                            workingItems.Insert(Math.Clamp(insertAt, 0, workingItems.Count), updated);
                            if (!recentlyUpdatedItems.Contains(updated)) recentlyUpdatedItems.Add(updated);
                            continue;
                        }

                        var defaultTarget = currentRows.FirstOrDefault();
                        if (defaultTarget == null) continue;
                        defaultTarget.SoLuong = update.SoLuong;
                        if (update.HasExplicitTopping)
                            defaultTarget.CoTranChau = update.CoTranChau;
                        if (update.HasExplicitTopping)
                            defaultTarget.DonGia = defaultTarget.DonGiaCoBan + GetSizeSurcharge(defaultTarget.MaSanPham, defaultTarget.Size) + (defaultTarget.CoTranChau ? GetPearlSurcharge(defaultTarget.MaSanPham) : 0m);
                        if (!string.IsNullOrWhiteSpace(update.GhiChu))
                            defaultTarget.GhiChu = update.GhiChu;
                        if (!recentlyUpdatedItems.Contains(defaultTarget)) recentlyUpdatedItems.Add(defaultTarget);
                    }
                }

                // Giữ nguyên thứ tự món ban đầu; chỉ cập nhật các dòng thực sự được sửa.
                var updateResult = await TaoDonChoXacNhanNhieuMonAsync(workingItems, maBan);
                if (updateResult.Action == "ORDER_CONFIRMATION_REQUIRED")
                {
                    string summaryMode = mode == "split_size" ? "split_size" : "update";
                    updateResult = (AddDraftChangeSummary(
                        updateResult.Result,
                        summaryMode,
                        recentlyUpdatedItems,
                        oldProductName: splitProductName,
                        removedQuantity: splitOriginalQuantity), updateResult.Action);
                }
                return updateResult;
            }

            if (mode == "append" && workingItems.Count > 0)
            {
                var recentlyAddedItems = incomingItems.Select(add => new PendingOrderItem
                {
                    MaSanPham = add.MaSanPham,
                    TenSanPham = add.TenSanPham,
                    Size = add.Size,
                    HasExplicitSize = add.HasExplicitSize,
                    SoLuong = add.SoLuong,
                    DonGiaCoBan = add.DonGiaCoBan,
                    DonGia = add.DonGia,
                    CoTranChau = add.CoTranChau,
                    GhiChu = add.GhiChu
                }).ToList();
                foreach (var add in incomingItems)
                {
                    var same = workingItems.FirstOrDefault(x =>
                        x.MaSanPham == add.MaSanPham && x.Size == add.Size &&
                        x.CoTranChau == add.CoTranChau &&
                        string.Equals(x.GhiChu, add.GhiChu, StringComparison.OrdinalIgnoreCase));
                    if (same != null) same.SoLuong += add.SoLuong;
                    else
                    {
                        same = add;
                        workingItems.Add(add);
                    }
                }

                // Món mới được nối ở cuối danh sách để thứ tự không bị nhảy sau mỗi lượt.
                var appendResult = await TaoDonChoXacNhanNhieuMonAsync(workingItems, maBan);
                if (appendResult.Action == "ORDER_CONFIRMATION_REQUIRED")
                    appendResult = (AddDraftChangeSummary(appendResult.Result, "append", recentlyAddedItems), appendResult.Action);
                return appendResult;
            }

            if (incomingItems.Count == 0)
                return (new { success = false, message = "Mình chưa tìm thấy món hợp lệ trong thực đơn. Bạn chọn lại giúp mình nhé!" }, "NONE");

            var replaceResult = await TaoDonChoXacNhanNhieuMonAsync(incomingItems, maBan);
            if (replaceResult.Action == "ORDER_CONFIRMATION_REQUIRED")
                replaceResult = (AddDraftChangeSummary(replaceResult.Result, "append", incomingItems), replaceResult.Action);
            return replaceResult;
        }

        private async Task<(object Result, string Action)> ToolSuaMonDaDat(JsonObject args, int maBan)
        {
            string tenMonKw = NormalizeProductText(args["ten_mon"]?.GetValue<string>() ?? "");
            tenMonKw = Regex.Replace(tenMonKw, @"^(?:doi\s+(?:mon\s+)?)", "").Trim();
            string tenMonMoiKw = NormalizeProductText(args["ten_mon_moi"]?.GetValue<string>() ?? "");
            string sizeMoi = (args["size_moi"]?.GetValue<string>() ?? "").Trim().ToUpperInvariant();
            string ghiChuMoi = (args["ghi_chu_moi"]?.GetValue<string>() ?? "").Trim();

            var tableLock = TableOrderLocks.GetOrAdd(maBan, _ => new SemaphoreSlim(1, 1));
            await tableLock.WaitAsync();
            try
            {
                // Nếu bàn đang có đơn nháp, ưu tiên thay món ngay trong đơn nháp.
                // Không được tìm món MỚI trong danh sách món CŨ (lỗi đảo nguồn/đích).
                var activeDraft = await GetActivePendingOrderForTableAsync(maBan);
                if (activeDraft != null && activeDraft.Items != null && activeDraft.Items.Count > 0 &&
                    string.IsNullOrWhiteSpace(tenMonMoiKw) && (sizeMoi is "S" or "M" or "L"))
                {
                    if (string.IsNullOrWhiteSpace(tenMonKw))
                        return (new { success = false, message = "Anh chị cho em biết tên món cần đổi size nhé. Đơn nháp vẫn được giữ nguyên ạ." }, "NONE");

                    var sizeTarget = activeDraft.Items
                        .Where(x => NormalizeProductText(x.TenSanPham) == tenMonKw ||
                                    NormalizeProductText(x.TenSanPham).Contains(tenMonKw, StringComparison.Ordinal) ||
                                    tenMonKw.Contains(NormalizeProductText(x.TenSanPham), StringComparison.Ordinal))
                        .OrderByDescending(x => NormalizeProductText(x.TenSanPham) == tenMonKw)
                        .ThenByDescending(x => NormalizeProductText(x.TenSanPham).Length)
                        .FirstOrDefault();

                    if (sizeTarget == null)
                        return (new { success = false, message = $"Em chưa tìm thấy món '{tenMonKw}' trong đơn nháp để đổi size. Đơn nháp vẫn được giữ nguyên ạ." }, "NONE");

                    var sizeProduct = await _context.SanPhams
                        .Include(p => p.DanhMuc)
                        .FirstOrDefaultAsync(p => p.MaSanPham == sizeTarget.MaSanPham);
                    if (sizeProduct != null && LaMonAn(sizeProduct))
                        return (new { success = false, message = $"{sizeTarget.TenSanPham} không hỗ trợ đổi size ạ." }, "NONE");

                    var sizeRows = activeDraft.Items.Where(x => x.MaSanPham == sizeTarget.MaSanPham).ToList();
                    int sizeQuantity = sizeRows.Sum(x => Math.Max(0, x.SoLuong));
                    decimal basePrice = sizeTarget.DonGiaCoBan > 0m
                        ? sizeTarget.DonGiaCoBan
                        : Math.Max(0m, sizeTarget.DonGia - GetSizeSurcharge(sizeTarget.MaSanPham, GetPendingItemSize(sizeTarget)) -
                            (sizeTarget.CoTranChau ? GetPearlSurcharge(sizeTarget.MaSanPham) : 0m));
                    var sizeUpdate = new PendingOrderItem
                    {
                        MaSanPham = sizeTarget.MaSanPham,
                        TenSanPham = sizeTarget.TenSanPham,
                        Size = sizeMoi,
                        HasExplicitSize = true,
                        SoLuong = sizeQuantity,
                        DonGiaCoBan = basePrice,
                        DonGia = basePrice + GetSizeSurcharge(sizeTarget.MaSanPham, sizeMoi) +
                            (sizeTarget.CoTranChau ? GetPearlSurcharge(sizeTarget.MaSanPham) : 0m),
                        CoTranChau = sizeTarget.CoTranChau,
                        HasExplicitTopping = false,
                        GhiChu = CleanOrderNoteSizePrefix(sizeTarget.GhiChu)
                    };
                    return await CapNhatDonNhapTheoCheDoAsync(
                        maBan, new List<PendingOrderItem> { sizeUpdate }, "update", activeDraft);
                }

                if (activeDraft != null && activeDraft.Items != null && activeDraft.Items.Count > 0 &&
                    !string.IsNullOrWhiteSpace(tenMonMoiKw))
                {
                    if (string.IsNullOrWhiteSpace(tenMonKw))
                        return (new { success = false, message = "Anh chị cho em biết món cũ cần đổi giúp em nhé. Đơn nháp vẫn được giữ nguyên ạ." }, "NONE");

                    var draftTarget = activeDraft.Items
                        .Where(x =>
                            NormalizeProductText(x.TenSanPham) == tenMonKw ||
                            NormalizeProductText(x.TenSanPham).Contains(tenMonKw, StringComparison.Ordinal) ||
                            tenMonKw.Contains(NormalizeProductText(x.TenSanPham), StringComparison.Ordinal))
                        .OrderByDescending(x => NormalizeProductText(x.TenSanPham) == tenMonKw)
                        .ThenByDescending(x => NormalizeProductText(x.TenSanPham).Length)
                        .FirstOrDefault();

                    if (draftTarget == null)
                    {
                        string draftNames = string.Join(", ", activeDraft.Items.Select(x => x.TenSanPham).Distinct());
                        return (new { success = false, message = $"Em chưa tìm thấy món cũ '{tenMonKw}' trong đơn nháp hiện tại ({draftNames}). Đơn nháp vẫn được giữ nguyên ạ." }, "NONE");
                    }

                    if (draftTarget != null)
                    {
                        var availableProductsForDraft = await _context.SanPhams
                            .Include(p => p.DanhMuc)
                            .Where(p => p.DangBan)
                            .ToListAsync();
                        var replacementProduct = availableProductsForDraft.FirstOrDefault(p =>
                            NormalizeProductText(p.TenSanPham) == tenMonMoiKw)
                            ?? availableProductsForDraft.FirstOrDefault(p =>
                                NormalizeProductText(p.TenSanPham).Contains(tenMonMoiKw, StringComparison.Ordinal));

                        if (replacementProduct == null)
                            return (new { success = false, message = $"Thực đơn hiện không có món thay thế '{tenMonMoiKw}'. Đơn nháp cũ vẫn được giữ nguyên." }, "NONE");

                        var oldDraftProduct = await _context.SanPhams
                            .Include(p => p.DanhMuc)
                            .FirstOrDefaultAsync(p => p.MaSanPham == draftTarget.MaSanPham);
                        bool oldWasFood = oldDraftProduct != null
                            ? LaMonAn(oldDraftProduct)
                            : string.IsNullOrWhiteSpace(draftTarget.Size);
                        bool newIsFood = LaMonAn(replacementProduct);

                        string oldDraftProductName = draftTarget.TenSanPham;
                        string oldDraftNote = CleanOrderNoteSizePrefix(draftTarget.GhiChu);
                        string currentDraftSize = GetPendingItemSize(draftTarget);
                        if (string.IsNullOrWhiteSpace(currentDraftSize) && !oldWasFood) currentDraftSize = "M";
                        string nextDraftSize = newIsFood
                            ? ""
                            : (sizeMoi is "S" or "M" or "L" ? sizeMoi : (oldWasFood ? "M" : currentDraftSize));
                        bool keepPearl = !newIsFood && !oldWasFood &&
                            (draftTarget.CoTranChau || oldDraftNote.Contains("trân châu", StringComparison.OrdinalIgnoreCase) ||
                             ghiChuMoi.Contains("trân châu", StringComparison.OrdinalIgnoreCase));

                        string oldCustomNote = Regex.Replace(oldDraftNote, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase)
                            .Replace("Phục vụ ngay", "", StringComparison.OrdinalIgnoreCase)
                            .Trim(' ', ',');
                        string nextCustomNote = !string.IsNullOrWhiteSpace(ghiChuMoi)
                            ? ghiChuMoi
                            : (string.IsNullOrWhiteSpace(oldCustomNote) || oldWasFood
                                ? "Đường thường, Đá thường"
                                : oldCustomNote);
                        nextCustomNote = NormalizeReplacementDrinkNote(nextCustomNote, oldDraftProductName, replacementProduct.TenSanPham, newIsFood);

                        draftTarget.MaSanPham = replacementProduct.MaSanPham;
                        draftTarget.TenSanPham = replacementProduct.TenSanPham;
                        draftTarget.DonGiaCoBan = replacementProduct.DonGia;
                        draftTarget.Size = nextDraftSize;
                        draftTarget.CoTranChau = keepPearl;
                        draftTarget.DonGia = replacementProduct.DonGia
                            + (!newIsFood ? GetSizeSurcharge(replacementProduct.MaSanPham, nextDraftSize) : 0m)
                            + (keepPearl ? GetPearlSurcharge(replacementProduct.MaSanPham) : 0m);
                        draftTarget.HasExplicitSize = !newIsFood && !string.IsNullOrWhiteSpace(nextDraftSize);
                        draftTarget.GhiChu = nextCustomNote;

                        var replacementResult = await TaoDonChoXacNhanNhieuMonAsync(activeDraft.Items, maBan);
                        if (replacementResult.Action == "ORDER_CONFIRMATION_REQUIRED")
                        {
                            var changedReplacement = new PendingOrderItem
                            {
                                MaSanPham = replacementProduct.MaSanPham,
                                TenSanPham = replacementProduct.TenSanPham,
                                SoLuong = draftTarget.SoLuong,
                                Size = nextDraftSize,
                                HasExplicitSize = !newIsFood && !string.IsNullOrWhiteSpace(nextDraftSize),
                                GhiChu = draftTarget.GhiChu
                            };
                            replacementResult = (AddDraftChangeSummary(replacementResult.Result, "replace",
                                new[] { changedReplacement }, oldDraftProductName), replacementResult.Action);
                        }
                        return replacementResult;
                    }
                }

                var hoaDon = await _context.HoaDons
                    .Include(h => h.ChiTietHoaDons!)
                    .ThenInclude(c => c.SanPham)
                    .ThenInclude(s => s!.DanhMuc)
                    .FirstOrDefaultAsync(h => h.MaBan == maBan && h.TrangThai == "DangPhucVu");

                if (hoaDon == null || hoaDon.ChiTietHoaDons == null || !hoaDon.ChiTietHoaDons.Any())
                {
                    if (activeDraft != null && !string.IsNullOrWhiteSpace(tenMonMoiKw))
                    {
                        var currentDraftNames = string.Join(", ", activeDraft.Items.Select(x => x.TenSanPham));
                        return (new { success = false, message = $"Không tìm thấy món cũ '{tenMonKw}' trong đơn nháp hiện tại ({currentDraftNames}). Đơn nháp được giữ nguyên." }, "NONE");
                    }
                    return (new { success = false, message = "Bàn mình chưa có đơn nào đã gửi xuống quầy ạ." }, "NONE");
                }

                var monChoPha = hoaDon.ChiTietHoaDons
                    .Where(c => c.TrangThaiMon == "ChoPhaChe" && c.SanPham != null)
                    .OrderByDescending(c => c.MaChiTiet)
                    .ToList();

                if (!monChoPha.Any())
                    return (new { success = false, message = "Các món của bàn mình đã pha chế xong rồi nên không đổi trực tiếp được nữa, để mình gọi nhân viên hỗ trợ nhé!" }, "NONE");

                var target = string.IsNullOrWhiteSpace(tenMonKw)
                    ? monChoPha.First()
                    : monChoPha.FirstOrDefault(c => NormalizeProductText(c.SanPham!.TenSanPham).Contains(tenMonKw));

                if (target == null || target.SanPham == null)
                    return (new { success = false, message = "Mình không tìm thấy món cũ trong danh sách đang chờ pha chế của bàn." }, "NONE");

                string oldProductName = target.SanPham.TenSanPham;
                SanPham effectiveProduct = target.SanPham;
                if (!string.IsNullOrWhiteSpace(tenMonMoiKw))
                {
                    var availableProducts = await _context.SanPhams
                        .Include(p => p.DanhMuc)
                        .Where(p => p.DangBan)
                        .ToListAsync();
                    effectiveProduct = availableProducts.FirstOrDefault(p =>
                        NormalizeProductText(p.TenSanPham) == tenMonMoiKw)
                        ?? availableProducts.FirstOrDefault(p =>
                            NormalizeProductText(p.TenSanPham).Contains(tenMonMoiKw, StringComparison.Ordinal));
                    if (effectiveProduct == null)
                        return (new { success = false, message = $"Thực đơn hiện không có món thay thế '{tenMonMoiKw}'. Đơn cũ vẫn được giữ nguyên." }, "NONE");
                }

                if (LaMonAn(target.SanPham) != LaMonAn(effectiveProduct) &&
                    (LaMonAn(target.SanPham) || LaMonAn(effectiveProduct)) &&
                    string.IsNullOrWhiteSpace(tenMonMoiKw))
                    return (new { success = false, message = $"{target.SanPham.TenSanPham} là món ăn/bánh nên không có tùy chọn đổi size ạ." }, "NONE");

                string oldNote = target.GhiChu ?? "Size M, Đường thường, Đá thường";
                var oldSizeMatch = Regex.Match(oldNote, @"Size\s*([SML])", RegexOptions.IgnoreCase);
                string currentSize = oldSizeMatch.Success ? oldSizeMatch.Groups[1].Value.ToUpperInvariant() : "M";
                bool isNewProductFood = LaMonAn(effectiveProduct);
                string finalSize = isNewProductFood ? "" : (sizeMoi is "S" or "M" or "L" ? sizeMoi : currentSize);

                bool hasPearl = !isNewProductFood &&
                    (oldNote.Contains("trân châu", StringComparison.OrdinalIgnoreCase) ||
                     ghiChuMoi.Contains("trân châu", StringComparison.OrdinalIgnoreCase));
                decimal newUnitPrice = effectiveProduct.DonGia
                    + (!isNewProductFood ? GetSizeSurcharge(effectiveProduct.MaSanPham, finalSize) : 0m)
                    + (hasPearl ? GetPearlSurcharge(effectiveProduct.MaSanPham) : 0m);

                string cleanOldNote = Regex.Replace(oldNote, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase).Trim(' ', ',');
                string finalSubNote = !string.IsNullOrWhiteSpace(ghiChuMoi)
                    ? ghiChuMoi
                    : (string.IsNullOrWhiteSpace(cleanOldNote) ? "Đường thường, Đá thường" : cleanOldNote);
                finalSubNote = NormalizeReplacementDrinkNote(finalSubNote, oldProductName, effectiveProduct.TenSanPham, isNewProductFood);
                string newFullNote = isNewProductFood
                    ? finalSubNote
                    : $"Size {finalSize}, {finalSubNote}";

                decimal chenhLech = (newUnitPrice - target.DonGiaLucDat) * target.SoLuong;
                target.MaSanPham = effectiveProduct.MaSanPham;
                target.SanPham = effectiveProduct;
                target.DonGiaLucDat = newUnitPrice;
                target.GhiChu = newFullNote;
                hoaDon.TongTien += chenhLech;

                await _context.SaveChangesAsync();

                var ban = await _context.Bans.FindAsync(maBan);
                string tenBan = ban?.TenBan ?? $"Bàn {maBan}";
                await _hubContext.Clients.All.SendAsync("CapNhatPhaChe");
                string changeNotice = !string.IsNullOrWhiteSpace(tenMonMoiKw)
                    ? $"[Bé Phin AI] {tenBan} vừa đổi {oldProductName} thành {effectiveProduct.TenSanPham}."
                    : $"[Bé Phin AI] {tenBan} vừa cập nhật {effectiveProduct.TenSanPham} sang size {finalSize}.";
                await _hubContext.Clients.All.SendAsync("NhanDonMoi", tenBan, changeNotice);

                return (new
                {
                    success = true,
                    tenSanPhamCu = !string.Equals(oldProductName, effectiveProduct.TenSanPham, StringComparison.OrdinalIgnoreCase)
                        ? oldProductName : "",
                    tenSanPham = effectiveProduct.TenSanPham,
                    size = finalSize,
                    ghiChu = newFullNote,
                    donGiaMoi = newUnitPrice,
                    tongTienHoaDon = hoaDon.TongTien
                }, "ORDER_UPDATED");
            }
            finally
            {
                tableLock.Release();
            }
        }

        private static bool LooksLikeSizeDistributionChange(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized)) return false;

            var changeMatch = Regex.Match(normalized, @"\bdoi\s+(?:thanh|sang|ra)\b");
            if (!changeMatch.Success)
            {
                // Hỗ trợ cả cách nói: "đổi Bạc xỉu thành một size M và một size L".
                changeMatch = Regex.Match(normalized,
                    @"^doi\s+(?<source>.+?)\s+(?:thanh|sang|ra)\b");
            }
            if (!changeMatch.Success) return false;

            string targetPart = normalized[(changeMatch.Index + changeMatch.Length)..].Trim();
            var sizeOptions = Regex.Matches(targetPart,
                @"(?<qty>\d+|mot|hai|ba|bon|tu|nam|lam|sau|bay|tam|chin|muoi)\s*(?:ly\s*)?(?:size|co)\s*(?<size>[sml])\b",
                RegexOptions.IgnoreCase);
            return sizeOptions.Count >= 2;
        }

        private static bool LooksLikeSingleSizeChangeCommand(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized) || LooksLikeSizeDistributionChange(normalized))
                return false;

            // Nhận cả "Trà dâu đổi sang size L" và "Đổi trà dâu sang size L".
            return Regex.IsMatch(normalized,
                @"\bdoi\b.*\b(?:sang|thanh|len|xuong)\s+(?:(?:size|co)\s*)?[sml]\b",
                RegexOptions.IgnoreCase);
        }

        private bool TryBuildSingleSizeChangeUpdate(
            string? text,
            PendingRobotOrder? draft,
            List<SanPham> products,
            out PendingOrderItem update,
            out string error)
        {
            update = new PendingOrderItem();
            error = string.Empty;
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized) || draft?.Items == null || draft.Items.Count == 0)
                return false;

            var match = Regex.Match(normalized,
                @"^(?:(?:cho toi|cho minh|minh muon|toi muon|hay|giup em|giup toi)\s+)*(?<source>.+?)\s+doi\s+(?:sang|thanh|len|xuong)\s+(?:(?:size|co)\s*)?(?<size>[sml])\b.*$",
                RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                // Cách nói phổ biến trên Live: "đổi trà dâu sang size L".
                match = Regex.Match(normalized,
                    @"^(?:(?:cho toi|cho minh|minh muon|toi muon|hay|giup em|giup toi)\s+)*doi\s+(?:mon\s+)?(?<source>.+?)\s+(?:sang|thanh|len|xuong)\s+(?:(?:size|co)\s*)?(?<size>[sml])\b.*$",
                    RegexOptions.IgnoreCase);
            }
            if (!match.Success) return false;

            string source = match.Groups["source"].Value.Trim();
            source = Regex.Replace(source,
                @"^(?:(?:cho toi|cho minh|minh muon|toi muon|hay|giup em|giup toi)\s+)+", "").Trim();
            source = Regex.Replace(source,
                @"^(?:\d+|mot|hai|ba|bon|tu|nam|lam|sau|bay|tam|chin|muoi)\s+(?:ly\s+)?", "").Trim();
            string size = match.Groups["size"].Value.ToUpperInvariant();
            var candidates = draft.Items
                .Where(item => DraftItemMatchesTranscript(item, source))
                .GroupBy(item => item.MaSanPham)
                .Select(group => group.First())
                .OrderByDescending(item => NormalizeProductText(item.TenSanPham).Length)
                .ToList();

            if (candidates.Count != 1)
            {
                error = candidates.Count == 0
                    ? "Em chưa tìm thấy món cần đổi size trong đơn nháp ạ."
                    : "Anh chị cho em biết chính xác món cần đổi size nhé.";
                return false;
            }

            var target = candidates[0];
            var product = products?.FirstOrDefault(item => item.MaSanPham == target.MaSanPham);
            if (product != null && LaMonAn(product))
            {
                error = $"{target.TenSanPham} không hỗ trợ đổi size ạ.";
                return false;
            }

            var rows = draft.Items.Where(item => item.MaSanPham == target.MaSanPham).ToList();
            int quantity = rows.Sum(item => Math.Max(0, item.SoLuong));
            if (quantity <= 0) return false;

            string currentSize = GetPendingItemSize(target);
            decimal basePrice = target.DonGiaCoBan > 0m
                ? target.DonGiaCoBan
                : Math.Max(0m, target.DonGia - GetSizeSurcharge(target.MaSanPham, currentSize) - (target.CoTranChau ? GetPearlSurcharge(target.MaSanPham) : 0m));
            string note = CleanOrderNoteSizePrefix(target.GhiChu);

            update = new PendingOrderItem
            {
                MaSanPham = target.MaSanPham,
                TenSanPham = target.TenSanPham,
                Size = size,
                HasExplicitSize = true,
                SoLuong = quantity,
                DonGiaCoBan = basePrice,
                DonGia = basePrice + GetSizeSurcharge(target.MaSanPham, size) + (target.CoTranChau ? GetPearlSurcharge(target.MaSanPham) : 0m),
                CoTranChau = target.CoTranChau,
                HasExplicitTopping = false,
                GhiChu = note
            };
            return true;
        }

        private bool TryBuildSizeDistributionUpdates(
            string? text,
            PendingRobotOrder? draft,
            out List<PendingOrderItem> updates,
            out string error)
        {
            updates = new List<PendingOrderItem>();
            error = "em chưa tìm thấy đơn nháp để đổi size. Anh chị kiểm tra lại đơn giúp em nhé!";

            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized) || draft?.Items == null || draft.Items.Count == 0)
                return false;

            var changeMatch = Regex.Match(normalized, @"\bdoi\s+(?:thanh|sang|ra)\b");
            string sourcePart;
            string targetPart;
            if (changeMatch.Success)
            {
                sourcePart = normalized[..changeMatch.Index].Trim();
                targetPart = normalized[(changeMatch.Index + changeMatch.Length)..].Trim();
            }
            else
            {
                changeMatch = Regex.Match(normalized,
                    @"^doi\s+(?<source>.+?)\s+(?:thanh|sang|ra)\b");
                if (!changeMatch.Success) return false;
                sourcePart = changeMatch.Groups["source"].Value.Trim();
                targetPart = normalized[(changeMatch.Index + changeMatch.Length)..].Trim();
            }
            var sizeOptions = Regex.Matches(targetPart,
                @"(?<qty>\d+|mot|hai|ba|bon|tu|nam|lam|sau|bay|tam|chin|muoi)\s*(?:ly\s*)?(?:size|co)\s*(?<size>[sml])\b",
                RegexOptions.IgnoreCase);
            if (sizeOptions.Count < 2)
            {
                error = "em chưa nghe rõ các size anh chị muốn chia. Anh chị nói lại số lượng từng size giúp em nhé!";
                return false;
            }

            var matchingDraftItems = draft.Items
                .Where(item => !string.IsNullOrWhiteSpace(GetPendingItemSize(item)) &&
                    DraftItemMatchesTranscript(item, sourcePart))
                .OrderByDescending(item => NormalizeProductText(item.TenSanPham).Length)
                .ToList();
            var sourceItem = matchingDraftItems.FirstOrDefault();
            if (sourceItem == null)
            {
                error = "em chưa xác định được món cần đổi size trong đơn nháp. Anh chị nói rõ tên món giúp em nhé!";
                return false;
            }

            var currentRows = draft.Items.Where(item => item.MaSanPham == sourceItem.MaSanPham).ToList();
            int currentQuantity = currentRows.Sum(item => item.SoLuong);
            int requestedQuantity = 0;
            var parsedOptions = new List<(int Quantity, string Size)>();
            foreach (Match option in sizeOptions)
            {
                int quantity = Math.Clamp(ParseVietnameseQuantity(option.Groups["qty"].Value), 1, 20);
                string size = option.Groups["size"].Value.ToUpperInvariant();
                requestedQuantity += quantity;
                parsedOptions.Add((quantity, size));
            }

            if (requestedQuantity != currentQuantity)
            {
                error = $"món {sourceItem.TenSanPham} đang có {currentQuantity} phần, còn các size anh chị vừa chọn cộng lại là {requestedQuantity} phần. Anh chị kiểm tra lại số lượng giúp em nhé!";
                return false;
            }

            string note = sourceItem.GhiChu ?? "";
            string customNote = Regex.Replace(note, @"(^|,\s*)Size\s*[SML]\s*(,\s*)?", "", RegexOptions.IgnoreCase)
                .Trim(' ', ',');
            customNote = string.IsNullOrWhiteSpace(customNote) ? "Đường thường, Đá thường" : customNote;
            decimal basePrice = sourceItem.DonGiaCoBan > 0m
                ? sourceItem.DonGiaCoBan
                : Math.Max(0m, sourceItem.DonGia - GetSizeSurcharge(sourceItem.MaSanPham, GetPendingItemSize(sourceItem)) - (sourceItem.CoTranChau ? GetPearlSurcharge(sourceItem.MaSanPham) : 0m));

            foreach (var option in parsedOptions)
            {
                updates.Add(new PendingOrderItem
                {
                    MaSanPham = sourceItem.MaSanPham,
                    TenSanPham = sourceItem.TenSanPham,
                    Size = option.Size,
                    HasExplicitSize = true,
                    SoLuong = option.Quantity,
                    DonGiaCoBan = basePrice,
                    DonGia = basePrice + GetSizeSurcharge(sourceItem.MaSanPham, option.Size) + (sourceItem.CoTranChau ? GetPearlSurcharge(sourceItem.MaSanPham) : 0m),
                    CoTranChau = sourceItem.CoTranChau,
                    HasExplicitTopping = false,
                    GhiChu = customNote
                });
            }

            error = string.Empty;
            return true;
        }

        private static bool TryParseMenuReplacement(string? text, out string sourceName, out string targetName)
        {
            sourceName = string.Empty;
            targetName = string.Empty;
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized) ||
                LooksLikeSizeDistributionChange(normalized) ||
                LooksLikeSingleSizeChangeCommand(normalized)) return false;

            var match = Regex.Match(normalized,
                @"^(?:(?:cho toi|cho minh|minh muon|toi muon|hay|giup minh)\s+)*(.*?)\s+doi\s+(?:thanh|sang|bang)\s+(.+)$");
            if (!match.Success)
            {
                match = Regex.Match(normalized,
                    @"^(?:hay\s+)?doi\s+(?:mon\s+)?(.+?)\s+(?:thanh|sang|bang)\s+(.+)$");
            }
            if (!match.Success)
            {
                // Một số khách nói ngắn gọn "Cà phê đen đá thành cà phê đen nóng".
                match = Regex.Match(normalized, @"^(.+?)\s+thanh\s+(.+)$");
            }
            if (!match.Success) return false;

            sourceName = Regex.Replace(match.Groups[1].Value, @"^(?:mon\s+)?", "").Trim();
            targetName = match.Groups[2].Value.Trim();
            if (sourceName.Length < 3 || targetName.Length < 3) return false;

            // Loại bỏ câu đệm ở cuối nếu speech recognition nối thêm từ lịch sự.
            targetName = Regex.Replace(targetName, @"\s+(?:nhe|nha|a|giup em)$", "").Trim();
            return sourceName.Length >= 3 && targetName.Length >= 3;
        }

        private static bool IsPaymentRequest(string? text)
        {
            string normalized = NormalizeProductText(text);
            return Regex.IsMatch(normalized,
                @"\b(thanh toan|tinh tien|tinh bill|tinh hoa don|lay hoa don|in hoa don|ra bill|in bill|tra tien|goi thu ngan)\b");
        }

        private static decimal ExtractBudgetFromText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0m;

            string normalized = NormalizeProductText(text);
            bool likelyBudget = Regex.IsMatch(normalized,
                @"\b(duoi|toi da|tro xuong|khong qua|voi|tam|khoang|ngan sach|combo|uong gi|nuoc gi|gia)\b");

            var matches = Regex.Matches(text,
                @"(?<!\d)(?<amount>\d{1,3}(?:[.,]\d{3})+|\d+)\s*(?<unit>k|nghìn|nghin|ngàn|ngan|đồng|dong|đ|d|vnd)?(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            decimal bestAmount = 0m;
            int bestPriority = -1;
            foreach (Match match in matches)
            {
                string rawAmount = match.Groups["amount"].Value;
                string digits = Regex.Replace(rawAmount, @"[^0-9]", "");
                if (!decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out decimal amount) || amount <= 0m)
                    continue;

                string tail = text.Substring(match.Index + match.Length);
                string normalizedTail = NormalizeProductText(tail);
                string unit = NormalizeProductText(match.Groups["unit"].Value);

                // Không lấy số người (ví dụ "2 người", "nhóm 4-5 người") làm ngân sách.
                if (string.IsNullOrWhiteSpace(unit))
                {
                    if (Regex.IsMatch(normalizedTail, @"^\s*(?:nguoi|khach|thanh\s+vien)\b"))
                        continue;
                    if (Regex.IsMatch(tail, @"^\s*[-–—]\s*\d+\s*(?:người|khách|thành\s+viên)", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(normalizedTail, @"^\s*(?:den|toi|hoac)\s*\d+\s*(?:nguoi|khach|thanh\s+vien)\b"))
                        continue;
                    string beforeAmount = NormalizeProductText(text.Substring(0, match.Index));
                    if (Regex.IsMatch(beforeAmount, @"\bnhom$"))
                        continue;
                }

                bool groupedThousands = rawAmount.Contains('.') || rawAmount.Contains(',');
                bool thousandUnit = unit is "k" or "nghin" or "ngan";
                bool currencyUnit = unit is "dong" or "d" or "vnd";
                int priority;

                if (thousandUnit)
                {
                    if (amount < 100000m) amount *= 1000m;
                    priority = 5;
                }
                else if (groupedThousands || currencyUnit)
                {
                    priority = 4;
                }
                else if (string.IsNullOrWhiteSpace(unit) && amount >= 1000m)
                {
                    priority = 3;
                }
                else if (string.IsNullOrWhiteSpace(unit) && amount < 1000m && likelyBudget)
                {
                    amount *= 1000m;
                    priority = 2;
                }
                else
                {
                    continue;
                }

                if (amount <= 0m || amount > 100000000m) continue;
                if (priority > bestPriority || (priority == bestPriority && amount > bestAmount))
                {
                    bestPriority = priority;
                    bestAmount = amount;
                }
            }

            return bestAmount;
        }

        private static List<int> ExtractPeopleCountOptions(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized)) return new List<int>();

            static int ParseCount(string token)
            {
                token = NormalizeProductText(token).Trim();
                if (int.TryParse(token, out int numeric)) return numeric is >= 1 and <= 10 ? numeric : 0;
                return token switch
                {
                    "mot" => 1, "hai" => 2, "ba" => 3, "bon" or "tu" => 4,
                    "nam" => 5, "sau" => 6, "bay" => 7, "tam" => 8,
                    "chin" => 9, "muoi" => 10, _ => 0
                };
            }

            const string numberToken = @"(?:10|[1-9]|muoi|chin|tam|bay|sau|nam|bon|tu|ba|hai|mot)";
            const string rawNumberToken = @"(?:10|[1-9]|mười|chín|tám|bảy|sáu|năm|bốn|tư|ba|hai|một)";
            // Parse khoảng số người từ chuỗi gốc để không làm mất dấu gạch nối khi bỏ dấu câu.
            // Hỗ trợ cả cách nói "từ 4 đến 5 người".
            var rawRange = Regex.Match(text ?? string.Empty,
                $@"(?<!\p{{L}})(?:(?:từ|tu)\s+)?(?<min>{rawNumberToken})\s*(?:-|–|—|đến|tới|den|toi|hoặc)\s*(?<max>{rawNumberToken})\s*(?:người|khách|thành\s+viên)",
                RegexOptions.IgnoreCase);
            if (rawRange.Success)
            {
                int min = ParseCount(rawRange.Groups["min"].Value);
                int max = ParseCount(rawRange.Groups["max"].Value);
                if (min > 0 && max > 0)
                {
                    if (min > max) (min, max) = (max, min);
                    if (max - min <= 3) return Enumerable.Range(min, max - min + 1).ToList();
                    return new List<int> { min, max };
                }
            }

            var range = Regex.Match(normalized,
                $@"(?<!\p{{L}})(?:tu\s+)?(?<min>{numberToken})\s+(?<max>{numberToken})(?=\s*(?:nguoi|khach|thanh\s+vien)\b)");
            if (range.Success)
            {
                int min = ParseCount(range.Groups["min"].Value);
                int max = ParseCount(range.Groups["max"].Value);
                if (min > 0 && max > 0)
                {
                    if (min > max) (min, max) = (max, min);
                    if (max - min <= 3) return Enumerable.Range(min, max - min + 1).ToList();
                    return new List<int> { min, max };
                }
            }

            var numeric = Regex.Match(normalized,
                @"(?<!\p{L})(?<count>10|[1-9])\s*(?:nguoi|khach|thanh\s+vien)\b");
            if (numeric.Success)
            {
                int count = ParseCount(numeric.Groups["count"].Value);
                if (count > 0) return new List<int> { count };
            }

            var word = Regex.Match(normalized,
                $@"(?<!\p{{L}})(?<count>{numberToken})\s+(?:nguoi|khach|thanh\s+vien)\b");
            if (word.Success)
            {
                int count = ParseCount(word.Groups["count"].Value);
                if (count > 0) return new List<int> { count };
            }

            var groupOnly = Regex.Match(normalized,
                $@"\bnhom\s+(?<count>{numberToken})(?=\s*(?:nguoi|khach|ban\b|$))");
            if (groupOnly.Success)
            {
                int count = ParseCount(groupOnly.Groups["count"].Value);
                if (count > 0) return new List<int> { count };
            }

            if (normalized.Contains("cap doi") || normalized.Contains("doi minh") || normalized.Contains("hai dua"))
                return new List<int> { 2 };
            return new List<int>();
        }

        private static int ExtractPeopleCount(string? text)
        {
            return ExtractPeopleCountOptions(text).DefaultIfEmpty(1).Max();
        }

        private static bool IsMenuBrowseRequest(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized)) return false;
            return Regex.IsMatch(normalized,
                @"\b(xem menu|mo menu|cho xem menu|menu quan|xem thuc don|mo thuc don|cho xem thuc don|danh sach mon|xem tat ca mon)\b");
        }

        private static bool IsFollowupFoodSuggestionRequest(string? text)
        {
            string normalized = NormalizeProductText(text);
            return Regex.IsMatch(normalized, @"\b(them|goi them|con|khac|nua)\b") &&
                   Regex.IsMatch(normalized, @"\b(banh|do an|an vat|mon an)\b");
        }

        private bool IsHotDrinkProduct(SanPham product)
        {
            if (LaMonAn(product)) return false;
            string? configured = _config[$"CoffeeAgent:ProductOptions:{product.MaSanPham}:IsHot"];
            if (bool.TryParse(configured, out bool isHot)) return isHot;
            string name = NormalizeProductText(product.TenSanPham);
            return name.Contains("nong") || name.Contains("hot");
        }

        private string NormalizeDrinkNoteForProduct(SanPham product, string? note)
        {
            if (LaMonAn(product))
                return string.IsNullOrWhiteSpace(note) ? "Phục vụ ngay" : note.Trim();

            string value = string.IsNullOrWhiteSpace(note) ? "Đường thường, Đá thường" : note.Trim();
            if (IsHotDrinkProduct(product))
            {
                value = Regex.Replace(value, @"(^|,\s*)Đá thường(?=\s*(,|$))", "", RegexOptions.IgnoreCase)
                    .Trim(' ', ',');
                if (string.IsNullOrWhiteSpace(value)) value = "Đường thường";
            }
            return value;
        }

        private string BuildDefaultSuggestionNote(
            SanPham product,
            bool preferLightSweet = false,
            string? preferredTaste = null)
        {
            if (LaMonAn(product)) return "Phục vụ ngay";
            string sugar = string.Equals(preferredTaste, "Không đường", StringComparison.OrdinalIgnoreCase)
                ? "Không đường"
                : (preferLightSweet || string.Equals(preferredTaste, "Ít ngọt", StringComparison.OrdinalIgnoreCase)
                    ? "Ít đường" : "Đường thường");
            return NormalizeDrinkNoteForProduct(product, sugar + ", Đá thường");
        }

        // Cấu hình tùy chọn theo mã sản phẩm trong appsettings/Environment Variables.
        // Nếu chưa cấu hình, dùng mặc định tương thích với cách tính giá hiện tại.
        private string[] GetAllowedSizes(SanPham product)
        {
            if (LaMonAn(product)) return Array.Empty<string>();
            string path = $"CoffeeAgent:ProductOptions:{product.MaSanPham}:AllowedSizes";
            var configured = _config.GetSection(path).GetChildren()
                .Select(x => (x.Value ?? string.Empty).Trim().ToUpperInvariant())
                .Where(x => x is "S" or "M" or "L")
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (configured.Length == 0)
            {
                string inline = _config[$"CoffeeAgent:ProductOptions:{product.MaSanPham}:Sizes"] ?? string.Empty;
                configured = inline.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().ToUpperInvariant())
                    .Where(x => x is "S" or "M" or "L")
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
            return configured.Length > 0 ? configured : new[] { "S", "M", "L" };
        }

        private string GetDefaultSize(SanPham product)
        {
            var allowed = GetAllowedSizes(product);
            if (allowed.Length == 0) return string.Empty;
            string configuredDefault = (_config[$"CoffeeAgent:ProductOptions:{product.MaSanPham}:DefaultSize"] ?? "")
                .Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(configuredDefault) && allowed.Contains(configuredDefault, StringComparer.Ordinal))
                return configuredDefault;
            return allowed.Contains("M", StringComparer.Ordinal) ? "M" : allowed[0];
        }

        private decimal GetSuggestedUnitPrice(SanPham product)
        {
            if (LaMonAn(product)) return product.DonGia;
            string defaultSize = GetDefaultSize(product);
            return product.DonGia + GetSizeSurcharge(product.MaSanPham, defaultSize);
        }

        private decimal GetSizeSurcharge(int maSanPham, string? size)
        {
            string normalized = (size ?? string.Empty).Trim().ToUpperInvariant();
            string? configured = _config[$"CoffeeAgent:ProductOptions:{maSanPham}:SizeSurcharge:{normalized}"];
            if (decimal.TryParse(configured, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal amount))
                return Math.Max(0m, amount);
            return normalized == "L" ? 10000m : 0m;
        }

        private decimal GetPearlSurcharge(int maSanPham)
        {
            string? configured = _config[$"CoffeeAgent:ProductOptions:{maSanPham}:PearlSurcharge"];
            return decimal.TryParse(configured, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal amount)
                ? Math.Max(0m, amount) : 10000m;
        }

        private bool SupportsPearl(SanPham product)
        {
            if (LaMonAn(product)) return false;
            string? configured = _config[$"CoffeeAgent:ProductOptions:{product.MaSanPham}:SupportsPearl"];
            if (bool.TryParse(configured, out bool enabled)) return enabled;
            string name = NormalizeProductText(product.TenSanPham);
            // Mặc định không gợi ý trân châu cho cà phê đen, espresso/americano hoặc đồ uống nóng.
            return !IsHotDrinkProduct(product) &&
                   !Regex.IsMatch(name, @"\b(ca phe den|espresso|americano|cold brew khong sua)\b");
        }

        private bool SupportsSugar(SanPham product)
        {
            if (LaMonAn(product)) return false;
            string? configured = _config[$"CoffeeAgent:ProductOptions:{product.MaSanPham}:SupportsSugar"];
            return !bool.TryParse(configured, out bool enabled) || enabled;
        }

        private bool SupportsIce(SanPham product)
        {
            if (LaMonAn(product)) return false;
            string? configured = _config[$"CoffeeAgent:ProductOptions:{product.MaSanPham}:SupportsIce"];
            if (bool.TryParse(configured, out bool enabled)) return enabled;
            return !IsHotDrinkProduct(product);
        }

        private string BuildProductOptionsContext(IEnumerable<SanPham> products)
        {
            var lines = new List<string>();
            foreach (var product in products.Where(p => p.DangBan))
            {
                if (LaMonAn(product))
                {
                    lines.Add($"- {product.TenSanPham}: món ăn/bánh, không chọn size, không đường/đá, giá {product.DonGia:0}đ.");
                    continue;
                }

                string sizes = string.Join(", ", GetAllowedSizes(product).Select(size =>
                    $"{size} ({(product.DonGia + GetSizeSurcharge(product.MaSanPham, size)).ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))}đ)"));
                string defaultSize = GetDefaultSize(product);
                string options = $"size: {sizes}; mặc định: {defaultSize}; điều chỉnh đường: {(SupportsSugar(product) ? "có" : "không")}; đá: {(SupportsIce(product) ? "có" : "không")}; trân châu: {(SupportsPearl(product) ? "có" : "không")}";
                if (SupportsPearl(product))
                    options += $" (+{GetPearlSurcharge(product.MaSanPham).ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))}đ)";
                lines.Add($"- {product.TenSanPham}: {options}.");
            }
            return string.Join("\n", lines);
        }

        private string? ValidateProductOptions(
            SanPham product,
            string? size,
            bool hasExplicitSize,
            bool hasPearl,
            bool hasExplicitTopping,
            string? note)
        {
            bool isFood = LaMonAn(product);
            if (isFood && hasExplicitSize)
                return $"{product.TenSanPham} không hỗ trợ chọn size ạ.";

            if (!isFood && hasExplicitSize)
            {
                string requestedSize = (size ?? string.Empty).Trim().ToUpperInvariant();
                var allowed = GetAllowedSizes(product);
                if (!allowed.Contains(requestedSize, StringComparer.Ordinal))
                {
                    string allowedText = allowed.Length > 0 ? string.Join(", ", allowed.Select(x => x)) : "không có size";
                    return $"{product.TenSanPham} hiện chỉ hỗ trợ {allowedText}, chưa có size {requestedSize} ạ.";
                }
            }

            if (hasPearl && hasExplicitTopping && !SupportsPearl(product))
                return $"{product.TenSanPham} chưa hỗ trợ thêm trân châu ạ.";

            string normalizedNote = NormalizeProductText(note);
            bool asksSugar = Regex.IsMatch(normalizedNote, @"\b(it duong|nhieu duong|khong duong|giam duong|duong it)\b");
            bool asksIce = Regex.IsMatch(normalizedNote, @"\b(it da|nhieu da|khong da|bo da|khong lay da)\b");
            if (asksSugar && !SupportsSugar(product))
                return $"{product.TenSanPham} không hỗ trợ điều chỉnh lượng đường ạ.";
            if (asksIce && !SupportsIce(product))
                return $"{product.TenSanPham} là món nóng nên không có tùy chọn đá ạ.";
            return null;
        }

        private static bool IsCoffeeDrink(SanPham product)
        {
            string text = NormalizeProductText(product.TenSanPham + " " + (product.DanhMuc?.TenDanhMuc ?? string.Empty));
            return Regex.IsMatch(text, @"\b(ca phe|cafe|bac xiu|espresso|americano|latte|cold brew)\b");
        }

        private static bool IsTeaDrink(SanPham product)
        {
            string text = NormalizeProductText(product.TenSanPham + " " + (product.DanhMuc?.TenDanhMuc ?? string.Empty));
            return Regex.IsMatch(text, @"\b(tra|matcha|hong tra|oolong|tra trai cay)\b");
        }

        private static bool IsNaturallyLighterDrink(SanPham product)
        {
            if (LaMonAn(product)) return false;
            string text = NormalizeProductText(product.TenSanPham);
            if (Regex.IsMatch(text, @"\b(tra sua|tran chau|socola|kem|sua dac|da xay)\b")) return false;
            return IsTeaDrink(product) || Regex.IsMatch(text, @"\b(ca phe den|den da|den nong|americano|espresso|chanh|quat|dao|vai)\b");
        }

        private static List<SanPham> PickPriceSpread(IEnumerable<SanPham> source, int take = 4)
        {
            var sorted = source.OrderBy(p => p.DonGia).ThenBy(p => p.TenSanPham).ToList();
            if (take <= 0 || sorted.Count == 0) return new List<SanPham>();
            if (sorted.Count <= take) return sorted;
            if (take == 1) return new List<SanPham> { sorted[0] };
            var indexes = new List<int>();
            for (int i = 0; i < take; i++)
            {
                int index = (int)Math.Round(i * (sorted.Count - 1d) / (take - 1d));
                if (!indexes.Contains(index)) indexes.Add(index);
            }
            return indexes.Select(i => sorted[i]).ToList();
        }

        private static bool IsRecommendationRequest(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized)) return false;
            bool hasTaste = normalized.Contains("it ngot") || normalized.Contains("it duong") ||
                            normalized.Contains("giam ngot") || normalized.Contains("khong qua ngot") ||
                            normalized.Contains("thanh mat") || normalized.Contains("dam ca phe");
            bool asksDrink = Regex.IsMatch(normalized, @"\b(uong|do uong|nuoc|tra|ca phe|cafe|bac xiu|latte)\b");
            bool asksRecommend = normalized.Contains("goi y") || normalized.Contains("tu van") ||
                                 normalized.Contains("uong gi") || normalized.Contains("hop voi") ||
                                 normalized.Contains("co gi") || normalized.Contains("co mon gi") ||
                                 normalized.Contains("hom nay co mon") || normalized.Contains("mon nao ngon") ||
                                 normalized.Contains("thuc don co gi");
            bool hasExplicitGroupSize = ExtractPeopleCountOptions(text).Count > 0;
            bool asksComboOrGroup = normalized.Contains("combo") || normalized.Contains("hai nguoi") ||
                                    normalized.Contains("nhom") || hasExplicitGroupSize;
            bool hasBudget = ExtractBudgetFromText(text) > 0m;
            bool asksBudgetChoice = hasBudget && (asksDrink || normalized.Contains("nuoc gi") || normalized.Contains("uong duoc"));
            return (hasTaste && (asksDrink || asksRecommend)) ||
                   (asksDrink && (asksRecommend || hasBudget)) ||
                   asksBudgetChoice ||
                   asksComboOrGroup ||
                   IsFollowupFoodSuggestionRequest(text) ||
                   (asksRecommend && (normalized.Contains("mon") || normalized.Contains("thuc don")));
        }

        // Loại các từ giao tiếp/loại đồ uống chung, chỉ giữ từ khóa phân biệt tên món.
        // Ví dụ: "có trà xoài không" -> ["xoai"], "mousse chanh leo" -> ["mousse", "chanh", "leo"].
        private static List<string> GetSpecificMenuSearchTerms(string? text)
        {
            var genericWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "em", "anh", "chi", "minh", "toi", "ban", "cho", "mot", "ly", "coc", "tach",
                "phan", "co", "la", "va", "cua", "theo", "phu", "hop", "muon", "thich", "nhe",
                "voi", "giup", "goi", "y", "tu", "van", "mon", "nao", "gi", "khong", "hay",
                "nha", "a", "dau", "rat", "ngon", "gia", "tien", "bao", "nhieu", "xem", "hoi",
                "kiem", "tra", "cung", "them", "hoac", "can", "duoc", "sao", "phai", "nhat",
                "tot", "ngay", "bang", "cach", "nhu", "the", "ma", "o", "trong", "dang", "hien",
                "tai", "tra", "ca", "phe", "cafe", "nuoc", "do", "uong", "banh", "combo", "it",
                "ngot", "duong", "da", "thanh", "mat", "ngan", "sach", "xuat", "khau", "khuyen",
                "mai", "khach", "hang", "nhan", "vien", "phuc", "vu", "dat", "mua", "lay", "order",
                "quan", "thuc", "don", "menu", "tim", "ben", "hom", "nay", "tai", "loai", "nhung",
                "nghin", "dong", "vnd", "trieu", "tram", "day", "k", "thi",
                "duoi", "tro", "xuong", "nguoi", "cap", "doi", "loai", "nua", "khac",
                "duoc", "de", "dang", "voi", "khoang", "toi", "han", "muc", "nhom", "thanh", "vien", "khach"
            };

            return NormalizeProductText(text)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(term => term.Length >= 2 && !genericWords.Contains(term) && !int.TryParse(term, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool IsSalesPopularityQuery(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized)) return false;

            return Regex.IsMatch(normalized,
                       @"\b(best\s*seller|bestseller|ban\s+chay(?:\s+nhat)?|mon\s+noi\s+bat|mon\s+duoc\s+ua\s+chuong)\b") ||
                   Regex.IsMatch(normalized,
                       @"\b(khach\s+(?:hay|thuong|thuong\s+xuyen)\s+goi|goi\s+nhieu\s+nhat|mon\s+duoc\s+goi\s+nhieu|mon\s+goi\s+nhieu\s+nhat|goi\s+mon\s+nao\s+nhieu\s+nhat|khach\s+goi\s+mon\s+nao)\b");
        }

        private static string GetSalesPopularityReportType(string? text)
        {
            string normalized = NormalizeProductText(text);
            return Regex.IsMatch(normalized, @"\b(best\s*seller|bestseller|ban\s+chay(?:\s+nhat)?|mon\s+noi\s+bat|mon\s+duoc\s+ua\s+chuong)\b")
                ? "best_seller"
                : "most_ordered";
        }

        private async Task<(object Result, string Action)> ToolTraCuuDoPhoBienAsync(
            string? query,
            int maBan,
            List<SanPham> sanPhams,
            List<object> suggestedItems)
        {
            string reportType = GetSalesPopularityReportType(query);
            int limit = reportType == "best_seller" ? 1 : 3;

            // Chỉ tính những món thuộc thực đơn đang bán và hóa đơn đã được xác nhận gửi quầy.
            // Đơn nháp trong YeuCauHoTro không tham gia thống kê.
            var groupedSales =
                from detail in _context.ChiTietHoaDons.AsNoTracking()
                join invoice in _context.HoaDons.AsNoTracking()
                    on detail.MaHoaDon equals invoice.MaHoaDon
                join product in _context.SanPhams.AsNoTracking()
                    on detail.MaSanPham equals product.MaSanPham
                where (invoice.TrangThai == "DangPhucVu" || invoice.TrangThai == "DaThanhToan")
                      && detail.SoLuong > 0
                      && detail.DonGiaLucDat > 0m
                      && product.DangBan
                group detail by new
                {
                    product.MaSanPham,
                    product.TenSanPham
                }
                into grouped
                select new
                {
                    grouped.Key.MaSanPham,
                    grouped.Key.TenSanPham,
                    LuotBan = grouped.Sum(x => x.SoLuong),
                    SoHoaDon = grouped.Select(x => x.MaHoaDon).Distinct().Count(),
                    DoanhThu = grouped.Sum(x => x.SoLuong * x.DonGiaLucDat)
                };

            // Bestseller xếp theo số phần bán; "khách hay gọi" xếp theo số hóa đơn có món đó.
            var orderedSales = reportType == "best_seller"
                ? groupedSales.OrderByDescending(x => x.LuotBan)
                    .ThenByDescending(x => x.SoHoaDon)
                    .ThenBy(x => x.TenSanPham)
                : groupedSales.OrderByDescending(x => x.SoHoaDon)
                    .ThenByDescending(x => x.LuotBan)
                    .ThenBy(x => x.TenSanPham);

            var statistics = await orderedSales.Take(limit).ToListAsync();

            string reportTitle = reportType == "best_seller"
                ? "Món bán chạy nhất của quán"
                : "Top 3 món khách gọi nhiều nhất";
            const string reportScope = "Tổng hợp toàn bộ lịch sử hóa đơn đã xác nhận gửi quầy (đang phục vụ hoặc đã thanh toán), chỉ tính món còn bán; không tính đơn nháp.";

            if (statistics.Count == 0)
            {
                return (new
                {
                    success = true,
                    reportType,
                    reportTitle,
                    reportScope,
                    found = 0,
                    items = Array.Empty<object>(),
                    message = "Dạ, quán chưa có hóa đơn đã xác nhận đủ dữ liệu để thống kê món bán chạy ạ."
                }, "NONE");
            }

            // Đọc lại đúng các sản phẩm thống kê từ DB để tránh menu cache cũ làm mất thẻ món.
            var statisticProductIds = statistics.Select(x => x.MaSanPham).ToList();
            var activeProducts = await _context.SanPhams
                .AsNoTracking()
                .Include(p => p.DanhMuc)
                .Where(p => statisticProductIds.Contains(p.MaSanPham) && p.DangBan)
                .ToDictionaryAsync(p => p.MaSanPham, p => p);

            var resultItems = new List<object>();
            var session = GetOrCreateSession(maBan);
            var suggestedIds = new List<int>();

            foreach (var row in statistics)
            {
                if (!activeProducts.TryGetValue(row.MaSanPham, out var product))
                    continue;

                suggestedIds.Add(product.MaSanPham);
                resultItems.Add(new
                {
                    maSanPham = product.MaSanPham,
                    tenSanPham = product.TenSanPham,
                    giaBan = GetSuggestedUnitPrice(product),
                    hinhAnh = ResolveApiImage(product.HinhAnh),
                    size = LaMonAn(product) ? "" : GetDefaultSize(product),
                    ghiChu = BuildDefaultSuggestionNote(product),
                    soLuong = 1, // Khi khách bấm Chọn món, mặc định chỉ thêm một phần.
                    luotBan = row.LuotBan,
                    soHoaDon = row.SoHoaDon,
                    doanhThu = row.DoanhThu,
                    thongKeBanHang = true
                });
            }

            if (resultItems.Count == 0)
            {
                return (new
                {
                    success = true,
                    reportType,
                    reportTitle,
                    reportScope,
                    found = 0,
                    items = Array.Empty<object>(),
                    message = "Dạ, quán chưa có hóa đơn đã xác nhận đủ dữ liệu để thống kê món bán chạy ạ."
                }, "NONE");
            }

            lock (session)
                session.LastSuggestedProductIds = suggestedIds;
            suggestedItems.AddRange(resultItems);

            return (new
            {
                success = true,
                reportType,
                reportTitle,
                reportScope,
                found = resultItems.Count,
                items = resultItems
            }, "SUGGEST_ITEMS");
        }

        private async Task<(object Result, string Action)> ToolTraCuuThucDon(
            JsonObject args,
            int maBan,
            List<SanPham> sanPhams,
            List<object> suggestedItems)
        {
            string kw = NormalizeProductText(args["tu_khoa"]?.GetValue<string>() ?? "");
            decimal maxPrice = args["gia_toi_da"]?.GetValue<decimal>() ?? 0m;
            decimal parsedMaxPrice = ExtractBudgetFromText(args["tu_khoa"]?.GetValue<string>());
            if (parsedMaxPrice > 0m) maxPrice = parsedMaxPrice;

            if (IsSalesPopularityQuery(kw))
                return await ToolTraCuuDoPhoBienAsync(kw, maBan, sanPhams, suggestedItems);

            if (IsMenuBrowseRequest(kw))
                return (new { found = 0, message = "Dạ, em đã mở thực đơn trên màn hình để anh chị xem các món đang bán ạ." }, "OPEN_MENU");

            if (IsOrderProgressLookup(kw))
            {
                var hoaDon = await _context.HoaDons
                    .AsNoTracking()
                    .Where(h => h.MaBan == maBan && h.TrangThai == "DangPhucVu" &&
                                h.TongTien > 0m &&
                                h.ChiTietHoaDons!.Any(c => c.SoLuong > 0 && c.DonGiaLucDat > 0m))
                    .OrderByDescending(h => h.NgayTao)
                    .Select(h => new
                    {
                        h.TongTien,
                        items = h.ChiTietHoaDons!.Select(c => new
                        {
                            tenSanPham = c.SanPham != null ? c.SanPham.TenSanPham : "Món",
                            soLuong = c.SoLuong,
                            donGia = c.DonGiaLucDat,
                            thanhTien = c.SoLuong * c.DonGiaLucDat,
                            ghiChu = c.GhiChu,
                            trangThai = c.TrangThaiMon == "DaLenMon" ? "Đã hoàn thành & lên món" : "Đang pha chế"
                        }).ToList()
                    })
                    .FirstOrDefaultAsync();

                var draft = await GetActivePendingOrderForTableAsync(maBan);
                bool hasInvoice = hoaDon != null && hoaDon.items.Count > 0;
                bool hasDraft = draft != null && draft.Items.Count > 0;
                bool asksDetails = Regex.IsMatch(kw,
                    @"\b(danh sach|liet ke|chi tiet|doc lai|xem lai hoa don|xem hoa don|xem don|xem cac mon|cac mon trong don|don co gi|don gom nhung mon|gom nhung mon|trong don co gi|hoa don gom nhung gi)\b");
                bool asksOnlyTotal = Regex.IsMatch(kw,
                    @"\b(tong tien|bao nhieu tien|het bao nhieu|tong don|thanh tien|tong hoa don|hoa don bao nhieu|tinh tien)\b") && !asksDetails;
                // Mặc định câu hỏi về hóa đơn chỉ đọc hóa đơn đã gửi quầy.
                // Chỉ đưa đơn nháp vào lời đọc khi khách chủ động hỏi đơn nháp/chờ xác nhận.
                bool includePendingDraft = Regex.IsMatch(kw,
                    @"\b(don nhap|don cho xac nhan|cho xac nhan|chua xac nhan|ban nhap)\b");
                return (new
                {
                    onlyTotal = asksOnlyTotal,
                    briefSummary = !asksDetails && !asksOnlyTotal,
                    includePendingDraft,
                    hasActiveOrder = hasInvoice,
                    tongTien = hasInvoice ? hoaDon!.TongTien : 0m,
                    items = hasInvoice ? (object)hoaDon!.items : Array.Empty<object>(),
                    hasPendingDraft = hasDraft,
                    pendingDraftTongTien = hasDraft ? draft!.TongTienDuKien : 0m,
                    pendingDraftTongSoLuong = hasDraft ? draft!.SoLuong : 0,
                    pendingDraftSoLoaiMon = hasDraft ? draft!.Items.Count : 0,
                    pendingDraftItems = hasDraft ? (object)draft!.Items.Select(i => new
                    {
                        tenSanPham = i.TenSanPham,
                        soLuong = i.SoLuong,
                        size = i.Size,
                        donGia = i.DonGia,
                        thanhTien = i.DonGia * i.SoLuong,
                        ghiChu = i.GhiChu
                    }).ToList() : Array.Empty<object>()
                }, "NONE");
            }

            // Bỏ phần số tiền khỏi chuỗi tìm tên món; nếu giữ "50.000" thì nó sẽ
            // bị hiểu nhầm là một từ khóa sản phẩm và làm hỏng lọc ngân sách.
            string keywordForSearch = Regex.Replace(kw,
                @"\b\d{1,3}(?:[.,]\d{3})+\b|\b\d+\s*(?:k|nghin|ngan|dong|d|vnd)\b|\b\d+\b",
                " ", RegexOptions.IgnoreCase);
            keywordForSearch = Regex.Replace(keywordForSearch, @"\s+", " ").Trim();

            var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "em", "anh", "chi", "minh", "toi", "ban", "cho", "mot", "mon", "nao", "gi",
                "co", "la", "va", "cua", "theo", "phu", "hop", "muon", "thich", "nhe", "voi",
                "giup", "goi", "y", "it", "nhieu", "ngon", "gia", "tien", "uong", "khong", "hay",
                "duoi", "toi", "da", "tro", "xuong", "duoc", "loai", "nuoc", "hom", "nay"
            };
            var tokens = Regex.Split(keywordForSearch, @"\s+")
                .Where(t => t.Length >= 2 && !stopWords.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var specificTerms = GetSpecificMenuSearchTerms(keywordForSearch);
            int requiredSpecificMatches = specificTerms.Count <= 1 ? specificTerms.Count : 2;

            // Khi khách hỏi thêm bánh, loại các món vừa gợi ý để đưa ra lựa chọn mới.
            if (IsFollowupFoodSuggestionRequest(kw))
            {
                var suggestionSession = GetOrCreateSession(maBan);
                List<int> previousIds;
                lock (suggestionSession) previousIds = suggestionSession.LastSuggestedProductIds?.ToList() ?? new List<int>();
                var extraFood = sanPhams.Where(p => p.DangBan && LaMonAn(p) &&
                                                    (maxPrice <= 0m || p.DonGia <= maxPrice) &&
                                                    !previousIds.Contains(p.MaSanPham))
                    .OrderBy(p => p.DonGia).Take(4).ToList();
                if (extraFood.Count > 0)
                {
                    lock (suggestionSession) suggestionSession.LastSuggestedProductIds = extraFood.Select(p => p.MaSanPham).ToList();
                    foreach (var product in extraFood)
                    {
                        suggestedItems.Add(new
                        {
                            maSanPham = product.MaSanPham,
                            tenSanPham = product.TenSanPham,
                            giaBan = product.DonGia,
                            hinhAnh = ResolveApiImage(product.HinhAnh),
                            size = "",
                            ghiChu = BuildDefaultSuggestionNote(product)
                        });
                    }
                    return (new
                    {
                        found = extraFood.Count,
                        items = extraFood.Select(p => new
                        {
                            maSanPham = p.MaSanPham,
                            tenSanPham = p.TenSanPham,
                            gia = p.DonGia,
                            loai = "Bánh / Đồ ăn kèm"
                        }).ToList()
                    }, "SUGGEST_ITEMS");
                }

                return (new
                {
                    success = true,
                    message = "Em đã gợi ý hết các loại bánh phù hợp còn lại trong thực đơn ạ."
                }, "NONE");
            }

            // Gợi ý ít ngọt phải lọc thực tế trên menu, kể cả khi Gemini gọi nhầm tool tra cứu.
            bool asksLightSweet = Regex.IsMatch(kw, @"\b(it ngot|it duong|khong ngot|thanh mat|giam ngot)\b");
            if (asksLightSweet)
            {
                var lightDrinks = sanPhams
                    .Where(p => p.DangBan && !LaMonAn(p) && (maxPrice <= 0m || p.DonGia <= maxPrice))
                    .Where(p =>
                    {
                        string name = NormalizeProductText(p.TenSanPham);
                        return !name.Contains("tra sua") &&
                               !name.Contains("tran chau") &&
                               !name.Contains("sua dac") &&
                               !name.Contains("socola") &&
                               !name.Contains("kem");
                    })
                    .OrderByDescending(p =>
                    {
                        string name = NormalizeProductText(p.TenSanPham);
                        int score = 0;
                        if (name.Contains("tra") || name.Contains("chanh") || name.Contains("quyt") ||
                            name.Contains("vai") || name.Contains("dao") || name.Contains("nha dam")) score += 5;
                        if (name.Contains("ca phe den") || name.Contains("den da") || name.Contains("den nong")) score += 4;
                        return score;
                    })
                    .ThenBy(p => p.DonGia)
                    .Take(4)
                    .ToList();

                if (lightDrinks.Count > 0)
                {
                    foreach (var product in lightDrinks)
                    {
                        suggestedItems.Add(new
                        {
                            maSanPham = product.MaSanPham,
                            tenSanPham = product.TenSanPham,
                            giaBan = product.DonGia,
                            hinhAnh = ResolveApiImage(product.HinhAnh),
                            size = "M",
                            ghiChu = BuildDefaultSuggestionNote(product, true)
                        });
                    }
                    var lightSession = GetOrCreateSession(maBan);
                    lock (lightSession) lightSession.LastSuggestedProductIds = lightDrinks.Select(p => p.MaSanPham).ToList();
                    return (new
                    {
                        found = lightDrinks.Count,
                        items = lightDrinks.Select(p => new
                        {
                            maSanPham = p.MaSanPham,
                            tenSanPham = p.TenSanPham,
                            gia = p.DonGia,
                            loai = "Đồ uống ít ngọt"
                        }).ToList()
                    }, "SUGGEST_ITEMS");
                }
            }

            // Câu hỏi ngân sách chung phải lọc theo giá và nhóm đồ uống,
            // không dùng cụm "nước gì/uống được" làm tên sản phẩm.
            bool asksDrinkByBudget = Regex.IsMatch(kw, @"\b(uong|do uong|nuoc|tra|ca phe|cafe)\b") &&
                                     maxPrice > 0m && specificTerms.Count == 0 &&
                                     !Regex.IsMatch(kw, @"\b(banh|mousse|cheesecake|tiramisu|an vat)\b");
            if (asksDrinkByBudget)
            {
                var budgetDrinks = PickPriceSpread(sanPhams.Where(p => p.DangBan && !LaMonAn(p) && p.DonGia <= maxPrice), 4);
                foreach (var product in budgetDrinks)
                {
                    suggestedItems.Add(new
                    {
                        maSanPham = product.MaSanPham,
                        tenSanPham = product.TenSanPham,
                        giaBan = product.DonGia,
                        hinhAnh = ResolveApiImage(product.HinhAnh),
                        size = "M",
                        ghiChu = BuildDefaultSuggestionNote(product)
                    });
                }
                var budgetSession = GetOrCreateSession(maBan);
                lock (budgetSession) budgetSession.LastSuggestedProductIds = budgetDrinks.Select(p => p.MaSanPham).ToList();
                if (budgetDrinks.Count > 0)
                    return (new
                    {
                        found = budgetDrinks.Count,
                        budgetApplied = maxPrice,
                        items = budgetDrinks.Select(p => new
                        {
                            maSanPham = p.MaSanPham,
                            tenSanPham = p.TenSanPham,
                            gia = p.DonGia,
                            loai = "Đồ uống"
                        }).ToList()
                    }, "SUGGEST_ITEMS");
            }

            var matched = sanPhams
                .Where(s => maxPrice <= 0 || s.DonGia <= maxPrice)
                .Select(s =>
                {
                    string normalizedName = NormalizeProductText(s.TenSanPham);
                    string normalizedCategory = NormalizeProductText(s.DanhMuc?.TenDanhMuc ?? "");
                    string searchable = normalizedName + " " + normalizedCategory;
                    int score = 0;
                    int specificMatchCount = specificTerms.Count(term => searchable.Contains(term, StringComparison.Ordinal));

                    if (!string.IsNullOrWhiteSpace(kw))
                    {
                        if (normalizedName.Equals(kw, StringComparison.Ordinal)) score += 100;
                        else if (normalizedName.Contains(kw, StringComparison.Ordinal)) score += 60;
                        if (normalizedCategory.Contains(kw, StringComparison.Ordinal)) score += 25;
                    }

                    foreach (string token in tokens)
                    {
                        if (normalizedName.Contains(token, StringComparison.Ordinal))
                            score += token.Length >= 5 ? 6 : 3;
                        else if (normalizedCategory.Contains(token, StringComparison.Ordinal))
                            score += 1;
                    }

                    var words = tokens.ToArray();
                    for (int i = 0; i + 1 < words.Length; i++)
                    {
                        string phrase = words[i] + " " + words[i + 1];
                        if (normalizedName.Contains(phrase, StringComparison.Ordinal)) score += 5;
                    }

                    return new { Product = s, Score = score, SpecificMatchCount = specificMatchCount };
                })
                .Where(x => specificTerms.Count > 0
                    ? x.SpecificMatchCount >= requiredSpecificMatches
                    : (string.IsNullOrWhiteSpace(kw) || x.Score > 0))
                .OrderByDescending(x => x.SpecificMatchCount)
                .ThenByDescending(x => x.Score)
                .ThenBy(x => x.Product.DonGia)
                .Take(4)
                .Select(x => x.Product)
                .ToList();

            if (!matched.Any())
            {
                return (new
                {
                    found = 0,
                    message = ProductNotFoundReply,
                    reply_to_customer = ProductNotFoundReply
                }, "NONE");
            }

            var session = GetOrCreateSession(maBan);
            lock (session)
            {
                session.LastSuggestedProductIds = matched.Select(m => m.MaSanPham).ToList();
            }

            foreach (var sp in matched.Take(4))
            {
                bool isFood = LaMonAn(sp);
                suggestedItems.Add(new
                {
                    maSanPham = sp.MaSanPham,
                    tenSanPham = sp.TenSanPham,
                    giaBan = GetSuggestedUnitPrice(sp),
                    hinhAnh = ResolveApiImage(sp.HinhAnh),
                    size = isFood ? "" : GetDefaultSize(sp),
                    ghiChu = BuildDefaultSuggestionNote(sp)
                });
            }

            return (new
            {
                found = matched.Count,
                items = matched.Select(s => new
                {
                    maSanPham = s.MaSanPham,
                    tenSanPham = s.TenSanPham,
                    DanhMuc = s.DanhMuc?.TenDanhMuc ?? "",
                    Gia = GetSuggestedUnitPrice(s),
                    Loai = LaMonAn(s) ? "Bánh / Đồ ăn kèm" : "Đồ uống"
                })
            }, "SUGGEST_ITEMS");
        }

        private (object Result, string Action) ToolGoiYMon(
            JsonObject args,
            int maBan,
            List<SanPham> sanPhams,
            List<object> suggestedItems)
        {
            string keyword = args["tu_khoa"]?.GetValue<string>() ?? "";
            string rawTaste = args["khau_vi"]?.GetValue<string>() ?? "";
            string combinedInput = $"{keyword} {rawTaste}".Trim();
            var rememberedPreferences = GetEffectivePreferences(maBan, combinedInput);
            string drinkPreference = rememberedPreferences.DrinkType;
            string tastePreference = rememberedPreferences.Taste;
            string intentText = NormalizeProductText(combinedInput + " " + drinkPreference + " " + tastePreference);
            decimal budget = args["ngan_sach"]?.GetValue<decimal>() ?? 0m;
            decimal parsedBudget = ExtractBudgetFromText($"{keyword} {rawTaste}");
            if (parsedBudget > 0m) budget = parsedBudget;

            string originalSuggestionText = $"{keyword} {rawTaste}";
            var peopleCountOptions = ExtractPeopleCountOptions(originalSuggestionText);
            int toolPeopleCount = args["so_nguoi"]?.GetValue<int>() ?? 0;
            if (peopleCountOptions.Count == 0 && toolPeopleCount is >= 1 and <= 10)
                peopleCountOptions.Add(toolPeopleCount);
            bool asksFood = Regex.IsMatch(intentText, @"\b(banh|mousse|croissant|cheesecake|tiramisu|snack|do an|an vat)\b");
            bool asksDrink = Regex.IsMatch(intentText, @"\b(uong|do uong|nuoc|tra|ca phe|cafe|chanh leo|dao|vai|matcha|bac xiu|latte)\b");
            bool wantsGroupRecommendation = peopleCountOptions.Count > 0 &&
                                            (intentText.Contains("nhom") || asksDrink || asksFood ||
                                             intentText.Contains("goi y") || intentText.Contains("tu van"));
            bool wantCombo = intentText.Contains("combo") || intentText.Contains("an kem") ||
                             (asksFood && asksDrink) || wantsGroupRecommendation;
            if (wantCombo && peopleCountOptions.Count == 0) peopleCountOptions.Add(2);
            int peopleCount = peopleCountOptions.Count > 0 ? peopleCountOptions.Max() : 1;
            bool wantLightSweet = intentText.Contains("it ngot") || intentText.Contains("it duong") ||
                                  intentText.Contains("khong ngot") || intentText.Contains("khong duong") ||
                                  intentText.Contains("thanh mat") || tastePreference == "Ít ngọt" || tastePreference == "Không đường";
            bool preferCoffee = drinkPreference == "Cà phê";
            bool preferTea = drinkPreference == "Trà";
            bool preferMixedDrinks = drinkPreference == "Kết hợp cà phê và trà";
            bool followupFood = IsFollowupFoodSuggestionRequest($"{keyword} {rawTaste}");

            string keywordForProducts = Regex.Replace(NormalizeProductText(keyword),
                @"\b\d{1,3}(?:[.,]\d{3})+\b|\b\d+\s*(?:k|nghin|ngan|dong|d|vnd)\b|\b\d+\b",
                " ", RegexOptions.IgnoreCase);
            keywordForProducts = Regex.Replace(keywordForProducts, @"\s+", " ").Trim();
            var specificTerms = GetSpecificMenuSearchTerms(keywordForProducts);

            List<int> previouslySuggested;
            var session = GetOrCreateSession(maBan);
            lock (session) previouslySuggested = session.LastSuggestedProductIds?.ToList() ?? new List<int>();

            IEnumerable<SanPham> baseMenu = sanPhams.Where(p => p.DangBan);
            if (followupFood)
            {
                baseMenu = baseMenu.Where(LaMonAn)
                    .Where(p => !previouslySuggested.Contains(p.MaSanPham));
                asksFood = true;
                asksDrink = false;
                wantCombo = false;
                specificTerms.Clear();
            }

            IEnumerable<SanPham> typeFiltered = baseMenu;
            if (!wantCombo)
            {
                if (asksDrink && !asksFood) typeFiltered = typeFiltered.Where(p => !LaMonAn(p));
                else if (asksFood && !asksDrink) typeFiltered = typeFiltered.Where(LaMonAn);
                else if (wantLightSweet && !asksFood) typeFiltered = typeFiltered.Where(p => !LaMonAn(p));

                // Sở thích trong câu hiện tại được ưu tiên; nếu không có thì dùng sở thích đã nhớ.
                if (preferCoffee)
                    typeFiltered = typeFiltered.Where(IsCoffeeDrink);
                else if (preferTea)
                    typeFiltered = typeFiltered.Where(IsTeaDrink);
                else if (preferMixedDrinks)
                    typeFiltered = typeFiltered.Where(p => IsCoffeeDrink(p) || IsTeaDrink(p));
            }

            var withinBudget = typeFiltered
                .Where(p => budget <= 0m || GetSuggestedUnitPrice(p) <= budget)
                .ToList();

            if (followupFood && withinBudget.Count == 0)
            {
                return (new
                {
                    success = true,
                    message = "Em đã gợi ý hết các loại bánh phù hợp còn lại trong thực đơn ạ."
                }, "NONE");
            }

            // Với yêu cầu ít ngọt, ưu tiên cà phê đen và trà trái cây; đẩy trà sữa/topping ngọt ra ngoài.
            if (wantLightSweet && !wantCombo)
            {
                var lighter = withinBudget.Where(p =>
                {
                    string n = NormalizeProductText(p.TenSanPham);
                    return !LaMonAn(p) &&
                           !n.Contains("tra sua") &&
                           !n.Contains("tran chau") &&
                           !n.Contains("sua dac") &&
                           !n.Contains("socola") &&
                           !n.Contains("kem");
                }).ToList();
                if (lighter.Count > 0) withinBudget = lighter;
            }

            // Tìm theo tên món khi khách nêu rõ; các từ ngân sách/loại đồ uống không được coi là tên món.
            List<SanPham> ranked;
            if (specificTerms.Count > 0 && !followupFood)
            {
                ranked = withinBudget
                    .Select(p =>
                    {
                        string searchable = NormalizeProductText(p.TenSanPham) + " " +
                                            NormalizeProductText(p.DanhMuc?.TenDanhMuc ?? "");
                        int matches = specificTerms.Count(term => searchable.Contains(term, StringComparison.Ordinal));
                        return new { Product = p, Matches = matches };
                    })
                    .Where(x => x.Matches >= (specificTerms.Count <= 1 ? 1 : Math.Min(2, specificTerms.Count)))
                    .OrderByDescending(x => x.Matches)
                    .ThenBy(x => x.Product.DonGia)
                    .Select(x => x.Product)
                    .Take(4)
                    .ToList();
            }
            else
            {
                ranked = new List<SanPham>();
            }

            // Combo theo số người thực tế: mỗi người tối thiểu một đồ uống.
            // Nếu khách nói khoảng 4-5 người, tạo phương án riêng cho nhóm 4 và nhóm 5.
            var comboOptions = new List<(List<(SanPham Product, int Quantity)> Items, decimal Total, int PeopleCount, string Name)>();
            if (wantCombo)
            {
                if (peopleCountOptions.Count == 0) peopleCountOptions.Add(2);
                var allAvailableDrinks = withinBudget.Where(p => !LaMonAn(p)).ToList();
                var drinks = allAvailableDrinks;
                if (preferCoffee) drinks = allAvailableDrinks.Where(IsCoffeeDrink).ToList();
                else if (preferTea) drinks = allAvailableDrinks.Where(IsTeaDrink).ToList();
                else if (preferMixedDrinks)
                {
                    var mixedPool = allAvailableDrinks.Where(p => IsCoffeeDrink(p) || IsTeaDrink(p)).ToList();
                    if (mixedPool.Count > 0) drinks = mixedPool;
                }

                if (wantLightSweet)
                {
                    var lighterPool = drinks.Where(IsNaturallyLighterDrink).ToList();
                    if (lighterPool.Count >= Math.Min(peopleCountOptions.DefaultIfEmpty(2).Min(), drinks.Count))
                        drinks = lighterPool;
                }
                drinks = drinks.OrderBy(GetSuggestedUnitPrice).ThenBy(p => p.TenSanPham).ToList();
                var foods = withinBudget.Where(LaMonAn).OrderBy(p => p.DonGia).ThenBy(p => p.TenSanPham).ToList();
                var candidateCombos = new List<(List<(SanPham Product, int Quantity)> Items, decimal Total, int PeopleCount, int Strategy, string Name, string Key)>();

                foreach (int requestedPeople in peopleCountOptions.Distinct().OrderBy(x => x))
                {
                    if (drinks.Count == 0) continue;
                    var strategySeeds = new List<(string Label, List<SanPham> Seed, int Strategy)>
                    {
                        ("tiết kiệm", drinks.OrderBy(GetSuggestedUnitPrice).ThenBy(p => p.TenSanPham).Take(requestedPeople).ToList(), 0),
                        ("đa dạng", PickPriceSpread(drinks, requestedPeople), 1),
                        ("nhiều lựa chọn", drinks.OrderByDescending(GetSuggestedUnitPrice).ThenBy(p => p.TenSanPham).Take(requestedPeople).ToList(), 2)
                    };

                    foreach (var strategy in strategySeeds)
                    {
                        var drinkSelection = strategy.Seed.ToList();
                        int fillIndex = 0;
                        while (drinkSelection.Count < requestedPeople && drinks.Count > 0)
                        {
                            drinkSelection.Add(drinks[fillIndex % drinks.Count]);
                            fillIndex++;
                        }
                        if (drinkSelection.Count != requestedPeople) continue;

                        if (preferMixedDrinks && requestedPeople >= 2)
                        {
                            var coffeeChoice = drinks.Where(IsCoffeeDrink).OrderBy(p => p.DonGia).FirstOrDefault();
                            var teaChoice = drinks.Where(IsTeaDrink).OrderBy(p => p.DonGia).FirstOrDefault();
                            if (coffeeChoice != null && teaChoice != null)
                            {
                                if (!drinkSelection.Any(IsCoffeeDrink)) drinkSelection[0] = coffeeChoice;
                                if (!drinkSelection.Any(IsTeaDrink)) drinkSelection[drinkSelection.Count - 1] = teaChoice;
                            }
                        }

                        decimal drinkTotal = drinkSelection.Sum(GetSuggestedUnitPrice);
                        if (budget > 0m && drinkTotal > budget) continue;

                        var items = drinkSelection
                            .GroupBy(p => p.MaSanPham)
                            .Select(g => (Product: g.First(), Quantity: g.Count()))
                            .ToList();
                        decimal total = drinkTotal;
                        decimal remainingBudget = budget > 0m ? budget - total : decimal.MaxValue;

                        // Bánh dùng chung: tính khoảng 1 phần bánh cho mỗi 2 người.
                        // Nhóm 4 người có ít nhất 2 phần; 5-6 người có 3 phần.
                        // Nếu quán chỉ có một loại bánh phù hợp, tăng số lượng cùng loại thay vì chỉ thêm 1 bánh.
                        int targetFoodPortions = Math.Max(1, (requestedPeople + 1) / 2);
                        int maxFoodTypes = Math.Min(requestedPeople >= 4 ? 2 : 1, foods.Count);
                        IEnumerable<SanPham> foodOrder = strategy.Strategy switch
                        {
                            0 => foods.OrderBy(p => GetSuggestedUnitPrice(p)),
                            1 => PickPriceSpread(foods, maxFoodTypes),
                            _ => foods.OrderByDescending(p => GetSuggestedUnitPrice(p))
                        };
                        var selectedFoods = foodOrder
                            .Where(food => !items.Any(x => x.Product.MaSanPham == food.MaSanPham))
                            .Take(maxFoodTypes)
                            .ToList();
                        if (selectedFoods.Count == 0 && foods.Count > 0)
                            selectedFoods = foodOrder.Take(1).ToList();

                        int remainingFoodPortions = targetFoodPortions;
                        for (int foodIndex = 0; foodIndex < selectedFoods.Count && remainingFoodPortions > 0; foodIndex++)
                        {
                            var food = selectedFoods[foodIndex];
                            int remainingTypes = selectedFoods.Count - foodIndex;
                            int targetForThisFood = (int)Math.Ceiling(remainingFoodPortions / (double)remainingTypes);
                            decimal foodUnitPrice = GetSuggestedUnitPrice(food);
                            int affordableQuantity = budget > 0m && foodUnitPrice > 0m
                                ? (int)Math.Floor(remainingBudget / foodUnitPrice)
                                : targetForThisFood;
                            int foodQuantity = Math.Min(targetForThisFood, affordableQuantity);
                            if (foodQuantity <= 0) continue;

                            items.Add((food, foodQuantity));
                            total += foodUnitPrice * foodQuantity;
                            if (budget > 0m) remainingBudget -= foodUnitPrice * foodQuantity;
                            remainingFoodPortions -= foodQuantity;
                        }

                        string key = string.Join("|", items.OrderBy(x => x.Product.MaSanPham)
                            .Select(x => $"{x.Product.MaSanPham}:{x.Quantity}"));
                        candidateCombos.Add((items, total, requestedPeople, strategy.Strategy,
                            $"Phương án kết hợp {requestedPeople} người – {strategy.Label}", key));
                    }
                }

                var uniqueCandidates = candidateCombos
                    .GroupBy(x => $"{x.PeopleCount}:{x.Key}")
                    .Select(g => g.First())
                    .ToList();

                // Với khoảng số người (ví dụ 4-5), cố gắng đưa ít nhất một phương án cho từng số lượng.
                foreach (int requestedPeople in peopleCountOptions.Distinct().OrderBy(x => x))
                {
                    var groupCandidates = uniqueCandidates
                        .Where(x => x.PeopleCount == requestedPeople)
                        .OrderBy(x => x.Strategy)
                        .ToList();
                    if (groupCandidates.Count > 0)
                    {
                        var firstForGroup = groupCandidates[0];
                        comboOptions.Add((firstForGroup.Items, firstForGroup.Total, firstForGroup.PeopleCount, firstForGroup.Name));
                    }
                }

                foreach (var candidate in uniqueCandidates.OrderBy(x => x.Strategy).ThenBy(x => x.PeopleCount))
                {
                    if (comboOptions.Count >= 3) break;
                    if (comboOptions.Any(x => x.PeopleCount == candidate.PeopleCount &&
                        string.Join("|", x.Items.OrderBy(y => y.Product.MaSanPham).Select(y => $"{y.Product.MaSanPham}:{y.Quantity}")) == candidate.Key))
                        continue;
                    comboOptions.Add((candidate.Items, candidate.Total, candidate.PeopleCount, candidate.Name));
                }
                if (comboOptions.Count > 3) comboOptions = comboOptions.Take(3).ToList();

                if (comboOptions.Count == 0)
                {
                    var activeDrinksQuery = sanPhams.Where(p => p.DangBan && !LaMonAn(p));
                    if (preferCoffee) activeDrinksQuery = activeDrinksQuery.Where(IsCoffeeDrink);
                    else if (preferTea) activeDrinksQuery = activeDrinksQuery.Where(IsTeaDrink);
                    else if (preferMixedDrinks) activeDrinksQuery = activeDrinksQuery.Where(p => IsCoffeeDrink(p) || IsTeaDrink(p));
                    var activeDrinks = activeDrinksQuery.OrderBy(GetSuggestedUnitPrice).ToList();
                    int targetPeople = peopleCountOptions.Distinct().DefaultIfEmpty(2).Min();
                    decimal minimumDrinkTotal = activeDrinks.Count == 0
                        ? 0m
                        : activeDrinks.Take(targetPeople).Sum(GetSuggestedUnitPrice) +
                          Math.Max(0, targetPeople - activeDrinks.Count) * GetSuggestedUnitPrice(activeDrinks.First());
                    string groupText = peopleCountOptions.Count > 1
                        ? $"nhóm {peopleCountOptions.Min()} đến {peopleCountOptions.Max()} người"
                        : $"nhóm {targetPeople} người";
                    string message = activeDrinks.Count == 0
                        ? $"Dạ, hiện thực đơn chưa có đủ đồ uống để tạo combo cho {groupText} ạ."
                        : budget > 0m && minimumDrinkTotal > budget
                            ? $"Dạ, ngân sách {budget.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đồng chưa đủ cho {groupText}. Chi phí tối thiểu cho mỗi người một đồ uống khoảng {minimumDrinkTotal.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} đồng ạ."
                            : $"Dạ, em chưa ghép được combo phù hợp cho {groupText} từ thực đơn hiện tại ạ.";
                    return (new
                    {
                        success = true,
                        found = 0,
                        peopleCount,
                        peopleCountOptions = peopleCountOptions,
                        budgetApplied = budget,
                        comboOptions = Array.Empty<object>(),
                        items = Array.Empty<object>(),
                        message
                    }, "SUGGEST_ITEMS");
                }
            }

            if (comboOptions.Count > 0)
            {
                var flattened = comboOptions.SelectMany(x => x.Items)
                    .GroupBy(x => x.Product.MaSanPham)
                    .Select(g => g.First().Product)
                    .ToList();

                foreach (var product in flattened)
                {
                    bool isFood = LaMonAn(product);
                    suggestedItems.Add(new
                    {
                        maSanPham = product.MaSanPham,
                        tenSanPham = product.TenSanPham,
                        giaBan = GetSuggestedUnitPrice(product),
                        hinhAnh = ResolveApiImage(product.HinhAnh),
                        size = isFood ? "" : GetDefaultSize(product),
                        ghiChu = BuildDefaultSuggestionNote(product, wantLightSweet, tastePreference)
                    });
                }

                var comboPayload = comboOptions.Select(option => new
                {
                    name = option.Name,
                    peopleCount = option.PeopleCount,
                    total = option.Total,
                    items = option.Items
                        .GroupBy(x => x.Product.MaSanPham)
                        .Select(group =>
                        {
                            var product = group.First().Product;
                            bool food = LaMonAn(product);
                            return new
                            {
                                maSanPham = product.MaSanPham,
                                tenSanPham = product.TenSanPham,
                                soLuong = group.Sum(x => x.Quantity),
                                giaBan = GetSuggestedUnitPrice(product),
                                size = food ? "" : GetDefaultSize(product),
                                ghiChu = BuildDefaultSuggestionNote(product, wantLightSweet, tastePreference)
                            };
                        }).ToList()
                }).ToList();

                lock (session) session.LastSuggestedProductIds = flattened.Select(p => p.MaSanPham).ToList();

                return (new
                {
                    success = true,
                    found = flattened.Count,
                    peopleCount,
                    peopleCountOptions = peopleCountOptions,
                    budgetApplied = budget,
                    comboOptions = comboPayload,
                    items = flattened.Select(p => new
                    {
                        maSanPham = p.MaSanPham,
                        tenSanPham = p.TenSanPham,
                        gia = GetSuggestedUnitPrice(p),
                        loai = LaMonAn(p) ? "Bánh / Đồ ăn kèm" : "Đồ uống"
                    }).ToList()
                }, "SUGGEST_ITEMS");
            }

            if (followupFood && ranked.Count == 0)
            {
                ranked = withinBudget.OrderBy(p => p.DonGia).Take(4).ToList();
            }
            else if (ranked.Count == 0 && (budget > 0m || wantLightSweet) && (asksDrink || wantLightSweet))
            {
                var drinkCandidates = withinBudget.Where(p => !LaMonAn(p)).ToList();
                ranked = wantLightSweet
                    ? drinkCandidates.OrderByDescending(p =>
                    {
                        string n = NormalizeProductText(p.TenSanPham);
                        int score = 0;
                        if (n.Contains("tra") || n.Contains("chanh") || n.Contains("quyt") || n.Contains("vai") || n.Contains("dao")) score += 5;
                        if (n.Contains("ca phe den") || n.Contains("den da") || n.Contains("den nong")) score += 4;
                        if (n.Contains("tra sua") || n.Contains("tran chau") || n.Contains("socola") || n.Contains("kem")) score -= 10;
                        return score;
                    }).ThenBy(p => p.DonGia).Take(4).ToList()
                    : PickPriceSpread(drinkCandidates, 4);
            }
            else if (ranked.Count == 0 && (asksFood || followupFood))
            {
                ranked = withinBudget.Where(LaMonAn).OrderBy(p => p.DonGia).Take(4).ToList();
            }
            else if (ranked.Count == 0 &&
                     (budget > 0m || Regex.IsMatch(intentText, @"\b(co mon gi|hom nay co mon|thuc don co gi|goi y mon|mon nao ngon|nuoc gi)\b")))
            {
                ranked = PickPriceSpread(withinBudget.Where(p => !LaMonAn(p)), 4);
                if (ranked.Count == 0) ranked = PickPriceSpread(withinBudget, 4);
            }

            ranked = ranked.DistinctBy(p => p.MaSanPham).Take(4).ToList();
            if (ranked.Count == 0)
            {
                lock (session) session.LastSuggestedProductIds.Clear();
                return (new
                {
                    success = true,
                    found = 0,
                    budgetApplied = budget,
                    items = Array.Empty<object>(),
                    message = "Dạ, em chưa tìm thấy món phù hợp trong thực đơn đang bán ạ."
                }, "SUGGEST_ITEMS");
            }

            lock (session) session.LastSuggestedProductIds = ranked.Select(p => p.MaSanPham).ToList();

            foreach (var product in ranked)
            {
                bool isFood = LaMonAn(product);
                suggestedItems.Add(new
                {
                    maSanPham = product.MaSanPham,
                    tenSanPham = product.TenSanPham,
                    giaBan = GetSuggestedUnitPrice(product),
                    hinhAnh = ResolveApiImage(product.HinhAnh),
                    size = isFood ? "" : GetDefaultSize(product),
                    ghiChu = BuildDefaultSuggestionNote(product, wantLightSweet, tastePreference)
                });
            }

            return (new
            {
                success = true,
                found = ranked.Count,
                budgetApplied = budget,
                peopleCount,
                items = ranked.Select(p => new
                {
                    maSanPham = p.MaSanPham,
                    tenSanPham = p.TenSanPham,
                    gia = GetSuggestedUnitPrice(p),
                    loai = LaMonAn(p) ? "Bánh / Đồ ăn kèm" : "Đồ uống"
                }).ToList()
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

        private static bool IsOrderProgressLookup(string? text)
        {
            string normalized = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(normalized)) return false;

            // Yêu cầu thanh toán/lấy bill phải được ưu tiên; không chuyển nhầm thành tra cứu đơn.
            bool isPaymentRequest = Regex.IsMatch(normalized,
                @"\b(thanh toan|tinh tien|tinh bill|tinh hoa don|lay hoa don|in hoa don|ra bill|in bill|tra tien|goi thu ngan)\b");
            if (isPaymentRequest) return false;

            bool mentionsOrder = normalized.Contains("don hang") ||
                                 normalized.Contains("don cua") ||
                                 normalized.Contains("don minh") ||
                                 normalized.Contains("don toi") ||
                                 normalized.Contains("don ban") ||
                                 normalized.Contains("hoa don") ||
                                 normalized.Contains("bill") ||
                                 Regex.IsMatch(normalized, @"\bdon\b");
            bool asksProgress = normalized.Contains("tien do") ||
                                normalized.Contains("hoa don") ||
                                normalized.Contains("bill") ||
                                normalized.Contains("trang thai") ||
                                normalized.Contains("pha che") ||
                                normalized.Contains("xong chua") ||
                                normalized.Contains("toi dau") ||
                                normalized.Contains("den dau") ||
                                normalized.Contains("bao gio") ||
                                normalized.Contains("khi nao") ||
                                normalized.Contains("bao lau") ||
                                normalized.Contains("the nao") ||
                                normalized.Contains("bao nhieu") ||
                                normalized.Contains("tong tien") ||
                                normalized.Contains("gia tri") ||
                                normalized.Contains("hien tai") ||
                                normalized.Contains("thanh tien") ||
                                normalized.Contains("kiem tra") ||
                                normalized.Contains("tra cuu") ||
                                normalized.Contains("xem") ||
                                normalized.Contains("tim");

            return mentionsOrder && asksProgress;
        }

        private static List<PendingOrderItem> MergeEquivalentPendingItems(IEnumerable<PendingOrderItem> source)
        {
            var merged = new List<PendingOrderItem>();
            var indexByKey = new Dictionary<string, PendingOrderItem>(StringComparer.Ordinal);

            foreach (var item in source ?? Enumerable.Empty<PendingOrderItem>())
            {
                string size = GetPendingItemSize(item).Trim().ToUpperInvariant();
                string note = NormalizeProductText(CleanOrderNoteSizePrefix(item.GhiChu));
                string key = $"{item.MaSanPham}|{size}|{(item.CoTranChau ? "1" : "0")}|{note}";

                if (indexByKey.TryGetValue(key, out var existing))
                {
                    existing.SoLuong += Math.Max(0, item.SoLuong);
                    continue;
                }

                var clone = new PendingOrderItem
                {
                    MaSanPham = item.MaSanPham,
                    TenSanPham = item.TenSanPham,
                    Size = size,
                    HasExplicitSize = item.HasExplicitSize || (size is "S" or "M" or "L"),
                    SoLuong = Math.Clamp(item.SoLuong, 1, 20),
                    DonGiaCoBan = item.DonGiaCoBan,
                    DonGia = item.DonGia,
                    CoTranChau = item.CoTranChau,
                    HasExplicitTopping = item.HasExplicitTopping,
                    GhiChu = CleanOrderNoteSizePrefix(item.GhiChu),
                    ValidationError = item.ValidationError
                };
                indexByKey[key] = clone;
                merged.Add(clone);
            }

            return merged;
        }

        private async Task<(object Result, string Action)> TaoDonChoXacNhanNhieuMonAsync(
            List<PendingOrderItem> items,
            int maBan,
            bool mergeWithExisting = false)
        {
            if (items == null || items.Count == 0)
                return (new { success = false, message = "Đơn nháp chưa có món hợp lệ." }, "NONE");

            var productIds = items.Select(x => x.MaSanPham).Distinct().ToList();
            var currentProducts = await _context.SanPhams.AsNoTracking()
                .Include(x => x.DanhMuc)
                .Where(x => productIds.Contains(x.MaSanPham) && x.DangBan)
                .ToDictionaryAsync(x => x.MaSanPham);
            foreach (var item in items)
            {
                if (!currentProducts.TryGetValue(item.MaSanPham, out var currentProduct))
                    return (new { success = false, message = $"{item.TenSanPham} hiện không còn bán. Đơn nháp chưa được thay đổi ạ." }, "NONE");
                if (!string.IsNullOrWhiteSpace(item.ValidationError))
                    return (new { success = false, message = item.ValidationError }, "NONE");
                item.TenSanPham = currentProduct.TenSanPham;
                item.DonGiaCoBan = currentProduct.DonGia;
                string? optionError = ValidateProductOptions(currentProduct, item.Size, item.HasExplicitSize,
                    item.CoTranChau, item.HasExplicitTopping, item.GhiChu);
                if (optionError != null)
                    return (new { success = false, message = optionError }, "NONE");
                item.SoLuong = Math.Clamp(item.SoLuong, 1, 20);
                string storedExplicitSize = (item.Size ?? string.Empty).Trim().ToUpperInvariant();
                string legacyNoteSize = ExtractSizeFromOrderNote(item.GhiChu);
                if (item.HasExplicitSize && (storedExplicitSize is "S" or "M" or "L"))
                    item.Size = storedExplicitSize;
                else if (legacyNoteSize is "S" or "M" or "L")
                {
                    item.Size = legacyNoteSize;
                    item.HasExplicitSize = true;
                }
                item.GhiChu = CleanOrderNoteSizePrefix(item.GhiChu);
                if (item.DonGiaCoBan <= 0m)
                    return (new { success = false, message = "Không xác định được giá gốc của một món trong đơn." }, "NONE");
                item.DonGia = item.DonGiaCoBan + (!LaMonAn(currentProduct) ? GetSizeSurcharge(item.MaSanPham, item.Size) : 0m)
                    + (item.CoTranChau ? GetPearlSurcharge(item.MaSanPham) : 0m);
            }

            // Sau thao tác đổi món, món mới có thể trùng với món đã có trong đơn.
            // Gộp các dòng giống hệt nhau để không hiển thị Bạc xỉu thành hai dòng M riêng.
            items = MergeEquivalentPendingItems(items);

            string token = Guid.NewGuid().ToString("N");
            var draft = new PendingRobotOrder(token, maBan, items, DateTime.UtcNow.AddMinutes(15));

            if (!await PersistPendingDraftAsync(draft))
                return (new { success = false, message = "Chưa lưu được đơn nháp. Bạn thử lại giúp mình nhé!" }, "NONE");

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
                    size = GetPendingItemSize(i),
                    coTranChau = i.CoTranChau,
                    ghiChu = CleanOrderNoteSizePrefix(i.GhiChu),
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
                ThoiGianTao = DateTime.UtcNow,
                TrangThai = "ChoXuLy"
            });
            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync("NhanYeuCauHoTro", ban.TenBan, "GoiNhanVien", noiDung);
            return (new { success = true, ban = ban.TenBan, noiDung }, "STAFF_CALLED");
        }

        private async Task<HoaDon?> GetLatestPayableInvoiceAsync(int maBan)
        {
            return await _context.HoaDons
                .AsNoTracking()
                .Include(h => h.ChiTietHoaDons!)
                .ThenInclude(c => c.SanPham)
                .Where(h => h.MaBan == maBan &&
                            h.TrangThai == "DangPhucVu" &&
                            h.TongTien > 0m &&
                            h.ChiTietHoaDons!.Any(c => c.SoLuong > 0 && c.DonGiaLucDat > 0m))
                .OrderByDescending(h => h.NgayTao)
                .FirstOrDefaultAsync();
        }

        private async Task<(object Result, string Action)> ToolYeuCauThanhToan(JsonObject args, int maBan)
        {
            string phuongThuc = args["phuong_thuc"]?.GetValue<string>() ?? "Tại bàn";
            var ban = await _context.Bans.FindAsync(maBan);
            if (ban == null) return (new { success = false, message = "Không tìm thấy bàn cần thanh toán." }, "NONE");

            var hoaDon = await GetLatestPayableInvoiceAsync(maBan);
            var pendingDraft = await GetActivePendingOrderForTableAsync(maBan);
            bool hasPayableInvoice = hoaDon != null;

            if (!hasPayableInvoice)
            {
                // Dọn trạng thái thanh toán cũ nếu bàn hiện không còn hóa đơn có món.
                if (string.Equals(ban.TrangThai, "ChoThanhToan", StringComparison.OrdinalIgnoreCase))
                {
                    ban.TrangThai = "DangSuDung";
                    await _context.SaveChangesAsync();
                    await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");
                }

                if (pendingDraft != null && pendingDraft.TongTienDuKien > 0m)
                {
                    return (new
                    {
                        success = true,
                        requiresDraftConfirmation = true,
                        tongTien = 0m,
                        pendingDraftTongTien = pendingDraft.TongTienDuKien,
                        pendingDraftTongSoLuong = pendingDraft.SoLuong,
                        pendingDraftSoLoaiMon = pendingDraft.Items.Count,
                        hasUnconfirmedDraft = true,
                        message = "Bàn chưa có hóa đơn đang phục vụ. Đơn nháp vẫn chưa xác nhận."
                    }, "PAYMENT_CONFIRMATION_REQUIRED");
                }

                return (new
                {
                    success = true,
                    tongTien = 0m,
                    pendingDraftTongTien = 0m,
                    hasUnconfirmedDraft = false,
                    message = "Bàn hiện chưa có hóa đơn nào để thanh toán."
                }, "NO_ACTIVE_INVOICE");
            }

            string noiDung = $"[Bé Phin AI] {ban.TenBan} yêu cầu thanh toán ({phuongThuc}) - Tổng hóa đơn hiện tại: {hoaDon!.TongTien:N0}đ";
            if (pendingDraft != null && pendingDraft.TongTienDuKien > 0m)
                noiDung += $" - Đơn nháp chưa xác nhận: {pendingDraft.TongTienDuKien:N0}đ (chưa gửi xuống quầy)";

            _context.YeuCauHoTros.Add(new YeuCauHoTro
            {
                MaBan = ban.MaBan,
                LoaiYeuCau = "ThanhToan",
                NoiDung = noiDung,
                ThoiGianTao = DateTime.UtcNow,
                TrangThai = "ChoXuLy"
            });

            ban.TrangThai = "ChoThanhToan";
            await _context.SaveChangesAsync();
            await _hubContext.Clients.All.SendAsync("NhanYeuCauHoTro", ban.TenBan, "ThanhToan", noiDung);
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return (new
            {
                success = true,
                tongTien = hoaDon.TongTien,
                pendingDraftTongTien = pendingDraft?.TongTienDuKien ?? 0m,
                hasUnconfirmedDraft = pendingDraft != null
            }, "OPEN_PAYMENT");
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
                    NgayTao = DateTime.UtcNow,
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

            if (IsPaymentRequest(msg))
            {
                var paymentExec = await ToolYeuCauThanhToan(new JsonObject(), maBan);
                string paymentReply = BuildVoiceToolReply(paymentExec.Action, paymentExec.Result);
                var draft = await GetActivePendingOrderForTableAsync(maBan);
                return Ok(new
                {
                    transcript = msg,
                    reply = paymentReply,
                    action = paymentExec.Action,
                    shouldListenNext = paymentExec.Action == "PAYMENT_CONFIRMATION_REQUIRED",
                    pendingOrder = BuildPendingOrderPayload(draft),
                    suggestedItems = Array.Empty<object>()
                });
            }

            if (msgLower.Contains("gọi nhân viên") || msgLower.Contains("hỗ trợ") || msgLower.Contains("thêm nước") || msgLower.Contains("khăn"))
            {
                await ToolGoiNhanVien(new JsonObject { ["noi_dung"] = msg }, maBan);
                return Ok(new
                {
                    transcript = msg,
                    reply = "Dạ, em đã báo nhân viên phục vụ ra hỗ trợ bàn anh chị ngay rồi ạ!",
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
                        ghiChu = BuildDefaultSuggestionNote(sp)
                    };
                })
                .ToList();

            if (monKhop.Any())
            {
                return Ok(new
                {
                    transcript = msg,
                    reply = $"Dạ, em tìm thấy {string.Join(", ", monKhop.Select(m => m.tenSanPham))} phù hợp với anh chị. Anh chị chọn món muốn thêm vào đơn ạ.",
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
                    size = isFood ? "" : GetDefaultSize(sp),
                    ghiChu = BuildDefaultSuggestionNote(sp)
                };
            });

            return Ok(new
            {
                transcript = msg,
                reply = "Dạ, đây là một số món đang bán tại quán. Anh chị muốn chọn món nào ạ?",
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
            var isPaymentRequest = string.Equals(req.LoaiYeuCau, "ThanhToan", StringComparison.OrdinalIgnoreCase);
            HoaDon? payableInvoice = null;

            if (isPaymentRequest)
            {
                payableInvoice = await GetLatestPayableInvoiceAsync(ban.MaBan);
                if (payableInvoice == null)
                {
                    // Không để banner hoặc trạng thái bàn cũ khiến khách tưởng đã gửi thanh toán.
                    if (string.Equals(ban.TrangThai, "ChoThanhToan", StringComparison.OrdinalIgnoreCase))
                    {
                        ban.TrangThai = "DangSuDung";
                        await _context.SaveChangesAsync();
                        await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");
                    }

                    var pendingDraft = await GetActivePendingOrderForTableAsync(ban.MaBan);
                    var message = pendingDraft != null && pendingDraft.TongTienDuKien > 0m
                        ? "Bàn chưa có hóa đơn được gửi xuống quầy. Đơn nháp vẫn cần được xác nhận trước khi yêu cầu thanh toán."
                        : "Bàn hiện chưa có hóa đơn có món để thanh toán. Vui lòng đặt và xác nhận đơn trước nhé!";
                    return Conflict(new { success = false, message });
                }
            }

            var noiDungYeuCau = (req.NoiDung ?? string.Empty).Trim();
            if (isPaymentRequest)
            {
                if (string.IsNullOrWhiteSpace(noiDungYeuCau))
                    noiDungYeuCau = "Yêu cầu thanh toán hóa đơn";
                noiDungYeuCau += $" - Tổng hóa đơn hiện tại: {payableInvoice!.TongTien:N0}đ";
            }

            _context.YeuCauHoTros.Add(new YeuCauHoTro
            {
                MaBan = ban.MaBan,
                LoaiYeuCau = req.LoaiYeuCau,
                NoiDung = noiDungYeuCau,
                ThoiGianTao = DateTime.UtcNow,
                TrangThai = "ChoXuLy"
            });

            if (isPaymentRequest)
                ban.TrangThai = "ChoThanhToan";

            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync("NhanYeuCauHoTro", ban.TenBan, req.LoaiYeuCau, noiDungYeuCau);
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

            var hoaDon = await GetLatestPayableInvoiceAsync(maBan);

            // Tự sửa trạng thái cũ nếu không còn hóa đơn có món thực tế.
            if (hoaDon == null && auth.Ban != null &&
                string.Equals(auth.Ban.TrangThai, "ChoThanhToan", StringComparison.OrdinalIgnoreCase))
            {
                auth.Ban.TrangThai = "DangSuDung";
                await _context.SaveChangesAsync();
                await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");
            }

            bool paymentRequested = hoaDon != null && string.Equals(
                auth.Ban?.TrangThai, "ChoThanhToan", StringComparison.OrdinalIgnoreCase);
            string paymentStatus = paymentRequested ? "Chờ thu ngân xác nhận thanh toán" : "";

            if (hoaDon == null)
                return Ok(new
                {
                    hasOrder = false,
                    tongTien = 0,
                    items = Array.Empty<object>(),
                    paymentRequested,
                    paymentStatus
                });

            var items = (hoaDon.ChiTietHoaDons ?? new List<ChiTietHoaDon>()).Select(c => new
            {
                tenSanPham = c.SanPham?.TenSanPham ?? "Đồ uống",
                hinhAnh = ResolveApiImage(c.SanPham?.HinhAnh),
                soLuong = c.SoLuong,
                size = ExtractSizeFromOrderNote(c.GhiChu),
                donGia = c.DonGiaLucDat,
                thanhTien = c.SoLuong * c.DonGiaLucDat,
                ghiChu = CleanOrderNoteSizePrefix(c.GhiChu),
                trangThaiMon = c.TrangThaiMon
            });

            return Ok(new
            {
                hasOrder = true,
                maHoaDon = hoaDon.MaHoaDon,
                gioTao = FormatVietnamLocalTime(hoaDon.NgayTao),
                tongTien = hoaDon.TongTien,
                items,
                paymentRequested,
                paymentStatus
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
        public string? ValidationError { get; set; }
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

    public class RobotLiveConversationRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public string UserText { get; set; } = string.Empty;
        public string AssistantText { get; set; } = string.Empty;
    }

    public class RobotComboAddRequest
    {
        public int MaBan { get; set; }
        public string? QrToken { get; set; }
        public List<RobotComboAddItemRequest> Items { get; set; } = new();
    }

    public class RobotComboAddItemRequest
    {
        public int MaSanPham { get; set; }
        public int SoLuong { get; set; } = 1;
        public string? Size { get; set; } = "M";
        public string? GhiChu { get; set; }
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